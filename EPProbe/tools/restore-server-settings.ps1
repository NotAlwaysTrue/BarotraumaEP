<#
.SYNOPSIS
  Recovery after a crashed/killed DedicatedServer during an EPProbe server test (sandbox round or test campaign):
  writes the backed-up serversettings.xml / Data\karmasettings.xml back and verifies them byte-for-byte (SHA-256).
.DESCRIPTION
  EPProbe (ServerGuard) copies these files to %LOCALAPPDATA%\EPProbe\server-backup\ with manifest.json before a
  server test and restores them itself at P.ServerEndRound(). If the server died in between, manifest.json is still there:
  run this with the server stopped. With the server running use eval P.ServerRestoreSettingsBackup() instead
  (a running server rewrites serversettings.xml when it quits). Files are copied as bytes; nothing is printed from them.
.EXAMPLE
  restore-server-settings.ps1           # restore if a backup is pending
  restore-server-settings.ps1 -Check    # only compare, change nothing
#>
param([switch]$Check)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ProbeIdentity.ps1')
$dir = Join-Path $ProbeDataDir 'server-backup'
$manifestPath = Join-Path $dir 'manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath)) { Write-Output '{"ok":true,"note":"no pending backup (nothing to restore)"}'; exit 0 }
if (-not $Check -and (Get-Process -Name DedicatedServer -ErrorAction SilentlyContinue)) {
    Write-Output '{"ok":false,"error":"DedicatedServer is running: use probe.ps1 server /eval -Body \"return P.ServerRestoreSettingsBackup();\" (or stop it first)"}'
    exit 1
}
function Get-Sha([string]$path) { return (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToUpperInvariant() }
$manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
$allOk = $true
$results = @()
foreach ($f in $manifest.files) {
    $r = [ordered]@{ path = $f.path }
    if (-not $f.exists) {
        if (Test-Path -LiteralPath $f.path) {
            if ($Check) { $r.action = 'exists now, did not before'; $allOk = $false }
            else { Remove-Item -LiteralPath $f.path; $r.action = 'deleted (did not exist before)' }
        }
        else { $r.action = 'absent as before' }
        $r.identical = -not (Test-Path -LiteralPath $f.path)
    }
    else {
        $want = ([string]$f.sha256).ToUpperInvariant()
        if ((Get-Sha $f.backup) -ne $want) { throw "backup copy $($f.backup) is corrupt (hash mismatch)" }
        $now = $null
        if (Test-Path -LiteralPath $f.path) { $now = Get-Sha $f.path }
        if ($now -eq $want) { $r.action = 'unchanged' }
        elseif ($Check) { $r.action = 'differs from backup' }
        else { Copy-Item -LiteralPath $f.backup -Destination $f.path -Force; $r.action = 'restored from backup' }
        $r.identical = ((Test-Path -LiteralPath $f.path) -and ((Get-Sha $f.path) -eq $want))
    }
    if (-not $r.identical) { $allOk = $false }
    $results += [pscustomobject]$r
}
if ($allOk -and -not $Check) {
    Move-Item -LiteralPath $manifestPath -Destination (Join-Path $dir ("manifest.done-{0}.json" -f (Get-Date -Format 'yyyyMMdd-HHmmss'))) -Force
}
Write-Output (ConvertTo-Json -InputObject ([ordered]@{ ok = $allOk; byteIdentical = $allOk; checkOnly = [bool]$Check; created = $manifest.created; reason = $manifest.reason; details = @($results) }) -Depth 4)
if ($allOk) { exit 0 } else { exit 1 }
