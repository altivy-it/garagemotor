[CmdletBinding()]
param(
    [ValidateSet("podman")]
    [string]$Engine = "podman",
    # Diretório local dos artefatos (ignorado pelo Git). Nada é publicado: sem push, registro, loja ou release.
    [string]$Output
)

# Pacote local (T067): imagens de produção da API e da web construídas com as bases fixadas por digest, contrato OpenAPI
# distribuído junto com o schema referenciado no mesmo diretório, fonte com avisos e checksums. O smoke confere o
# contrato (todo `$ref` externo resolve no schema ao lado), os avisos, a ausência de configuração privada nas imagens e
# que a ferramenta operacional sobe sem credenciais. Configuração e segredos continuam no arquivo externo.
$ErrorActionPreference = 'Stop'
if (-not [OperatingSystem]::IsLinux()) { throw 'Pacote validado somente em Linux.' }
$rootless = & $Engine info --format '{{.Host.Security.Rootless}}' 2>$null
if ($LASTEXITCODE -ne 0 -or "$rootless".Trim() -ne 'true') { throw 'Podman rootless é obrigatório.' }

$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (-not $Output) { $Output = Join-Path $repositoryRoot 'dist/package' }
$out = [System.IO.Path]::GetFullPath($Output)
$lock = Get-Content -LiteralPath (Join-Path $repositoryRoot 'deploy/images.lock.json') -Raw | ConvertFrom-Json
$platform = 'linux/amd64'
function Get-Image([string]$Component) {
    $entry = $lock.images | Where-Object component -eq $Component | Select-Object -First 1
    $digest = $entry.digestsByPlatform.PSObject.Properties[$platform]
    if ($null -eq $entry -or $null -eq $digest) { throw "Imagem sem digest fixado: $Component" }
    return "$($entry.image)@$($digest.Value)"
}

Push-Location $repositoryRoot
try {
    $commit = (& git rev-parse --short=12 HEAD).Trim()
    $dirty = (& git status --porcelain --untracked-files=no) -ne $null
}
finally { Pop-Location }
$packageVersion = (Get-Content -LiteralPath (Join-Path $repositoryRoot 'frontend/web/package.json') -Raw | ConvertFrom-Json).version
$version = "$packageVersion-$commit"
if ($dirty) { Write-Warning 'Há alterações não commitadas em arquivos versionados; a fonte empacotada é a do commit atual.' }
$apiImage = "local/garagemotor-api:$version"
$webImage = "local/garagemotor-web:$version"

function Invoke-Engine([string[]]$Arguments, [string]$Failure) {
    & $Engine @Arguments *> $null
    if ($LASTEXITCODE -ne 0) { throw $Failure }
}

if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
New-Item -ItemType Directory -Path (Join-Path $out 'contracts') -Force | Out-Null

Invoke-Engine @('build', '--platform', $platform, '--pull=missing', '-f', 'deploy/Dockerfile.api', '--target', 'production',
    '--build-arg', "DOTNET_SDK_IMAGE=$(Get-Image 'dotnet-sdk-lockfile-runner')", '--build-arg', "ASPNET_RUNTIME_IMAGE=$(Get-Image 'dotnet-aspnet-runtime')",
    '-t', $apiImage, $repositoryRoot) 'Build da imagem de produção da API falhou.'
Invoke-Engine @('build', '--platform', $platform, '--pull=missing', '-f', 'deploy/Dockerfile.web', '--target', 'production',
    '--build-arg', "NODE_IMAGE=$(Get-Image 'node-lockfile-runner')", '--build-arg', "NGINX_IMAGE=$(Get-Image 'nginx')",
    '-t', $webImage, $repositoryRoot) 'Build da imagem de produção da web falhou.'

# Smoke 1: contrato distribuído no mesmo diretório e `$ref` externo resolvido.
$container = (& $Engine create $apiImage).Trim()
try {
    Invoke-Engine @('cp', "${container}:/app/contracts/.", (Join-Path $out 'contracts')) 'Contrato ausente na imagem da API.'
}
finally { & $Engine rm $container *> $null }
$openapiPath = Join-Path $out 'contracts/openapi.json'
$schemaPath = Join-Path $out 'contracts/resources.schema.json'
if (-not (Test-Path -LiteralPath $openapiPath) -or -not (Test-Path -LiteralPath $schemaPath)) { throw 'openapi.json e resources.schema.json precisam estar no mesmo diretório.' }
$schema = Get-Content -LiteralPath $schemaPath -Raw | ConvertFrom-Json -AsHashtable
$references = [regex]::Matches((Get-Content -LiteralPath $openapiPath -Raw), '"\$ref"\s*:\s*"([^"#]+)#([^"]*)"') | ForEach-Object { [pscustomobject]@{ File = $_.Groups[1].Value; Pointer = $_.Groups[2].Value } }
if (@($references).Count -eq 0) { throw 'Nenhuma referência externa encontrada no contrato distribuído.' }
foreach ($reference in $references) {
    if ($reference.File -ne 'resources.schema.json') { throw "Referência externa inesperada: $($reference.File)" }
    $node = $schema
    foreach ($part in ($reference.Pointer.TrimStart('/') -split '/')) {
        if ($part -eq '') { continue }
        $key = $part.Replace('~1', '/').Replace('~0', '~')
        if ($node -isnot [System.Collections.IDictionary] -or -not $node.ContainsKey($key)) { throw "Referência sem destino no schema: #$($reference.Pointer)" }
        $node = $node[$key]
    }
}

# Smoke 2: avisos presentes, nenhuma configuração privada embutida e a ferramenta sobe sem credenciais.
Invoke-Engine @('run', '--rm', '--network', 'none', '--entrypoint', '/bin/sh', $apiImage, '-c',
    'test -s /app/LICENSE && test -s /app/NOTICE.md && test -d /app/Migrations && ! find /app -name ".env*" | grep -q . && ! grep -rIlE "Password=|BEGIN (RSA |EC )?PRIVATE KEY" /app --include=*.json --include=*.config --include=*.env | grep -q .') 'Imagem da API sem avisos ou com configuração privada embutida.'
$probe = & $Engine run --rm --network none $apiImage ops 2>$null
if ($LASTEXITCODE -ne 2 -or "$probe" -notmatch '"error":"command-missing"') { throw 'Ferramenta operacional da imagem não respondeu como esperado.' }
Invoke-Engine @('run', '--rm', '--network', 'none', '--entrypoint', '/bin/sh', $webImage, '-c',
    'test -s /usr/share/nginx/html/index.html && test -s /usr/share/garagemotor/LICENSE && test -s /usr/share/garagemotor/NOTICE.md && nginx -t -c /etc/nginx/nginx.conf') 'Imagem da web incompleta ou configuração nginx inválida.'

# Artefatos locais: imagens OCI, fonte do commit com avisos e checksums.
Invoke-Engine @('save', '--format', 'oci-archive', '-o', (Join-Path $out "garagemotor-api-$version.oci.tar"), $apiImage) 'Exportação da imagem da API falhou.'
Invoke-Engine @('save', '--format', 'oci-archive', '-o', (Join-Path $out "garagemotor-web-$version.oci.tar"), $webImage) 'Exportação da imagem da web falhou.'
Push-Location $repositoryRoot
try {
    & git archive --format=tar.gz --prefix="garagemotor-$version/" -o (Join-Path $out "garagemotor-$version-source.tar.gz") HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Arquivo de fonte não pôde ser gerado.' }
}
finally { Pop-Location }
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'LICENSE'), (Join-Path $repositoryRoot 'NOTICE.md'), (Join-Path $repositoryRoot 'docs/install.md') -Destination $out
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'deploy/images.lock.json') -Destination $out

$sums = Get-ChildItem -LiteralPath $out -File -Recurse | Sort-Object FullName | ForEach-Object {
    "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $([System.IO.Path]::GetRelativePath($out, $_.FullName).Replace('\', '/'))"
}
Set-Content -LiteralPath (Join-Path $out 'SHA256SUMS') -Value $sums -Encoding utf8NoBOM
Write-Output "Pacote local $version gerado com $(@($sums).Count) arquivos e SHA256SUMS; contrato com $(@($references).Count) referências externas resolvidas. Nada foi publicado."
