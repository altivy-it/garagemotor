# Funções comuns dos scripts Android (build-android.ps1 e test-android.ps1). Uso: dot-source com
# $Engine definido. As imagens são locais, derivadas dos hashes de deploy/images.lock.json, e
# nunca são publicadas.
$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$androidLock = Get-Content -LiteralPath (Join-Path $repositoryRoot 'deploy/images.lock.json') -Raw | ConvertFrom-Json
$androidPlatform = 'linux/amd64'

function Assert-RootlessEngine {
    $rootless = & $Engine info --format '{{.Host.Security.Rootless}}' 2>$null
    if ($LASTEXITCODE -ne 0 -or "$rootless".Trim() -ne 'true') { throw 'Podman rootless é obrigatório.' }
}
function Get-Entry([string]$Component) {
    $entry = $androidLock.images | Where-Object component -eq $Component | Select-Object -First 1
    if ($null -eq $entry) { throw "Componente ausente em deploy/images.lock.json: $Component" }
    return $entry
}
function Get-Image([string]$Component) {
    $entry = Get-Entry $Component
    $digest = $entry.digestsByPlatform.PSObject.Properties[$androidPlatform]
    if ($null -eq $digest) { throw "Imagem sem digest fixado para ${androidPlatform}: $Component" }
    return "$($entry.image)@$($digest.Value)"
}
function Invoke-Engine([string[]]$Arguments, [string]$Failure) {
    # Saída para o console, nunca para o pipeline: as funções retornam só a tag da imagem.
    & $Engine @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw $Failure }
}
function Get-Fingerprint([string[]]$Values) {
    $bytes = [System.Text.Encoding]::UTF8.GetBytes(($Values -join '|'))
    return [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($bytes)).Substring(0, 12).ToLowerInvariant()
}
function Use-LargeBuildTemp {
    # O commit das camadas do SDK passa de 1 GB; o temporário padrão (/var/tmp) pode não comportar.
    # Sem TMPDIR definido, usa uma pasta ao lado do armazenamento do próprio Podman rootless.
    if (-not $env:TMPDIR) {
        $graphRoot = (& $Engine info --format '{{.Store.GraphRoot}}').Trim()
        $env:TMPDIR = Join-Path (Split-Path -Parent $graphRoot) 'tmp'
        New-Item -ItemType Directory -Path $env:TMPDIR -Force | Out-Null
    }
}
function Get-BuildArgs($Pairs) {
    $result = @()
    foreach ($pair in $Pairs.GetEnumerator()) { $result += @('--build-arg', "$($pair.Key)=$($pair.Value)") }
    return $result
}

# Toolchain (JDK, Gradle, plataforma e build-tools). Hash divergente falha o build.
function Get-AndroidToolchainImage {
    $entry = Get-Entry 'android-toolchain'
    $a = $entry.artifacts
    $base = Get-Image $entry.build.baseComponent
    $tag = "$($entry.image):$(Get-Fingerprint @($a.jdk.sha256, $a.gradle.sha256, $a.platform.sha256, $a.buildTools.sha256, $base))"
    & $Engine image exists $tag
    if ($LASTEXITCODE -ne 0) {
        Use-LargeBuildTemp
        Write-Host "Construindo o toolchain Android $tag"
        $buildArgs = Get-BuildArgs ([ordered]@{
                BASE_IMAGE = $base
                JDK_URL = $a.jdk.url; JDK_SHA256 = $a.jdk.sha256
                GRADLE_URL = $a.gradle.url; GRADLE_SHA256 = $a.gradle.sha256
                PLATFORM_URL = $a.platform.url; PLATFORM_SHA1 = $a.platform.sha1; PLATFORM_SHA256 = $a.platform.sha256
                BUILD_TOOLS_URL = $a.buildTools.url; BUILD_TOOLS_SHA1 = $a.buildTools.sha1; BUILD_TOOLS_SHA256 = $a.buildTools.sha256
            })
        Invoke-Engine (@('build', '--pull=missing', '--platform', $androidPlatform, '-f', (Join-Path $repositoryRoot $entry.build.dockerfile)) +
            $buildArgs + @('-t', $tag, (Join-Path $repositoryRoot 'deploy'))) 'Build do toolchain Android falhou (hash, versão ou origem divergente, ou falta de espaço).'
    }
    return $tag
}

# Emulador (platform-tools, emulator e imagens de sistema 35/36) sobre o toolchain.
function Get-AndroidEmulatorImage {
    $toolchain = Get-AndroidToolchainImage
    $entry = Get-Entry 'android-emulator'
    $a = $entry.artifacts
    $base = Get-Image $entry.build.baseComponent
    $tag = "$($entry.image):$(Get-Fingerprint @($toolchain, $a.platformTools.sha256, $a.emulator.sha256, $a.systemImage35.sha256, $a.systemImage36.sha256, $entry.aptSnapshot))"
    & $Engine image exists $tag
    if ($LASTEXITCODE -ne 0) {
        Use-LargeBuildTemp
        Write-Host "Construindo o emulador Android $tag"
        $buildArgs = Get-BuildArgs ([ordered]@{
                BASE_IMAGE = $base; TOOLCHAIN_IMAGE = $toolchain; APT_SNAPSHOT = $entry.aptSnapshot
                PLATFORM_TOOLS_URL = $a.platformTools.url; PLATFORM_TOOLS_SHA1 = $a.platformTools.sha1; PLATFORM_TOOLS_SHA256 = $a.platformTools.sha256
                EMULATOR_URL = $a.emulator.url; EMULATOR_SHA1 = $a.emulator.sha1; EMULATOR_SHA256 = $a.emulator.sha256
                SYSTEM_IMAGE_35_URL = $a.systemImage35.url; SYSTEM_IMAGE_35_SHA1 = $a.systemImage35.sha1; SYSTEM_IMAGE_35_SHA256 = $a.systemImage35.sha256
                SYSTEM_IMAGE_36_URL = $a.systemImage36.url; SYSTEM_IMAGE_36_SHA1 = $a.systemImage36.sha1; SYSTEM_IMAGE_36_SHA256 = $a.systemImage36.sha256
            })
        Invoke-Engine (@('build', '--pull=missing', '--platform', $androidPlatform, '-f', (Join-Path $repositoryRoot $entry.build.dockerfile)) +
            $buildArgs + @('-t', $tag, (Join-Path $repositoryRoot 'deploy'))) 'Build do emulador Android falhou (hash, versão, snapshot ou falta de espaço).'
    }
    return $tag
}

# Gateway compartilhado (stack altivy-identity), localizado por labels. Devolve o IPv4 na rede
# identity-global e a CA pública ao lado do certificado servido, conferindo que o certificado encadeia
# nela. A chave privada nunca é lida nem montada.
function Get-SharedGateway {
    $containers = @(& $Engine ps --filter 'label=com.docker.compose.project=altivy-identity' --filter 'label=com.docker.compose.service=gateway' --format '{{.Names}}' 2>$null | Where-Object { $_ })
    if ($LASTEXITCODE -ne 0 -or $containers.Count -ne 1) { throw 'Gateway compartilhado não pôde ser identificado de forma única (a stack está no ar?).' }
    $name = $containers[0]
    $address = (& $Engine inspect --format '{{(index .NetworkSettings.Networks "identity-global").IPAddress}}' $name 2>$null)
    $parsed = $null
    if (-not [System.Net.IPAddress]::TryParse("$address".Trim(), [ref]$parsed) -or $parsed.AddressFamily -ne [System.Net.Sockets.AddressFamily]::InterNetwork) {
        throw 'IPv4 do gateway na rede identity-global indisponível.'
    }
    $source = (& $Engine inspect --format '{{range .Mounts}}{{if eq .Destination "/etc/nginx/certs/tls.crt"}}{{.Source}}{{end}}{{end}}' $name 2>$null)
    if ([string]::IsNullOrWhiteSpace("$source")) { throw 'Certificado público do gateway não identificado.' }
    $certificate = [System.IO.Path]::GetFullPath("$source".Trim())
    $ca = Join-Path ([System.IO.Path]::GetDirectoryName($certificate)) 'rootCA.pem'
    if (-not (Test-Path -LiteralPath $ca -PathType Leaf)) { throw 'CA pública do gateway indisponível; nenhum bypass TLS permitido.' }
    $leaf = [System.Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadCertificateFromFile($certificate)
    $root = [System.Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadCertificateFromFile($ca)
    $chain = [System.Security.Cryptography.X509Certificates.X509Chain]::new()
    try {
        $chain.ChainPolicy.TrustMode = [System.Security.Cryptography.X509Certificates.X509ChainTrustMode]::CustomRootTrust
        $chain.ChainPolicy.RevocationMode = [System.Security.Cryptography.X509Certificates.X509RevocationMode]::NoCheck
        [void]$chain.ChainPolicy.CustomTrustStore.Add($root)
        if (-not $chain.Build($leaf)) { throw 'Certificado do gateway não encadeia na CA encontrada; nenhum bypass TLS permitido.' }
    }
    finally { $chain.Dispose(); $leaf.Dispose(); $root.Dispose() }
    return [pscustomobject]@{ Ip = $parsed.ToString(); CaPath = $ca }
}

