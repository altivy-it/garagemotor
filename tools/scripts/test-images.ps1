[CmdletBinding()]
param(
    [ValidateSet("podman")]
    [string]$Engine = "podman",
    # Versão anterior para upgrade/rollback (commit ou branch local). O padrão é a linha principal já publicada no repo.
    [string]$Baseline = "main",
    # Caminho opcional para a saída dos estágios (sem segredos: senhas e chaves efêmeras nunca são impressas).
    [string]$LogPath
)

# Smoke e compatibilidade das imagens (T077), numa instalação própria isolada e descartável:
# - imagens de produção da API e da web (bases fixadas por digest) e a API da versão anterior construída do commit
#   `$Baseline`;
# - rede interna do Podman sem porta publicada; só a borda TLS (`deploy/nginx.selfhosted.conf`) atende, com CA e
#   certificado efêmeros, e o runner Playwright valida a cadeia (sem bypass);
# - PostgreSQL efêmero (tmpfs) com roles sem superusuário, migrations da versão anterior e depois as atuais;
# - estágios baseline -> expanded -> upgraded -> rollback -> reupgraded sobre o mesmo banco e volumes, sem perda;
# - conferências do runtime: usuário não-root, sem SDK, rootfs somente leitura e sem capabilities.
# Nada toca o banco, o gateway ou as redes compartilhados. Tudo é removido ao fim.
$ErrorActionPreference = 'Stop'
if (-not [OperatingSystem]::IsLinux()) { throw 'Smoke de imagens validado somente em Linux.' }
$rootless = & $Engine info --format '{{.Host.Security.Rootless}}' 2>$null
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
function Invoke-Engine([string[]]$Arguments, [string]$Failure) {
    & $Engine @Arguments *> $null
    if ($LASTEXITCODE -ne 0) { throw $Failure }
}
function Write-PrivateFile([string]$Path, [string[]]$Lines) {
    $stream = [System.IO.File]::Open($Path, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
    try {
        [System.IO.File]::SetUnixFileMode($Path, [System.IO.UnixFileMode]::UserRead -bor [System.IO.UnixFileMode]::UserWrite)
        $bytes = [System.Text.Encoding]::UTF8.GetBytes(($Lines -join "`n") + "`n")
        $stream.Write($bytes, 0, $bytes.Length)
    }
    finally { $stream.Dispose() }
}

Push-Location $repositoryRoot
try {
    $baselineCommit = (& git rev-parse --verify --quiet "$Baseline^{commit}")
    if ($LASTEXITCODE -ne 0 -or -not $baselineCommit) { throw "Versão anterior inexistente: $Baseline" }
    $baselineCommit = "$baselineCommit".Trim()
    $currentCommit = (& git rev-parse HEAD).Trim()
}
finally { Pop-Location }
if ($baselineCommit -eq $currentCommit) { throw 'A versão anterior precisa ser diferente do commit atual.' }

$suffix = [Convert]::ToHexString([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(4)).ToLowerInvariant()
$network = "garagemotor-images-$suffix"
$subnetOctet = 200 + [System.Security.Cryptography.RandomNumberGenerator]::GetInt32(0, 50)
$subnet = "10.231.$subnetOctet.0/24"
$edgeAddress = "10.231.$subnetOctet.10"
$names = @{ Postgres = "gm-images-pg-$suffix"; Api = "gm-images-api-$suffix"; Web = "gm-images-web-$suffix"; Edge = "gm-images-edge-$suffix" }
$volumes = @{ Keys = "gm-images-keys-$suffix"; Files = "gm-images-files-$suffix" }
$images = @{ Current = "local/garagemotor-api:smoke-$suffix"; Baseline = "local/garagemotor-api:smoke-baseline-$suffix"; Web = "local/garagemotor-web:smoke-$suffix" }
$private = Join-Path ([System.IO.Path]::GetTempPath()) "garagemotor-images-$suffix"
$hostName = 'garagemotor.test'
$publicOrigin = "https://${hostName}:8443"
$superPassword = New-Secret
$runtimePassword = New-Secret
$migrationPassword = New-Secret
$certificatePassword = New-Secret
$checks = [System.Collections.Generic.List[string]]::new()

function Invoke-Psql([string]$Database, [string]$Sql) {
    $start = [System.Diagnostics.ProcessStartInfo]::new($Engine)
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in @('exec', '--interactive', $names.Postgres, 'psql', '-X', '--username', 'postgres', '--dbname', $Database, '--set', 'ON_ERROR_STOP=1', '--no-align', '--tuples-only', '--quiet')) {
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
        if ($process.ExitCode -ne 0) { throw 'Etapa PostgreSQL do smoke falhou; detalhes suprimidos.' }
        return $output.GetAwaiter().GetResult().Trim()
    }
    finally { $process.Dispose() }
}

function Invoke-Migrations([string]$Directory) {
    $files = @(Get-ChildItem -LiteralPath $Directory -Filter '*.sql' -File | Sort-Object Name)
    if ($files.Count -eq 0 -or @($files | Where-Object { $_.Name -notmatch '^\d{3}_[a-z0-9_]+\.sql$' }).Count -gt 0) { throw 'Migrations inválidas.' }
    foreach ($file in $files) { [void](Invoke-Psql 'garagemotor' (Get-Content -LiteralPath $file.FullName -Raw)) }
    return $files.Count
}

function New-Certificates {
    $now = [DateTimeOffset]::UtcNow
    $caKey = [System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    $caRequest = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=GarageMotor smoke CA', $caKey, [System.Security.Cryptography.HashAlgorithmName]::SHA256)
    $caRequest.CertificateExtensions.Add([System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($true, $true, 0, $true))
    $caRequest.CertificateExtensions.Add([System.Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new([System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyCertSign -bor [System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::CrlSign, $true))
    $ca = $caRequest.CreateSelfSigned($now.AddMinutes(-5), $now.AddDays(1))

    $leafKey = [System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    $leafRequest = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new("CN=$hostName", $leafKey, [System.Security.Cryptography.HashAlgorithmName]::SHA256)
    $san = [System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
    $san.AddDnsName($hostName)
    $leafRequest.CertificateExtensions.Add($san.Build())
    $leafRequest.CertificateExtensions.Add([System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($false, $false, 0, $true))
    $usage = [System.Security.Cryptography.OidCollection]::new()
    [void]$usage.Add([System.Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.1'))
    $leafRequest.CertificateExtensions.Add([System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($usage, $false))
    $leaf = $leafRequest.Create($ca, $now.AddMinutes(-5), $now.AddDays(1), [System.Security.Cryptography.RandomNumberGenerator]::GetBytes(12))

    $tls = Join-Path $private 'tls'
    New-Item -ItemType Directory -Path $tls | Out-Null
    Write-PrivateFile (Join-Path $tls 'tls.crt') @($leaf.ExportCertificatePem())
    Write-PrivateFile (Join-Path $tls 'tls.key') @($leafKey.ExportPkcs8PrivateKeyPem())
    $trust = Join-Path $private 'trust'
    New-Item -ItemType Directory -Path $trust | Out-Null
    Write-PrivateFile (Join-Path $trust 'rootCA.pem') @($ca.ExportCertificatePem())

    # Certificado efêmero do Data Protection (não é TLS nem chave Android); descartado com o diretório privado.
    $rsa = [System.Security.Cryptography.RSA]::Create(3072)
    $protectionRequest = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=GarageMotor smoke data protection', $rsa, [System.Security.Cryptography.HashAlgorithmName]::SHA256, [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $protection = $protectionRequest.CreateSelfSigned($now.AddMinutes(-5), $now.AddDays(1))
    return [Convert]::ToBase64String($protection.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Pkcs12, $certificatePassword))
}

function Start-Api([string]$Image) {
    & $Engine rm -f $names.Api *> $null
    Invoke-Engine @('run', '-d', '--name', $names.Api, '--network', $network, '--network-alias', 'garagemotor-api', '--platform', $platform,
        '--read-only', '--tmpfs', '/tmp:rw,size=64m', '--cap-drop', 'ALL', '--security-opt', 'no-new-privileges',
        '-v', "$($volumes.Keys):/var/lib/garagemotor/keys", '-v', "$($volumes.Files):/var/lib/garagemotor/files",
        '--env-file', (Join-Path $private 'api.env'), $Image) 'API não pôde ser iniciada.'
    # A borda resolve o nome da API ao carregar a configuração; recarregar após a troca de container.
    if (@(& $Engine ps --filter "name=^$($names.Edge)$" --format '{{.Names}}').Count -eq 1) {
        Invoke-Engine @('exec', $names.Edge, 'nginx', '-s', 'reload') 'Borda não recarregou após a troca da API.'
    }
}

function Invoke-Stage([string]$Stage) {
    $arguments = @('run', '--rm', '--platform', $platform, '--pull=missing', '--user', '0:0', '--network', $network,
        '-v', "${repositoryRoot}:/workspace:Z", '-v', "$(Join-Path $private 'trust'):/trust:ro,Z", '-v', "$(Join-Path $private 'state'):/smoke-state:Z",
        '--env', "GARAGEMOTOR_SMOKE_URL=$publicOrigin/", '--env', "GARAGEMOTOR_SMOKE_STAGE=$Stage", '--env', 'GARAGEMOTOR_SMOKE_STATE=/smoke-state/state.json',
        '--env', "PWTEST_CACHE_DIR=/tmp/garagemotor-smoke-$suffix")
    foreach ($proxy in @('HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY', 'http_proxy', 'https_proxy', 'all_proxy')) { $arguments += @('--env', "$proxy=") }
    $arguments += @('-w', '/workspace/frontend/tests', (Get-Image 'playwright-test-runner'), 'node', 'integrated/run-image-smoke.cjs')
    if ($LogPath) { & $Engine @arguments *>> $LogPath } else { & $Engine @arguments *> $null }
    if ($LASTEXITCODE -ne 0) { throw "Estágio $Stage do smoke falhou." }
    $checks.Add("estágio $Stage aprovado")
}

$exitCode = 1
$work = Join-Path $private 'baseline-source'
New-Item -ItemType Directory -Path $private | Out-Null
[System.IO.File]::SetUnixFileMode($private, [System.IO.UnixFileMode]::UserRead -bor [System.IO.UnixFileMode]::UserWrite -bor [System.IO.UnixFileMode]::UserExecute)
try {
    if ($LogPath) { Set-Content -LiteralPath $LogPath -Value "smoke de imagens: atual $($currentCommit.Substring(0, 12)), anterior $($baselineCommit.Substring(0, 12))" }

    # Imagens: atual (API e web) e API anterior construída da fonte exata do commit anterior.
    $sdk = Get-Image 'dotnet-sdk-lockfile-runner'
    $aspnet = Get-Image 'dotnet-aspnet-runtime'
    Invoke-Engine @('build', '--platform', $platform, '--pull=missing', '-f', 'deploy/Dockerfile.api', '--target', 'production',
        '--build-arg', "DOTNET_SDK_IMAGE=$sdk", '--build-arg', "ASPNET_RUNTIME_IMAGE=$aspnet", '-t', $images.Current, $repositoryRoot) 'Build da API atual falhou.'
    Invoke-Engine @('build', '--platform', $platform, '--pull=missing', '-f', 'deploy/Dockerfile.web', '--target', 'production',
        '--build-arg', "NODE_IMAGE=$(Get-Image 'node-lockfile-runner')", '--build-arg', "NGINX_IMAGE=$(Get-Image 'nginx')", '-t', $images.Web, $repositoryRoot) 'Build da web atual falhou.'
    New-Item -ItemType Directory -Path $work | Out-Null
    $archive = Join-Path $private 'baseline.tar'
    Push-Location $repositoryRoot
    try {
        & git archive --format=tar -o $archive $baselineCommit
        if ($LASTEXITCODE -ne 0) { throw 'Fonte da versão anterior não pôde ser extraída.' }
    }
    finally { Pop-Location }
    & tar -xf $archive -C $work
    if ($LASTEXITCODE -ne 0) { throw 'Fonte da versão anterior não pôde ser extraída.' }
    Invoke-Engine @('build', '--platform', $platform, '--pull=missing', '-f', 'deploy/Dockerfile.api', '--target', 'production',
        '--build-arg', "DOTNET_SDK_IMAGE=$sdk", '--build-arg', "ASPNET_RUNTIME_IMAGE=$aspnet", '-t', $images.Baseline, $work) 'Build da API anterior falhou.'

    # Runtime: não-root, sem SDK, sem compilador e sem configuração privada; web não-root.
    foreach ($image in @($images.Current, $images.Baseline)) {
        $user = (& $Engine image inspect --format '{{.Config.User}}' $image).Trim()
        if ($user -ne '1654:1654') { throw 'Imagem da API não roda como UID 1654.' }
    }
    if ((& $Engine image inspect --format '{{.Config.User}}' $images.Web).Trim() -ne '101:101') { throw 'Imagem web não roda como UID 101.' }
    $sdks = & $Engine run --rm --network none --entrypoint dotnet $images.Current --list-sdks 2>$null
    if (-not [string]::IsNullOrWhiteSpace("$sdks")) { throw 'Imagem de produção da API contém SDK.' }
    $checks.Add('runtime não-root (API 1654, web 101) e sem SDK')

    # Rede interna sem porta publicada; PostgreSQL efêmero com roles sem superusuário.
    Invoke-Engine @('network', 'create', '--internal', '--subnet', $subnet, $network) 'Rede interna do smoke não pôde ser criada.'
    Invoke-Engine @('volume', 'create', $volumes.Keys) 'Volume de chaves não pôde ser criado.'
    Invoke-Engine @('volume', 'create', $volumes.Files) 'Volume de arquivos não pôde ser criado.'
    Write-PrivateFile (Join-Path $private 'postgres.env') @("POSTGRES_PASSWORD=$superPassword")
    Invoke-Engine @('run', '-d', '--name', $names.Postgres, '--network', $network, '--network-alias', 'postgres', '--tmpfs', '/var/lib/postgresql:rw,size=512m',
        '--env-file', (Join-Path $private 'postgres.env'), '--platform', $platform, '--pull=missing', (Get-Image 'postgresql')) 'PostgreSQL efêmero não pôde ser iniciado.'
    $ready = $false
    for ($attempt = 0; $attempt -lt 60 -and -not $ready; $attempt++) {
        try { [void](Invoke-Psql 'postgres' 'SELECT 1;'); $ready = $true } catch { Start-Sleep -Seconds 1 }
    }
    if (-not $ready) { throw 'PostgreSQL efêmero não ficou pronto.' }
    [void](Invoke-Psql 'postgres' @"
CREATE ROLE garagemotor_runtime LOGIN PASSWORD '$runtimePassword' NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS;
CREATE ROLE garagemotor_migrations LOGIN PASSWORD '$migrationPassword' NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS;
CREATE DATABASE garagemotor OWNER garagemotor_migrations;
REVOKE ALL ON DATABASE garagemotor FROM PUBLIC;
GRANT CONNECT ON DATABASE garagemotor TO garagemotor_runtime, garagemotor_migrations;
"@)
    $baselineMigrations = Invoke-Migrations (Join-Path $work 'backend/GarageMotor.Api/Migrations')
    $checks.Add("schema da versão anterior: $baselineMigrations migrations")

    $protection = New-Certificates
    New-Item -ItemType Directory -Path (Join-Path $private 'state') | Out-Null
    Write-PrivateFile (Join-Path $private 'api.env') @(
        'ASPNETCORE_URLS=http://+:8080',
        "ConnectionStrings__GarageMotor=Host=postgres;Port=5432;Database=garagemotor;Username=garagemotor_runtime;Password=$runtimePassword;Search Path=garagemotor",
        "ConnectionStrings__GarageMotorMigrations=Host=postgres;Port=5432;Database=garagemotor;Username=garagemotor_migrations;Password=$migrationPassword;Search Path=garagemotor",
        "Security__TrustedOrigins__0=$publicOrigin",
        "Security__TrustedProxy=$edgeAddress",
        'Security__DataProtection__KeysPath=/var/lib/garagemotor/keys',
        "Security__DataProtection__CertificateBase64=$protection",
        "Security__DataProtection__CertificatePassword=$certificatePassword",
        'Storage__AttachmentsPath=/var/lib/garagemotor/files'
    )

    Start-Api $images.Baseline
    Invoke-Engine @('run', '-d', '--name', $names.Web, '--network', $network, '--network-alias', 'garagemotor-web', '--platform', $platform,
        '--read-only', '--tmpfs', '/tmp:rw,size=16m', '--cap-drop', 'ALL', '--security-opt', 'no-new-privileges', $images.Web) 'Web não pôde ser iniciada.'
    # A API precisa existir antes da borda resolver o nome; ela sobe antes e a borda espera os dois.
    Start-Sleep -Seconds 2
    Invoke-Engine @('run', '-d', '--name', $names.Edge, '--network', $network, '--ip', $edgeAddress, '--network-alias', $hostName, '--platform', $platform,
        '--read-only', '--tmpfs', '/tmp:rw,size=16m', '--tmpfs', '/var/cache/nginx:rw,size=16m', '--tmpfs', '/var/run:rw,size=1m',
        '-v', "$(Join-Path $repositoryRoot 'deploy/nginx.selfhosted.conf'):/etc/nginx/nginx.conf:ro,Z", '-v', "$(Join-Path $private 'tls'):/etc/garagemotor/tls:ro,Z",
        (Get-Image 'nginx')) 'Borda TLS não pôde ser iniciada.'

    Invoke-Stage 'baseline'
    # Expand: migrations atuais com a API anterior no ar; ela continua lendo e escrevendo no schema expandido.
    $currentMigrations = Invoke-Migrations (Join-Path $repositoryRoot 'backend/GarageMotor.Api/Migrations')
    $checks.Add("upgrade expand-only: $currentMigrations migrations com a API anterior ativa")
    Invoke-Stage 'expanded'
    Start-Api $images.Current
    Invoke-Stage 'upgraded'
    Start-Api $images.Baseline
    Invoke-Stage 'rollback'
    Start-Api $images.Current
    Invoke-Stage 'reupgraded'

    # Sem borda pública além da TLS: rede interna e nenhum container com porta publicada no host.
    if ((& $Engine network inspect --format '{{.Internal}}' $network).Trim() -ne 'true') { throw 'Rede do smoke não é interna.' }
    foreach ($container in $names.Values) {
        $ports = & $Engine port $container 2>$null
        if (-not [string]::IsNullOrWhiteSpace("$ports")) { throw 'Container do smoke publicou porta no host.' }
    }
    $checks.Add('rede interna, nenhuma porta publicada; só a borda TLS atende web e /api/v1')
    $exitCode = 0
}
finally {
    foreach ($container in $names.Values) { & $Engine rm -f $container *> $null }
    foreach ($volume in $volumes.Values) { & $Engine volume rm -f $volume *> $null }
    & $Engine network rm $network *> $null
    foreach ($image in $images.Values) { & $Engine rmi -f $image *> $null }
    if (Test-Path -LiteralPath $private) { Remove-Item -LiteralPath $private -Recurse -Force }
}

if ($exitCode -ne 0) { throw 'Smoke de imagens falhou; consulte o log informado, que não contém credenciais.' }
Write-Output "Smoke de imagens aprovado ($($checks.Count) verificações): $($checks -join '; '). Recursos efêmeros removidos; nenhuma credencial exibida."
