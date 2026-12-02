# Identity of this probe for the PowerShell tools; dot-sourced by them (. (Join-Path $PSScriptRoot 'ProbeIdentity.ps1')).
# Must match CSharp/Shared/ProbeIdentity.cs. A fork of the probe changes the name here (and in that file) only.
# Windows PowerShell 5.1: variable names are case-insensitive, so scripts that dot-source this must not use
# $probeName / $probeDataDir for anything else.
$ProbeName = 'EPProbe'
# %LOCALAPPDATA%\<name>: <side>.json (port, token, pid), server-backup\, shots\.
$ProbeDataDir = Join-Path $env:LOCALAPPDATA $ProbeName
