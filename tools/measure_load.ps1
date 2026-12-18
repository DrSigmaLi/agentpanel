<#
.SYNOPSIS
  Measure what Agent Panel, or any other program, costs: CPU, private memory and GPU, averaged over a window.

.DESCRIPTION
  Reads the "Process V2" and "GPU Engine" performance counters, which carry the process id in the
  instance name and need no elevation, so elevated processes (the data service) are measured as well.
  CPU is in % of one logical core (divide by the number of logical processors for % of the whole CPU);
  GPU is the sum of the processes' engine utilisation, in % of the GPU.

  With no -Process: Agent Panel, i.e. the data service (the pwsh registered for the configured port) and
  the display (pwsh running agentpanel_display.ps1: the tray controller and the renderer).
  -Process <name>: every process of that name, e.g. another panel program to compare with.
#>
param(
    [string] $Config,
    [string] $Process,
    [int] $Seconds = 40
)
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path -Parent $PSScriptRoot) 'lib\common.ps1')

function Get-TargetPids {
    if ($Process) { return @(Get-Process $Process -ErrorAction SilentlyContinue | ForEach-Object Id) }
    $cfg = Get-PanelConfig $Config
    $service = @(Get-ServicePid ([int]$cfg.port))
    $display = @(Get-CimInstance Win32_Process -Filter "Name='pwsh.exe'" |
        Where-Object { $_.CommandLine -like '*agentpanel_display.ps1*' } | ForEach-Object { [int]$_.ProcessId })
    $service + $display | Sort-Object -Unique
}

$target = if ($Process) { $Process } else { 'Agent Panel' }
$pids = @(Get-TargetPids)
if (-not $pids.Count) { throw "no $target process running" }
$names = @{}
Get-Process -Id $pids -ErrorAction SilentlyContinue | ForEach-Object { $names[$_.Id] = $_.ProcessName }

$samples = [Math]::Max(2, [int]($Seconds / 2))
# Named instances only: a "(*)" over every process can overflow Get-Counter's buffer.
$paths = foreach ($id in $pids) {
    "\Process V2($($names[$id]):$id)\% Processor Time"
    "\Process V2($($names[$id]):$id)\Working Set - Private"
    "\GPU Engine(pid_$($id)_*)\Utilization Percentage"
}
$counters = Get-Counter -Counter $paths -SampleInterval 2 -MaxSamples $samples -ErrorAction SilentlyContinue
$cpu = @{}; $mem = @{}; $gpu = 0.0
foreach ($set in $counters) {
    foreach ($s in $set.CounterSamples) {
        if ($s.Path -match '\\process v2\((.+):(\d+)\)\\(.+)$') {
            $id = [int]$Matches[2]
            if ($pids -notcontains $id) { continue }
            if ($Matches[3] -eq '% processor time') { $cpu[$id] += $s.CookedValue / $samples }
            else { $mem[$id] = [Math]::Max([double]$mem[$id], $s.CookedValue) }
        } elseif ($s.Path -match '\\gpu engine\(pid_(\d+)_') {
            if ($pids -contains [int]$Matches[1]) { $gpu += $s.CookedValue / $samples }
        }
    }
}
$rows = foreach ($id in $pids) {
    [pscustomobject]@{ Pid = $id; Name = $names[$id]; 'CPU % of a core' = [Math]::Round($cpu[$id], 1); 'Private MB' = [Math]::Round($mem[$id] / 1MB) }
}
$rows | Sort-Object 'CPU % of a core' -Descending | Format-Table -AutoSize | Out-String -Width 200
'{0}: CPU {1:N1}% of a core ({2:N2}% of the whole CPU), private memory {3:N0} MB, GPU {4:N1}%, over {5} s' -f `
    $target, ($cpu.Values | Measure-Object -Sum).Sum, (($cpu.Values | Measure-Object -Sum).Sum / [Environment]::ProcessorCount),
    (($mem.Values | Measure-Object -Sum).Sum / 1MB), $gpu, ($samples * 2)
