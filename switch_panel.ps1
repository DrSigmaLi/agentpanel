<#
.SYNOPSIS
  Switch the bar screen between Agent Panel and another panel program (config "alternate"). Run
  elevated; the tray menu does that (UAC).

.DESCRIPTION
  -To Alternate   pause Agent Panel's display (display.off), then enable and start the alternate
                  program's scheduled tasks. Agent Panel's data service keeps running.
  -To AgentPanel  stop and disable those tasks, end the alternate program's process, and remove
                  display.off: Agent Panel's controller then starts the renderer within 10 s.
  The alternate program's tasks are only enabled and disabled, never deleted.
  Log: switch_panel.log in paths.logs.

  "alternate": { "name": "InfoPanel", "process": "InfoPanel", "tasks": ["InfoPanel"] }
#>
param(
    [string] $Config,
    [Parameter(Mandatory)] [ValidateSet('Alternate', 'AgentPanel')] [string] $To
)
. (Join-Path $PSScriptRoot 'lib\common.ps1')
$cfg = Get-PanelConfig $Config
$log = Join-Path $cfg.paths.logs 'switch_panel.log'
$pause = Join-Path $cfg.paths.logs 'display.off'
$alt = $cfg.alternate
try {
    if (-not $alt) { throw 'no "alternate" in the configuration' }
    $tasks = @($alt.tasks)
    if ($To -eq 'Alternate') {
        New-Item -ItemType File -Force -Path $pause | Out-Null
        foreach ($t in $tasks) { Enable-ScheduledTask -TaskName $t | Out-Null }
        foreach ($t in $tasks) { Start-ScheduledTask -TaskName $t }
        Write-PanelLog $log "switched to $($alt.name)"
    } else {
        [array]::Reverse($tasks)
        foreach ($t in $tasks) {
            Stop-ScheduledTask -TaskName $t -ErrorAction SilentlyContinue
            Disable-ScheduledTask -TaskName $t | Out-Null
        }
        if ($alt.process) {
            $out = & taskkill.exe /F /IM "$($alt.process).exe" 2>&1
            Write-PanelLog $log "taskkill: $out"
        }
        if (Test-Path -LiteralPath $pause) { Remove-Item -LiteralPath $pause }
        Write-PanelLog $log 'switched to Agent Panel'
    }
} catch { Write-PanelLog $log "FAILED ($To): $_" }
