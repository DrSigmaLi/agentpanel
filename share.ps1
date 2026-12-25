<#
.SYNOPSIS
  Sharing between devices: show its state, pair a device with the hub, remove one.

.DESCRIPTION
  Set share.role in the configuration first ("hub" on one device, "member" on the others, with share.hub the
  hub's address) and restart the data service. Then:

    on the hub       ./share.ps1 -NewCode              prints a code, good once, for ten minutes
    on the member    ./share.ps1 -Join ABCD2345        exchanges it for a key of its own

  The key stays in <paths.logs>\share_key.txt on the member; the hub keeps only its hash, in share_devices.json.
  Everything goes through the data service on 127.0.0.1, so no administrator rights are needed.

.PARAMETER NewCode   on the hub: make a pairing code
.PARAMETER Join      on a member: pair with the code the hub printed
.PARAMETER Remove    on the hub: forget a device, by its id; its key stops working at once
#>
param([string] $Config, [switch] $NewCode, [string] $Join, [string] $Remove)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\common.ps1')
$url = "http://127.0.0.1:$((Get-PanelConfig $Config).port)/api/share"
function Send-Share([string] $what, $body) {
    $r = Invoke-WebRequest "$url/$what" -Method Post -Headers @{ 'X-AgentPanel' = '1' } -Body ($body | ConvertTo-Json) -ContentType 'application/json' -SkipHttpErrorCheck -TimeoutSec 60
    if ($r.StatusCode -ne 200) { throw $r.Content }
    $r.Content | ConvertFrom-Json
}
if ($NewCode) { (Send-Share 'code' @{}).code; return }
if ($Join) { $null = Send-Share 'join' @{ code = $Join }; 'paired' }
if ($Remove) { $null = Send-Share 'remove' @{ id = $Remove }; "removed $Remove" }
$s = Invoke-RestMethod $url -TimeoutSec 10
"$($s.name) ($($s.id)): $($s.role)" + $(if ($s.role -ne 'off') { ", " + $(if ($s.connected) { 'connected' } else { 'not connected' }) }) + $(if ($s.error) { ": $($s.error)" })
$s.devices | Format-Table id, name, @{ n = 'last heard, s'; e = { $_.age } }
