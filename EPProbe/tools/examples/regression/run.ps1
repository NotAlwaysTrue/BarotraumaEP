<#
.SYNOPSIS
  Example regression runner for EPProbe: runs every test under tests\ against the running game and reports PASS / FAIL / SKIP.
.DESCRIPTION
  A test is one .cs file: header comments (metadata) followed by one or more /eval steps.
  The last step must return a string. "PASS" or "PASS: detail" passes; anything else fails.
  See README.md in this folder for the file format and the conventions.
.EXAMPLE
  run.ps1                       # every test whose requirements are met; the others are skipped
  run.ps1 -List                 # show what would run
  run.ps1 -Filter 'smoke/*'     # by id (path under tests\, forward slashes, no extension)
  run.ps1 -StartRound           # start a sandbox round for the tests that need one and end it afterwards
                                #   (client at the main menu: P.StartTestRound; server in the lobby: P.ServerStartSandbox)
  run.ps1 -Json                 # machine-readable result
.NOTES
  Windows PowerShell 5.1. Exit code 0 = no failures (skips do not count), 1 = at least one failure, 2 = nothing ran.
  Copy this folder next to your own mod and point -TestsDir at your tests; nothing here is specific to one mod.
#>
param(
    [string]$Filter = '*',
    [string]$TestsDir = (Join-Path $PSScriptRoot 'tests'),
    [string]$Probe = (Join-Path $PSScriptRoot '..\..\probe.ps1'),
    [switch]$List,
    [switch]$StartRound,
    [switch]$Json
)
$ErrorActionPreference = 'Stop'
$TestsDir = (Resolve-Path -LiteralPath $TestsDir).Path
$Probe = (Resolve-Path -LiteralPath $Probe).Path
# Probe name for messages: from ProbeIdentity.ps1 next to probe.ps1 when there is one.
$ProbeName = 'the probe'
$identityFile = Join-Path (Split-Path -Parent $Probe) 'ProbeIdentity.ps1'
if (Test-Path -LiteralPath $identityFile) { . $identityFile }

function Read-Test([IO.FileInfo]$file) {
    $id = $file.FullName.Substring($TestsDir.Length).TrimStart('\').Replace('\', '/')
    $id = $id.Substring(0, $id.Length - $file.Extension.Length)
    $meta = @{ test = $id; side = 'client'; needs = 'any' }
    $steps = New-Object System.Collections.ArrayList
    $current = $null
    $inHeader = $true
    foreach ($line in [IO.File]::ReadAllLines($file.FullName, [Text.Encoding]::UTF8)) {
        if ($line -match '^////\s*step\b(.*)$') {
            $inHeader = $false
            $wait = 0.0
            if ($Matches[1] -match 'wait=([0-9.]+)') { $wait = [double]::Parse($Matches[1], [Globalization.CultureInfo]::InvariantCulture) }
            $current = @{ Wait = $wait; Code = (New-Object System.Text.StringBuilder) }
            [void]$steps.Add($current)
            continue
        }
        if ($inHeader -and $line -match '^//\s*([a-z]+)\s*:\s*(.+?)\s*$') { $meta[$Matches[1]] = $Matches[2]; continue }
        if ($inHeader -and $line.Trim() -eq '') { continue }
        if ($null -eq $current) {
            # No "//// step" marker: the whole body is a single step.
            $inHeader = $false
            $current = @{ Wait = 0.0; Code = (New-Object System.Text.StringBuilder) }
            [void]$steps.Add($current)
        }
        [void]$current.Code.AppendLine($line)
    }
    return @{ Id = $id; Name = $meta.test; Side = $meta.side; Needs = $meta.needs; Steps = $steps }
}

function Invoke-Probe([string]$side, [string]$path, [string]$body) {
    # Returns the parsed JSON, or an object with ok=false when the probe did not answer with JSON.
    $tmp = $null
    try {
        if ($body) {
            $tmp = [IO.Path]::GetTempFileName()
            [IO.File]::WriteAllText($tmp, $body, (New-Object Text.UTF8Encoding($false)))
            $raw = (& $Probe $side $path -BodyFile $tmp -TimeoutSec 60) -join "`n"
        }
        else { $raw = (& $Probe $side $path -TimeoutSec 20) -join "`n" }
    }
    finally { if ($tmp) { Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue } }
    try { return ($raw | ConvertFrom-Json) }
    catch { return [pscustomobject]@{ ok = $false; error = "not JSON: $raw" } }
}

function Get-Failure($response) {
    $parts = @()
    if ($response.errors) { $parts += ($response.errors -join ' | ') }
    if ($response.error) { $parts += [string]$response.error }
    if ($response.exception) { $parts += [string]$response.exception }
    if ($parts.Count -eq 0) { $parts += 'eval failed' }
    return ($parts -join ' | ')
}

$tests = @(Get-ChildItem -LiteralPath $TestsDir -Recurse -Filter *.cs | Sort-Object FullName | ForEach-Object { Read-Test $_ } | Where-Object { $_.Id -like $Filter })
if ($List) {
    foreach ($t in $tests) { '{0,-34} side={1,-6} needs={2,-5} steps={3}  {4}' -f $t.Id, $t.Side, $t.Needs, $t.Steps.Count, $t.Name }
    exit 0
}

# One /state per side tells us what can run.
$screens = @{}
foreach ($side in @($tests | ForEach-Object { $_.Side } | Sort-Object -Unique)) {
    $state = Invoke-Probe $side '/state' ''
    $screens[$side] = if ($state.ok) { [string]$state.screen } else { $null }
}

# -StartRound: a sandbox round on each side that has tests needing one (client: single player at the main menu;
# server: P.ServerStartSandbox in the lobby, which also guards the server settings). Ended again after the tests.
$startedRound = @{}
$roundStart = @{
    client = @{ screen = 'MainMenuScreen'; start = 'return P.StartTestRound();'; end = 'return P.QuitToMenu();'
                ready = 'return Screen.Selected is GameScreen && P.Me != null && GameMain.GameSession != null && GameMain.GameSession.RoundDuration > 1;' }
    server = @{ screen = 'NetLobbyScreen'; start = 'return P.ServerStartSandbox();'; end = 'return P.ServerEndRound();'
                ready = 'return Screen.Selected is GameScreen && GameMain.GameSession != null && GameMain.GameSession.IsRunning && GameMain.GameSession.RoundDuration > 1;' }
}
foreach ($side in @($tests | Where-Object { $_.Needs -eq 'round' } | ForEach-Object { $_.Side } | Sort-Object -Unique)) {
    $how = $roundStart[$side]
    if (-not $StartRound -or -not $how -or $screens[$side] -ne $how.screen) { continue }
    $start = Invoke-Probe $side '/eval' $how.start
    if (-not $start.ok) { continue }
    $startedRound[$side] = $true
    $deadline = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 2
        $ready = Invoke-Probe $side '/eval' $how.ready
        if ($ready.ok -and "$($ready.result)" -eq 'True') { $screens[$side] = 'GameScreen'; break }
    }
}

$results = New-Object System.Collections.ArrayList
foreach ($t in $tests) {
    $screen = $screens[$t.Side]
    $skip = $null
    if ($null -eq $screen) { $skip = "$ProbeName is not answering on the $($t.Side) side" }
    elseif ($t.Needs -eq 'round' -and $screen -ne 'GameScreen') { $skip = "needs a round (screen is $screen; use -StartRound)" }
    elseif ($t.Needs -eq 'menu' -and $screen -ne $roundStart[$t.Side].screen) { $skip = "needs the main menu / server lobby (screen is $screen)" }
    if ($skip) { [void]$results.Add([pscustomobject]@{ id = $t.Id; status = 'SKIP'; ms = 0; detail = $skip }); continue }

    $watch = [Diagnostics.Stopwatch]::StartNew()
    $status = 'FAIL'; $detail = 'test has no steps'
    foreach ($step in $t.Steps) {
        if ($step.Wait -gt 0) { Start-Sleep -Milliseconds ([int]($step.Wait * 1000)) }
        $response = Invoke-Probe $t.Side '/eval' $step.Code.ToString()
        if (-not $response.ok) { $status = 'FAIL'; $detail = Get-Failure $response; break }
        $detail = [string]$response.result
        $status = if ($detail -eq 'PASS' -or $detail.StartsWith('PASS:')) { 'PASS' } else { 'FAIL' }
    }
    [void]$results.Add([pscustomobject]@{ id = $t.Id; status = $status; ms = [int]$watch.ElapsedMilliseconds; detail = $detail })
}

foreach ($side in $startedRound.Keys) { [void](Invoke-Probe $side '/eval' $roundStart[$side].end) }

$failed = @($results | Where-Object { $_.status -eq 'FAIL' }).Count
$passed = @($results | Where-Object { $_.status -eq 'PASS' }).Count
$skipped = @($results | Where-Object { $_.status -eq 'SKIP' }).Count
if ($Json) {
    [pscustomobject]@{ passed = $passed; failed = $failed; skipped = $skipped; results = @($results) } | ConvertTo-Json -Depth 4
}
else {
    foreach ($r in $results) { '{0,-4} {1,-34} {2,6} ms  {3}' -f $r.status, $r.id, $r.ms, $r.detail }
    "passed=$passed failed=$failed skipped=$skipped"
}
if ($failed -gt 0) { exit 1 }
if ($passed -eq 0) { exit 2 }
exit 0
