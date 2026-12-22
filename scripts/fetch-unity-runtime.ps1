[CmdletBinding()]
param(
    [string]$RuntimeRoot = "",
    [string]$CacheDirectory = "",
    [string]$MirrorPrefix = "https://gh-proxy.org/",
    [switch]$NoMirror
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($RuntimeRoot)) {
    $RuntimeRoot = Join-Path $repoRoot "src\LinguaForge.App\runtimes\Unity"
}
$lockPath = Join-Path $PSScriptRoot "unity-runtime.lock.json"
$lock = Get-Content -LiteralPath $lockPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ([string]::IsNullOrWhiteSpace($CacheDirectory)) {
    $cache = Join-Path $env:LOCALAPPDATA "LinguaForge\runtime-cache"
} else {
    $cache = $CacheDirectory
}
New-Item -ItemType Directory -Path $cache -Force | Out-Null

function Get-Sha256([string]$path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant()
}

function Get-Archive([string]$url, [string]$destination) {
    if (-not (Test-Path -LiteralPath $url -PathType Leaf)) { return $false }
    $curlOutput = & curl.exe -fsSL --retry 3 --retry-all-errors --retry-delay 1 --connect-timeout 15 --max-time 90 -o $destination $url 2>&1
    $ok = ($LASTEXITCODE -eq 0)
    if (-not $ok) { Write-Warning "curl failed for $url`: $(($curlOutput | Out-String).Trim())" }
    return $ok
}

$resolved = @{}
foreach ($archive in $lock.archives) {
    $cachePath = Join-Path $cache $archive.fileName
    if (Test-Path -LiteralPath $cachePath -PathType Leaf) {
        if ((Get-Sha256 $cachePath) -ne $archive.sha256) {
            Remove-Item -LiteralPath $cachePath -Force
        }
    }
    if (-not (Test-Path -LiteralPath $cachePath -PathType Leaf)) {
        $ok = Get-Archive $archive.url $cachePath
        if (-not $ok) {
            if ($NoMirror -or [string]::IsNullOrWhiteSpace($MirrorPrefix)) {
                throw "Official download failed for $($archive.fileName)."
            }
            $mirrorUrl = $MirrorPrefix.TrimEnd("/") + "/" + $archive.url
            Write-Host "Official download failed; trying mirror for $($archive.fileName)"
            if (Test-Path -LiteralPath $cachePath -PathType Leaf) { Remove-Item -LiteralPath $cachePath -Force }
            $ok = Get-Archive $mirrorUrl $cachePath
        }
        if (-not $ok) { throw "Download failed for $($archive.fileName)." }
    }
    $actualHash = Get-Sha256 $cachePath
    $actualSize = (Get-Item -LiteralPath $cachePath).Length
    if ($actualHash -ne $archive.sha256) {
        Remove-Item -LiteralPath $cachePath -Force
        throw "SHA-256 mismatch for $($archive.fileName): $actualHash"
    }
    if ($actualSize -ne [int64]$archive.size) {
        throw "Size mismatch for $($archive.fileName): $actualSize"
    }
    Write-Host "Verified $($archive.fileName) $actualHash"
    $resolved[$archive.id] = $cachePath
}

foreach ($pack in $lock.packs) {
    $packDir = Join-Path $RuntimeRoot $pack.name
    if (Test-Path -LiteralPath $packDir) {
        Remove-Item -LiteralPath $packDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $packDir -Force | Out-Null
    $manifestLines = New-Object System.Collections.Generic.List[string]
    $manifestLines.Add("LinguaForge pinned Unity runtime pack: $($pack.name)")
    foreach ($archiveId in $pack.archives) {
        $archive = $lock.archives | Where-Object { $_.id -eq $archiveId } | Select-Object -First 1
        if (-not $archive) { throw "Unknown archive id $archiveId" }
        Expand-Archive -LiteralPath $resolved[$archiveId] -DestinationPath $packDir -Force
        $manifestLines.Add("$($archive.fileName) sha256=$($archive.sha256)")
    }
    foreach ($license in $lock.licenses) {
        $licenseSource = Join-Path $repoRoot ($license.source -replace "/", "\")
        $licenseDestination = Join-Path $packDir ($license.destination -replace "/", "\")
        New-Item -ItemType Directory -Path (Split-Path -Parent $licenseDestination) -Force | Out-Null
        Copy-Item -LiteralPath $licenseSource -Destination $licenseDestination -Force
    }
    $required = @(
        "winhttp.dll",
        "doorstop_config.ini",
        "BepInEx\core\BepInEx.dll",
        "BepInEx\plugins\XUnity.AutoTranslator\XUnity.AutoTranslator.Plugin.BepInEx.dll",
        "BepInEx\plugins\XUnity.AutoTranslator\Translators\CustomTranslate.dll",
        "BepInEx\plugins\XUnity.ResourceRedirector\XUnity.ResourceRedirector.BepInEx.dll"
    )
    foreach ($relative in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $packDir $relative) -PathType Leaf)) {
            throw "Assembled pack is missing $relative"
        }
    }
    $manifestLines | Set-Content -LiteralPath (Join-Path $packDir "RUNTIME_MANIFEST.txt") -Encoding ASCII
    $fileCount = @(Get-ChildItem -LiteralPath $packDir -Recurse -File).Count
    Write-Host "Assembled $packDir ($fileCount files)"
}
Write-Host "Runtime payloads ready below $RuntimeRoot. Binaries stay git-ignored; build copies them to output."
