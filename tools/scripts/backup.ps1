[CmdletBinding()]
param(
    [ValidateSet("podman")]
    [string]$Engine = "podman",
    # Diretório do operador para as cópias gerenciadas (fora do repositório e fora da raiz web).
    [Parameter(Mandatory = $true)]
    [string]$Destination,
    [ValidateRange(1, 3650)]
    [int]$RetentionDays = 30,
    # Aplica retenção e prazos de exclusão às cópias existentes (rodar ao menos diariamente).
    [switch]$Prune,
    # Só aplica a retenção, sem criar cópia nova.
    [switch]$PruneOnly,
    [ValidatePattern("^[a-zA-Z0-9][a-zA-Z0-9_./:@-]*$")]
    [string]$Image = "local/garagemotor-api:dev",
    # Imagem de produção (`deploy/Dockerfile.api`, alvo production) em vez da imagem de desenvolvimento.
    [switch]$Production,
    [ValidatePattern("^[a-zA-Z0-9][a-zA-Z0-9_.-]*$")]
    [string]$DatabaseNetwork = "identity-client",
    [ValidatePattern("^[a-zA-Z0-9][a-zA-Z0-9_.-]*$")]
    [string]$FilesVolume = "garagemotor_garagemotor-api-files"
)

# Backup operacional (T064): banco e volume privados num snapshot consistente com manifesto e checksums. A ferramenta
# roda dentro da imagem da API, com o arquivo externo de configuração entregue pelo engine (este script nunca o lê nem
# exibe). Com a API em execução, a escrita é pausada (503 com Retry-After) e drenada antes do snapshot; a pausa é sempre
# liberada. A cópia é registrada no catálogo operacional, que aplica a retenção e os prazos de exclusão.
$ErrorActionPreference = 'Stop'
if (-not [OperatingSystem]::IsLinux()) { throw 'Backup validado somente em Linux.' }
$rootless = & $Engine info --format '{{.Host.Security.Rootless}}' 2>$null
if ($LASTEXITCODE -ne 0 -or "$rootless".Trim() -ne 'true') { throw 'Podman rootless é obrigatório.' }

$secretPath = [System.IO.Path]::GetFullPath((Join-Path $HOME '.microsoft/usersecrets/GarageMotor/.env'))
if (-not (Test-Path -LiteralPath $secretPath -PathType Leaf)) { throw 'Configuração externa ausente; o conteúdo não foi lido.' }
$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$target = [System.IO.Path]::GetFullPath($Destination)
if ($target.StartsWith($repositoryRoot + [System.IO.Path]::DirectorySeparatorChar, [StringComparison]::Ordinal) -or $target -eq $repositoryRoot) {
    throw 'O destino das cópias não pode ficar dentro do repositório.'
}
if (-not (Test-Path -LiteralPath $target)) {
    New-Item -ItemType Directory -Path $target | Out-Null
    [System.IO.File]::SetUnixFileMode($target, [System.IO.UnixFileMode]::UserRead -bor [System.IO.UnixFileMode]::UserWrite -bor [System.IO.UnixFileMode]::UserExecute)
}

$dll = if ($Production) { '/app/GarageMotor.Api.dll' } else { '/workspace/backend/GarageMotor.Api/bin/Debug/net10.0/GarageMotor.Api.dll' }
function Invoke-Ops([string[]]$Arguments, [string]$Mode) {
    $run = @('run', '--rm', '--user', '0:0', '--network', $DatabaseNetwork, '--env-file', $secretPath,
        '-v', "${FilesVolume}:/var/lib/garagemotor/files:$Mode", '-v', "${target}:/backups:Z", '--entrypoint', 'dotnet', $Image, $dll, 'ops')
    $output = & $Engine @($run + $Arguments) 2>$null
    $code = $LASTEXITCODE
    $line = @($output | Where-Object { "$_".StartsWith('{') } | Select-Object -Last 1)
    $result = if ($line.Count -gt 0) { $line[0] | ConvertFrom-Json } else { $null }
    if ($code -ne 0 -or $null -eq $result -or $result.status -ne 'ok') {
        $reason = if ($null -ne $result -and $result.error) { $result.error } else { 'tool-failed' }
        throw "Etapa '$($Arguments[0])' falhou: $reason. A pausa de escrita foi liberada; nenhuma credencial foi exibida."
    }
    return $result.summary
}

if (-not $PruneOnly) {
    $apiRunning = @(& $Engine ps --filter 'label=com.docker.compose.project=garagemotor' --filter 'label=com.docker.compose.service=api' --format '{{.Names}}' 2>$null | Where-Object { $_ }).Count -gt 0
    $location = 'garagemotor-' + [DateTime]::UtcNow.ToString('yyyyMMdd\THHmmss\Z', [Globalization.CultureInfo]::InvariantCulture)
    $arguments = @('backup', '--destination', '/backups', '--location', $location, '--retention-days', "$RetentionDays")
    if (-not $apiRunning) { $arguments += '--api-stopped' }
    $summary = Invoke-Ops $arguments 'ro'
    Write-Output "Cópia '$location' criada e registrada: $($summary.tables) tabelas, $($summary.rows) linhas, $($summary.files) arquivos, $($summary.garages) garagens."
}

if ($Prune -or $PruneOnly) {
    $pruned = Invoke-Ops @('prune', '--destination', '/backups') 'ro'
    Write-Output "Retenção aplicada: $($pruned.expired) vencidas removidas, $($pruned.reprocessed) reprocessadas sem garagens excluídas, $($pruned.discarded) descartadas, $($pruned.overdue) fora do prazo."
}
