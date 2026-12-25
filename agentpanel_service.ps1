<#
.SYNOPSIS
  Agent Panel data service: reads the sensors and serves them as JSON on 127.0.0.1.

.DESCRIPTION
  GET /api/state    refreshed every second:
                      lhm    { "<LibreHardwareMonitor sensor id>": value }  CPU, GPU, memory, DIMMs, disks
                      ext    { "<index>": value }  external values from the registry (config "external"):
                             by default HWiNFO's Gadget output, HKCU\SOFTWARE\HWiNFO64\VSB ValueRaw<index>
                      disks  [ { label, id } ]  one row per physical disk with a drive letter and at least
                             disks.min_size_gb, looked up again every 5 minutes
                      usage  token usage from the local Codex, Claude Code and Antigravity logs, when usage.enabled
                      device, devices, quota  this device's id, the readings of every device, the accounts' quotas
  GET /api/sensors  every sensor with its id, hardware, name, type and value: use it to write a layout
  GET /api/series   the "record" sources, one value a minute for 24 h
  GET /m            the phone page; with remote.enabled also on remote.port of every address, where its
                    data needs the access key kept in <paths.logs>\remote_key.txt

  With share.role "member" or "hub" the service exchanges its data with the other devices (src\AgentPanelShare.cs).

  The per-second work runs in src\AgentPanelService.cs, compiled by Add-Type at start and cached under
  paths.build by the file's hash. This script loads it, looks up the disks every 5 minutes, and keeps
  the process alive.

  Run it elevated (CPU and DIMM temperatures, disk SMART need it): install.ps1 registers it as a
  scheduled task at the highest run level.

.PARAMETER Config
  The configuration file. Default: ~\.config\agentpanel\config.json, else config.example.json.
.PARAMETER Port
  Overrides the configured port (for a test instance beside the running one).
.PARAMETER LogDir
  Overrides paths.logs.
#>
param(
    [string] $Config,
    [int] $Port,
    [string] $LogDir
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\common.ps1')
$Log = Join-Path $HOME '.config\agentpanel\service.log'
trap { Write-PanelLog $Log "fatal: $($_.Exception.Message)"; exit 1 }

$cfg = Get-PanelConfig $Config
if (-not $Port) { $Port = [int]$cfg.port }
if (-not $LogDir) { $LogDir = $cfg.paths.logs }
New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
$Log = Join-Path $LogDir 'service.log'

$mutex = [Threading.Mutex]::new($false, "Global\AgentPanelService_$Port")
if (-not $mutex.WaitOne(0)) { Write-PanelLog $Log 'another instance is running; exiting'; exit 0 }

$elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
Write-PanelLog $Log "service starting, port $Port, elevated $elevated, pid $PID, config $($cfg.file)"

# ------------------------------------------------------------------ load LibreHardwareMonitor, compile the core
$lhmDll = Join-Path $cfg.paths.lhm 'LibreHardwareMonitorLib.dll'
if (-not (Test-Path -LiteralPath $lhmDll)) { throw "LibreHardwareMonitorLib.dll not found in $($cfg.paths.lhm): run get_dependencies.ps1" }
Get-ChildItem -LiteralPath $cfg.paths.lhm -Filter *.dll | ForEach-Object { Add-Type -Path $_.FullName }
$refs = @($lhmDll, 'System.Net.HttpListener', 'System.Net.Primitives', 'System.Net.WebHeaderCollection',
          'System.Collections.Specialized', 'System.Diagnostics.PerformanceCounter', 'System.ComponentModel.Primitives',
          'Microsoft.Win32.Registry', 'System.Collections', 'System.Linq', 'System.Threading', 'System.Threading.Thread',
          'System.Diagnostics.Process', 'System.Text.Json', 'System.Memory', 'System.Private.CoreLib',
          'System.Net.NetworkInformation', 'System.Net.Sockets', 'System.Security.Cryptography', 'System.Text.Encodings.Web',
          'System.Runtime.InteropServices', 'System.Net.Http', 'System.IO.Compression', 'System.Threading.ThreadPool',
          'System.IO.FileSystem.DriveInfo', 'System.Text.RegularExpressions')
$null = Import-PanelCompiled @((Join-Path $PSScriptRoot 'src\AgentPanelService.cs'), (Join-Path $PSScriptRoot 'src\AgentPanelShare.cs')) 'AgentPanelService' $refs $cfg.paths.build
$skip = @($cfg.sensors.skip_hardware) -join ','
Write-PanelLog $Log ('hardware: ' + [AgentPanelService.Service]::Open($elevated, $Log, $skip))
[AgentPanelService.Service]::SetExternal([string]$cfg.external.registry_key, [string]$cfg.external.value_prefix)
[AgentPanelService.Service]::SetStale((@($cfg.external.stale.Keys | ForEach-Object { "$_=$($cfg.external.stale[$_])" }) -join ';'))
[AgentPanelService.Service]::StorageSeconds = [int]$cfg.sensors.storage_seconds

[AgentPanelService.Service]::SetPaths($cfg.file, $LogDir, (Join-Path $PSScriptRoot 'web'))

# ------------------------------------------------------------------ this device, and sharing with others
$share = $cfg.share
$named = @($share.accounts.Keys | ForEach-Object { "$_=$($share.accounts[$_])" }) -join ';'
[AgentPanelService.Share]::Setup([string]$share.role, [string]$share.device, [string]$share.name, $named,
    (@($share.hub | Where-Object { $_ }) -join ';'), [string]$share.listen, [int]$share.port, $cfg.paths.data, $LogDir)

# ------------------------------------------------------------------ token usage and minute series
$cfgDir = Split-Path -Parent $cfg.file
if ($cfg.usage.enabled) {
    $codex = Expand-PanelPath ([string]$cfg.usage.codex) $cfgDir
    $claude = @($cfg.usage.claude | Where-Object { $_ } | ForEach-Object { Expand-PanelPath ([string]$_) $cfgDir }) -join ';'
    $antigravity = Expand-PanelPath ([string]$cfg.usage.antigravity) $cfgDir
    $sessions = if ($cfg.usage.claude_sessions) { Expand-PanelPath ([string]$cfg.usage.claude_sessions) $cfgDir } else { '' }
    # claude_accounts: { "<provider>": "<organization id>" }, a hashtable or an object depending on the merge
    $acc = $cfg.usage.claude_accounts
    $pairs = if ($acc -is [Collections.IDictionary]) { @($acc.GetEnumerator() | ForEach-Object { @($_.Key, $_.Value) }) }
             elseif ($acc) { @($acc.PSObject.Properties | ForEach-Object { @($_.Name, $_.Value) }) } else { @() }
    $accounts = @(for ($i = 0; $i -lt $pairs.Count; $i += 2) { "$($pairs[$i])=$($pairs[$i + 1])" }) -join ';'
    [AgentPanelService.Usage]::Start($cfg.paths.data, $codex, $claude, $antigravity, $sessions, $accounts, [int]$cfg.usage.days)
    Write-PanelLog $Log "usage scanning on: codex $codex; claude $claude; antigravity $antigravity; claude logins $(@(for ($i = 0; $i -lt $pairs.Count; $i += 2) { $pairs[$i] }) -join ', ')"
}
$record = @($cfg.record | Where-Object { $_ }) -join ','
if ($record) {
    [AgentPanelService.Series]::Start($cfg.paths.data, $record)
    Write-PanelLog $Log "recording every minute: $record"
}

# ------------------------------------------------------------------ disks
$labels = $cfg.disks.labels
$minSize = [double]$cfg.disks.min_size_gb * 1GB
function Get-PanelDisks {
    $lhmIds = @([AgentPanelService.Service]::StorageIds())
    $parts = Get-Partition | Where-Object DriveLetter | Sort-Object DriveLetter
    $rows = foreach ($g in ($parts | Group-Object DiskNumber)) {
        $n = [int]$g.Name
        $pd = Get-PhysicalDisk | Where-Object { [int]$_.DeviceId -eq $n }
        if (-not $pd -or $pd.Size -lt $minSize) { continue }
        $letters = @($g.Group | ForEach-Object { [string]$_.DriveLetter })
        $names = @($letters | ForEach-Object {
            $l = (Get-Volume -DriveLetter $_).FileSystemLabel
            if ($labels -and $labels.Contains($l)) { $labels[$l] } else { $l } })
        $kind = if ($pd.BusType -eq 'NVMe') { 'nvme' } elseif ($pd.MediaType -eq 'SSD') { 'ssd' } else { 'hdd' }
        $id = "/$kind/$n"
        if ($lhmIds.Count -and $lhmIds -notcontains $id) {
            $alt = $lhmIds | Where-Object { $_ -match "/$n$" } | Select-Object -First 1
            if ($alt) { $id = $alt }
        }
        [pscustomobject]@{
            first = $letters[0]
            label = (($letters | ForEach-Object { "$($_):" }) -join ' ') + '  ' + (@($names | Where-Object { $_ }) -join '·')
            id    = $id
        }
    }
    @($rows | Sort-Object first | ForEach-Object { [ordered]@{ label = $_.label.Trim(); id = $_.id } })
}
function Update-Disks {
    $disks = @(Get-PanelDisks)
    [AgentPanelService.Service]::SetDisks((ConvertTo-Json -InputObject $disks -Compress -Depth 3))
    $disks
}

# ------------------------------------------------------------------ run
# The disk rows can wait: a storage service that does not answer must not keep the sensors from being served.
$disks = @()
try { $disks = Update-Disks } catch { Write-PanelLog $Log "disk lookup failed, next try in 5 minutes: $($_.Exception.Message)" }
Write-PanelLog $Log ('disks: ' + (($disks | ForEach-Object { "$($_.label)=$($_.id)" }) -join ', '))
[AgentPanelService.Service]::SetMobilePages((@($cfg.remote.pages | Where-Object { $_ }) -join ','), [bool]$cfg.remote.enabled)
[AgentPanelService.Service]::Start($Port)
[AgentPanelService.Share]::Start()
if ($cfg.remote.enabled) {
    $remotePort = [int]$cfg.remote.port
    if (-not $elevated) { Write-PanelLog $Log 'phone page not started: the service is not elevated' }
    elseif ($remotePort -eq $Port) { Write-PanelLog $Log "phone page not started: remote.port $remotePort is the service port" }
    else {
        $key = [AgentPanelService.Service]::LoadKey((Join-Path $LogDir 'remote_key.txt'))
        $err = [AgentPanelService.Service]::StartRemote($remotePort, $key)
        if ($err) { Write-PanelLog $Log "phone page not started on port ${remotePort}: $err" }
    }
}
while ($true) {
    Start-Sleep -Seconds 300
    try { $null = Update-Disks } catch { Write-PanelLog $Log "disk lookup failed: $($_.Exception.Message)" }
}
