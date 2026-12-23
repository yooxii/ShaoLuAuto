<#
.SYNOPSIS
    打包并发布 AutoShaoLu 测试版到共享目录（含更新说明 update.json）。

.DESCRIPTION
    流程：
      1. 确定版本号（-Version，否则读 ShaoLu\ShaoLu.csproj 的 ApplicationVersion）。
      2. 构建并打包主体包 AutoShaoLu_<版本>.zip（除非 -SkipBuild 且 zip 已存在）。
      3. 构建并打包 OCR 扩展包（除非 -SkipOcrExtension 或 -SkipBuild 且已有）。
4. 构建安装包 AutoShaoLu_Setup_<版本>.exe（Inno Setup；除非 -SkipInstaller）。
5. 更新说明来源优先级：-Notes > -NotesFile > 更新日志.md 末尾最后一段连续条目。
6. 复制 zip / OCR 扩展包 / 安装包到共享目录（先写临时名再原子改名），生成 update.json 并校验。
         共享目录默认：\\bnt56\品保部\ORT實驗資料\21. ORT Programs\6. AutoShaoLu\测试版

.EXAMPLE
    powershell -NoProfile -File tools\publish-update.ps1
    powershell -NoProfile -File tools\publish-update.ps1 -Notes "修复了 xxx"
    powershell -NoProfile -File tools\publish-update.ps1 -SkipBuild
#>
[CmdletBinding()]
param(
    [string]$Version,
    [string]$PublishDir = '\\bnt56\品保部\ORT實驗資料\21. ORT Programs\6. AutoShaoLu\测试版',
    [string]$Notes,
    [string]$NotesFile,
    [switch]$SkipBuild,
    [switch]$SkipOcrExtension,
    [switch]$SkipInstaller,
    [string]$Iscc
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $root 'ShaoLu\ShaoLu.csproj'
$publishRoot = Join-Path $root 'ShaoLu\bin\publish'
$packMain = Join-Path $PSScriptRoot 'pack-release.ps1'
$packOcr = Join-Path $PSScriptRoot 'pack-ocr-extension.ps1'
$buildInstaller = Join-Path $PSScriptRoot 'build-installer.ps1'
$updateLog = Join-Path $root '更新日志.md'

function Resolve-Version {
    param([string]$CsprojPath)
    if (-not (Test-Path -LiteralPath $CsprojPath)) { throw "找不到工程文件：$CsprojPath" }
    [xml]$xml = Get-Content -LiteralPath $CsprojPath -Encoding UTF8
    $node = $xml.SelectSingleNode("/*[local-name()='Project']/*[local-name()='PropertyGroup']/*[local-name()='ApplicationVersion']")
    $raw = ''
    if ($node) { $raw = $node.InnerText.Trim() }
    if (-not $raw) { $raw = [string]$xml.Project.PropertyGroup.ApplicationVersion }
    $raw = $raw.Trim()
    if (-not $raw) { throw '读不到 <ApplicationVersion>，请用 -Version 指定。' }
    return (($raw -replace '%2[aA]', '*') -replace '\.\*$', '')
}

function Get-NotesFromUpdateLog {
    param([string]$Path)
    $lines = [System.IO.File]::ReadAllLines($Path, [System.Text.Encoding]::UTF8)
    $end = $lines.Count - 1
    while ($end -ge 0 -and [string]::IsNullOrWhiteSpace($lines[$end])) { $end-- }
    if ($end -lt 0) { return '' }
    $start = $end
    while ($start -ge 0 -and -not [string]::IsNullOrWhiteSpace($lines[$start])) { $start-- }
    $block = @()
    for ($i = $start + 1; $i -le $end; $i++) { $block += $lines[$i] }
    return ($block -join "`r`n").Trim()
}

function Copy-WithTempName {
    param([string]$Source, [string]$Destination)
    $destDir = Split-Path -Parent $Destination
    $temp = Join-Path $destDir (".$([System.IO.Path]::GetFileName($Destination)).tmp_$([guid]::NewGuid().ToString('N'))")
    try {
        Copy-Item -LiteralPath $Source -Destination $temp -Force
        if (Test-Path -LiteralPath $Destination) {
            Remove-Item -LiteralPath $Destination -Force
        }
        Move-Item -LiteralPath $temp -Destination $Destination -Force
    }
    catch {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue }
        throw
    }
}

try {
    if (-not $Version) { $Version = Resolve-Version -CsprojPath $csproj }
    if ($Version -notmatch '^\d+(\.\d+){1,3}$') {
        throw "版本号不合法：'$Version'（示例 0.8.1.2645）"
    }

    $mainZip = Join-Path $publishRoot "AutoShaoLu_$Version.zip"
    $extZip = Join-Path $publishRoot "AutoShaoLu_${Version}_OcrExtension.zip"

    Write-Host "==> 版本：$Version"

    # ---------- 构建 ----------
    if (-not $SkipBuild) {
        Write-Host '==> 构建并打包主体'
        & $packMain -Version $Version -Zip -Force
        if (-not (Test-Path -LiteralPath $mainZip)) { throw "主体包没有生成：$mainZip" }
    }
    else {
        Write-Host '==> 跳过构建（-SkipBuild）'
    }
    if (-not (Test-Path -LiteralPath $mainZip)) {
        throw "主体包不存在：$mainZip（去掉 -SkipBuild 重新打包）"
    }

    if (-not $SkipOcrExtension) {
        if (-not $SkipBuild -or -not (Test-Path -LiteralPath $extZip)) {
            Write-Host '==> 构建并打包 OCR 扩展'
            & $packOcr -Version $Version -Zip -Force
        }
        if (-not (Test-Path -LiteralPath $extZip)) { throw "OCR 扩展包没有生成：$extZip" }
    }

    $setupExe = $null
    $setupHash = $null
    $setupSize = 0
    if (-not $SkipInstaller) {
        Write-Host '==> 构建安装包（Inno Setup）'
        & $buildInstaller -Version $Version -SkipBuild -Iscc $Iscc
        if ($LASTEXITCODE -ne 0) { throw '安装包构建失败。' }
        $setupExe = Join-Path $publishRoot "AutoShaoLu_Setup_$Version.exe"
        if (-not (Test-Path -LiteralPath $setupExe)) { throw "安装包没有生成：$setupExe" }
        $setupHash = (Get-FileHash -LiteralPath $setupExe -Algorithm SHA256).Hash
        $setupSize = [long](Get-Item -LiteralPath $setupExe).Length
    }

    # ---------- 更新说明 ----------
    if (-not [string]::IsNullOrWhiteSpace($Notes)) {
        $notesText = $Notes.Trim()
    }
    elseif (-not [string]::IsNullOrWhiteSpace($NotesFile)) {
        $notesPath = $NotesFile
        if (-not [System.IO.Path]::IsPathRooted($notesPath)) { $notesPath = Join-Path $root $notesPath }
        if (-not (Test-Path -LiteralPath $notesPath)) { throw "找不到更新说明文件：$notesPath" }
        $notesText = [System.IO.File]::ReadAllText($notesPath, [System.Text.Encoding]::UTF8).Trim()
    }
    else {
        if (-not (Test-Path -LiteralPath $updateLog)) { throw "找不到 更新日志.md，无法生成更新说明；请用 -Notes 传入。" }
        $notesText = Get-NotesFromUpdateLog -Path $updateLog
    }
    if ([string]::IsNullOrWhiteSpace($notesText)) {
        throw '更新说明为空：请用 -Notes 或 -NotesFile 指定，或在 更新日志.md 末尾追加本轮条目。'
    }

    # ---------- 打包信息 ----------
    $mainHash = (Get-FileHash -LiteralPath $mainZip -Algorithm SHA256).Hash
    $mainSize = (Get-Item -LiteralPath $mainZip).Length
    $manifest = [ordered]@{
        version     = $Version
        package     = [System.IO.Path]::GetFileName($mainZip)
        sha256      = $mainHash
        size        = [long]$mainSize
        publishedAt = [DateTimeOffset]::Now.ToString('o')
        notes       = $notesText
    }
    if (-not $SkipOcrExtension -and (Test-Path -LiteralPath $extZip)) {
        $manifest.ocrExtension = 'AutoShaoLu_OcrExtension.zip'
        $manifest.ocrExtensionSha256 = (Get-FileHash -LiteralPath $extZip -Algorithm SHA256).Hash
        $manifest.ocrExtensionSize = [long](Get-Item -LiteralPath $extZip).Length
    }
    if ($setupExe) {
        $manifest.installer = [System.IO.Path]::GetFileName($setupExe)
        $manifest.installerSha256 = $setupHash
        $manifest.installerSize = $setupSize
    }

    # ---------- 复制到共享目录 ----------
    if (-not (Test-Path -LiteralPath $PublishDir)) {
        $null = New-Item -ItemType Directory -Path $PublishDir -Force
    }

    Write-Host "==> 复制主体包到共享目录：$PublishDir"
    $remoteMain = Join-Path $PublishDir ([System.IO.Path]::GetFileName($mainZip))
    Copy-WithTempName -Source $mainZip -Destination $remoteMain
    $remoteHash = (Get-FileHash -LiteralPath $remoteMain -Algorithm SHA256).Hash
    if ($remoteHash -ne $mainHash) { throw "共享目录主体包 SHA256 校验不一致：$remoteMain" }
    if ((Get-Item -LiteralPath $remoteMain).Length -ne $mainSize) { throw "共享目录主体包大小校验不一致：$remoteMain" }

    if (-not $SkipOcrExtension -and (Test-Path -LiteralPath $extZip)) {
        Write-Host '==> 复制 OCR 扩展包到共享目录（保持通用文件名）'
        $remoteExt = Join-Path $PublishDir 'AutoShaoLu_OcrExtension.zip'
        Copy-WithTempName -Source $extZip -Destination $remoteExt
        $remoteExtHash = (Get-FileHash -LiteralPath $remoteExt -Algorithm SHA256).Hash
        if ($remoteExtHash -ne $manifest.ocrExtensionSha256) { throw "共享目录 OCR 扩展包 SHA256 校验不一致：$remoteExt" }
    }
    if ($setupExe) {
        Write-Host '==> 复制安装包到共享目录'
        $remoteSetup = Join-Path $PublishDir ([System.IO.Path]::GetFileName($setupExe))
        Copy-WithTempName -Source $setupExe -Destination $remoteSetup
        $remoteSetupHash = (Get-FileHash -LiteralPath $remoteSetup -Algorithm SHA256).Hash
        if ($remoteSetupHash -ne $setupHash) { throw "共享目录安装包 SHA256 校验不一致：$remoteSetup" }
        if ((Get-Item -LiteralPath $remoteSetup).Length -ne $setupSize) { throw "共享目录安装包大小校验不一致：$remoteSetup" }
    }

    # ---------- 写 update.json（最后写，保证客户端不会看到指向缺包的清单） ----------
    $manifestJson = $manifest | ConvertTo-Json -Depth 5
    $remoteManifest = Join-Path $PublishDir 'update.json'
    $tempManifest = Join-Path $PublishDir (".update.json.tmp_$([guid]::NewGuid().ToString('N'))")
    try {
        [System.IO.File]::WriteAllText($tempManifest, $manifestJson, (New-Object System.Text.UTF8Encoding($false)))
        if (Test-Path -LiteralPath $remoteManifest) { Remove-Item -LiteralPath $remoteManifest -Force }
        Move-Item -LiteralPath $tempManifest -Destination $remoteManifest -Force
    }
    catch {
        if (Test-Path -LiteralPath $tempManifest) { Remove-Item -LiteralPath $tempManifest -Force -ErrorAction SilentlyContinue }
        throw
    }

    $check = Get-Content -LiteralPath $remoteManifest -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($check.version -ne $Version -or $check.sha256 -ne $mainHash) {
        throw '共享目录 update.json 校验失败。'
    }

    Write-Host ''
    Write-Host "==> 发布成功：$PublishDir" -ForegroundColor Green
    Write-Host "==> 版本：$Version"
    Write-Host "==> 主体包：$(Split-Path -Leaf $mainZip)（$([math]::Round($mainSize / 1MB, 1)) MB，SHA256=$mainHash）"
    if ($manifest.Contains('ocrExtension')) { Write-Host "==> 扩展包：AutoShaoLu_OcrExtension.zip" }
    if ($manifest.Contains('installer')) { Write-Host "==> 安装包：$($manifest.installer)（$([math]::Round($setupSize / 1MB, 1)) MB，SHA256=$setupHash）" }
    Write-Host "==> 更新说明：$(@($notesText -split "`r?`n").Count) 行"
    Write-Host "==> 清单：$remoteManifest"
}
catch {
    Write-Host "==> 发布失败：$($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
