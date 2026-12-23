# Identity of this probe for the PowerShell tools; dot-sourced by them (. (Join-Path $PSScriptRoot 'ProbeIdentity.ps1')).
# Must match CSharp/Shared/ProbeIdentity.cs. A fork of the probe changes the name here (and in that file) only.
# Windows PowerShell 5.1: variable names are case-insensitive, so scripts that dot-source this must not use
# $probeName / $probeDataDir for anything else.
$ProbeName = 'EPProbe'
# %LOCALAPPDATA%\<name>: <side>.json (port, token, pid), server-backup\, shots\.
$ProbeDataDir = Join-Path $env:LOCALAPPDATA $ProbeName

# Slots: a slot is a private copy of the game folder (tools\slot.ps1 / .Local\tools\slot.ps1) so several games can run
# side by side. The scripts take -Slot <name> (or read $env:EPPROBE_SLOT as a default); empty = the normal install. The plugin finds its slot from $ProbeSlotFile next to the exe (ProbeIdentity.cs) and uses the same
# data folder: %LOCALAPPDATA%\<name>\slots\<slot>.
# Names to avoid in scripts that dot-source this (PowerShell is case-insensitive): $ProbeSlot, $ProbeSlotsRoot, $ProbeSlotDir, $ProbeSlotFile.
# $Slot is the calling script's -Slot parameter (dot-sourcing shares its scope); $env:EPPROBE_SLOT is a per-session default.
# Slot marker file name, same rule as ProbeIdentity.SlotFileName: lower-case probe name + '-slot.txt'.
$ProbeSlotFile = $ProbeName.ToLowerInvariant() + '-slot.txt'
$ProbeSlot = if ($Slot) { $Slot } else { $env:EPPROBE_SLOT }
$ProbeSlotsRoot = if ($env:EPPROBE_SLOTS_ROOT) { $env:EPPROBE_SLOTS_ROOT } else { [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..\.Local\slots')) }
$ProbeSlotDir = $null
if ($ProbeSlot) {
    if ($ProbeSlot -notmatch '^[A-Za-z0-9_-]{1,32}$') { throw "invalid slot name '$ProbeSlot' (letters, digits, - and _ only)" }
    $ProbeSlotDir = Join-Path $ProbeSlotsRoot $ProbeSlot
    $ProbeDataDir = Join-Path $ProbeDataDir "slots\$ProbeSlot"
}

# Live processes of <exeName> that belong to the selected slot: with a slot, the ones whose exe is in the slot folder;
# without, the ones in a game folder that has LocalMods\<probe name> and is not a slot (the normal install), so the
# slot-less tools never see slot games or other workspaces' games.
function Get-ProbeProcesses([string]$ExeName) {
    $root = $ProbeSlotsRoot.TrimEnd('\') + '\'
    $mine = if ($ProbeSlotDir) { $ProbeSlotDir.TrimEnd('\') + '\' } else { $null }
    @(Get-Process -Name $ExeName -ErrorAction SilentlyContinue | Where-Object {
            $path = $null
            try { $path = $_.Path } catch { }
            if (-not $path) { return -not $mine }
            if ($mine) { return $path.StartsWith($mine, [StringComparison]::OrdinalIgnoreCase) }
            if ($path.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { return $false }
            # The normal install: a game folder this probe is deployed in. Another workspace's game copy (e.g. the EP
            # workspace's Run\Client, which has its own probe) is not ours and must not count as "already running".
            return (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $path) "LocalMods\$ProbeName"))
        })
}
