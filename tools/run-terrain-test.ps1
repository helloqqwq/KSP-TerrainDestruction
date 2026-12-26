#Requires -Version 5.1
[CmdletBinding()]
param(
    [string]$SourceSave = '',
    [string]$SaveName = 'KspHotDevTest',
    [double]$Radius = 25.0,
    [double]$Distance = 30.0,
    [double]$DepthRatio = 0.25
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$localPropsPath = Join-Path $root 'ksp-hot-dev.local.props'
[xml]$props = [System.IO.File]::ReadAllText($localPropsPath, [System.Text.Encoding]::UTF8)
$kspDir = [string]$props.Project.PropertyGroup.KspDir
$configPath = Join-Path $kspDir 'GameData\KSP-TerrainDestruction\terrain.cfg'
$port = 0
if (Test-Path -LiteralPath $configPath) {
    foreach ($line in [System.IO.File]::ReadAllLines($configPath)) {
        if ($line -match '^\s*debugPort\s*=\s*(\d+)\s*$') {
            $port = [int]$Matches[1]
            break
        }
    }
}
if ($port -le 0) {
    throw "调试端口未开启。请把 $configPath 中的 debugPort 设为 31080 并重启 KSP 后再运行自动化测试。"
}

function Send-Hot {
    param([string]$Text, [int]$TimeoutMs = 120000)

    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $async = $client.BeginConnect('127.0.0.1', $port, $null, $null)
        if (-not $async.AsyncWaitHandle.WaitOne(5000)) {
            throw 'Connection timeout'
        }
        $client.EndConnect($async)
        $client.ReceiveTimeout = $TimeoutMs
        $client.SendTimeout = 5000
        $stream = $client.GetStream()
        $encoding = New-Object System.Text.UTF8Encoding($false)
        $writer = New-Object System.IO.StreamWriter($stream, $encoding, 4096, $true)
        $reader = New-Object System.IO.StreamReader($stream, $encoding, $false, 4096, $true)
        try {
            $writer.NewLine = "`n"
            $writer.AutoFlush = $true
            $writer.WriteLine($Text)
            $reply = $reader.ReadLine()
            if ($null -eq $reply) {
                throw 'Empty response'
            }
            return $reply
        }
        finally {
            $writer.Dispose()
            $reader.Dispose()
        }
    }
    finally {
        $client.Dispose()
    }
}

function Assert-Ok {
    param([string]$Response, [string]$Context)
    if (-not $Response.StartsWith('OK')) {
        throw "$Context failed: $Response"
    }
    if ($Response -like '*lastError=*' -and $Response -notlike '*lastError=-*') {
        throw "$Context reported an error: $Response"
    }
}

function Get-Field {
    param([string]$Text, [string]$Name)
    if ($Text -match "(?:^|\s)$([regex]::Escape($Name))=([^\s]+)") {
        return $Matches[1]
    }
    return $null
}

function Wait-Status {
    param([string[]]$Patterns, [string]$Description, [int]$TimeoutSeconds = 120)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $last = ''
    while ((Get-Date) -lt $deadline) {
        try {
            $response = Send-Hot 'CMD terrain.status' -TimeoutMs 30000
            $last = $response
            if ($response.StartsWith('OK')) {
                $all = $true
                foreach ($pattern in $Patterns) {
                    if ($response -notmatch $pattern) {
                        $all = $false
                        break
                    }
                }
                if ($all) {
                    return $response
                }
            }
        }
        catch {
            $last = $_.Exception.Message
        }
        Start-Sleep -Milliseconds 800
    }
    throw "Timed out waiting for $Description. Last status: $last"
}

function Wait-RebuildDone {
    param([int]$PreviousRebuilds, [int]$TimeoutSeconds = 40)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $last = ''
    while ((Get-Date) -lt $deadline) {
        try {
            $response = Send-Hot 'CMD terrain.status' -TimeoutMs 30000
            $last = $response
            if ($response.StartsWith('OK')) {
                $pending = Get-Field $response 'pending'
                $rebuilds = Get-Field $response 'rebuilds'
                if ($pending -eq '0' -and $rebuilds -ne $null -and [int]$rebuilds -gt $PreviousRebuilds) {
                    return $response
                }
            }
        }
        catch {
            $last = $_.Exception.Message
        }
        Start-Sleep -Milliseconds 800
    }
    throw "Timed out waiting for PQS rebuild. Last status: $last"
}

function Wait-RevisionGreater {
    param([int]$PreviousRevision, [string]$RequiredPattern, [string]$Description, [int]$TimeoutSeconds = 120)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $last = ''
    while ((Get-Date) -lt $deadline) {
        try {
            $response = Send-Hot 'CMD terrain.status' -TimeoutMs 30000
            $last = $response
            if ($response.StartsWith('OK') -and $response -match $RequiredPattern) {
                $revisionText = Get-Field $response 'scenarioRevision'
                if ($revisionText -ne $null -and [int]$revisionText -gt $PreviousRevision) {
                    return $response
                }
            }
        }
        catch {
            $last = $_.Exception.Message
        }
        Start-Sleep -Milliseconds 800
    }
    throw "Timed out waiting for $Description. Last status: $last"
}

function Convert-Double {
    param([string]$Text, [string]$Name)
    $value = 0.0
    if (-not [double]::TryParse($Text, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$value)) {
        throw "Invalid $Name value: $Text"
    }
    return $value
}

function Assert-Near {
    param([double]$Actual, [double]$Expected, [double]$Tolerance, [string]$Description)
    $difference = [Math]::Abs($Actual - $Expected)
    if ($difference -gt $Tolerance) {
        throw "$Description expected $Expected +/- $Tolerance but got $Actual (difference $difference)"
    }
}

$makeTestSave = Join-Path $PSScriptRoot 'make-test-save.ps1'

try {
    Write-Host "KSP Hot Dev terrain workflow (port $port)" -ForegroundColor Cyan

    $status = Wait-Status -Patterns @('scene=(MAINMENU|FLIGHT)') -Description 'KSP main menu or an existing test flight' -TimeoutSeconds 300
    $scene = Get-Field $status 'scene'
    if ($scene -eq 'FLIGHT') {
        $currentSave = Get-Field $status 'saveFolder'
        if ($currentSave -ne $SaveName) {
            throw "KSP is in flight in save '$currentSave'. Start the test from the main menu or load $SaveName first."
        }

        Write-Host "Reusing current test flight in $SaveName (no restart needed)."
        if ((Get-Field $status 'events') -ne '0') {
            Write-Host 'Cleaning existing test impacts before starting...'
            $cleanupRebuildBase = [int](Get-Field $status 'rebuilds')
            $response = Send-Hot 'CMD terrain.restore all'
            Assert-Ok $response 'cleanup terrain.restore all'
            $status = Wait-Status -Patterns @('scene=FLIGHT', "saveFolder=$([regex]::Escape($SaveName))", 'events=0') -Description 'clean test flight' -TimeoutSeconds 60
            $status = Wait-RebuildDone -PreviousRebuilds $cleanupRebuildBase -TimeoutSeconds 40
        }
        $beforeRebuilds = [int](Get-Field $status 'rebuilds')
    }
    else {
        Write-Host 'KSP main menu ready.'
        Write-Host "Creating disposable test save $SaveName from the source save..."
        $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $makeTestSave, '-TargetSave', $SaveName)
        if ($SourceSave.Length -gt 0) {
            $arguments += @('-SourceSave', $SourceSave)
        }
        & powershell.exe @arguments
        if ($LASTEXITCODE -ne 0) {
            throw 'make-test-save.ps1 failed.'
        }
        Start-Sleep -Seconds 1

        Write-Host 'Loading test flight...'
        $response = Send-Hot "CMD test.loadflight $SaveName"
        Assert-Ok $response 'test.loadflight'
        $status = Wait-Status -Patterns @('scene=FLIGHT', "saveFolder=$([regex]::Escape($SaveName))", 'events=0') -Description 'fresh flight scene' -TimeoutSeconds 150
        $beforeRebuilds = [int](Get-Field $status 'rebuilds')
        Start-Sleep -Seconds 2
    }

    Write-Host "Flight ready: $(Get-Field $status 'vessel') on $(Get-Field $status 'body')"

    Write-Host 'Creating test impact...'
    $response = Send-Hot ("CMD terrain.impact " + $Radius.ToString([System.Globalization.CultureInfo]::InvariantCulture) + " " + $Distance.ToString([System.Globalization.CultureInfo]::InvariantCulture) + " " + $DepthRatio.ToString([System.Globalization.CultureInfo]::InvariantCulture))
    Assert-Ok $response 'terrain.impact'
    $id = Get-Field $response 'id'
    $body = Get-Field $response 'body'
    $lat = Get-Field $response 'lat'
    $lon = Get-Field $response 'lon'
    $deltaText = Get-Field $response 'delta'
    if ($null -eq $id -or $null -eq $body -or $null -eq $lat -or $null -eq $lon -or $null -eq $deltaText) {
        throw "Unexpected impact response: $response"
    }
    $depth = $Radius * $DepthRatio
    $impactDelta = Convert-Double $deltaText 'impact delta'
    Assert-Near $impactDelta (-$depth) 0.25 'immediate impact delta'
    $statusAfterImpact = Wait-RebuildDone -PreviousRebuilds $beforeRebuilds -TimeoutSeconds 40
    Write-Host "Impact id=$id at lat=$lat lon=$lon; height delta=$deltaText; PQS rebuild invokeMs=$(Get-Field $statusAfterImpact 'lastRebuildMs')"

    $heightResponse = Send-Hot "CMD terrain.heightat $body $lat $lon"
    Assert-Ok $heightResponse 'terrain.heightat'
    $heightDelta = Convert-Double (Get-Field $heightResponse 'delta') 'height delta'
    Assert-Near $heightDelta (-$depth) 0.25 'heightat delta after impact'

    Write-Host 'Quick-saving and quick-loading the flight scene...'
    $preReloadStatus = Send-Hot 'CMD terrain.status'
    $revisionBefore = [int](Get-Field $preReloadStatus 'scenarioRevision')
    $response = Send-Hot 'CMD test.quicksave'
    Assert-Ok $response 'test.quicksave'
    $response = Send-Hot 'CMD test.quickload'
    Assert-Ok $response 'test.quickload'
    $status = Wait-RevisionGreater -PreviousRevision $revisionBefore -RequiredPattern 'scene=FLIGHT.*events=1' -Description 'quickload with persisted impact'
    $status = Wait-RebuildDone -PreviousRebuilds ([int](Get-Field $status 'rebuilds')) -TimeoutSeconds 40
    $heightResponse = Send-Hot "CMD terrain.heightat $body $lat $lon"
    Assert-Ok $heightResponse 'terrain.heightat after reload'
    $persistedDelta = Convert-Double (Get-Field $heightResponse 'delta') 'persisted height delta'
    Assert-Near $persistedDelta (-$depth) 0.3 'persisted height delta'
    Write-Host "Persistence verified: height delta=$persistedDelta"

    Write-Host 'Restoring terrain...'
    $response = Send-Hot 'CMD terrain.restore all'
    Assert-Ok $response 'terrain.restore all'
    if ($response -notmatch 'removed=1') {
        throw "Unexpected restore response: $response"
    }
    $heightResponse = Send-Hot "CMD terrain.heightat $body $lat $lon"
    Assert-Ok $heightResponse 'terrain.heightat after restore'
    $restoredDelta = Convert-Double (Get-Field $heightResponse 'delta') 'restored height delta'
    Assert-Near $restoredDelta 0.0 0.05 'height delta after restore'
    $status = Wait-RebuildDone -PreviousRebuilds ([int](Get-Field $status 'rebuilds')) -TimeoutSeconds 40
    Write-Host "Restore height delta=$restoredDelta; PQS rebuild invokeMs=$(Get-Field $status 'lastRebuildMs')"

    Write-Host 'Saving reloaded state and verifying restored terrain persists...'
    $preReloadStatus = Send-Hot 'CMD terrain.status'
    $revisionBefore = [int](Get-Field $preReloadStatus 'scenarioRevision')
    $response = Send-Hot 'CMD test.quicksave'
    Assert-Ok $response 'test.quicksave'
    $response = Send-Hot 'CMD test.quickload'
    Assert-Ok $response 'test.quickload'
    $status = Wait-RevisionGreater -PreviousRevision $revisionBefore -RequiredPattern 'scene=FLIGHT.*events=0' -Description 'quickload of restored terrain'
    $heightResponse = Send-Hot "CMD terrain.heightat $body $lat $lon"
    Assert-Ok $heightResponse 'terrain.heightat after restore reload'
    $finalDelta = Convert-Double (Get-Field $heightResponse 'delta') 'final height delta'
    Assert-Near $finalDelta 0.0 0.05 'height delta after restore reload'

    Write-Host ''
    Write-Host "PASS: impact, PQS rebuild, save/load persistence, restore, and restored-state persistence all verified." -ForegroundColor Green
    Write-Host "Final scene: $(Get-Field $status 'scene'), events: $(Get-Field $status 'events'), last rebuild invokeMs: $(Get-Field $status 'lastRebuildMs')"
}
catch {
    Write-Host ''
    Write-Host "FAIL: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
