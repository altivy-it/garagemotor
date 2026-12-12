#!/usr/bin/env pwsh
# Gera e compila o app Android do GarageMotor (T065), só em containers Podman rootless:
#  1. build Angular de produção e `cap sync android` no runner Node travado, sem rede;
#  2. toolchain Android travado (deploy/Dockerfile.android): auditoria de licenças do runtime,
#     APK debug e APK/AAB release sem assinatura, com verificação de dependências do Gradle;
#  3. conferência do manifest gerado (aapt2) contra a política do app.
# Não assina, não instala em aparelho e não publica. A assinatura fica com a T067.
[CmdletBinding()]
param(
    [string]$Engine = 'podman',
    # Primeira resolução das dependências Maven: grava gradle/verification-metadata.xml (SHA-256).
    # Depois disso, toda resolução é conferida contra esse arquivo e falha em divergência.
    [switch]$WriteVerificationMetadata,
    # Só para testes: CA pública (PEM) que o APK debug passa a aceitar, além das CAs do sistema, via
    # app/src/debug (gerado, não versionado). O release nunca a recebe; a conferência abaixo verifica.
    [string]$DebugTrustCa
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. (Join-Path $PSScriptRoot 'android-common.ps1')
Assert-RootlessEngine
$androidDir = Join-Path $repositoryRoot 'frontend/web/android'
$toolchainImage = Get-AndroidToolchainImage

# Política de rede do debug: sem -DebugTrustCa, o debug usa a mesma do main (só CAs do sistema, e CA
# de usuário via debug-overrides); com ela, acrescenta só aquela CA pública, nunca chave privada.
$debugRes = Join-Path $androidDir 'app/src/debug/res'
if (Test-Path -LiteralPath $debugRes) { Remove-Item -LiteralPath $debugRes -Recurse -Force }
if ($DebugTrustCa) {
    $caText = Get-Content -LiteralPath $DebugTrustCa -Raw
    if ($caText -notmatch '-----BEGIN CERTIFICATE-----' -or $caText -match 'PRIVATE KEY') {
        throw 'A CA de teste deve ser um certificado PEM público, sem chave privada.'
    }
    New-Item -ItemType Directory -Path (Join-Path $debugRes 'raw'), (Join-Path $debugRes 'xml') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $debugRes 'raw/garagemotor_test_ca.pem') -Value $caText -NoNewline
    Set-Content -LiteralPath (Join-Path $debugRes 'xml/network_security_config.xml') -Value @'
<?xml version="1.0" encoding="utf-8"?>
<!-- GERADO por tools/scripts/build-android.ps1 -DebugTrustCa, só no build debug de teste. Não versionar. -->
<network-security-config>
    <base-config cleartextTrafficPermitted="false">
        <trust-anchors>
            <certificates src="system" />
            <certificates src="@raw/garagemotor_test_ca" />
        </trust-anchors>
    </base-config>
</network-security-config>
'@
}

# keep-id: os arquivos gerados ficam com o usuário do host, inclusive os extraídos dos templates.
$user = "$(& id -u):$(& id -g)"
$common = @('run', '--rm', '--userns=keep-id', '--user', $user, '-v', "${repositoryRoot}:/workspace:Z")

# 1. Web + Capacitor, sem rede (as dependências npm já vêm do lockfile, como nos outros perfis).
Write-Host 'Build Angular de produção e cap sync android'
Invoke-Engine ($common + @('--network=none', '-e', 'CI=true', '-e', 'HOME=/tmp', '-w', '/workspace/frontend/web', (Get-Image 'node-lockfile-runner'),
        'sh', '-c', 'npm exec -- ng build --configuration production && npm exec -- cap sync android')) 'Build web ou cap sync falhou.'

# 2. Gradle no toolchain. Rede só para o repositório Maven, com cada artefato conferido pelo
#    gradle/verification-metadata.xml; cache em volume privado do Podman.
$metadata = Join-Path $androidDir 'gradle/verification-metadata.xml'
$gradleArgs = @('--no-daemon', '--console=plain', '--warning-mode=all', ':app:auditRuntimeLicenses', ':app:assembleDebug', ':app:assembleRelease', ':app:bundleRelease')
if ($WriteVerificationMetadata) {
    $gradleArgs += @('--write-verification-metadata', 'sha256')
}
elseif (-not (Test-Path -LiteralPath $metadata)) {
    throw 'gradle/verification-metadata.xml ausente: rode uma vez com -WriteVerificationMetadata e revise o arquivo antes de commitar.'
}
# O Java não lê HTTPS_PROXY: em rede com proxy, repassa como propriedades de sistema do Gradle.
$proxyValue = if ($env:HTTPS_PROXY) { $env:HTTPS_PROXY } elseif ($env:https_proxy) { $env:https_proxy } else { $null }
if ($proxyValue) {
    $proxy = [Uri]$proxyValue
    if ($proxy.UserInfo) { throw 'Proxy com credencial embutida não é suportado: configure o proxy sem usuário e senha na URL.' }
    $noProxy = if ($env:NO_PROXY) { $env:NO_PROXY } else { "$env:no_proxy" }
    $nonProxyHosts = (($noProxy -split ',' | Where-Object { $_ } | ForEach-Object { $h = $_.Trim().TrimStart('.'); @($h, "*.$h") }) -join '|')
    foreach ($scheme in 'http', 'https') {
        $gradleArgs += @("-D$scheme.proxyHost=$($proxy.Host)", "-D$scheme.proxyPort=$($proxy.Port)")
    }
    if ($nonProxyHosts) { $gradleArgs += "-Dhttp.nonProxyHosts=$nonProxyHosts" }
}
& $Engine volume exists garagemotor-gradle-cache
if ($LASTEXITCODE -ne 0) { Invoke-Engine @('volume', 'create', 'garagemotor-gradle-cache') 'Volume do cache Gradle não pôde ser criado.' }
Write-Host 'Gradle: licenças do runtime, APK debug, APK/AAB release sem assinatura'
# HOME em tmpfs: a chave de debug que o AGP gera para o APK debug some com o container.
Invoke-Engine ($common + @('--tmpfs', '/home/build:rw,mode=1777', '-e', 'HOME=/home/build', '-e', 'ANDROID_USER_HOME=/home/build/.android', '-e', 'JAVA_TOOL_OPTIONS=-Duser.home=/home/build', '-v', 'garagemotor-gradle-cache:/gradle-cache:U', '-w', '/workspace/frontend/web/android', $toolchainImage,
        'gradle') + $gradleArgs) 'Build Gradle falhou.'

# 3. Manifest gerado: conferido no próprio artefato, não só no código-fonte.
$check = @'
set -eu
check() { apk="$1"; debuggable="$2"
  badging=$(aapt2 dump badging "$apk")
  manifest=$(aapt2 dump xmltree --file AndroidManifest.xml "$apk")
  echo "$badging" | grep -q "package: name='it.altivy.garagemotor'" || { echo "$apk: applicationId"; exit 1; }
  echo "$badging" | grep -q "minSdkVersion:'35'" || { echo "$apk: minSdk"; exit 1; }
  echo "$badging" | grep -q "targetSdkVersion:'36'" || { echo "$apk: targetSdk"; exit 1; }
  echo "$badging" | grep -q "compileSdkVersion='36'" || { echo "$apk: compileSdk"; exit 1; }
  echo "$manifest" | grep -q 'android:allowBackup.*=false' || { echo "$apk: allowBackup"; exit 1; }
  echo "$manifest" | grep -q 'android:usesCleartextTraffic.*=false' || { echo "$apk: cleartext"; exit 1; }
  echo "$manifest" | grep -q 'android:networkSecurityConfig' || { echo "$apk: networkSecurityConfig"; exit 1; }
  echo "$manifest" | grep -q 'android:dataExtractionRules' || { echo "$apk: dataExtractionRules"; exit 1; }
  if [ "$debuggable" = no ] && echo "$manifest" | grep -q 'android:debuggable.*=true'; then echo "$apk: debuggable"; exit 1; fi
  perms=$(echo "$badging" | sed -n "s/^uses-permission: name='\([^']*\)'.*/\1/p" | sort | tr '\n' ' ')
  echo "$apk ok; permissões: $perms"
}
check app/build/outputs/apk/debug/app-debug.apk yes
check app/build/outputs/apk/release/app-release-unsigned.apk no
if aapt2 dump resources app/build/outputs/apk/release/app-release-unsigned.apk | grep -q garagemotor_test_ca; then
  echo 'release: contém a CA de teste'; exit 1; fi
test -f app/build/outputs/bundle/release/app-release.aab
'@
# Os .ps1 saem do Git com CRLF (.gitattributes); o sh do container exige LF.
$check = $check -replace "`r", ''
Write-Host 'Conferindo os manifests gerados'
Invoke-Engine ($common + @('--network=none', '-w', '/workspace/frontend/web/android', $toolchainImage, 'sh', '-c', $check)) 'Manifest gerado fora da política do app.'
Write-Host "Licenças do runtime: frontend/web/android/app/build/reports/runtime-licenses.tsv"
Write-Host 'Build Android concluído (sem assinatura, sem instalação e sem publicação).'
