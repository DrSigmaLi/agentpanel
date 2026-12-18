<#
.SYNOPSIS
  Stop Agent Panel and remove its two scheduled tasks and its firewall rule. Run elevated.

.DESCRIPTION
  Ends the tray controller, the renderer and the data service, and unregisters the tasks named in the
  configuration. Files are left in place: this folder, the configuration, the logs, the downloaded
  dependencies and the compile cache.
#>
param([string] $Config)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\common.ps1')
$cfg = Get-PanelConfig $Config
foreach ($name in @($cfg.tasks.display, $cfg.tasks.service)) {
    if (Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue) {
        Stop-ScheduledTask -TaskName $name
        Unregister-ScheduledTask -TaskName $name -Confirm:$false
        Write-Host "removed: $name"
    }
}
foreach ($id in Get-ServicePid ([int]$cfg.port)) { & taskkill.exe /F /T /PID $id | Out-Null }
Get-CimInstance Win32_Process -Filter "Name='pwsh.exe'" |
    Where-Object { $_.CommandLine -like '*agentpanel_display.ps1*' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
if (Get-NetFirewallRule -DisplayName 'Agent Panel phone page' -ErrorAction SilentlyContinue) {
    Remove-NetFirewallRule -DisplayName 'Agent Panel phone page'
    Write-Host 'removed: firewall rule Agent Panel phone page'
}
Write-Host 'Agent Panel stopped.'
