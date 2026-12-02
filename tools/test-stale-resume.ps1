#requires -Version 5.1
<#
.SYNOPSIS
    Regression check for "resume from sleep while holding a dead session".

.DESCRIPTION
    Needs a test-hook build of the service (dotnet build -p:TestHooks=true) deployed and a
    connected device. Run as the signed-in user, not elevated.

    Sends TEST:STALE_RESUME, which makes the service unsubscribe from the device's
    notifications and rewind its watchdog clock, so the next watchdog tick treats it as
    "just resumed from sleep, session silent". The service must then probe, get no reply,
    rebuild the session, and answer commands again.

    Exit code 0 = recovered, 1 = did not.
    ASCII only on purpose (Windows PowerShell 5.1 reads BOM-less files as ANSI).
#>
param([int]$TimeoutSec = 60)
$ErrorActionPreference = 'Stop'

function Send-Pipe([string]$cmd) {
    $p = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'immurok', 'InOut')
    try {
        $p.Connect(3000)
        $msg = [Text.Encoding]::UTF8.GetBytes($cmd)
        $p.Write([BitConverter]::GetBytes([int]$msg.Length), 0, 4)
        $p.Write($msg, 0, $msg.Length); $p.Flush()
        $lenBuf = New-Object byte[] 4
        [void]$p.Read($lenBuf, 0, 4)
        $n = [BitConverter]::ToInt32($lenBuf, 0)
        $buf = New-Object byte[] $n
        $read = 0
        while ($read -lt $n) { $r = $p.Read($buf, $read, $n - $read); if ($r -le 0) { break }; $read += $r }
        return [Text.Encoding]::UTF8.GetString($buf, 0, $read)
    }
    finally { $p.Dispose() }
}

$before = Send-Pipe 'STATUS'
"before : $before"
if ($before -notlike 'STATUS:1:*') { Write-Error 'device not connected; connect it first'; exit 1 }

$r = Send-Pipe 'TEST:STALE_RESUME'
"hook   : $r"
if ($r -ne 'OK') { Write-Error "hook refused ($r): is this a -p:TestHooks=true build?"; exit 1 }

# The session must go down (probe got no reply) and come back up.
$sw = [Diagnostics.Stopwatch]::StartNew()
$wentDown = $false; $backUp = $false
while ($sw.Elapsed.TotalSeconds -lt $TimeoutSec) {
    Start-Sleep -Milliseconds 500
    $s = Send-Pipe 'STATUS'
    if (-not $wentDown -and $s -like 'STATUS:0:*') { $wentDown = $true; "t+{0,4:n1}s session dropped" -f $sw.Elapsed.TotalSeconds }
    elseif ($wentDown -and $s -like 'STATUS:1:*') { $backUp = $true; "t+{0,4:n1}s session rebuilt" -f $sw.Elapsed.TotalSeconds; break }
}
if (-not $wentDown) { Write-Error 'session was never dropped: the dead session went unnoticed'; exit 1 }
if (-not $backUp)   { Write-Error "session not rebuilt within $TimeoutSec s"; exit 1 }

# A real device round trip proves notifications work again.
$info = Send-Pipe 'INFO'
"after  : $info"
if ($info -notlike 'OK:*') { Write-Error 'device does not answer after the rebuild'; exit 1 }
'PASS'
exit 0
