param(
    [string]$SptPath = ""
)

$ErrorActionPreference = 'Stop'
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

# 1. Build EngineFixesNative.dll via MSYS2 UCRT64
$bash = 'C:\Program Files\Git\bin\bash.exe'
if (-not (Test-Path $bash)) { throw "Git Bash not found at $bash" }
$nativeDirUnix = ($RepoRoot -replace '\\', '/' -replace '^([A-Za-z]):', { '/' + $_.Groups[1].Value.ToLower() }) + '/Native'
$script = @"
export PATH="/c/Projects/tools/mingw-shim:/c/msys64/ucrt64/bin:`$PATH"
cd "$nativeDirUnix"
bash ./build.sh
"@
$script | & $bash
if ($LASTEXITCODE -ne 0) { throw "Native build failed" }

# 2. Build Release managed plugin
$props = @('-c', 'Release')
if ($SptPath) { $props += "-p:SptPath=$SptPath" }
& dotnet build (Join-Path $RepoRoot 'Client\EngineFixes.Client.csproj') @props
if ($LASTEXITCODE -ne 0) { throw "Client Release build failed" }

# 3. Run automated test suite
& dotnet run --project (Join-Path $RepoRoot 'Tests\EngineFixes.Tests\EngineFixes.Tests.csproj') -c Release
if ($LASTEXITCODE -ne 0) { throw "EngineFixes.Tests failed" }

# 4. Package staged folder into dist/
$propsXml = [xml](Get-Content (Join-Path $RepoRoot 'Directory.Build.props'))
$version = $propsXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$stageDir = Join-Path $RepoRoot 'bin\package'
$distDir = Join-Path $RepoRoot 'dist'
New-Item -ItemType Directory -Force -Path $distDir | Out-Null
$zipPath = Join-Path $distDir "ODT-EngineFixes-$version.zip"
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }

& 7z a -tzip $zipPath (Join-Path $stageDir '*') | Out-Null
if ($LASTEXITCODE -ne 0) { throw "7z packaging failed" }

Write-Host "Packaged -> $zipPath"
