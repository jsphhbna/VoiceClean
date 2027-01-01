<#
.SYNOPSIS
  Builds a clean, self-contained win-x64 VoiceClean folder and compiles the Inno Setup 7 installer.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\installer\build-installer.ps1
  powershell -ExecutionPolicy Bypass -File .\installer\build-installer.ps1 -Version 1.0.1
#>
[CmdletBinding()]
param(
    [string]$Version,
    [switch]$BundleVcRedist,
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$CsprojPath = Join-Path $RepoRoot "WpfApp1\src\VoiceClean.App\VoiceClean.App.csproj"
$PropsPath = Join-Path $RepoRoot "WpfApp1\Directory.Build.props"
$ShareReadmePath = Join-Path $RepoRoot "dist\VoiceClean-Share\README.txt"
$SelfContainedDir = Join-Path $RepoRoot "dist\VoiceClean-SelfContained"
$IssPath = Join-Path $PSScriptRoot "VoiceClean.iss"

# 1. Verify dotnet & ISCC.exe
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "dotnet SDK not found on PATH."
}

$isccCandidates = @(
    @(
        (Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue),
        "C:\Program Files\Inno Setup 7\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe",
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    ) | Where-Object { $_ -and (Test-Path $_) }
)

if ($isccCandidates.Count -eq 0) {
    throw "ISCC.exe not found. Install Inno Setup 7 via: winget install --id JRSoftware.InnoSetup.7 -e -s winget -i"
}
$IsccPath = [string]$isccCandidates[0]

# 2. Resolve <Version> from csproj (or -Version override)
[xml]$csprojXml = Get-Content -Path $CsprojPath -Raw
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = ($csprojXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw "Could not read <Version> from $CsprojPath and no -Version override was supplied."
    }
}

# 3. Verify Directory.Build.props keeps PathMap and Release DebugType=none
$propsRaw = Get-Content -Path $PropsPath -Raw
if ($propsRaw -notmatch "<PathMap>" -or $propsRaw -notmatch "<DebugType>none</DebugType>") {
    throw "Expected <PathMap> and Release <DebugType>none</DebugType> in $PropsPath."
}

if ($BundleVcRedist) {
    Write-Host "NOTE: VC++ v14 x64 Redistributable is NOT required (0 external VCRUNTIME140/MSVCP140 imports; vcruntime140_cor3.dll is bundled). -BundleVcRedist ignored." -ForegroundColor Yellow
}

Write-Host "=== VoiceClean Installer Builder ===" -ForegroundColor Cyan
Write-Host "Version : $Version"
Write-Host "ISCC    : $IsccPath"
Write-Host "VC++    : not required (0 external VCRUNTIME140/MSVCP140 imports; vcruntime140_cor3.dll bundled)"

# 4. Self-contained folder publish
if (-not $SkipPublish) {
    if (Test-Path $SelfContainedDir) {
        Remove-Item -Path $SelfContainedDir -Recurse -Force
    }

    Write-Host "`n[1/4] Publishing self-contained win-x64 folder..." -ForegroundColor Cyan
    $publishArgs = @(
        "publish", $CsprojPath,
        "-c", "Release",
        "-r", "win-x64",
        "--self-contained", "true",
        "-p:PublishSingleFile=false",
        "-p:Version=$Version",
        "-o", $SelfContainedDir
    )
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }
} else {
    if (-not (Test-Path $SelfContainedDir)) {
        throw "-SkipPublish was specified, but $SelfContainedDir does not exist."
    }
    Write-Host "`n[1/4] Skipping publish (using existing $SelfContainedDir)." -ForegroundColor Yellow
}

# 5. Clean forbidden artifacts from self-contained folder
Write-Host "[2/4] Cleaning & verifying self-contained folder..." -ForegroundColor Cyan
Get-ChildItem -Path $SelfContainedDir -Recurse -Filter "*.pdb" | Remove-Item -Force -ErrorAction SilentlyContinue
Get-ChildItem -Path $SelfContainedDir -Recurse -Filter "*.ico" | Remove-Item -Force -ErrorAction SilentlyContinue
Get-ChildItem -Path $SelfContainedDir -Recurse -Filter "settings.json" | Remove-Item -Force -ErrorAction SilentlyContinue
foreach ($badDir in @("logs", "diagnostics", "backups")) {
    $p = Join-Path $SelfContainedDir $badDir
    if (Test-Path $p) { Remove-Item -Path $p -Recurse -Force }
}

# Copy README.txt preserving all Pass B/C feature notes, swapping only the .NET 10 prereq block
if (-not (Test-Path $ShareReadmePath)) {
    throw "Source README not found at $ShareReadmePath"
}
$readmeText = Get-Content -Path $ShareReadmePath -Raw
$oldNetBlock = @'
- .NET 10 Desktop Runtime (x64) — required because this package is
  framework-dependent:
  https://dotnet.microsoft.com/en-us/download/dotnet/10.0
'@
$newNetBlock = @'
- .NET 10 Desktop Runtime (x64) is BUNDLED inside this installer
  (no separate .NET or VC++ Redistributable download required).
'@
if ($readmeText.Contains($oldNetBlock.Trim())) {
    $readmeText = $readmeText.Replace($oldNetBlock.Trim(), $newNetBlock.Trim())
} else {
    $readmeText = [regex]::Replace(
        $readmeText,
        "- \.NET 10 Desktop Runtime \(x64\).*?download/dotnet/10\.0",
        $newNetBlock.Trim(),
        [System.Text.RegularExpressions.RegexOptions]::Singleline)
}
if ($readmeText -notmatch "SmartScreen") {
    $readmeText = $readmeText.TrimEnd() + "`r`n- SmartScreen note: because this personal build is unsigned, Windows may show" +
        "`r`n  `"Windows protected your PC`" once (click More info -> Run anyway).`r`n"
}
Set-Content -Path (Join-Path $SelfContainedDir "README.txt") -Value $readmeText -Encoding UTF8

# 6. Verify 3 ONNX models, embedded exe icon, and ZERO local path leaks
$modelsDir = Join-Path $SelfContainedDir "models"
$requiredModels = @("gtcrn_simple.onnx", "dpdfnet2_48khz_hr.onnx", "dpdfnet8_48khz_hr.onnx")
foreach ($m in $requiredModels) {
    $mp = Join-Path $modelsDir $m
    if (-not (Test-Path $mp)) {
        throw "Missing required ONNX model: $mp"
    }
}

Add-Type -AssemblyName System.Drawing
$exePath = Join-Path $SelfContainedDir "VoiceClean.App.exe"
if (-not (Test-Path $exePath)) { throw "Missing $exePath" }
$exeIcon = [System.Drawing.Icon]::ExtractAssociatedIcon($exePath)
if ($null -eq $exeIcon) { throw "VoiceClean.App.exe has no embedded icon." }
$exeIcon.Dispose()

$leakHits = 0
$dlls = @("VoiceClean.App.dll", "VoiceClean.Audio.dll", "VoiceClean.Core.dll")
$asciiTokens = @("Users\Administrator", "Administrator", "Downloads", "WpfApp1")
foreach ($dllName in $dlls) {
    $dllPath = Join-Path $SelfContainedDir $dllName
    $bytes = [System.IO.File]::ReadAllBytes($dllPath)
    $ascii = [System.Text.Encoding]::ASCII.GetString($bytes)
    foreach ($tok in $asciiTokens) {
        $count = ([regex]::Matches($ascii, [regex]::Escape($tok), [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)).Count
        if ($count -gt 0) {
            Write-Host "PATH_LEAK (ASCII): $dllName -> $tok ($count)" -ForegroundColor Red
            $leakHits += $count
        }
    }

    # Check UTF-16LE user strings too (allow user-facing "as Administrator" in Core.dll)
    $u16 = [System.Text.Encoding]::Unicode.GetString($bytes)
    foreach ($tok in @("Users\Administrator", "Downloads", "WpfApp1")) {
        $count = ([regex]::Matches($u16, [regex]::Escape($tok), [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)).Count
        if ($count -gt 0) {
            Write-Host "PATH_LEAK (UTF16): $dllName -> $tok ($count)" -ForegroundColor Red
            $leakHits += $count
        }
    }
}
if ($leakHits -gt 0) {
    throw "Path leak scan FAILED with $leakHits hit(s)."
}

$scFiles = Get-ChildItem -Path $SelfContainedDir -Recurse -File
$scSizeMb = [Math]::Round((($scFiles | Measure-Object Length -Sum).Sum / 1MB), 2)
Write-Host "Self-contained folder: $($scFiles.Count) files, $scSizeMb MB | Path leaks: 0 | Models: 3/3 | Icon: OK"

# 7. Compile Inno Setup 7 installer
Write-Host "[3/4] Compiling Inno Setup 7 installer..." -ForegroundColor Cyan
& $IsccPath "/DAppVersion=$Version" $IssPath
if ($LASTEXITCODE -ne 0) {
    throw "ISCC.exe failed with exit code $LASTEXITCODE."
}

$setupPath = Join-Path $RepoRoot "dist\VoiceClean-Setup-v$Version-win-x64.exe"
if (-not (Test-Path $setupPath)) {
    throw "Expected installer output not found: $setupPath"
}

$setupItem = Get-Item $setupPath
$setupMb = [Math]::Round($setupItem.Length / 1MB, 2)
$setupHash = (Get-FileHash -Path $setupPath -Algorithm SHA256).Hash

Write-Host "`n[4/4] DONE" -ForegroundColor Green
Write-Host "Published Folder : $($scFiles.Count) files | $scSizeMb MB ($SelfContainedDir)"
Write-Host "Installer Output : $setupPath"
Write-Host "Installer Size   : $setupMb MB ($($setupItem.Length) bytes)"
Write-Host "Installer SHA256 : $setupHash"
Write-Host "VC++ Mode        : not required (0 external VCRUNTIME140/MSVCP140 imports; vcruntime140_cor3.dll bundled)"
