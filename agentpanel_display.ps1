<#
.SYNOPSIS
  Agent Panel display: the native renderer (src\AgentPanelRenderer.cs, SkiaSharp) in a borderless window
  on the 1920x480 bar screen, and its controller with the tray icon (src\AgentPanelControl.cs).

.DESCRIPTION
  (no switch)    run the renderer window in this process until it is closed
  -Png <path>    draw one frame to a PNG, no window: from the running service, or with -State from a
                 state file (examples\demo_state.json draws the pictures of config.example.json; its
                 "series" stands in for /api/series). -Page <id> picks the page; a "corners" page is drawn over a
                 neutral stand-in for the wallpaper, or with -Transparent over nothing, for compositing
  -Watch         run the controller: the tray icon and menu, and the watcher that starts the renderer
                 (this script with no switch, in a child process) once the data service answers and
                 restarts it when it exits. This is what the "display" scheduled task runs.
                 An empty file display.off in the log folder stops the renderer and pauses it.
  -Settings      the settings page in a window of its own (src\AgentPanelSettings.cs, WebView2 from
                 paths.webview2); one at a time: a second call brings the open window to the front.
                 -Section phone|desktop opens it at that tab (the open window switches to it).
                 The tray menu's "Open settings" runs this.

  The C# files are compiled by Add-Type at start and cached under paths.build, keyed by each file's
  hash, so a restart after no change loads them at once.

  The renderer places itself on the screen whose size is 1920x480 and follows it when Windows changes
  the display layout; with no such screen it hides. Logs: display.log (controller) and renderer.log
  (renderer) in paths.logs.

.PARAMETER Config
  The configuration file. Default: ~\.config\agentpanel\config.json, else config.example.json.
#>
param(
    [string] $Config,
    [string] $Png,
    [string] $State,
    [string] $Page = '',
    [int] $Polls = 3,
    [switch] $Transparent,
    [switch] $Watch,
    [switch] $Settings,
    [string] $Section = ''
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\common.ps1')
$cfg = Get-PanelConfig $Config
$LogDir = $cfg.paths.logs
New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
$Url = "http://127.0.0.1:$($cfg.port)/"

# ------------------------------------------------------------------ controller (tray + watcher)
if ($Watch) {
    $refs = @('System.Windows.Forms', 'System.Windows.Forms.Primitives', 'System.Drawing', 'System.Drawing.Common',
              'System.Drawing.Primitives', 'System.Private.Windows.GdiPlus', 'System.Private.Windows.Core',
              'System.ComponentModel.Primitives', 'System.Net.Http', 'System.Net.Primitives', 'System.Management',
              'System.Text.Json', 'System.Memory', 'System.Collections', 'System.Linq', 'System.Runtime.InteropServices', 'System.Threading',
              'System.Threading.Thread', 'System.Threading.Tasks', 'System.Diagnostics.Process', 'System.Private.CoreLib',
              'Microsoft.Win32.Registry', 'System.Text.Encodings.Web', 'System.Text.RegularExpressions')
    try {
        $null = Import-PanelCompiled (Join-Path $PSScriptRoot 'src\AgentPanelControl.cs') 'AgentPanelControl' $refs $cfg.paths.build
    } catch {
        Write-PanelLog (Join-Path $LogDir 'display.log') "controller failed to load: $($_.Exception.Message)"
        exit 1
    }
    exit ([AgentPanelControl.Control]::Run($Url, $PSScriptRoot, $LogDir, (Get-Process -Id $PID).Path, $cfg.file,
        [string]$cfg.language, [string]$cfg.paths.webview2))
}

# ------------------------------------------------------------------ settings window
if ($Settings) {
    $wv = $cfg.paths.webview2
    $winforms = Join-Path $wv 'Microsoft.Web.WebView2.WinForms.dll'; $core = Join-Path $wv 'Microsoft.Web.WebView2.Core.dll'
    if (-not (Test-Path -LiteralPath $winforms)) { throw "WebView2 DLLs not found in ${wv}: run get_dependencies.ps1 -Only webview2" }
    Add-Type -Path $core; Add-Type -Path $winforms
    $refs = @($winforms, $core, 'System.Windows.Forms', 'System.Windows.Forms.Primitives', 'System.Drawing', 'System.Drawing.Common',
              'System.Drawing.Primitives', 'System.Private.Windows.GdiPlus', 'System.Private.Windows.Core',
              'System.ComponentModel.Primitives', 'System.Text.Json', 'System.Memory', 'System.Collections', 'System.Linq',
              'System.Runtime.InteropServices', 'System.Threading', 'System.Threading.Thread', 'System.Threading.Tasks',
              'System.Diagnostics.Process', 'System.Private.CoreLib', 'System.Runtime', 'mscorlib', 'netstandard',
              'System.Text.RegularExpressions')
    try {
        $null = Import-PanelCompiled (Join-Path $PSScriptRoot 'src\AgentPanelSettings.cs') 'AgentPanelSettings' $refs $cfg.paths.build
    } catch {
        Write-PanelLog (Join-Path $LogDir 'display.log') "settings window failed to load: $($_.Exception.Message)"
        exit 1
    }
    $sec = if ($Section -match '^[a-z]+$') { $Section } else { '' }
    exit ([AgentPanelSettings.Window]::Run($Url + 'settings', $wv, (Join-Path $LogDir 'webview2'), $LogDir, [string]$cfg.language, $sec))
}

# ------------------------------------------------------------------ renderer
$startClock = [Diagnostics.Stopwatch]::StartNew()
$RendererLog = Join-Path $LogDir 'renderer.log'
$skia = Join-Path $cfg.paths.skia 'SkiaSharp.dll'
if (-not (Test-Path -LiteralPath $skia)) { throw "SkiaSharp.dll not found in $($cfg.paths.skia): run get_dependencies.ps1" }
Add-Type -Path $skia
$refs = @($skia, 'System.Windows.Forms', 'System.Windows.Forms.Primitives', 'System.Drawing',
          'System.Drawing.Common', 'System.Drawing.Primitives', 'System.ComponentModel.Primitives', 'System.Net.Http',
          'System.Net.Primitives', 'System.Text.Json', 'Microsoft.Win32.SystemEvents', 'System.Collections',
          'System.Linq', 'System.Memory', 'System.Runtime.InteropServices', 'System.Threading', 'System.Threading.Thread',
          'System.Diagnostics.Process', 'System.Console', 'System.Private.CoreLib')
$dll = Import-PanelCompiled (Join-Path $PSScriptRoot 'src\AgentPanelRenderer.cs') 'AgentPanelRenderer' $refs $cfg.paths.build
if ($Png) {
    $out = [IO.Path]::GetFullPath($Png, (Get-Location).Path)
    $statePath = if ($State) { (Resolve-Path -LiteralPath $State).Path } else { '' }
    [AgentPanel.Program]::RenderPng($Url, $cfg.file, $statePath, $out, $Polls, $Page, [bool]$Transparent)
    return
}
Write-PanelLog $RendererLog ('pid {0}: loaded {1} after {2} ms' -f $PID, (Split-Path $dll -Leaf), $startClock.ElapsedMilliseconds)
exit ([AgentPanel.Program]::Run($Url, $cfg.file, $RendererLog))
