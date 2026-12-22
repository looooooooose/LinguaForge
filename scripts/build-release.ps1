[CmdletBinding()]
param(
    [string]$Version = "0.15.0"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    dotnet restore LinguaForge.sln --locked-mode --nologo --verbosity minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed" }
    dotnet build LinguaForge.sln -c Release --no-restore --nologo --verbosity minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }
    dotnet test LinguaForge.sln -c Release --no-build --no-restore --nologo --verbosity minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet test failed" }

    $outputDir = Join-Path $repoRoot "artifacts\LinguaForge-$Version-win-x64"
    if (Test-Path -LiteralPath $outputDir) { Remove-Item -LiteralPath $outputDir -Recurse -Force }
    dotnet publish "src\LinguaForge.App\LinguaForge.App.csproj" -c Release --no-restore -o $outputDir --nologo --verbosity minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

    $required = @(
        "LinguaForge.exe",
        "LinguaForge.dll",
        "LinguaForge.Core.dll",
        "runtimes\Unity\Mono-x64\BepInEx\plugins\XUnity.AutoTranslator\Translators\CustomTranslate.dll",
        "runtimes\Unity\Mono-x86\winhttp.dll",
        "runtimes\Unity\IL2CPP-x64\BepInEx\core\BepInEx.Unity.IL2CPP.dll",
        "runtimes\Unity\IL2CPP-x64\dotnet\coreclr.dll",
        "runtimes\Unity\IL2CPP-x86\BepInEx\core\BepInEx.Unity.IL2CPP.dll",
        "runtimes\Unity\IL2CPP-x86\dotnet\coreclr.dll"
    )
    foreach ($relative in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $outputDir $relative) -PathType Leaf)) {
            throw "Published output is missing $relative. Run scripts\fetch-unity-runtime.ps1 for Mono and place both IL2CPP packs (see docs\IL2CPP-runtime.md) before packaging."
        }
    }

    $zipPath = Join-Path $repoRoot "artifacts\LinguaForge-$Version-win-x64.zip"
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    Compress-Archive -Path (Join-Path $outputDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
    if (-not (Test-Path -LiteralPath $zipPath -PathType Leaf)) { throw "Zip creation failed" }
    $sha = (Get-FileHash -Algorithm SHA256 -LiteralPath $zipPath).Hash.ToLowerInvariant()
    Write-Host "Framework-dependent portable package created (requires .NET 9 Desktop Runtime):"
    Write-Host "  $zipPath"
    Write-Host "  sha256=$sha"
    Write-Host "Signing is not configured: this is an unsigned development build."
}
finally {
    Pop-Location
}
