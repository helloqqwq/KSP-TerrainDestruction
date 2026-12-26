#Requires -Version 5.1
[CmdletBinding()]
param(
    [string]$SourceSave = '默认',
    [string]$TargetSave = 'KspHotDevTest'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$localPropsPath = Join-Path $root 'ksp-hot-dev.local.props'
[xml]$props = [System.IO.File]::ReadAllText($localPropsPath, [System.Text.Encoding]::UTF8)
$kspDir = [string]$props.Project.PropertyGroup.KspDir
$savesDir = Join-Path $kspDir 'saves'
$sourceDir = Join-Path $savesDir $SourceSave
$targetDir = Join-Path $savesDir $TargetSave

if (-not (Test-Path -LiteralPath $sourceDir)) {
    throw "Source save not found: $sourceDir"
}
if ($TargetSave -eq $SourceSave -or $TargetSave -eq '默认') {
    throw 'Refusing to overwrite the source save.'
}

if (Test-Path -LiteralPath $targetDir) {
    Remove-Item -LiteralPath $targetDir -Recurse -Force
}

Copy-Item -LiteralPath $sourceDir -Destination $targetDir -Recurse -Force
$meta = Join-Path $targetDir 'persistent.loadmeta'
if (Test-Path -LiteralPath $meta) {
    Remove-Item -LiteralPath $meta -Force
}

$savePath = Join-Path $targetDir 'persistent.sfs'
$text = [System.IO.File]::ReadAllText($savePath, [System.Text.Encoding]::UTF8)
$newline = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }
$lines = $text -split "`r?`n"

$flightStateIndex = -1
for ($i = 0; $i -lt $lines.Length; $i++) {
    if ($lines[$i] -eq "`tFLIGHTSTATE") {
        $flightStateIndex = $i
        break
    }
}
if ($flightStateIndex -lt 0) {
    throw 'FLIGHTSTATE not found in save.'
}

$vesselStarts = New-Object System.Collections.Generic.List[int]
for ($i = $flightStateIndex + 1; $i -lt $lines.Length; $i++) {
    if ($lines[$i] -eq "`t`tVESSEL") {
        $vesselStarts.Add($i)
    }
    elseif ($lines[$i] -match '^\t[A-Z0-9_]+$') {
        break
    }
}
if ($vesselStarts.Count -eq 0) {
    throw 'No vessels found in FLIGHTSTATE.'
}

$selectedIndex = -1
$selectedType = ''
for ($v = 0; $v -lt $vesselStarts.Count; $v++) {
    $start = $vesselStarts[$v]
    $end = if ($v + 1 -lt $vesselStarts.Count) { $vesselStarts[$v + 1] - 1 } else { [Math]::Min($start + 120, $lines.Length - 1) }
    $type = ''
    $sit = ''
    for ($j = $start; $j -le $end; $j++) {
        if ($type -eq '' -and $lines[$j] -match '^\s*type = (.+)$') { $type = $Matches[1].Trim() }
        if ($sit -eq '' -and $lines[$j] -match '^\s*sit = (.+)$') { $sit = $Matches[1].Trim() }
    }
    if ($sit -eq 'LANDED' -and $type -eq 'Ship') {
        $selectedIndex = $v
        $selectedType = $type
        break
    }
    if ($selectedIndex -lt 0 -and $sit -eq 'LANDED' -and $type -eq 'Debris') {
        $selectedIndex = $v
        $selectedType = $type
    }
}
if ($selectedIndex -lt 0) {
    throw 'No landed vessel found for the test flight scene.'
}

$sceneChanged = $false
for ($i = 0; $i -lt $flightStateIndex; $i++) {
    if ($lines[$i] -match '^\tscene = \d+$') {
        $lines[$i] = "`tscene = 7"
        $sceneChanged = $true
        break
    }
}
if (-not $sceneChanged) {
    throw 'Top-level scene value not found.'
}

$activeChanged = $false
for ($i = $flightStateIndex; $i -lt $lines.Length; $i++) {
    if ($lines[$i] -match '^\t\tactiveVessel = \d+$') {
        $lines[$i] = "`t`tactiveVessel = $selectedIndex"
        $activeChanged = $true
        break
    }
}
if (-not $activeChanged) {
    throw 'activeVessel value not found.'
}

$outText = ($lines -join $newline)
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($savePath, $outText, $utf8NoBom)

Write-Host "Created test save: $targetDir"
Write-Host "Active vessel index: $selectedIndex (type=$selectedType, landed)"
Write-Host "Scene set to FLIGHT (7). Source save untouched."
