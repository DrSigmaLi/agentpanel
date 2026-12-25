<#
.SYNOPSIS
  What the panel shows when a source fails: run the tests, three at a time, each in a process of its own.

.DESCRIPTION
  Needs the libraries get_dependencies.ps1 downloads. No sensor is opened, no window, no scheduled task and no registry
  value is made: the sensors are stand-ins (Fakes.cs), the registry is a file, the servers listen on 127.0.0.1.
  Everything written goes to -Work. Exit code: the number of failed tests.

.PARAMETER Root   the sources to test (default: this repository), for example an older checkout
.PARAMETER Lhm    folder of LibreHardwareMonitorLib.dll
.PARAMETER Skia   folder of SkiaSharp.dll
.PARAMETER Work   folder for compiled files, logs and pictures
.PARAMETER Suite  only these suites
#>
param(
    [string] $Root = (Split-Path -Parent $PSScriptRoot),
    [string] $Lhm = '~/.local/share/agentpanel/lhm',
    [string] $Skia = '~/.local/share/agentpanel/skia',
    [string] $Work = (Join-Path ([IO.Path]::GetTempPath()) 'agentpanel-tests'),
    [string[]] $Suite = @('hang', 'down', 'remote', 'peer', 'sensors', 'usage', 'draw', 'start', 'gaps', 'gapshare', 'gapweb', 'gapdraw', 'again', 'scans', 'later', 'tray', 'install')
)
$ErrorActionPreference = 'Stop'
$full = { param($p) [IO.Path]::GetFullPath(($p -replace '^~', $HOME)) }
$run = Join-Path (& $full $Work) "$(Get-Date -Format 'yyyyMMdd_HHmmss_fff')_$PID"
New-Item -ItemType Directory -Force -Path $run | Out-Null
$arguments = @{ Root = & $full $Root; Lhm = & $full $Lhm; Skia = & $full $Skia; Build = Join-Path (& $full $Work) 'build'; Run = $run }
$results = $Suite | ForEach-Object -ThrottleLimit 3 -Parallel {
    $a = $using:arguments
    $out = & pwsh -NoLogo -NoProfile -NonInteractive -File (Join-Path $using:PSScriptRoot 'suites.ps1') -Suite $_ `
        -Root $a.Root -Lhm $a.Lhm -Skia $a.Skia -Build $a.Build -Run $a.Run 2>&1
    if ($LASTEXITCODE -ne 0) { "FAIL  $_ : the suite stopped: $(@($out | Select-Object -Last 3) -join ' | ')" }
    $out | Where-Object { "$_" -match '^(ok|FAIL)  ' } | ForEach-Object { "$_" }
}
if (Get-Command node -ErrorAction SilentlyContinue) {
    foreach ($page in @('phone', 'mobile'), @('settings', 'settings')) {
        $out = @(& node (Join-Path $PSScriptRoot "$($page[0]).mjs") (Join-Path $arguments.Root "web/$($page[1]).html") 2>&1 | ForEach-Object { "$_" })
        $results = @($results) + @($out | Where-Object { $_ -match '^(ok|FAIL)  ' })
        if (-not ($out -match '^(ok|FAIL)  ')) { $results += "FAIL  $($page[0]): the test did not run: $($out | Select-Object -Last 1)" }
    }
} else { 'phone page and settings page not tested: node is not installed' }
$results
$failed = @($results | Where-Object { $_ -like 'FAIL*' }).Count
"$(@($results).Count) tests, $failed failed. Files: $run"
exit $failed
