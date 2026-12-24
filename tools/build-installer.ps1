<#
.SYNOPSIS
    构建 AutoShaoLu 安装包（Inno Setup）。

.DESCRIPTION
    1. 取 ShaoLu.csproj 的 ApplicationVersion；
    2. 构建/准备主体目录（可用 -SkipBuild 复用已有产物，但仍需存在）；
    3. 将主体文件复制到临时 stage（安装包不包含 OCR 扩展，扩展由程序内「扩展 → 下载 OCR 扩展」按需下载）；
    4. 调用 Inno Setup 的 ISCC.exe 输出 AutoShaoLu_Setup_<版本>.exe 到 ShaoLu\bin\publish。

.EXAMPLE
    powershell -NoProfile -File tools\build-installer.ps1
    powershell -NoProfile -File tools\build-installer.ps1 -SkipBuild -Iscc .analysis\inno\ISCC.exe
#>
[CmdletBinding()]
param(
    [string]$Version,
    [string]$Iscc,
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $root 'ShaoLu\ShaoLu.csproj'
$publishRoot = Join-Path $root 'ShaoLu\bin\publish'
$packMain = Join-Path $PSScriptRoot 'pack-release.ps1'
$iss = Join-Path $PSScriptRoot 'installer\AutoShaoLu.iss'

function Resolve-Version {
    param([string]$CsprojPath)
    [xml]$xml = Get-Content -LiteralPath $CsprojPath -Encoding UTF8
    $node = $xml.SelectSingleNode("/*[local-name()='Project']/*[local-name()='PropertyGroup']/*[local-name()='ApplicationVersion']")
    if (-not $node -or [string]::IsNullOrWhiteSpace($node.InnerText)) { throw '读不到 ApplicationVersion。' }
    return $node.InnerText.Trim()
}

function Resolve-Iscc {
    param([string]$Explicit)
    $candidates = @()
    if ($Explicit) { $candidates += $Explicit }
    if ($env:INNO_SETUP_ISCC) { $candidates += $env:INNO_SETUP_ISCC }
    $candidates += @(
        (Join-Path $root '.analysis\inno\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 7\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 7\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
    )
    foreach ($c in $candidates) {
        if ($c -and (Test-Path -LiteralPath $c)) { return (Resolve-Path -LiteralPath $c).Path }
    }
    throw '找不到 Inno Setup 编译器 ISCC.exe。请安装 Inno Setup，或用 -Iscc 指定路径（也支持环境变量 INNO_SETUP_ISCC）。'
}

if (-not $Version) { $Version = Resolve-Version -CsprojPath $csproj }
$iscc = Resolve-Iscc -Explicit $Iscc
$mainDir = Join-Path $publishRoot "AutoShaoLu_$Version"

if (-not $SkipBuild) {
    Write-Host "==> 打包主体目录（$Version）"
    & $packMain -Version $Version -Force
    if ($LASTEXITCODE -ne 0) { throw '主体目录打包失败。' }
}

if (-not (Test-Path -LiteralPath (Join-Path $mainDir 'ShaoLu.exe'))) { throw "主体目录缺少 ShaoLu.exe：$mainDir" }

$stageRoot = Join-Path $publishRoot 'installer-stage'
$stage = Join-Path $stageRoot $Version
if (Test-Path -LiteralPath $stage) {
    $resolvedStage = (Resolve-Path -LiteralPath $stage).Path
    $resolvedRoot = (Resolve-Path -LiteralPath $stageRoot).Path
    if (-not $resolvedStage.StartsWith($resolvedRoot, [System.StringComparison]::OrdinalIgnoreCase)) { throw 'stage 路径异常，拒绝清理。' }
    Remove-Item -LiteralPath $resolvedStage -Recurse -Force
}
New-Item -ItemType Directory -Path $stage -Force | Out-Null
Copy-Item -Path (Join-Path $mainDir '*') -Destination $stage -Recurse -Force
if (Test-Path -LiteralPath (Join-Path $stage 'extensions\Ocr')) {
    throw '主体目录不应包含 extensions\Ocr（OCR 扩展由程序内按需下载）。'
}

$outExe = Join-Path $publishRoot "AutoShaoLu_Setup_$Version.exe"
if (Test-Path -LiteralPath $outExe) { Remove-Item -LiteralPath $outExe -Force }

Write-Host "==> Inno Setup：$iscc"
& $iscc "/DAppVersion=$Version" "/DSourceDir=$stage" "/DOutputDir=$publishRoot" $iss
if ($LASTEXITCODE -ne 0) { throw "Inno Setup 编译失败（exit $LASTEXITCODE）。" }
if (-not (Test-Path -LiteralPath $outExe) -or (Get-Item -LiteralPath $outExe).Length -le 0) {
    throw "安装包没有生成或为空：$outExe"
}
Write-Host "==> 安装包：$outExe（$([math]::Round((Get-Item -LiteralPath $outExe).Length / 1MB, 1)) MB）"
