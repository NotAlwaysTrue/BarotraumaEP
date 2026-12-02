<#
.SYNOPSIS
  Wait until the game reaches a state, returning at once if it crashes or exits instead of running into a timeout.
.EXAMPLE
  wait.ps1 client -Until ready                 # EPProbe answers and the main loop ticks (after launch)
  wait.ps1 client -Until menu -TimeoutSec 180  # main menu
  wait.ps1 client -Until round                 # a round is running
  wait.ps1 client -Until noround               # no round running (round ended, back in a lobby or menu)
  wait.ps1 client -Eval 'return P.Job(3)?.Done == true;'   # any C# condition that returns true
.NOTES
  Windows PowerShell 5.1. Polls every -PollSec seconds. Prints one line of JSON and exits with:
    0 reached: {"ok":true,"reached":<what>,"seconds":N,"last":<last /state or eval result>}
    1 timed out (ok=false, reason=timeout, with the last answer)
    2 not running or exited (reason=not-running|exited)
    3 crashed (reason=crashed, crashReport, exception): a crash report newer than the process start appeared in
      the game folder. The crash message box keeps the process alive; Stop-Process it.
    4 crash-screen (menu/round only): the game opened the crash info screen of an earlier crash. It does that
      while the hidden .last_crash.xml (written on every crash) is in the game folder; delete it before launching.
  The process is looked up through <side>.json, so start waiting after EPProbe has loaded at least once
  (with -Until ready right after launch, a missing or stale <side>.json is waited out, not an error; if no game
  process shows up within 30 polls it returns not-running).
  menu/round/noround read GET /state (main thread, ?timeout=3000): during loading screens it does not answer, which
  just counts as "not yet".
#>
param(
    [Parameter(Position = 0)][ValidateSet('client', 'server')][string]$Side = 'client',
    [ValidateSet('ready', 'menu', 'round', 'noround', '')][string]$Until = '',
    [string]$Eval = '',
    [int]$TimeoutSec = 120,
    [double]$PollSec = 1
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ProbeIdentity.ps1')
. (Join-Path $PSScriptRoot 'ProbeCrash.ps1')
if (-not $Until -and -not $Eval) { $Until = 'ready' }
$what = if ($Eval) { 'eval' } else { $Until }
$infoPath = Join-Path $ProbeDataDir "$Side.json"
$exeName = if ($Side -eq 'client') { 'Barotrauma' } else { 'DedicatedServer' }
[Console]::OutputEncoding = [Text.Encoding]::UTF8

function Send([object]$Info, [string]$Method, [string]$PathAndQuery, [string]$Text, [int]$TimeoutMs) {
    $req = [Net.HttpWebRequest]::Create("http://127.0.0.1:$($Info.port)$PathAndQuery")
    $req.Method = $Method; $req.Proxy = $null; $req.Timeout = $TimeoutMs; $req.ReadWriteTimeout = $TimeoutMs
    $req.Headers.Add('X-Probe-Token', $Info.token)
    if ($Method -eq 'POST') {
        $bytes = [Text.Encoding]::UTF8.GetBytes($Text)
        $req.ContentType = 'text/plain; charset=utf-8'; $req.ContentLength = $bytes.Length
        $st = $req.GetRequestStream(); $st.Write($bytes, 0, $bytes.Length); $st.Close()
    }
    try { $resp = $req.GetResponse() } catch [Net.WebException] { $resp = $_.Exception.Response; if (-not $resp) { return $null } }
    $rd = New-Object IO.StreamReader($resp.GetResponseStream(), [Text.Encoding]::UTF8)
    $body = $rd.ReadToEnd(); $rd.Close(); $resp.Close()
    try { return ($body | ConvertFrom-Json) } catch { return $null }
}

function Done([int]$Code, [Collections.Specialized.OrderedDictionary]$O) {
    Write-Output (ConvertTo-Json -InputObject $O -Compress -Depth 6)
    exit $Code
}

$watch = [Diagnostics.Stopwatch]::StartNew()
$proc = $null; $gameDir = $null; $procStart = $null; $info = $null; $last = $null
while ($true) {
    # Find the process through <side>.json (it is rewritten on every launch).
    if (-not $proc -and (Test-Path -LiteralPath $infoPath)) {
        try {
            $i = Get-Content -Raw -LiteralPath $infoPath | ConvertFrom-Json
            $p = Get-Process -Id $i.pid -ErrorAction SilentlyContinue
            if ($p -and $p.ProcessName -eq $exeName) { $info = $i; $proc = $p; $gameDir = Get-ProbeGameDir $p; $procStart = $p.StartTime }
        } catch { }
    }
    if ($proc) {
        $alive = -not $proc.HasExited
        $crash = Find-ProbeCrash $gameDir $procStart
        if ($crash) { Write-Output (Format-ProbeCrash 'crashed' $proc.Id $alive $crash); exit 3 }
        if (-not $alive) { Write-Output (Format-ProbeCrash 'exited' $proc.Id $false $null); exit 2 }

        $reached = $false
        if ($Eval) {
            $r = Send $info 'POST' '/eval?timeout=3000' $Eval 5000
            if ($r) { $last = $r; $reached = ($r.ok -eq $true -and $r.result -eq $true) }
        }
        elseif ($Until -eq 'ready') {
            $r = Send $info 'GET' '/ping' '' 3000
            if ($r) { $last = $r; $reached = ($r.msSinceLastTick -ge 0 -and $r.msSinceLastTick -lt 2000) }
        }
        else {
            $r = Send $info 'GET' '/state?timeout=3000' '' 5000
            if ($r -and $r.screen) {
                $last = $r
                # After a crash the game leaves a hidden .last_crash.xml in its folder and the next start opens the
                # crash info screen instead of the main menu; it stays there until someone closes it.
                if ($r.screen -eq 'CrashInfoScreen' -and $Until -ne 'noround') {
                    Done 4 ([ordered]@{ ok = $false; ready = $false; reason = 'crash-screen'; error = "the game shows the crash info screen of an earlier crash (delete .last_crash.xml in the game folder before launching to skip it)"; messages = @() })
                }
                $running = ($r.session -and $r.session.roundRunning -eq $true)
                switch ($Until) {
                    'menu' { $reached = ($r.screen -eq 'MainMenuScreen') }
                    'round' { $reached = $running }
                    'noround' { $reached = -not $running }
                }
            }
        }
        if ($reached) { Done 0 ([ordered]@{ ok = $true; reached = $what; seconds = [Math]::Round($watch.Elapsed.TotalSeconds, 1); last = $last }) }
    }
    else {
        # EPProbe has not written <side>.json for a live process yet (still starting, or it crashed first).
        $starting = @(Get-Process -Name $exeName -ErrorAction SilentlyContinue)
        foreach ($sp in $starting) {
            $crash = Find-ProbeCrash (Get-ProbeGameDir $sp) $sp.StartTime
            if ($crash) { Write-Output (Format-ProbeCrash 'crashed' $sp.Id (-not $sp.HasExited) $crash); exit 3 }
        }
        # Only "-Until ready" waits for the game to come up; everything else needs it running already.
        if ($starting.Count -eq 0 -and ($Until -ne 'ready' -or $watch.Elapsed.TotalSeconds -ge $PollSec * 30)) {
            Done 2 ([ordered]@{ ok = $false; ready = $false; reason = 'not-running'; error = "$exeName is not running"; messages = @() })
        }
    }
    if ($watch.Elapsed.TotalSeconds -ge $TimeoutSec) {
        Done 1 ([ordered]@{ ok = $false; ready = $false; reason = 'timeout'; error = "$what not reached within $TimeoutSec s"; last = $last; messages = @() })
    }
    Start-Sleep -Milliseconds ([int]($PollSec * 1000))
}
