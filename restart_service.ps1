<#
.SYNOPSIS
  Restart the data service's scheduled task. Run elevated; the tray menu does that (UAC).

.DESCRIPTION
  Stopping the task does not always end its pwsh, which then keeps the port and the instance mutex, so
  the process registered with http.sys for the service's port is ended as well before the task is
  started again. Log: restart_service.log in paths.logs.
#>
param([string] $Config)
. (Join-Path $PSScriptRoot 'lib\common.ps1')
$cfg = Get-PanelConfig $Config
$log = Join-Path $cfg.paths.logs 'restart_service.log'
try {
    $ids = @(Get-ServicePid ([int]$cfg.port))
    Stop-ScheduledTask -TaskName $cfg.tasks.service
    foreach ($id in $ids) { $out = & taskkill.exe /F /T /PID $id 2>&1; Write-PanelLog $log "taskkill $id : $out" }
    Start-Sleep -Seconds 2
    Start-ScheduledTask -TaskName $cfg.tasks.service
    Write-PanelLog $log "service task started: $($cfg.tasks.service)"
} catch { Write-PanelLog $log "FAILED: $_" }
