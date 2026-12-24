<#
.SYNOPSIS
    Release packaging: build Release, then copy the runtime-required files to bin\publish\<name>_<version>\.

.DESCRIPTION
    1. Resolve the version: -Version, otherwise <ApplicationVersion> in ShaoLu\ShaoLu.csproj
       (the single version source; AssemblyVersion/FileVersion are passed the same value).
    2. Build Release|x64 with -p:OutputPath=<staging> -p:ApplicationVersion=<version>, so the
       staging tree is fresh and ShaoLu\bin\Release is left untouched.
    3. Build AcbelBridge (the x86 bridge process) and copy AcbelBridge.exe plus its native
       Acbel_Chroma_Test.dll into the package root, right next to ShaoLu.exe.
    4. Copy everything runtime-required into ShaoLu\bin\publish\<name>_<version>\,
       excluding pdb, ClickOnce manifests, the WebView2 user cache, logs and user data.
    5. No archive by default; pass -Zip for an additional .zip next to the package folder.

.EXAMPLE
    powershell -NoProfile -File tools/pack-release.ps1
    powershell -NoProfile -File tools/pack-release.ps1 -Version 0.6.2.5 -Force
    powershell -NoProfile -File tools/pack-release.ps1 -Zip
#>
[CmdletBinding()]
param(
    # Empty: read <ApplicationVersion> from ShaoLu.csproj.
    [string]$Version,

    [string]$ProgramName = 'AutoShaoLu',

    # Overwrite an existing package folder (and its zip) of the same version.
    [switch]$Force,

    # Opt-in: also write <name>_<version>.zip next to the folder (the tree is ~150 MB).
    [switch]$Zip
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

$csproj = Join-Path $root 'ShaoLu\ShaoLu.csproj'
if (-not (Test-Path $csproj)) { throw "Not found: $csproj" }

# ---------- version ----------
function Resolve-Version {
    param([string]$CsprojPath)

    [xml]$xml = Get-Content -LiteralPath $CsprojPath -Encoding UTF8
    # The csproj declares the MSBuild XML namespace, so a namespace-less XPath finds nothing;
    # match on local-name() instead and fall back to property navigation.
    $node = $xml.SelectSingleNode("/*[local-name()='Project']/*[local-name()='PropertyGroup']/*[local-name()='ApplicationVersion']")
    $raw = ''
    if ($node) { $raw = $node.InnerText.Trim() }
    if (-not $raw) { $raw = [string]$xml.Project.PropertyGroup.ApplicationVersion }
    $raw = $raw.Trim()
    if (-not $raw) { throw 'Cannot read <ApplicationVersion> from ShaoLu.csproj; pass -Version instead.' }
    # MSBuild may store '*' URL-encoded as %2a; drop a trailing automatic field.
    $raw = ($raw -replace '%2[aA]', '*') -replace '\.\*$', ''
    return $raw
}

if (-not $Version) { $Version = Resolve-Version -CsprojPath $csproj }
if ($Version -notmatch '^\d+(\.\d+){1,3}$') {
    throw "Invalid -Version '$Version' (expected e.g. 0.6.2 or 0.6.2.0)."
}

# ---------- paths ----------
$stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
$staging = Join-Path ([System.IO.Path]::GetTempPath()) "ShaoLu_release_$stamp"
$publishRoot = Join-Path $root 'ShaoLu\bin\publish'
$packageName = "${ProgramName}_$Version"
$packageDir = Join-Path $publishRoot $packageName
$zipPath = Join-Path $publishRoot "$packageName.zip"

if (Test-Path -LiteralPath $packageDir) {
    if (-not $Force) { throw "$packageDir already exists. Re-run with -Force to replace it." }
    Remove-Item -LiteralPath $packageDir -Recurse -Force
}
New-Item -ItemType Directory -Path $packageDir -Force | Out-Null
if ($Zip -and $Force -and (Test-Path -LiteralPath $zipPath)) { Remove-Item -LiteralPath $zipPath -Force }

# ---------- build ----------
Write-Host "==> Version: $Version"
& (Join-Path $PSScriptRoot 'build-app.ps1') `
    -Configuration Release `
    -Platform x64 `
    -Target 'ShaoLu\ShaoLu.csproj' `
    -Version $Version `
    -ExtraProperties @{
        OutputPath = "$staging\"
    }

# ---------- AcbelBridge（x86 桥接进程） ----------
# 主程序通过 AcbelBridgeClient 从自身目录旁启动 AcbelBridge.exe（Acbel_Chroma_Test.dll 是
# 32 位原生 DLL，必须与这个 x86 的 exe 同目录）；客户机上没有源码树，所以这两个文件必须进包，
# 否则 ResolveBridgeExe 只能落到「向上找 AcbelBridge\bin\Debug|Release」那一步并最终抛异常。
# 桥接工程只声明了 Debug|AnyCPU 与 Release|AnyCPU，默认的 -Platform x64 会落到没有 OutputPath
# 的 Debug|x64 组合，所以这里显式指定 AnyCPU（真正的位数仍由 csproj 里的 PlatformTarget=x86 决定）。
# 它的产物走自己的 bin\<Configuration>，不套主程序那份 OutputPath 覆盖。
$bridgeConfiguration = 'Release'
$bridgeDir = Join-Path $root "AcbelBridge\bin\$bridgeConfiguration"
Write-Host "==> AcbelBridge: 构建（$bridgeConfiguration|AnyCPU）"
& (Join-Path $PSScriptRoot 'build-app.ps1') `
    -Configuration $bridgeConfiguration `
    -Platform AnyCPU `
    -Target 'AcbelBridge\AcbelBridge.csproj'
if ($LASTEXITCODE -ne 0) {
    throw "AcbelBridge build FAILED (MSBuild exit code $LASTEXITCODE, Configuration=$bridgeConfiguration, Platform=AnyCPU)."
}

# ---------- copy runtime files ----------
# Not needed at runtime: debug symbols, ClickOnce manifests, the WebView2 user cache,
# logs, and per-machine user data (regenerated on first launch).
$excludeDirs = @('app.publish', 'ShaoLu.exe.WebView2', 'logs', 'Logs')
$excludeFiles = @(
    '*.pdb', '*.xml', '*.application', '*.manifest', '*.tmp',
    'settings.json', 'users.json', 'current_language.txt'
)

$copied = 0
$stagingItems = Get-ChildItem -LiteralPath $staging -Recurse -Force
foreach ($item in $stagingItems) {
    $relative = $item.FullName.Substring($staging.Length).TrimStart('\')
    $topLevel = $relative.Split('\')[0]
    if ($excludeDirs -contains $topLevel) { continue }

    if ($item.PSIsContainer) {
        $null = New-Item -ItemType Directory -Path (Join-Path $packageDir $relative) -Force
        continue
    }

    $skip = $false
    foreach ($pattern in $excludeFiles) {
        if ($item.Name -like $pattern) { $skip = $true; break }
    }
    if ($skip) { continue }

    # OpenCvSharp 原生库只保留 dll\x64\ 那一份（WindowsLibraryLoader 的查找路径）：
    # 构建产物若又把同样的 53 MB 复制到根目录，这里兜底跳过，避免发布包里同一文件出现两次。
    if ($relative -eq 'OpenCvSharpExtern.dll') { continue }

    $destination = Join-Path $packageDir $relative
    $destinationDir = Split-Path -Parent $destination
    if (-not (Test-Path -LiteralPath $destinationDir)) {
        $null = New-Item -ItemType Directory -Path $destinationDir -Force
    }
    Copy-Item -LiteralPath $item.FullName -Destination $destination -Force
    $copied++
}

if ($copied -eq 0) { throw "Staging tree is empty: $staging" }

# ---------- OCR 运行时不得进入主体包 ----------
# OCR（TesseractOCR.dll + tesseract55/leptonica + tessdata 语言包，约 100 MB）改为单独发布的扩展：
# 主体包里一旦出现这些文件就说明构建又把它带回来了，直接报错，避免包体悄悄变大。
$ocrLeftovers = @(
    'tessdata',
    'TesseractOCR.dll',
    'TesseractOCR.xml',
    'x64\tesseract55.dll',
    'x64\leptonica-1.85.0.dll',
    'x86\tesseract55.dll',
    'x86\leptonica-1.85.0.dll'
)
foreach ($relative in $ocrLeftovers) {
    if (Test-Path -LiteralPath (Join-Path $packageDir $relative)) {
        throw "主体包不应包含 OCR 运行时：$relative（OCR 由 tools\pack-ocr-extension.ps1 单独打包）"
    }
}

# ---------- OpenCvSharp 原生库只应有一份 ----------
# 53 MB 的 OpenCvSharpExtern.dll 若同时出现在根目录与 dll\x64\，包体会白白多一份。
$openCvCopies = @(Get-ChildItem -LiteralPath $packageDir -Recurse -File -Filter 'OpenCvSharpExtern.dll' -ErrorAction SilentlyContinue)
if ($openCvCopies.Count -eq 0) {
    throw "主体包缺少 OpenCvSharpExtern.dll（图像识别无法运行）"
}
if ($openCvCopies.Count -gt 1) {
    throw "主体包里 OpenCvSharpExtern.dll 出现了 $($openCvCopies.Count) 份（应只有 dll\x64\ 一份）"
}

# ---------- 复制 AcbelBridge ----------
# 复制 exe 到包目录根（ResolveBridgeExe 第 3 条找 ShaoLu.exe 旁边），两份同名 DLL 分目录存放：
# Acbel\Legacy\Acbel_Chroma_Test.dll（旧系统）与 Acbel\Mes\Acbel_Chroma_Test.dll（新系统 MES）。
$bridgeExe = Join-Path $bridgeDir 'AcbelBridge.exe'
if (-not (Test-Path -LiteralPath $bridgeExe)) {
    throw "AcbelBridge output missing: $bridgeExe"
}
Copy-Item -LiteralPath $bridgeExe -Destination (Join-Path $packageDir 'AcbelBridge.exe') -Force
$bridgeDlls = @(
    @{ Source = Join-Path $bridgeDir 'Acbel\Legacy\Acbel_Chroma_Test.dll'; Relative = 'Acbel\Legacy\Acbel_Chroma_Test.dll' },
    @{ Source = Join-Path $bridgeDir 'Acbel\Mes\Acbel_Chroma_Test.dll'; Relative = 'Acbel\Mes\Acbel_Chroma_Test.dll' }
)
foreach ($dll in $bridgeDlls) {
    if (-not (Test-Path -LiteralPath $dll.Source)) {
        throw "AcbelBridge output missing: $($dll.Source)（两份 Acbel DLL 都必须随包）"
    }
    $dest = Join-Path $packageDir $dll.Relative
    $destDir = Split-Path -Parent $dest
    if (-not (Test-Path -LiteralPath $destDir)) { $null = New-Item -ItemType Directory -Path $destDir -Force }
    Copy-Item -LiteralPath $dll.Source -Destination $dest -Force
}
Write-Host "==> AcbelBridge: 复制到 $packageDir"

if ($Zip) {
    # 包内顶层目录与 zip 同名（解压后得到 AutoShaoLu_<版本>\ShaoLu.exe）
    Compress-Archive -Path $packageDir -DestinationPath $zipPath -Force
}

Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ''
Write-Host "==> Package folder: $packageDir"
if ($Zip) { Write-Host "==> Package zip:    $zipPath" }
Write-Host "==> File count:     $copied"
$packageSizeMb = [math]::Round(((Get-ChildItem -LiteralPath $packageDir -Recurse -File | Measure-Object -Property Length -Sum).Sum / 1MB), 1)
Write-Host "==> Package size:   $packageSizeMb MB"
Write-Host "==> 注意：OCR 功能需另装扩展包（tools\pack-ocr-extension.ps1 产出，装到 extensions\Ocr）"
