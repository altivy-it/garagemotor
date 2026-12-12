#!/usr/bin/env pwsh
# Matriz Android do GarageMotor: emulador headless com KVM em container Podman rootless, nas APIs
# 35 e 36. Em cada API, instala o APK debug e confere identificador, versões e backup no pacote
# instalado. Depois:
#  - padrão (T065): sem rede, abre o app e confere que o WebView renderiza o SPA local (tela de instância) sem falha fatal;
#  - -Journeys (T060/T061): num pod na rede do gateway compartilhado, roda as jornadas Playwright do
#    app contra a instância real pela borda nginx, com TLS validado pela CA pública do gateway (só no
#    APK debug de teste). Exige a stack compartilhada no ar.
# Não usa aparelho real, não assina e não publica.
[CmdletBinding()]
param(
    [string]$Engine = 'podman',
    [int[]]$Api = @(35, 36),
    # Reaproveita o APK já gerado por build-android.ps1 (só no modo padrão).
    [switch]$SkipBuild,
    [switch]$Journeys
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. (Join-Path $PSScriptRoot 'android-common.ps1')
Assert-RootlessEngine
if (-not (Test-Path -LiteralPath '/dev/kvm')) { throw 'KVM indisponível (/dev/kvm): o emulador exige aceleração de hardware.' }

$gateway = $null
if ($Journeys) {
    $gateway = Get-SharedGateway
    # O APK de teste precisa da CA do gateway: sempre recompila, e o release continua sem ela.
    & (Join-Path $PSScriptRoot 'build-android.ps1') -Engine $Engine -DebugTrustCa $gateway.CaPath
}
elseif (-not $SkipBuild) {
    & (Join-Path $PSScriptRoot 'build-android.ps1') -Engine $Engine
}
$apk = Join-Path $repositoryRoot 'frontend/web/android/app/build/outputs/apk/debug/app-debug.apk'
if (-not (Test-Path -LiteralPath $apk)) { throw 'APK debug ausente: rode tools/scripts/build-android.ps1.' }
$version = (Get-Content -LiteralPath (Join-Path $repositoryRoot 'frontend/web/package.json') -Raw | ConvertFrom-Json).version
$emulatorImage = Get-AndroidEmulatorImage

$boot = @'
set -eu
api="$1"; version="$2"
export ANDROID_USER_HOME="$HOME/.android" ANDROID_AVD_HOME="$HOME/.android/avd"
avd="$ANDROID_AVD_HOME/gm$api.avd"; mkdir -p "$avd"
printf 'avd.ini.encoding=UTF-8\npath=%s\ntarget=android-%s\n' "$avd" "$api" > "$ANDROID_AVD_HOME/gm$api.ini"
cat > "$avd/config.ini" <<EOF
avd.ini.encoding=UTF-8
abi.type=x86_64
hw.cpu.arch=x86_64
hw.cpu.ncore=4
hw.ramSize=3072
disk.dataPartition.size=2G
image.sysdir.1=system-images/android-$api/google_apis/x86_64/
tag.id=google_apis
target=android-$api
hw.lcd.width=1080
hw.lcd.height=2400
hw.lcd.density=420
hw.keyboard=yes
hw.gpu.enabled=yes
hw.gpu.mode=swiftshader_indirect
EOF
emulator -avd "gm$api" -no-window -no-audio -no-boot-anim -no-snapshot -no-metrics -gpu swiftshader_indirect -accel on \
  > "$HOME/emulator.log" 2>&1 &
fail() { echo "API $api: $1"; tail -5 "$HOME/emulator.log" | sed 's/^/  emulador: /'; exit 1; }
timeout 120 adb wait-for-device || fail 'emulador não apareceu no adb'
i=0; until [ "$(adb shell getprop sys.boot_completed 2>/dev/null | tr -d '\r')" = 1 ]; do
  i=$((i+1)); [ $i -le 150 ] || fail 'boot não concluiu em 5 min'; sleep 2; done
sdk=$(adb shell getprop ro.build.version.sdk | tr -d '\r'); [ "$sdk" = "$api" ] || fail "imagem reporta API $sdk"
# Sistema assentado antes do teste: animação de boot encerrada, gerenciador de pacotes pronto, sem
# animações e sem diálogos de ANR do sistema (o emulador por software sobrecarrega a System UI logo
# após o boot; isso não é falha do app).
i=0; # Com -no-boot-anim, a API 36 deixa init.svc.bootanim vazio; a 35 marca stopped.
until anim=$(adb shell getprop init.svc.bootanim 2>/dev/null | tr -d '\r'); { [ -z "$anim" ] || [ "$anim" = stopped ]; } && adb shell pm path android >/dev/null 2>&1; do
  i=$((i+1)); [ $i -le 60 ] || fail 'sistema não ficou pronto após o boot'; sleep 2; done
for k in window_animation_scale transition_animation_scale animator_duration_scale; do adb shell settings put global $k 0; done
adb shell settings put global hide_error_dialogs 1
adb shell input keyevent 82 >/dev/null 2>&1 || true
sleep 20
adb shell am broadcast -a android.intent.action.CLOSE_SYSTEM_DIALOGS >/dev/null 2>&1 || true
adb install -r /apk/app-debug.apk >/dev/null || fail 'instalação do APK falhou'
pkg=$(adb shell dumpsys package it.altivy.garagemotor)
echo "$pkg" | grep -q "versionName=$version" || fail 'versionName instalado diverge'
echo "$pkg" | grep -q 'minSdk=35' || fail 'minSdk instalado diverge'
echo "$pkg" | grep -q 'targetSdk=36' || fail 'targetSdk instalado diverge'
echo "$pkg" | grep -E 'pkgFlags=|flags=' | grep -q 'ALLOW_BACKUP' && fail 'backup permitido no pacote instalado'
'@

$smoke = @'
adb logcat -c
tries=0; start=''
while [ $tries -lt 3 ]; do
  start=$(adb shell am start -W -n it.altivy.garagemotor/.MainActivity 2>&1 | tr -d '\r')
  echo "$start" | grep -q 'Status: ok' && break
  tries=$((tries+1)); sleep 10
done
if ! echo "$start" | grep -q 'Status: ok'; then
  echo "$start" | sed 's/^/  am: /'
  adb logcat -d -b crash | tail -40 | sed 's/^/  crash: /'
  fail 'a atividade não abriu'
fi
i=0; found=no
while [ $i -lt 60 ]; do
  adb shell uiautomator dump /sdcard/ui.xml >/dev/null 2>&1 || true
  if adb shell cat /sdcard/ui.xml 2>/dev/null | grep -q 'Conecte o app à sua garagem'; then found=yes; break; fi
  i=$((i+1)); sleep 2
done
if [ "$found" != yes ]; then
  adb shell cat /sdcard/ui.xml 2>/dev/null | grep -o 'text="[^"]*"\|class="[^"]*"\|package="[^"]*"' | sort | uniq -c | sort -rn | head -15 | sed 's/^/  tela: /'
  adb shell dumpsys activity activities 2>/dev/null | grep -E 'topResumedActivity|mResumedActivity' | head -3 | sed 's/^/  topo: /'
  adb logcat -d | grep -i -E 'chromium|webview|garagemotor' | tail -15 | sed 's/^/  log: /'
  fail 'o SPA local não apareceu no WebView em 120 s'
fi
adb shell pidof it.altivy.garagemotor >/dev/null || fail 'o processo do app terminou'
if adb logcat -d -b crash | grep -q 'it.altivy.garagemotor'; then fail 'falha fatal registrada no logcat'; fi
echo "API $api ok: instalado, minSdk 35, targetSdk 36, sem backup, SPA local renderizado, sem falha fatal"
adb emu kill >/dev/null 2>&1 || true
'@
# Jornadas (T060/T061): o emulador fica no ar até o runner Playwright, no mesmo pod, terminar. O app
# alcança 127.0.0.1:7443 do pod (ponte para o gateway) por adb reverse; 10.0.2.2 chega ao mesmo lugar.
$journey = @'
adb reverse tcp:7443 tcp:7443 > "$HOME/reverse.log" 2>&1 || { sed 's/^/  adb: /' "$HOME/reverse.log"; fail 'adb reverse falhou'; }
touch /signals/ready
while [ ! -f /signals/done ]; do sleep 2; done
adb emu kill >/dev/null 2>&1 || true
'@
# Os .ps1 saem do Git com CRLF (.gitattributes); o sh do container exige LF.
$boot = $boot -replace "`r", ''
$smoke = $smoke -replace "`r", ''
$journey = $journey -replace "`r", ''

$user = "$(& id -u):$(& id -g)"
$failed = @()
foreach ($level in $Api) {
    if (-not $Journeys) {
        Write-Host "Matriz Android: API $level"
        # Sem rede; HOME e AVD em tmpfs, descartados com o container.
        & $Engine run --rm --network=none --device /dev/kvm --userns=keep-id --user $user `
            --tmpfs '/home/test:rw,mode=1777,size=8g' -e HOME=/home/test `
            -v "${apk}:/apk/app-debug.apk:ro,Z" $emulatorImage sh -c ($boot + "`n" + $smoke) smoke "$level" "$version"
        if ($LASTEXITCODE -ne 0) { $failed += $level }
        continue
    }

    Write-Host "Jornadas Android: API $level"
    $suffix = [guid]::NewGuid().ToString('N').Substring(0, 8)
    $pod = "garagemotor-android-$level-$suffix"
    $signals = Join-Path ([System.IO.Path]::GetTempPath()) "garagemotor-android-$suffix"
    New-Item -ItemType Directory -Path $signals -Force | Out-Null
    try {
        # Pod na rede do gateway: emulador e runner compartilham 127.0.0.1 (adb em 5037, ponte em 7443).
        Invoke-Engine @('pod', 'create', '--name', $pod, '--network', 'identity-global', '--userns=keep-id') 'Pod das jornadas não pôde ser criado.'
        Invoke-Engine @('run', '-d', '--log-driver', 'k8s-file', '--name', "$pod-emulator", '--pod', $pod, '--device', '/dev/kvm', '--user', $user,
            '--tmpfs', '/home/test:rw,mode=1777,size=8g', '-e', 'HOME=/home/test',
            '-v', "${apk}:/apk/app-debug.apk:ro,Z", '-v', "${signals}:/signals:Z", $emulatorImage,
            'sh', '-c', ($boot + "`n" + $journey), 'journey', "$level", "$version") 'Emulador das jornadas não subiu.'
        $deadline = [DateTime]::UtcNow.AddMinutes(10)
        while (-not (Test-Path -LiteralPath (Join-Path $signals 'ready'))) {
            $state = (& $Engine inspect --format '{{.State.Running}}' "$pod-emulator" 2>$null)
            if ("$state".Trim() -ne 'true' -or [DateTime]::UtcNow -gt $deadline) {
                & $Engine logs --tail 15 "$pod-emulator" 2>&1 | Out-Host
                throw "Emulador da API $level não ficou pronto."
            }
            Start-Sleep -Seconds 5
        }
        $runner = @('run', '--rm', '--pod', $pod, '--user', $user, '-e', 'HOME=/tmp', '-v', "${repositoryRoot}:/workspace:Z",
            '-e', "GARAGEMOTOR_GATEWAY_IP=$($gateway.Ip)", '-e', 'GARAGEMOTOR_ANDROID_JOURNEYS=1',
            '-e', "PWTEST_CACHE_DIR=/tmp/garagemotor-android-$suffix")
        foreach ($proxy in @('HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY', 'http_proxy', 'https_proxy', 'all_proxy')) { $runner += @('-e', "$proxy=") }
        $runner += @('-w', '/workspace/frontend/tests', (Get-Image 'playwright-test-runner'),
            'node', '../web/node_modules/@playwright/test/cli.js', 'test', '-c', 'android.playwright.config.ts')
        & $Engine @runner
        if ($LASTEXITCODE -ne 0) { $failed += $level }
    }
    finally {
        New-Item -ItemType File -Path (Join-Path $signals 'done') -Force | Out-Null
        & $Engine pod rm -f -t 10 $pod *> $null
        Remove-Item -LiteralPath $signals -Recurse -Force -ErrorAction SilentlyContinue
    }
}
$mode = if ($Journeys) { 'Jornadas Android' } else { 'Matriz Android' }
if ($failed.Count -gt 0) { throw "$mode falhou nas APIs: $($failed -join ', ')" }
Write-Host "$mode passou: APIs $($Api -join ', ')"
