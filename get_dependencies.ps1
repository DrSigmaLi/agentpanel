<#
.SYNOPSIS
  Download the two libraries Agent Panel loads, from nuget.org, into the folders the configuration names.

.DESCRIPTION
  paths.lhm    LibreHardwareMonitorLib (MPL-2.0) and the packages it depends on, managed DLLs only
  paths.skia   SkiaSharp (MIT): SkiaSharp.dll and the native libSkiaSharp.dll for this processor

  Each package is read in memory from https://api.nuget.org/v3-flatcontainer/ and only its DLLs are
  written; nothing else is unpacked. Packages named System.* and Microsoft.* are skipped: PowerShell's
  .NET runtime provides them. Stop Agent Panel first if it is running (uninstall.ps1, or Exit in the
  tray menu and stop the service task): Windows keeps loaded DLLs locked.
#>
param(
    [string] $Config,
    [string] $LhmVersion = '0.9.5',
    [string] $SkiaVersion = '3.119.1'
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

# ------------------------------------------------------------------ SkiaSharp
Write-Host "SkiaSharp $SkiaVersion -> $($cfg.paths.skia)"
$zip = Get-Package 'SkiaSharp' $SkiaVersion
try { Save-Lib $zip $cfg.paths.skia } finally { $zip.Dispose() }
$zip = Get-Package 'SkiaSharp.NativeAssets.Win32' $SkiaVersion
try {
    $native = $zip.Entries | Where-Object { $_.FullName -eq "runtimes/$rid/native/libSkiaSharp.dll" }
    if (-not $native) { throw "no libSkiaSharp.dll for $rid in SkiaSharp.NativeAssets.Win32 $SkiaVersion" }
    Save-Entry $native $cfg.paths.skia
} finally { $zip.Dispose() }

Write-Host 'done:'
Get-ChildItem -LiteralPath $cfg.paths.lhm, $cfg.paths.skia -Filter *.dll | ForEach-Object { "  $($_.FullName)" }
