<#
.SYNOPSIS
  One-shot health check of both sides: Barotrauma (client) and DedicatedServer (server) processes -
  pid, start time, memory, whether the window responds, and whether EPProbe answers (/ping, main-thread tick age).
.EXAMPLE
  status.ps1
  status.ps1 -Json
.NOTES
  Windows PowerShell 5.1. Read-only: never starts, stops or changes anything.
  probe.state: ok = /ping answered and the main loop ticked within 2 s; stalled = /ping answered but no tick for longer
  (loading screen or frozen); no-answer = process up but EPProbe did not answer; not-loaded = no <side>.json for this pid;
  crashed = a crash report newer than the process start is in the game folder (crashReport, exception; the crash
  message box keeps the process alive).
#>
param([switch]$Json)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ProbeIdentity.ps1')
. (Join-Path $PSScriptRoot 'ProbeCrash.ps1')
$rows = @()
foreach ($pair in @(@('client', 'Barotrauma'), @('server', 'DedicatedServer'))) {
    $side = $pair[0]; $exe = $pair[1]
    $procs = @(Get-Process -Name $exe -ErrorAction SilentlyContinue)
    $infoPath = Join-Path $ProbeDataDir "$side.json"
    $info = $null
    if (Test-Path -LiteralPath $infoPath) { try { $info = Get-Content -Raw -LiteralPath $infoPath | ConvertFrom-Json } catch { $info = $null } }
    if ($procs.Count -eq 0) {
        $rows += [pscustomobject]@{ side = $side; process = $exe; running = $false; pid = $null; started = $null; workingSetMB = $null; privateMB = $null; responding = $null; probe = 'process not running'; msSinceLastTick = $null; gcHeapMB = $null; uptimeSeconds = $null; crashReport = $null; exception = $null }
        continue
    }
    foreach ($p in $procs) {
        $row = [pscustomobject]@{
            side = $side; process = $exe; running = $true; pid = $p.Id
            started = $p.StartTime.ToString('yyyy-MM-dd HH:mm:ss')
            workingSetMB = [math]::Round($p.WorkingSet64 / 1MB, 1)
            privateMB = [math]::Round($p.PrivateMemorySize64 / 1MB, 1)
            responding = $p.Responding
            probe = 'not-loaded'; msSinceLastTick = $null; gcHeapMB = $null; uptimeSeconds = $null; crashReport = $null; exception = $null
        }
        $crash = Find-ProbeCrash (Get-ProbeGameDir $p) $p.StartTime
        if ($crash) {
            $row.probe = 'crashed'; $row.crashReport = $crash.report; $row.exception = @($crash.exception)
            $rows += $row
            continue
        }
        if ($info -and $info.pid -eq $p.Id) {
            try {
                $req = [Net.HttpWebRequest]::Create("http://127.0.0.1:$($info.port)/ping")
                $req.Proxy = $null; $req.Timeout = 3000; $req.ReadWriteTimeout = 3000
                $req.Headers.Add('X-Probe-Token', $info.token)
                $resp = $req.GetResponse()
                $reader = New-Object IO.StreamReader($resp.GetResponseStream(), [Text.Encoding]::UTF8)
                $ping = $reader.ReadToEnd() | ConvertFrom-Json
                $reader.Close(); $resp.Close()
                $row.msSinceLastTick = $ping.msSinceLastTick
                $row.uptimeSeconds = $ping.uptimeSeconds
                if ($ping.memory) { $row.gcHeapMB = $ping.memory.gcHeapMB }
                if ($ping.msSinceLastTick -ge 0 -and $ping.msSinceLastTick -lt 2000) { $row.probe = 'ok' } else { $row.probe = 'stalled' }
            }
            catch { $row.probe = 'no-answer' }
        }
        $rows += $row
    }
}
if ($Json) { Write-Output (ConvertTo-Json -InputObject @($rows) -Depth 3) }
else {
    $rows | Format-Table side, pid, started, workingSetMB, privateMB, gcHeapMB, responding, probe, msSinceLastTick, uptimeSeconds -AutoSize | Out-String -Width 200 | Write-Output
    foreach ($r in $rows | Where-Object { $_.crashReport }) { Write-Output "$($r.side) crashed: $($r.crashReport)"; $r.exception | ForEach-Object { Write-Output "  $_" } }
}
