#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Position = 0, Mandatory = $true)]
    [string]$Command,
    [Parameter(Position = 1, ValueFromRemainingArguments = $true)]
    [string[]]$Args = @(),
    [string]$KspDir = '',
    [int]$Port = 0
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($KspDir)) {
    $localProps = Join-Path $Root 'ksp-hot-dev.local.props'
    if (Test-Path -LiteralPath $localProps) {
        [xml]$doc = Get-Content -LiteralPath $localProps -Raw
        $KspDir = [string]$doc.Project.PropertyGroup.KspDir
    }
}

if ($Port -le 0) {
    $cfgCandidates = @()
    if (-not [string]::IsNullOrWhiteSpace($KspDir)) {
        $cfgCandidates += (Join-Path $KspDir 'GameData\KSP-TerrainDestruction\terrain.cfg')
    }
    $cfgCandidates += (Join-Path $Root 'GameData\KSP-TerrainDestruction\terrain.cfg')
    $Port = 31080
    foreach ($cfg in $cfgCandidates) {
        if (Test-Path -LiteralPath $cfg) {
            foreach ($line in [System.IO.File]::ReadAllLines($cfg)) {
                if ($line -match '^\s*debugPort\s*=\s*(\d+)\s*$') {
                    $parsed = [int]$Matches[1]
                    if ($parsed -gt 0) { $Port = $parsed }
                    break
                }
            }
            break
        }
    }
}

$line = 'CMD ' + $Command
if ($Args -and $Args.Count -gt 0) {
    $line += ' ' + ($Args -join ' ')
}

$client = New-Object System.Net.Sockets.TcpClient
try {
    $async = $client.BeginConnect('127.0.0.1', $Port, $null, $null)
    if (-not $async.AsyncWaitHandle.WaitOne(5000)) { throw "连接 127.0.0.1:$Port 超时" }
    $client.EndConnect($async)
    $client.ReceiveTimeout = 120000
    $client.SendTimeout = 5000
    $stream = $client.GetStream()
    $encoding = New-Object System.Text.UTF8Encoding($false)
    $writer = New-Object System.IO.StreamWriter($stream, $encoding, 4096, $true)
    $reader = New-Object System.IO.StreamReader($stream, $encoding, $false, 4096, $true)
    try {
        $writer.NewLine = "`n"
        $writer.AutoFlush = $true
        $writer.WriteLine($line)
        $response = $reader.ReadLine()
        if ($null -eq $response) { throw '连接被关闭，未收到响应。' }
        Write-Output $response
    }
    finally {
        $writer.Dispose()
        $reader.Dispose()
    }
}
finally {
    $client.Dispose()
}
