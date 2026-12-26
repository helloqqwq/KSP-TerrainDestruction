#Requires -Version 5.1
[CmdletBinding()]
param(
    [string]$KspDir = '',
    [switch]$Install,
    [switch]$NoZip
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Root = $PSScriptRoot
$localProps = Join-Path $Root 'ksp-hot-dev.local.props'

if ([string]::IsNullOrWhiteSpace($KspDir)) {
    if (-not (Test-Path -LiteralPath $localProps)) {
        throw "缺少 $localProps。请复制 ksp-hot-dev.local.props.example 为 ksp-hot-dev.local.props 并填写 KspDir，或使用 -KspDir 参数。"
    }
    [xml]$doc = Get-Content -LiteralPath $localProps -Raw
    $node = $doc.SelectSingleNode('/Project/PropertyGroup/KspDir')
    if ($null -eq $node -or [string]::IsNullOrWhiteSpace($node.InnerText)) {
        throw "无法从 $localProps 读取 KspDir。"
    }
    $KspDir = $node.InnerText.Trim()
}

if (-not (Test-Path -LiteralPath (Join-Path $KspDir 'KSP_x64.exe'))) {
    throw "KspDir 无效，找不到 KSP_x64.exe: $KspDir"
}

$harmonyDir = Join-Path $KspDir 'GameData\000_Harmony'
if (-not (Test-Path -LiteralPath (Join-Path $harmonyDir '0Harmony.dll'))) {
    throw "未找到 Harmony: $harmonyDir\0Harmony.dll。请先在 KSP 中安装 Harmony 2.x。"
}

$project = Join-Path $Root 'src\KspTerrainDestruction\KspTerrainDestruction.csproj'
Write-Host ">> 编译 KspTerrainDestruction" -ForegroundColor Cyan
& dotnet build $project -c Release --nologo -v:minimal "/p:KspDir=$KspDir"
if ($LASTEXITCODE -ne 0) { throw 'KspTerrainDestruction 编译失败' }

$modName = 'KSP-TerrainDestruction'
$gameData = Join-Path $Root 'GameData'
$modDir = Join-Path $gameData $modName
$dll = Join-Path $modDir 'Plugins\KspTerrainDestruction.dll'
if (-not (Test-Path -LiteralPath $dll)) {
    throw "找不到编译产物: $dll"
}

# 组装可直接放入 KSP GameData 的分发目录（含 Harmony 依赖，方便全新 KSP 直接使用）
$distGameData = Join-Path $Root 'dist\GameData'
$distModDir = Join-Path $distGameData $modName
if (Test-Path -LiteralPath $distGameData) {
    Remove-Item -LiteralPath $distGameData -Recurse -Force
}
New-Item -ItemType Directory -Force -Path (Join-Path $distModDir 'Plugins') | Out-Null
Copy-Item -LiteralPath $dll -Destination (Join-Path $distModDir 'Plugins\KspTerrainDestruction.dll') -Force
foreach ($extra in @('terrain.cfg', 'KSP_TerrainDestruction.version', 'README.txt')) {
    $srcExtra = Join-Path $modDir $extra
    if (Test-Path -LiteralPath $srcExtra) {
        Copy-Item -LiteralPath $srcExtra -Destination (Join-Path $distModDir $extra) -Force
    }
}
$distHarmony = Join-Path $distGameData '000_Harmony'
New-Item -ItemType Directory -Force -Path $distHarmony | Out-Null
foreach ($hf in @('0Harmony.dll', 'Harmony.version', 'ReadMe.txt')) {
    $srcH = Join-Path $harmonyDir $hf
    if (Test-Path -LiteralPath $srcH) {
        Copy-Item -LiteralPath $srcH -Destination (Join-Path $distHarmony $hf) -Force
    }
}

if (-not $NoZip) {
    $zip = Join-Path $Root ("dist\{0}-1.0.0.zip" -f $modName)
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    Compress-Archive -Path (Join-Path $distGameData $modName) -DestinationPath $zip -Force
    Write-Host ">> 已生成分发包: $zip" -ForegroundColor Green
}

if ($Install) {
    $targetMod = Join-Path $KspDir ("GameData\{0}" -f $modName)
    New-Item -ItemType Directory -Force -Path $targetMod | Out-Null
    Copy-Item -Path (Join-Path $distModDir '*') -Destination $targetMod -Recurse -Force
    $targetHarmony = Join-Path $KspDir 'GameData\000_Harmony'
    if (-not (Test-Path -LiteralPath (Join-Path $targetHarmony '0Harmony.dll'))) {
        New-Item -ItemType Directory -Force -Path $targetHarmony | Out-Null
        Copy-Item -Path (Join-Path $distHarmony '*') -Destination $targetHarmony -Recurse -Force
        Write-Host ">> 已同时安装 Harmony 依赖到 GameData\000_Harmony" -ForegroundColor Yellow
    }
    Write-Host ">> 已安装模组到: $targetMod" -ForegroundColor Green
}

Write-Host ">> 完成。把 GameData\KSP-TerrainDestruction（以及未安装 Harmony 时的 000_Harmony）放入 KSP 的 GameData 即可使用。" -ForegroundColor Green
Write-Host ">> 或直接使用：.\build.ps1 -Install 自动安装到本地 KSP。" -ForegroundColor Green
