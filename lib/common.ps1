# Shared by the Agent Panel scripts: reading the configuration, logging, and compiling the C# sources.
# Dot-source it: . (Join-Path $PSScriptRoot 'lib\common.ps1')

# Every setting has a default here, so a configuration file only needs what differs.
$script:PanelDefaults = @{
    port      = 8830
    language  = 'auto'   # 'en', 'zh-CN', or 'auto': Chinese when Windows' display language is Chinese
    paths     = @{
        lhm   = '~/.local/share/agentpanel/lhm'
        skia  = '~/.local/share/agentpanel/skia'
        webview2 = '~/.local/share/agentpanel/webview2'
        build = '~/.local/share/agentpanel/build'
        logs  = '~/.config/agentpanel'
        data  = '~/.local/share/agentpanel/data'
    }
    # Token usage from the local Codex, Claude Code and Antigravity session logs (off unless enabled).
    usage     = @{ enabled = $false; codex = '~/.codex/sessions'; claude = @('~/.claude/projects'); antigravity = '~/.gemini/antigravity/conversations'; days = 31 }
    # Sources sampled once a minute and kept for 24 h (/api/series), e.g. @('ext:944').
    record    = @()
    tasks     = @{ service = 'Agent Panel service'; display = 'Agent Panel display' }
    sensors   = @{ skip_hardware = @(); storage_seconds = 30 }
    # stale: values of one source, and the seconds without a change after which it counts as stopped: @{ '900-965' = 600 }
    external  = @{ registry_key = 'HKCU\SOFTWARE\HWiNFO64\VSB'; value_prefix = 'ValueRaw'; stale = @{} }
    disks     = @{ min_size_gb = 100; labels = @{} }
    # The phone page on the local network (off unless enabled): http://<this PC>:<port>/m. Every data
    # request must carry the access key, kept in <paths.logs>\remote_key.txt, made on first start.
    # pages: the page ids it shows, in order (empty = every enabled page).
    remote    = @{ enabled = $false; port = 8831; pages = @() }
    # Several devices, one set of data (off by default). role: "off", "member" (pushes to the hub) or "hub"
    # (listens on port; listen "+" is every address of this PC). hub: the hub's address, or several tried in order. accounts: { "codex": "work" } names an
    # account other than the main one. Pair a member with share.ps1.
    share     = @{ role = 'off'; device = ''; name = ''; hub = @(); listen = '+'; port = 8832; accounts = @{} }
}

$script:RepoRoot = Split-Path -Parent $PSScriptRoot

# The configuration file: the one given, else ~/.config/agentpanel/config.json, else the example.
function Resolve-PanelConfigPath([string] $Path) {
    if ($Path) { return (Resolve-Path -LiteralPath $Path).Path }
    $user = Join-Path $HOME '.config\agentpanel\config.json'
    if (Test-Path -LiteralPath $user) { return $user }
    Join-Path $script:RepoRoot 'config.example.json'
}

# Is a 1920x480 screen connected? Asked in real pixels: Windows gives a program that ignores scaling other sizes.
function Test-BarScreen {
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -Namespace AgentPanelInstall -Name Dpi -MemberDefinition '[DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);'
    $before = [AgentPanelInstall.Dpi]::SetThreadDpiAwarenessContext([IntPtr]::new(-4))
    try { [bool]([System.Windows.Forms.Screen]::AllScreens | Where-Object { $_.Bounds.Width -eq 1920 -and $_.Bounds.Height -eq 480 }) }
    finally { $null = [AgentPanelInstall.Dpi]::SetThreadDpiAwarenessContext($before) }
}

# PawnIO, the driver LibreHardwareMonitor reads the processor through.
function Test-PawnIO { Test-Path -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\PawnIO' }

# A new user's configuration. Without a bar screen the desktop cards are on: otherwise nothing at all would show.
function New-PanelConfig([string] $Starter, [string] $To, [bool] $BarScreen) {
    New-Item -ItemType Directory -Force -Path (Split-Path $To) | Out-Null
    $text = Get-Content -LiteralPath $Starter -Raw -Encoding utf8
    if (-not $BarScreen) { $text = $text.Replace('"enabled": false, "screen": "primary"', '"enabled": true, "screen": "primary"') }
    [IO.File]::WriteAllText($To, $text)
}

function Merge-PanelConfig($base, $over) {
    $out = @{}
    foreach ($k in $base.Keys) { $out[$k] = $base[$k] }
    foreach ($k in $over.Keys) {
        if ($out[$k] -is [System.Collections.IDictionary] -and $over[$k] -is [System.Collections.IDictionary]) {
            $out[$k] = Merge-PanelConfig $out[$k] $over[$k]
        } else { $out[$k] = $over[$k] }
    }
    $out
}

# "~/..." is under the home folder; a relative path is relative to the configuration file.
function Expand-PanelPath([string] $p, [string] $base) {
    if ($p -match '^~[\\/]') { $p = Join-Path $HOME $p.Substring(2) }
    elseif (-not [IO.Path]::IsPathRooted($p)) { $p = Join-Path $base $p }
    [IO.Path]::GetFullPath($p)
}

function Get-PanelConfig([string] $Path) {
    $file = Resolve-PanelConfigPath $Path
    $json = Get-Content -LiteralPath $file -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
    $cfg = Merge-PanelConfig $script:PanelDefaults $json
    $base = Split-Path -Parent $file
    $paths = @{}
    foreach ($k in @($cfg.paths.Keys)) { $paths[$k] = Expand-PanelPath $cfg.paths[$k] $base }
    $cfg.paths = $paths
    $cfg.file = $file
    $cfg
}

function Write-PanelLog([string] $File, [string] $Message) {
    try { Add-Content -LiteralPath $File -Value ('{0:yyyy-MM-dd HH:mm:ss}  {1}' -f (Get-Date), $Message) -Encoding utf8 } catch { }
}

# The process registered with http.sys for 127.0.0.1:<port>. HttpListener goes through http.sys, so the
# port's owner is System (pid 4); http.sys's own request-queue table names the real process.
function Get-ServicePid([int] $Port) {
    # One block per request queue: its processes, then its registered URLs.
    $q = (netsh http show servicestate view=requestq verbose=no) -join "`n"
    foreach ($block in ($q -split '(?m)^Request queue name:')) {
        if ($block -notmatch "HTTP://127\.0\.0\.1:$Port(?!\d)") { continue }
        [regex]::Matches($block, 'ID: (\d+), image: [^\n]*pwsh\.exe') | ForEach-Object { [int]$_.Groups[1].Value }
    }
}

# Assembly names this PowerShell can resolve: the WinForms helper assemblies differ between .NET versions.
function Resolve-PanelReferences([string[]] $Refs) {
    $dirs = @($PSHOME, [Runtime.InteropServices.RuntimeEnvironment]::GetRuntimeDirectory())
    foreach ($r in $Refs) {
        if ([IO.Path]::IsPathRooted($r)) { $r; continue }
        if ($dirs | Where-Object { Test-Path -LiteralPath (Join-Path $_ "$r.dll") }) { $r }
    }
}

# Compile C# files (into one assembly) once per content and PowerShell version, and load it. Compiled to a temporary name
# first: a failed compile leaves an empty file, which must not become the cache. If another process
# compiled the same source meanwhile, its file is kept.
function Import-PanelCompiled([string[]] $Source, [string] $Name, [string[]] $Refs, [string] $BuildDir) {
    New-Item -ItemType Directory -Force -Path $BuildDir | Out-Null
    $bytes = [byte[]]@($Source | ForEach-Object { [IO.File]::ReadAllBytes($_) }) + [Text.Encoding]::UTF8.GetBytes($PSVersionTable.PSVersion.ToString())
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).Substring(0, 12)
    $dll = Join-Path $BuildDir "${Name}_$hash.dll"
    if (-not (Test-Path -LiteralPath $dll)) {
        $tmp = "$dll.$PID.tmp"
        try {
            Add-Type -Path $Source -ReferencedAssemblies (Resolve-PanelReferences $Refs) -OutputAssembly $tmp `
                -OutputType Library -IgnoreWarnings -WarningAction SilentlyContinue
            if (-not (Test-Path -LiteralPath $dll)) { Move-Item -LiteralPath $tmp -Destination $dll -ErrorAction SilentlyContinue }
        } finally {
            if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp }
        }
    }
    Add-Type -Path $dll
    $dll
}
