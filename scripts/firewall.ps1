<#
.SYNOPSIS
  Creates (or removes) the Windows Firewall rules needed by the AirPlay2Win receiver.

.DESCRIPTION
  Inbound rules:
    - TCP 7000                : RTSP/HTTP control (GET /info, pair-setup, SETUP...)
    - TCP <DynamicRange>      : eventPort / buffered audio dataPort (type 103)
    - UDP 319, 320            : PTP event / general messages (clock sync)
    - UDP <DynamicRange>      : realtime audio dataPort (type 96) / controlPort
  mDNS (UDP 5353) is handled by the Windows mDNS service and is NOT opened here.

  By default rules apply to the Private and Domain profiles only. Your Wi-Fi is
  currently on the Public profile: either switch it to Private
  (Settings > Network > Wi-Fi > properties > Private network) or use -IncludePublic.

.PARAMETER DynamicRange
  Port range the app uses for its dynamic sockets. Must match the app setting.
.PARAMETER IncludePublic
  Also apply the rules to the Public profile.
.PARAMETER AnyRemote
  Accept traffic from any address (default: local subnet only).
.PARAMETER Remove
  Delete all rules created by this script.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\firewall.ps1
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\firewall.ps1 -IncludePublic
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\firewall.ps1 -Remove
#>
[CmdletBinding()]
param(
    [string]$DynamicRange = '7001-7010',
    [switch]$IncludePublic,
    [switch]$AnyRemote,
    [switch]$Remove
)

$ErrorActionPreference = 'Stop'
$Group = 'AirPlay2Win'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host 'Relaunching as administrator...' -ForegroundColor Yellow
    $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-DynamicRange', $DynamicRange)
    if ($IncludePublic) { $argsList += '-IncludePublic' }
    if ($Remove) { $argsList += '-Remove' }
    if ($AnyRemote) { $argsList += '-AnyRemote' }
    Start-Process powershell.exe -Verb RunAs -ArgumentList $argsList
    return
}

# Always clear our previous rules first so the script is idempotent.
$existing = Get-NetFirewallRule -Group $Group -ErrorAction SilentlyContinue
if ($existing) {
    $existing | Remove-NetFirewallRule
    Write-Host "Removed $(@($existing).Count) existing '$Group' rule(s)."
}
if ($Remove) { Write-Host 'Done.'; return }

if ($DynamicRange -notmatch '^\d{1,5}-\d{1,5}$') { throw "DynamicRange must look like 7001-7010" }

$profiles = @('Private', 'Domain')
if ($IncludePublic) { $profiles += 'Public' }
$remote = if ($AnyRemote) { 'Any' } else { 'LocalSubnet' }

$rules = @(
    @{ Name = 'AirPlay2Win-RTSP-TCP7000';  Protocol = 'TCP'; Port = '7000';        Desc = 'AirPlay 2 RTSP/HTTP control' },
    @{ Name = 'AirPlay2Win-Dynamic-TCP';   Protocol = 'TCP'; Port = $DynamicRange; Desc = 'AirPlay 2 event + buffered audio' },
    @{ Name = 'AirPlay2Win-PTP-UDP319';    Protocol = 'UDP'; Port = '319';         Desc = 'PTP event messages (Sync)' },
    @{ Name = 'AirPlay2Win-PTP-UDP320';    Protocol = 'UDP'; Port = '320';         Desc = 'PTP general messages (Announce/Follow_Up)' },
    @{ Name = 'AirPlay2Win-Dynamic-UDP';   Protocol = 'UDP'; Port = $DynamicRange; Desc = 'AirPlay 2 realtime audio + control' }
)

foreach ($r in $rules) {
    New-NetFirewallRule -Name $r.Name -DisplayName $r.Name -Group $Group -Description $r.Desc `
        -Direction Inbound -Action Allow -Protocol $r.Protocol -LocalPort $r.Port `
        -RemoteAddress $remote -Profile $profiles | Out-Null
    Write-Host ("Added {0,-28} {1} {2,-10} profiles={3}" -f $r.Name, $r.Protocol, $r.Port, ($profiles -join ','))
}

# Diagnostics
Write-Host ''
Write-Host 'Network profiles:' -ForegroundColor Cyan
Get-NetConnectionProfile | ForEach-Object {
    $warn = if ($_.NetworkCategory -eq 'Public' -and -not $IncludePublic) { '  <-- rules NOT active here (use -IncludePublic or switch to Private)' } else { '' }
    Write-Host ("  {0}: {1}{2}" -f $_.InterfaceAlias, $_.NetworkCategory, $warn)
}
Write-Host 'Port usage (should be empty before the app starts):' -ForegroundColor Cyan
Get-NetUDPEndpoint -ErrorAction SilentlyContinue | Where-Object LocalPort -in 319, 320 |
    ForEach-Object { Write-Host ("  UDP {0}:{1} used by pid {2}" -f $_.LocalAddress, $_.LocalPort, $_.OwningProcess) -ForegroundColor Yellow }
Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Where-Object LocalPort -eq 7000 |
    ForEach-Object { Write-Host ("  TCP {0}:7000 used by pid {1}" -f $_.LocalAddress, $_.OwningProcess) -ForegroundColor Yellow }
Write-Host 'Done.'
