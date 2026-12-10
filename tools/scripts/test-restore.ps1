[CmdletBinding()]
param(
    [ValidateSet("podman")]
    [string]$Engine = "podman",
    # Caminho opcional para a saída do dotnet test (sem segredos: as senhas efêmeras nunca são impressas).
    [string]$LogPath
)

# Perfil `restore` (T059/T064): PostgreSQL efêmero e isolado (rede interna, dados em tmpfs, senhas geradas aqui e
# descartadas), com banco de origem e banco de destino vazio criados pelas migrations do produto; executa os testes
# `Category=Restore` com arquivos reais num container do SDK fixado. Não toca o banco nem o gateway compartilhados.
$ErrorActionPreference = 'Stop'
if (-not [OperatingSystem]::IsLinux()) { throw 'Perfil restore validado somente em Linux.' }
$rootless = & podman info --format '{{.Host.Security.Rootless}}' 2>$null
if ($LASTEXITCODE -ne 0 -or "$rootless".Trim() -ne 'true') { throw 'Podman rootless é obrigatório.' }

$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$lock = Get-Content -LiteralPath (Join-Path $repositoryRoot 'deploy/images.lock.json') -Raw | ConvertFrom-Json
$platform = 'linux/amd64'
function Get-Image([string]$Component) {
    $entry = $lock.images | Where-Object component -eq $Component | Select-Object -First 1
    if ($null -eq $entry) { throw "Imagem ausente do lock: $Component" }
    $digest = $entry.digestsByPlatform.PSObject.Properties[$platform]
    if ($null -eq $digest) { throw "Imagem sem digest para ${platform}: $Component" }
    return "$($entry.image)@$($digest.Value)"
}
function New-Secret { return [Convert]::ToHexString([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(24)).ToLowerInvariant() }

$suffix = [Convert]::ToHexString([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(4)).ToLowerInvariant()
$network = "garagemotor-restore-test-$suffix"
$pgContainer = "garagemotor-restore-pg-$suffix"
$private = Join-Path ([System.IO.Path]::GetTempPath()) "garagemotor-restore-$suffix"
$superPassword = New-Secret
$runtimePassword = New-Secret
$migrationPassword = New-Secret

function Write-PrivateFile([string]$Path, [string[]]$Lines) {
    $stream = [System.IO.File]::Open($Path, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
    try {
        [System.IO.File]::SetUnixFileMode($Path, [System.IO.UnixFileMode]::UserRead -bor [System.IO.UnixFileMode]::UserWrite)
        $bytes = [System.Text.Encoding]::UTF8.GetBytes(($Lines -join "`n") + "`n")
        $stream.Write($bytes, 0, $bytes.Length)
    }
    finally { $stream.Dispose() }
}

function Invoke-Psql([string]$Database, [string]$Sql) {
    $start = [System.Diagnostics.ProcessStartInfo]::new($Engine)
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in @('exec', '--interactive', $pgContainer, 'psql', '-X', '--username', 'postgres', '--dbname', $Database, '--set', 'ON_ERROR_STOP=1', '--no-align', '--tuples-only', '--quiet')) {
        $start.ArgumentList.Add($argument)
    }
    $process = [System.Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $errors = $process.StandardError.ReadToEndAsync()
        $process.StandardInput.WriteLine($Sql)
        $process.StandardInput.Close()
        if (-not $process.WaitForExit(120000)) { $process.Kill($true); throw 'psql excedeu o tempo limite.' }
        [void]$errors.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) { throw 'Etapa PostgreSQL do perfil restore falhou; detalhes suprimidos.' }
        return $output.GetAwaiter().GetResult().Trim()
    }
    finally { $process.Dispose() }
}

$exitCode = 1
New-Item -ItemType Directory -Path $private | Out-Null
[System.IO.File]::SetUnixFileMode($private, [System.IO.UnixFileMode]::UserRead -bor [System.IO.UnixFileMode]::UserWrite -bor [System.IO.UnixFileMode]::UserExecute)
try {
    $databaseEnv = Join-Path $private 'postgres.env'
    Write-PrivateFile $databaseEnv @("POSTGRES_PASSWORD=$superPassword")
    & $Engine network create --internal $network *> $null
    if ($LASTEXITCODE -ne 0) { throw 'Rede interna do perfil restore não pôde ser criada.' }
    & $Engine run -d --name $pgContainer --network $network --network-alias postgres --tmpfs /var/lib/postgresql:rw,size=512m --env-file $databaseEnv --platform $platform --pull=missing (Get-Image 'postgresql') *> $null
    if ($LASTEXITCODE -ne 0) { throw 'PostgreSQL efêmero não pôde ser iniciado.' }

    $ready = $false
    for ($attempt = 0; $attempt -lt 60 -and -not $ready; $attempt++) {
        & $Engine exec $pgContainer pg_isready -U postgres -d postgres *> $null
        $ready = $LASTEXITCODE -eq 0
        if (-not $ready) { Start-Sleep -Seconds 1 }
    }
    if (-not $ready) { throw 'PostgreSQL efêmero não ficou pronto.' }
    # pg_isready responde antes do fim do bootstrap da imagem; confirma com uma consulta real.
    for ($attempt = 0; $attempt -lt 30; $attempt++) {
        try { [void](Invoke-Psql 'postgres' 'SELECT 1;'); break } catch { Start-Sleep -Seconds 1 }
    }

    [void](Invoke-Psql 'postgres' @"
CREATE ROLE garagemotor_runtime LOGIN PASSWORD '$runtimePassword' NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS;
CREATE ROLE garagemotor_migrations LOGIN PASSWORD '$migrationPassword' NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS;
CREATE DATABASE garagemotor OWNER garagemotor_migrations;
CREATE DATABASE garagemotor_restore_target OWNER garagemotor_migrations;
REVOKE ALL ON DATABASE garagemotor FROM PUBLIC;
REVOKE ALL ON DATABASE garagemotor_restore_target FROM PUBLIC;
GRANT CONNECT ON DATABASE garagemotor TO garagemotor_runtime, garagemotor_migrations;
GRANT CONNECT ON DATABASE garagemotor_restore_target TO garagemotor_runtime, garagemotor_migrations;
"@)
    $migrations = @(Get-ChildItem -LiteralPath (Join-Path $repositoryRoot 'backend/GarageMotor.Api/Migrations') -Filter '*.sql' -File | Sort-Object Name)
    if ($migrations.Count -eq 0 -or @($migrations | Where-Object { $_.Name -notmatch '^\d{3}_[a-z0-9_]+\.sql$' }).Count -gt 0) { throw 'Migrations do produto inválidas.' }
    foreach ($target in @('garagemotor', 'garagemotor_restore_target')) {
        foreach ($migration in $migrations) { [void](Invoke-Psql $target (Get-Content -LiteralPath $migration.FullName -Raw)) }
    }

    $testEnv = Join-Path $private 'tests.env'
    Write-PrivateFile $testEnv @(
        "ConnectionStrings__GarageMotor=Host=postgres;Port=5432;Database=garagemotor;Username=garagemotor_runtime;Password=$runtimePassword;Search Path=garagemotor",
        "ConnectionStrings__GarageMotorMigrations=Host=postgres;Port=5432;Database=garagemotor;Username=garagemotor_migrations;Password=$migrationPassword;Search Path=garagemotor",
        "ConnectionStrings__GarageMotorRestoreTarget=Host=postgres;Port=5432;Database=garagemotor_restore_target;Username=garagemotor_migrations;Password=$migrationPassword;Search Path=garagemotor"
    )
    $arguments = @('run', '--rm', '--platform', $platform, '--pull=missing', '--user', '0:0', '--network', $network,
        '-v', "${repositoryRoot}:/workspace:Z", '-v', 'garagemotor-nuget-cache:/root/.nuget/packages', '--env-file', $testEnv,
        '-w', '/workspace', (Get-Image 'dotnet-sdk-lockfile-runner'),
        'dotnet', 'test', 'backend/GarageMotor.Tests/GarageMotor.Tests.csproj', '--filter-trait', 'Category=Restore', '--property:RestoreLockedMode=true')
    if ($LogPath) { & $Engine @arguments *> $LogPath } else { & $Engine @arguments *> $null }
    $exitCode = $LASTEXITCODE
}
finally {
    & $Engine rm -f $pgContainer *> $null
    & $Engine network rm $network *> $null
    if (Test-Path -LiteralPath $private) { Remove-Item -LiteralPath $private -Recurse -Force }
}

if ($exitCode -ne 0) { throw 'Testes do perfil restore falharam; consulte o log informado, que não contém credenciais.' }
Write-Output 'Perfil restore: origem e destino efêmeros, testes Restore aprovados; recursos removidos e nenhuma credencial exibida.'
