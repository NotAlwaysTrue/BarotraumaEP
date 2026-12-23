<#
.SYNOPSIS
  Talk to the EPProbe plugin running in Barotrauma (client) or DedicatedServer (server) on this machine.
.EXAMPLE
  probe.ps1 client /state
  probe.ps1 client /cmd -Body 'antikick'
  probe.ps1 server /log -Query 'since=120&contains=TrashBin'
  probe.ps1 client /eval -Body 'return P.Items("steel").Count;'
  probe.ps1 client /eval -BodyFile C:\tmp\snippet.cs
  probe.ps1 client /waitlog -Query 'contains=loaded&timeout=60000' -TimeoutSec 70
.NOTES
  Windows PowerShell 5.1 compatible. Prints the raw JSON response. Exit code 1 on HTTP errors (body still printed).
  Not-ready outputs carry ready=false, reason, messages=[].
  Crash-aware: while waiting it checks every 0.5 s whether the game crashed (a crash report in the game folder newer
  than the process start) or exited, and returns at once with reason=crashed (exit 3, with crashReport and the
  exception lines) or reason=exited (exit 2) instead of waiting for the timeout. A crashed game keeps answering
  nothing until it is stopped, so every later call also returns crashed right away. GET for /ping /log /waitlog /state /plugins /patches /mods /screenshot /ui /watch /jobs /logconfig /help when there is no body, POST otherwise (override with -Method).
#>
param(
    [Parameter(Position = 0)][ValidateSet('client', 'server')][string]$Side = 'client',
    [Parameter(Position = 1)][string]$Path = '/state',
    [string]$Query = '',
    [string]$Body = '',
    [string]$BodyFile = '',
    [string]$Method = '',
    [int]$TimeoutSec = 60,
    [string]$Slot = ''
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ProbeIdentity.ps1')
$infoPath = Join-Path $ProbeDataDir "$Side.json"
if (-not (Test-Path -LiteralPath $infoPath)) {
    Write-Output "{`"ok`":false,`"ready`":false,`"reason`":`"not-running`",`"error`":`"$($infoPath -replace '\\','\\') not found: $ProbeName is not running on the $Side side`",`"messages`":[]}"
    exit 2
}
$info = Get-Content -Raw -LiteralPath $infoPath | ConvertFrom-Json
$proc = Get-Process -Id $info.pid -ErrorAction SilentlyContinue
if (-not $proc) {
    Write-Output "{`"ok`":false,`"ready`":false,`"reason`":`"stale`",`"error`":`"process $($info.pid) from $Side.json is not running (stale file)`",`"messages`":[]}"
    exit 2
}
. (Join-Path $PSScriptRoot 'ProbeCrash.ps1')
$gameDir = Get-ProbeGameDir $proc
$procStart = $proc.StartTime
$crash = Find-ProbeCrash $gameDir $procStart
if ($crash) { Write-Output (Format-ProbeCrash 'crashed' $info.pid $true $crash); exit 3 }

if ($BodyFile) { $Body = [IO.File]::ReadAllText($BodyFile, [Text.Encoding]::UTF8) }
if (-not $Method) {
    if (@('/ping', '/log', '/waitlog', '/state', '/plugins', '/patches', '/mods', '/screenshot', '/ui', '/watch', '/jobs', '/logconfig', '/help', '/') -contains $Path.ToLowerInvariant() -and -not $Body) { $Method = 'GET' } else { $Method = 'POST' }
}
$uri = "http://127.0.0.1:$($info.port)$Path"
if ($Query) { $uri = "$uri`?$Query" }

$req = [Net.HttpWebRequest]::Create($uri)
$req.Method = $Method
$req.Proxy = $null
$req.Timeout = $TimeoutSec * 1000
$req.ReadWriteTimeout = $TimeoutSec * 1000
$req.Headers.Add('X-Probe-Token', $info.token)
if ($Method -eq 'POST') {
    $bytes = [Text.Encoding]::UTF8.GetBytes($Body)
    $req.ContentType = 'text/plain; charset=utf-8'
    $req.ContentLength = $bytes.Length
    try { $s = $req.GetRequestStream(); $s.Write($bytes, 0, $bytes.Length); $s.Close() }
    catch [Net.WebException] {
        Write-Output "{`"ok`":false,`"ready`":false,`"reason`":`"no-answer`",`"error`":`"$($_.Exception.Message -replace '"','\"')`",`"messages`":[]}"; exit 1
    }
}

# Wait for the answer without blocking, so a crash or exit is noticed within 0.5 s.
# (HttpWebRequest.Timeout does not apply to BeginGetResponse: the overall timeout is enforced here.)
$async = $req.BeginGetResponse($null, $null)
$watch = [Diagnostics.Stopwatch]::StartNew()
while (-not $async.AsyncWaitHandle.WaitOne(500)) {
    $alive = -not $proc.HasExited
    $crash = Find-ProbeCrash $gameDir $procStart
    if ($crash -or -not $alive) {
        $req.Abort()
        if ($crash) { Write-Output (Format-ProbeCrash 'crashed' $info.pid $alive $crash); exit 3 }
        Write-Output (Format-ProbeCrash 'exited' $info.pid $false $null); exit 2
    }
    if ($watch.Elapsed.TotalSeconds -ge $TimeoutSec) {
        $req.Abort()
        Write-Output "{`"ok`":false,`"ready`":false,`"reason`":`"no-answer`",`"error`":`"no answer within $TimeoutSec s`",`"messages`":[]}"; exit 1
    }
}
$code = 0
try { $resp = $req.EndGetResponse($async) }
catch [Net.WebException] {
    $resp = $_.Exception.Response
    if (-not $resp) { Write-Output "{`"ok`":false,`"ready`":false,`"reason`":`"no-answer`",`"error`":`"$($_.Exception.Message -replace '"','\"')`",`"messages`":[]}"; exit 1 }
    $code = 1
}
$reader = New-Object IO.StreamReader($resp.GetResponseStream(), [Text.Encoding]::UTF8)
[Console]::OutputEncoding = [Text.Encoding]::UTF8
Write-Output $reader.ReadToEnd()
$reader.Close(); $resp.Close()
exit $code
