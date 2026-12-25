<#
.SYNOPSIS
  Download the libraries Agent Panel loads, from nuget.org, into the folders the configuration names.

.DESCRIPTION
  paths.lhm       LibreHardwareMonitorLib (MPL-2.0) and the packages it depends on, managed DLLs only
  paths.skia      SkiaSharp (MIT): SkiaSharp.dll and the native libSkiaSharp.dll for this processor
  paths.webview2  Microsoft.Web.WebView2 (Microsoft's licence, redistributable): the WinForms and Core DLLs and
                  WebView2Loader.dll, for the settings window. Windows 11 has the WebView2 Runtime it uses;
                  without these files the settings open in the default browser instead
  -Only lhm,skia,webview2 downloads just those (the running panel keeps its loaded DLLs locked).

  Each package is read in memory from https://api.nuget.org/v3-flatcontainer/ and only its DLLs are
  written; nothing else is unpacked. Packages named System.* and Microsoft.* are skipped: PowerShell's
  .NET runtime provides them. Stop Agent Panel first if it is running (uninstall.ps1, or Quit Agent Panel in the
  tray menu and stop the service task): Windows keeps loaded DLLs locked.
#>
param(
    [string] $Config,
    [string] $LhmVersion = '0.9.5',
    [string] $SkiaVersion = '3.119.1',
    [string] $WebView2Version = '1.0.4402.50',
    [string[]] $Only = @('lhm', 'skia', 'webview2')
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\common.ps1')
Add-Type -AssemblyName System.IO.Compression
$cfg = Get-PanelConfig $Config
$feed = 'https://api.nuget.org/v3-flatcontainer'
$frameworks = @('net10.0', 'net9.0', 'net8.0', 'net7.0', 'net6.0', 'netstandard2.1', 'netstandard2.0')
$rid = switch ([Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture) {
    'Arm64' { 'win-arm64' } 'X86' { 'win-x86' } default { 'win-x64' } }

function Get-Package([string] $Id, [string] $Version) {
    $id = $Id.ToLowerInvariant(); $v = $Version.ToLowerInvariant()
    Write-Host "  $Id $Version"
    $bytes = (Invoke-WebRequest -UseBasicParsing "$feed/$id/$v/$id.$v.nupkg").Content
    [IO.Compression.ZipArchive]::new([IO.MemoryStream]::new([byte[]]$bytes), [IO.Compression.ZipArchiveMode]::Read)
}

function Save-Entry($Entry, [string] $Dir) {
    New-Item -ItemType Directory -Force -Path $Dir | Out-Null
    $ms = [IO.MemoryStream]::new()
    $s = $Entry.Open(); $s.CopyTo($ms); $s.Dispose()
    [IO.File]::WriteAllBytes((Join-Path $Dir $Entry.Name), $ms.ToArray())
}

# The package's DLLs for the newest framework it has a lib folder for: this processor's
# runtimes/<rid>/lib/ first (LibreHardwareMonitorLib and Mono.Posix.NETStandard ship there), then lib/.
function Save-Lib($Zip, [string] $Dir) {
    foreach ($prefix in @("runtimes/$rid/lib", 'lib')) {
        foreach ($fw in $frameworks) {
            $dlls = @($Zip.Entries | Where-Object { $_.FullName -like "$prefix/$fw/*.dll" })
            if ($dlls.Count) { foreach ($e in $dlls) { Save-Entry $e $Dir }; return }
        }
    }
}

# The dependencies listed for the newest framework the .nuspec names.
function Get-Dependencies($Zip) {
    $entry = $Zip.Entries | Where-Object { $_.FullName -like '*.nuspec' -and $_.FullName -notlike '*/*' } | Select-Object -First 1
    $r = [IO.StreamReader]::new($entry.Open()); $x = [xml]$r.ReadToEnd(); $r.Dispose()
    $groups = @($x.package.metadata.dependencies.group)
    foreach ($fw in $frameworks) {
        $g = $groups | Where-Object { ([string]$_.targetFramework).ToLowerInvariant().TrimStart('.') -eq $fw } | Select-Object -First 1
        if ($g) {
            foreach ($d in @($g.dependency)) {
                if (-not $d) { continue }
                # "1.1.1", "[1.0.0, )" or "[2.6.4]": the lowest version allowed
                [pscustomobject]@{ Id = $d.id; Version = ($d.version -replace '[\[\]\(\)\s]', '').Split(',')[0] }
            }
            return
        }
    }
}

# ------------------------------------------------------------------ LibreHardwareMonitor and what it needs
if ($Only -contains 'lhm') {
Write-Host "LibreHardwareMonitorLib $LhmVersion -> $($cfg.paths.lhm)"
$seen = @{}
$queue = [Collections.Generic.Queue[object]]::new()
$queue.Enqueue([pscustomobject]@{ Id = 'LibreHardwareMonitorLib'; Version = $LhmVersion })
while ($queue.Count) {
    $p = $queue.Dequeue()
    if ($seen.ContainsKey($p.Id.ToLowerInvariant()) -or $p.Id -match '^(System|Microsoft)\.') { continue }
    $seen[$p.Id.ToLowerInvariant()] = $true
    $zip = Get-Package $p.Id $p.Version
    try {
        Save-Lib $zip $cfg.paths.lhm
        foreach ($d in @(Get-Dependencies $zip)) { $queue.Enqueue($d) }
    } finally { $zip.Dispose() }
}
}

# ------------------------------------------------------------------ SkiaSharp
if ($Only -contains 'skia') {
Write-Host "SkiaSharp $SkiaVersion -> $($cfg.paths.skia)"
$zip = Get-Package 'SkiaSharp' $SkiaVersion
try { Save-Lib $zip $cfg.paths.skia } finally { $zip.Dispose() }
$zip = Get-Package 'SkiaSharp.NativeAssets.Win32' $SkiaVersion
try {
    $native = $zip.Entries | Where-Object { $_.FullName -eq "runtimes/$rid/native/libSkiaSharp.dll" }
    if (-not $native) { throw "no libSkiaSharp.dll for $rid in SkiaSharp.NativeAssets.Win32 $SkiaVersion" }
    Save-Entry $native $cfg.paths.skia
} finally { $zip.Dispose() }
}

# ------------------------------------------------------------------ WebView2 (the settings window)
if ($Only -contains 'webview2') {
Write-Host "Microsoft.Web.WebView2 $WebView2Version -> $($cfg.paths.webview2)"
$zip = Get-Package 'Microsoft.Web.WebView2' $WebView2Version
try {
    foreach ($name in 'Microsoft.Web.WebView2.WinForms.dll', 'Microsoft.Web.WebView2.Core.dll') {
        # the .NET (Core) build, wherever this version keeps it (lib/ or lib_manual/, netcoreapp3.0 or net*)
        $e = $zip.Entries | Where-Object { $_.Name -eq $name -and $_.FullName -match '/(netcoreapp|net\d)[^/]*/' -and $_.FullName -notmatch 'net4' } |
             Sort-Object FullName | Select-Object -First 1
        if (-not $e) { throw "no .NET build of $name in Microsoft.Web.WebView2 $WebView2Version" }
        Write-Host "    $($e.FullName)"
        Save-Entry $e $cfg.paths.webview2
    }
    $loader = $zip.Entries | Where-Object { $_.FullName -eq "runtimes/$rid/native/WebView2Loader.dll" }
    if (-not $loader) { throw "no WebView2Loader.dll for $rid in Microsoft.Web.WebView2 $WebView2Version" }
    Save-Entry $loader $cfg.paths.webview2
} finally { $zip.Dispose() }
}

Write-Host 'done:'
foreach ($k in $Only) { if ($cfg.paths[$k] -and (Test-Path -LiteralPath $cfg.paths[$k])) {
    Get-ChildItem -LiteralPath $cfg.paths[$k] -Filter *.dll | ForEach-Object { "  $($_.FullName)" } } }
