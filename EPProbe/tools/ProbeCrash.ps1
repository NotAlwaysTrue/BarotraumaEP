# Crash detection for the PowerShell tools; dot-sourced by them (. (Join-Path $PSScriptRoot 'ProbeCrash.ps1')).
# When the game crashes it writes a crash report into its working directory (the game folder) and then shows a
# message box: the process stays alive with the main thread blocked, so main-thread requests only time out.
# A crash report written after the process started means this process crashed.
# Windows PowerShell 5.1: only function-local variables here, so nothing leaks into the calling script.

function Get-ProbeGameDir([Diagnostics.Process]$Process) {
    # Working directory = folder of the exe for every way we launch the game (launch.ps1, Steam).
    try { return Split-Path -Parent $Process.Path } catch { return $null }
}

# Returns $null, or @{ report = <full path>; exception = <the exception lines> } for the newest crash report in
# $GameDir written at or after $Since. Client: crashreport*.log, crashreportslim.log; server: servercrashreport*.log.
function Find-ProbeCrash([string]$GameDir, [datetime]$Since) {
    if (-not $GameDir -or -not (Test-Path -LiteralPath $GameDir)) { return $null }
    $file = Get-ChildItem -LiteralPath $GameDir -File -Filter '*crashreport*.log' -ErrorAction SilentlyContinue |
        Where-Object { $_.LastWriteTime -ge $Since.AddSeconds(-1) } |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $file) { return $null }
    # The report may still be being written: read what is there, retry once on a sharing violation.
    $text = $null
    for ($try = 0; $try -lt 2 -and $null -eq $text; $try++) {
        try { $text = [IO.File]::ReadAllText($file.FullName) } catch { Start-Sleep -Milliseconds 300 }
    }
    $lines = @()
    if ($text) {
        $all = $text -split "`r?`n"
        $start = -1
        for ($i = 0; $i -lt $all.Count; $i++) { if ($all[$i] -match '^(Exception|Initial exception|Exception handler failed):') { $start = $i; break } }
        if ($start -ge 0) {
            # Exception message and the top of the stack. The report header (player name, SteamID) is never included.
            $lines = @($all[$start..([Math]::Min($all.Count - 1, $start + 11))] | Where-Object { $_ -and $_ -notmatch 'SteamID|Logged in as' })
        }
    }
    return [pscustomobject]@{ report = $file.FullName; exception = $lines }
}

# One-line JSON for a crashed or exited process, in the shape of probe.ps1's other not-ready outputs.
function Format-ProbeCrash([string]$Reason, [int]$ProcessId, [bool]$Alive, $Crash) {
    $o = [ordered]@{ ok = $false; ready = $false; reason = $Reason; pid = $ProcessId; processAlive = $Alive }
    if ($Crash) { $o.crashReport = $Crash.report; $o.exception = @($Crash.exception) }
    if ($Alive) { $o.hint = 'crash message box is up; Stop-Process the game to close it' }
    $o.messages = @()
    return (ConvertTo-Json -InputObject $o -Compress -Depth 3)
}
