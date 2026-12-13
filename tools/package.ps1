#Requires -Version 7.0
<#
.SYNOPSIS
    Builds ODT-EngineFixes in Release, runs offline verification tests, and packages dist/ODT-EngineFixes-<Version>.zip.

.DESCRIPTION
    Produces a self-contained release archive containing:
      - BepInEx/patchers/ODT-EngineFixes.Preloader.dll
      - BepInEx/plugins/ODT-EngineFixes/ODT-EngineFixes.dll
      - BepInEx/plugins/ODT-EngineFixes/EngineFixesNative.dll
      - BepInEx/plugins/ODT-EngineFixes/README.md
      - BepInEx/plugins/ODT-EngineFixes/LICENSE

    Pass -SptPath when SPT is not in C:\Games\SPT (or set SPT_PATH, or create Spt.User.props).
    Pass -RebuildNative to recompile Native/EngineFixesNative.dll via MSYS2 UCRT64 (auto-runs if missing).
#>
[CmdletBinding()]
param(
    [string]$SptPath = "",
    [switch]$RebuildNative,
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$Project = Join-Path $RepoRoot 'Client\EngineFixes.Client.csproj'
$PreloaderProject = Join-Path $RepoRoot 'Preloader\EngineFixes.Preloader.csproj'
$NativeDll = Join-Path $RepoRoot 'Native\EngineFixesNative.dll'

# 1. Build EngineFixesNative.dll via MSYS2 UCRT64 (only if requested or missing)
if ($RebuildNative -or -not (Test-Path $NativeDll)) {
    $bashCandidates = @(
        'C:\Program Files\Git\bin\bash.exe',
        (Get-Command bash.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue)
    ) | Where-Object { $_ -and (Test-Path $_) }
    $bash = $bashCandidates | Select-Object -First 1
    if (-not $bash) { throw "Git Bash not found; install Git for Windows or build Native/EngineFixesNative.dll manually." }

    $nativeDir = (Join-Path $RepoRoot 'Native') -replace '\\', '/'
    $nativeDirUnix = [regex]::Replace($nativeDir, '^([A-Za-z]):', { param($m) '/' + $m.Groups[1].Value.ToLowerInvariant() })
    $script = @"
export PATH="/c/msys64/ucrt64/bin:`$PATH"
cd "$nativeDirUnix"
bash ./build.sh
"@
    $script | & $bash
    if ($LASTEXITCODE -ne 0) { throw "Native build failed" }
}

# 2. Clean staging and build Release managed plugin (--no-incremental guarantees fresh SourceLink commit SHA)
$stageDir = Join-Path $RepoRoot 'bin\package'
if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }

$extra = @()
if ($SptPath) { $extra += "-p:SptPath=$SptPath" }

& dotnet build $Project -c Release --no-incremental -nologo -v minimal @extra
if ($LASTEXITCODE -ne 0) { throw "Client Release build failed" }

& dotnet build $PreloaderProject -c Release --no-incremental -nologo -v minimal @extra
if ($LASTEXITCODE -ne 0) { throw "Preloader Release build failed" }

# 3. Run automated offline test suite
if (-not $SkipTests) {
    $prevSptPath = $env:SPT_PATH
    try {
        if ($SptPath) { $env:SPT_PATH = $SptPath }
        & dotnet run --project (Join-Path $RepoRoot 'Tests\EngineFixes.Tests\EngineFixes.Tests.csproj') -c Release @extra
        if ($LASTEXITCODE -ne 0) { throw "EngineFixes.Tests failed" }
    }
    finally {
        $env:SPT_PATH = $prevSptPath
    }
}

# 4. Copy README + LICENSE into staged plugin directory and package into dist/
$props = & dotnet msbuild $Project -nologo -p:Configuration=Release @extra -getProperty:Version -getProperty:SptPackageSubDir | ConvertFrom-Json
$version = $props.Properties.Version
$pluginStage = Join-Path $stageDir $props.Properties.SptPackageSubDir

foreach ($doc in @('README.md', 'LICENSE')) {
    $src = Join-Path $RepoRoot $doc
    if (Test-Path $src) { Copy-Item $src -Destination $pluginStage -Force }
}

$requiredFiles = @(
    (Join-Path $stageDir 'BepInEx\patchers\ODT-EngineFixes.Preloader.dll'),
    (Join-Path $pluginStage 'ODT-EngineFixes.dll'),
    (Join-Path $pluginStage 'EngineFixesNative.dll')
)
foreach ($req in $requiredFiles) {
    if (-not (Test-Path $req)) {
        throw "Required release artifact missing from staging directory: $req"
    }
}

$distDir = Join-Path $RepoRoot 'dist'
New-Item -ItemType Directory -Force -Path $distDir | Out-Null
$zipPath = Join-Path $distDir "ODT-EngineFixes-$version.zip"
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }

# ZipFile writes '/' separators as the zip spec requires; Compress-Archive writes '\', which some extractors mangle.
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $zipPath, [IO.Compression.CompressionLevel]::Optimal, $false)

$stagedDll = Join-Path $pluginStage 'ODT-EngineFixes.dll'
$productVer = (Get-Item $stagedDll).VersionInfo.ProductVersion
$sha256 = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([IO.File]::ReadAllBytes($zipPath))).Replace('-', '').ToLowerInvariant()

Write-Host "`nPackaged -> $zipPath"
Write-Host "ProductVersion: $productVer"
Write-Host "SHA-256:        $sha256"
Get-ChildItem $stageDir -Recurse -File | ForEach-Object { '  ' + $_.FullName.Substring($stageDir.Length + 1) }
