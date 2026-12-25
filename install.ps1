<#
.SYNOPSIS
  Register Agent Panel's two scheduled tasks and start them. Run elevated, once.

.DESCRIPTION
  service   agentpanel_service.ps1 at logon of the current user, at the highest run level (CPU and DIMM
            temperatures and disk SMART need it)
  display   agentpanel_display.ps1 -Watch at logon, at the normal run level: the tray icon, and the
            watcher that keeps the renderer on the 1920x480 screen
  Both run hidden behind `conhost --headless`, with no time limit, restarted up to three times a minute
  apart if they exit with an error. Task names come from the configuration ("tasks"). Running it again
  replaces the tasks, so run it again after moving the folder or the configuration file.

  With no -Config and no ~\.config\agentpanel\config.json yet, config.starter.json is copied there first: a layout that
  names no hardware, so it fits any computer. When no 1920x480 screen is connected, its desktop cards are switched on.
  The dependencies (LibreHardwareMonitor, SkiaSharp) must be in place: get_dependencies.ps1.

  With remote.enabled it also adds an inbound firewall rule, "Agent Panel phone page", for remote.port
  over TCP: Private network profile only, from the local subnet only. Without it, the rule is removed.

  With share.role "hub" it adds the rule "Agent Panel sharing" for share.port over TCP: Private network profile only,
  from the local subnet and from Tailscale's addresses (100.64.0.0/10). Otherwise that rule is removed.

  Remove the tasks and the rules with uninstall.ps1.

.PARAMETER ServiceOnly
  Register the data service alone: for a device that shares its data and shows no panel. SkiaSharp is not needed.
#>
param([string] $Config, [switch] $ServiceOnly)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\common.ps1')

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { throw 'Run install.ps1 from an elevated PowerShell (Run as administrator).' }

if (-not $Config) {
    $Config = Join-Path $HOME '.config\agentpanel\config.json'
    if (-not (Test-Path -LiteralPath $Config)) {
        $bar = Test-BarScreen
        New-PanelConfig (Join-Path $PSScriptRoot 'config.starter.json') $Config $bar
        Write-Host "created $Config from config.starter.json; config.example.json shows what else the panel can do"
        if (-not $bar) { Write-Host 'no 1920x480 screen found: the panel shows as cards in the corner of your main screen. Tray icon, Display mode: other places' }
    }
}
$cfg = Get-PanelConfig $Config
$need = @(Join-Path $cfg.paths.lhm 'LibreHardwareMonitorLib.dll')
if (-not $ServiceOnly) { $need += (Join-Path $cfg.paths.skia 'SkiaSharp.dll'), (Join-Path $cfg.paths.skia 'libSkiaSharp.dll') }
foreach ($f in $need) {
    if (-not (Test-Path -LiteralPath $f)) { throw "$f not found: run get_dependencies.ps1 first" }
}

$pwsh = (Get-Process -Id $PID).Path
$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name   # USERDOMAIN is the workgroup in an ssh session
function Register-PanelTask([string] $Name, [string] $Script, [string] $Extra, [string] $RunLevel) {
    $file = Join-Path $PSScriptRoot $Script
    $action = New-ScheduledTaskAction -Execute 'conhost.exe' -Argument (
        "--headless `"$pwsh`" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$file`" -Config `"$($cfg.file)`" $Extra").Trim()
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
    $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel $RunLevel
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew `
        -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -Priority 5
    # 5 is the normal class. The default, 7, is below normal: on a busy machine the service then answers too late
    # to be of use (requests from other devices timed out after 20 s at 100 % CPU).
    if (Get-ScheduledTask -TaskName $Name -ErrorAction SilentlyContinue) { Stop-ScheduledTask -TaskName $Name }
    Register-ScheduledTask -TaskName $Name -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force -ErrorAction Stop | Out-Null
    Write-Host "registered: $Name"
}

# A service or display started before (by hand or by an older task) keeps the port or the tray's
# single-instance lock: end them first. Stopping a task does not always end its pwsh.
foreach ($id in Get-ServicePid ([int]$cfg.port)) { & taskkill.exe /F /T /PID $id | Out-Null }
Get-CimInstance Win32_Process -Filter "Name='pwsh.exe'" |
    Where-Object { $_.CommandLine -like '*agentpanel_display.ps1*' -and $_.ProcessId -ne $PID } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Register-PanelTask $cfg.tasks.service 'agentpanel_service.ps1' '' 'Highest'
if (-not $ServiceOnly) { Register-PanelTask $cfg.tasks.display 'agentpanel_display.ps1' '-Watch' 'Limited' }
$ruleName = 'Agent Panel phone page'
Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue | Remove-NetFirewallRule
if ($cfg.remote.enabled) {
    New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Action Allow -Protocol TCP `
        -LocalPort ([int]$cfg.remote.port) -Profile Private -RemoteAddress LocalSubnet | Out-Null
    Write-Host "firewall: $ruleName allows TCP $($cfg.remote.port) from the local subnet on Private networks"
}
$shareRule = 'Agent Panel sharing'
Get-NetFirewallRule -DisplayName $shareRule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
if ($cfg.share.role -eq 'hub') {
    New-NetFirewallRule -DisplayName $shareRule -Direction Inbound -Action Allow -Protocol TCP `
        -LocalPort ([int]$cfg.share.port) -Profile Private -RemoteAddress LocalSubnet, '100.64.0.0/10' | Out-Null
    Write-Host "firewall: $shareRule allows TCP $($cfg.share.port) from the local subnet and Tailscale on Private networks"
}
Start-ScheduledTask -TaskName $cfg.tasks.service
if (-not $ServiceOnly) { Start-ScheduledTask -TaskName $cfg.tasks.display }
if (-not (Test-PawnIO)) { Write-Host 'PawnIO is not installed: the processor''s temperature, power and clock will be missing. Get it from https://pawnio.eu/, then restart the data service' }
Write-Host "started. Config: $($cfg.file); logs: $($cfg.paths.logs)"
