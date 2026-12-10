[CmdletBinding()]
param(
    [ValidateSet("podman")]
    [string]$Engine = "podman",
    # Diretório de uma cópia criada por backup.ps1.
    [Parameter(Mandatory = $true)]
    [string]$BackupPath,
    # Artefato independente da autoridade de exclusões (ops deletion-state) quando a origem não está disponível. Com a
    # origem disponível e sem este parâmetro, o estado atual é capturado da própria origem, autenticado.
    [string]$DeletionStatePath,
    [ValidateRange(1, 60)]
    [int]$MaxAuthorityAgeMinutes = 15,
    # Promove o destino restaurado (troca de banco e de arquivos) depois de validado; sem isto o destino fica isolado.
    [switch]$Promote,
    # Remove o destino isolado depois da validação (ensaio de restauração).
    [switch]$DiscardAfterValidation,
    [ValidatePattern("^[a-zA-Z0-9][a-zA-Z0-9_./:@-]*$")]
    [string]$Image = "local/garagemotor-api:dev",
    [switch]$Production,
    [ValidatePattern("^[a-zA-Z0-9][a-zA-Z0-9_.-]*$")]
    [string]$DatabaseNetwork = "identity-client",
    [ValidatePattern("^[a-zA-Z0-9][a-zA-Z0-9_.-]*$")]
    [string]$FilesVolume = "garagemotor_garagemotor-api-files",
    [ValidatePattern("^[a-zA-Z0-9][a-zA-Z0-9_.-]*$")]
    [string]$KeysVolume = "garagemotor_garagemotor-api-keys"
)

# Restauração (T064, FR-023): primeiro num destino isolado e vazio (banco `garagemotor_restore_*` e volume novo), nunca
# sobre a origem. A ferramenta confere a cópia, exige a autoridade de exclusões atual fora do dump (autenticada, mesma
# origem, cobertura desde antes do snapshot, atualidade e sequência coordenada), reaplica as exclusões, invalida sessões e
# códigos e só então o destino pode ser promovido. Qualquer bloqueio remove o destino isolado e mantém a origem intacta.
$ErrorActionPreference = 'Stop'
if (-not [OperatingSystem]::IsLinux()) { throw 'Restauração validada somente em Linux.' }
if ($Promote -and $DiscardAfterValidation) { throw 'Escolha promover ou descartar, não ambos.' }
$rootless = & $Engine info --format '{{.Host.Security.Rootless}}' 2>$null
if ($LASTEXITCODE -ne 0 -or "$rootless".Trim() -ne 'true') { throw 'Podman rootless é obrigatório.' }

$secretPath = [System.IO.Path]::GetFullPath((Join-Path $HOME '.microsoft/usersecrets/GarageMotor/.env'))
if (-not (Test-Path -LiteralPath $secretPath -PathType Leaf)) { throw 'Configuração externa ausente; o conteúdo não foi lido.' }
$copy = [System.IO.Path]::GetFullPath($BackupPath)
if (-not (Test-Path -LiteralPath (Join-Path $copy 'manifest.json') -PathType Leaf)) { throw 'Cópia inexistente ou incompleta.' }
$copyRoot = Split-Path -Parent $copy
$copyName = Split-Path -Leaf $copy
$statePath = $null
if ($DeletionStatePath) {
    $statePath = [System.IO.Path]::GetFullPath($DeletionStatePath)
    if (-not (Test-Path -LiteralPath $statePath -PathType Leaf)) { throw 'Artefato da autoridade de exclusões ausente: a restauração é bloqueada.' }
}

$postgres = @(& $Engine ps --filter 'label=com.docker.compose.project=altivy-identity' --filter 'label=com.docker.compose.service=postgres' --format '{{.Names}}' 2>$null | Where-Object { $_ })
if ($postgres.Count -ne 1) { throw 'PostgreSQL compartilhado não pôde ser identificado de forma única.' }
$postgresContainer = $postgres[0]
$stamp = [DateTime]::UtcNow.ToString('yyyyMMddHHmmss', [Globalization.CultureInfo]::InvariantCulture)
$targetDatabase = "garagemotor_restore_$stamp"
$targetVolume = "garagemotor-restore-files-$stamp"
$private = Join-Path ([System.IO.Path]::GetTempPath()) "garagemotor-restore-$stamp"
$dll = if ($Production) { '/app/GarageMotor.Api.dll' } else { '/workspace/backend/GarageMotor.Api/bin/Debug/net10.0/GarageMotor.Api.dll' }

function Invoke-AdminPsql([string]$Database, [string]$Sql) {
    if ($Database -ne 'postgres' -and $Database -ne 'garagemotor' -and $Database -notmatch '^garagemotor_restore_\d{14}$') { throw 'Banco fora do escopo da restauração.' }
    $start = [System.Diagnostics.ProcessStartInfo]::new($Engine)
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $command = 'export PGPASSWORD="$POSTGRES_PASSWORD"; export PGOPTIONS="-c log_statement=none -c log_min_error_statement=panic"; exec psql -X --username "$POSTGRES_USER" --dbname "$1" --set ON_ERROR_STOP=1 --no-align --tuples-only --quiet'
    foreach ($argument in @('exec', '--interactive', $postgresContainer, '/bin/sh', '-c', $command, '--', $Database)) { $start.ArgumentList.Add($argument) }
    $process = [System.Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $errors = $process.StandardError.ReadToEndAsync()
        $process.StandardInput.WriteLine($Sql)
        $process.StandardInput.Close()
        if (-not $process.WaitForExit(300000)) { $process.Kill($true); throw 'Operação PostgreSQL excedeu o tempo limite.' }
        [void]$errors.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) { throw 'Operação PostgreSQL falhou; detalhes suprimidos.' }
        return $output.GetAwaiter().GetResult().Trim()
    }
    finally { $process.Dispose() }
}

function Invoke-Ops([string[]]$Arguments) {
    $run = @('run', '--rm', '--user', '0:0', '--network', $DatabaseNetwork, '--env-file', $secretPath,
        '-v', "${KeysVolume}:/var/lib/garagemotor/keys:ro", '-v', "${targetVolume}:/restore-files",
        '-v', "${copyRoot}:/backups:ro,z", '-v', "${private}:/state:Z", '--entrypoint', 'dotnet', $Image, $dll, 'ops')
    $output = & $Engine @($run + $Arguments) 2>$null
    $code = $LASTEXITCODE
    $line = @($output | Where-Object { "$_".StartsWith('{') } | Select-Object -Last 1)
    $result = if ($line.Count -gt 0) { $line[0] | ConvertFrom-Json } else { $null }
    if ($code -ne 0 -or $null -eq $result -or $result.status -ne 'ok') {
        $reason = if ($null -ne $result -and $result.error) { $result.error } else { 'tool-failed' }
        throw "Restauração bloqueada em '$($Arguments[0])': $reason. A origem permanece intacta."
    }
    return $result.summary
}

$created = $false
$volumeCreated = $false
$validated = $false
$promoted = $false
$stoppedApi = @()
New-Item -ItemType Directory -Path $private | Out-Null
[System.IO.File]::SetUnixFileMode($private, [System.IO.UnixFileMode]::UserRead -bor [System.IO.UnixFileMode]::UserWrite -bor [System.IO.UnixFileMode]::UserExecute)
try {
    if ((Invoke-AdminPsql 'postgres' "SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = '$targetDatabase');") -ne 'f') { throw 'Destino já existe; a restauração exige destino vazio.' }
    [void](Invoke-AdminPsql 'postgres' @"
CREATE DATABASE $targetDatabase OWNER garagemotor_migrations;
REVOKE ALL ON DATABASE $targetDatabase FROM PUBLIC;
GRANT CONNECT ON DATABASE $targetDatabase TO garagemotor_runtime, garagemotor_migrations;
"@)
    $created = $true
    $migrations = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot '../../backend/GarageMotor.Api/Migrations') -Filter '*.sql' -File | Sort-Object Name)
    foreach ($migration in $migrations) { [void](Invoke-AdminPsql $targetDatabase (Get-Content -LiteralPath $migration.FullName -Raw)) }
    & $Engine volume create $targetVolume *> $null
    if ($LASTEXITCODE -ne 0) { throw 'Volume de destino isolado não pôde ser criado.' }
    $volumeCreated = $true

    if ($Promote) {
        # Sem novas escritas até a promoção: a sequência da autoridade não avança entre a captura e a troca.
        $stoppedApi = @(& $Engine ps --filter 'label=com.docker.compose.project=garagemotor' --filter 'label=com.docker.compose.service=api' --format '{{.Names}}' 2>$null | Where-Object { $_ })
        foreach ($container in $stoppedApi) { & $Engine stop $container *> $null }
    }

    if ($statePath) {
        Copy-Item -LiteralPath $statePath -Destination (Join-Path $private 'deletion-state')
        $coordinate = @()
    }
    else {
        [void](Invoke-Ops @('deletion-state', '--output', '/state/deletion-state'))
        $coordinate = @('--coordinate-with-source')
    }

    $summary = Invoke-Ops (@('restore', '--snapshot', "/backups/$copyName", '--deletion-state', '/state/deletion-state',
            '--target-database', $targetDatabase, '--target-files', '/restore-files', '--max-authority-age-minutes', "$MaxAuthorityAgeMinutes") + $coordinate)
    $validated = $true
    Write-Output "Destino isolado validado: $($summary.tables) tabelas, $($summary.rows) linhas, $($summary.files) arquivos; $($summary.garagesRemoved) garagens excluídas reaplicadas."

    if ($Promote) {
        $connections = Invoke-AdminPsql 'postgres' "SELECT count(*) FROM pg_stat_activity WHERE datname IN ('garagemotor', '$targetDatabase') AND pid <> pg_backend_pid();"
        if ($connections -ne '0') { throw 'Há conexões abertas nos bancos envolvidos; a promoção não foi feita.' }
        $previous = "garagemotor_previous_$stamp"
        [void](Invoke-AdminPsql 'postgres' "ALTER DATABASE garagemotor RENAME TO $previous;")
        try { [void](Invoke-AdminPsql 'postgres' "ALTER DATABASE $targetDatabase RENAME TO garagemotor;") }
        catch { [void](Invoke-AdminPsql 'postgres' "ALTER DATABASE $previous RENAME TO garagemotor;"); throw }
        # Arquivos: o conteúdo anterior fica preservado no próprio volume para retorno; o restaurado passa a valer.
        & $Engine run --rm --user 0:0 -v "${FilesVolume}:/files" -v "${targetVolume}:/restored:ro" --entrypoint /bin/sh $Image -c "set -e; mkdir -m 0700 /files/previous-$stamp; for d in objects exports staging; do if [ -e /files/`$d ]; then mv /files/`$d /files/previous-$stamp/; fi; done; if [ -e /restored/objects ]; then cp -a /restored/objects /files/objects; else mkdir -m 0700 /files/objects; fi" *> $null
        if ($LASTEXITCODE -ne 0) { throw 'Troca de arquivos falhou depois da troca do banco; banco e arquivos anteriores estão preservados para retorno.' }
        $promoted = $true
        Write-Output "Destino promovido. Banco anterior preservado como '$previous' e arquivos anteriores em 'previous-$stamp' no volume; remova-os pelo procedimento operacional depois de conferir a instância."
    }
    elseif (-not $DiscardAfterValidation) {
        Write-Output "Destino isolado mantido para conferência: banco '$targetDatabase' e volume '$targetVolume' (não usados por nenhum serviço)."
    }
}
finally {
    foreach ($container in $stoppedApi) { & $Engine start $container *> $null }
    # Destino bloqueado ou descartado nunca fica disponível: banco e volume isolados são removidos.
    if (-not $promoted -and ($DiscardAfterValidation -or -not $validated)) {
        if ($created) { try { [void](Invoke-AdminPsql 'postgres' "DROP DATABASE IF EXISTS $targetDatabase;") } catch { Write-Warning 'Banco isolado não pôde ser removido; remova-o manualmente.' } }
        if ($volumeCreated) { & $Engine volume rm -f $targetVolume *> $null }
    }
    if (Test-Path -LiteralPath $private) { Remove-Item -LiteralPath $private -Recurse -Force }
}
