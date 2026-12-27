# One suite of tests in this process; run.ps1 starts it. The service and the renderer keep their state in static members,
# so every suite has a process of its own. Private members are reached by reflection: the tests need no hook in the code.
param([string] $Suite, [string] $Root, [string] $Lhm, [string] $Skia, [string] $Build, [string] $Run)
$ErrorActionPreference = 'Stop'
$dir = Join-Path $Run $Suite
New-Item -ItemType Directory -Force -Path $dir | Out-Null
. (Join-Path $Root 'lib\common.ps1')

function Test([string] $Name, [scriptblock] $Body) {
    try { & $Body; "ok    $Name" }
    catch {
        $e = $_.Exception; while ($e.InnerException) { $e = $e.InnerException }
        "FAIL  $Name : $($e.Message -replace '\s+', ' ')"
    }
}
function Assert([bool] $Condition, [string] $Message) { if (-not $Condition) { throw $Message } }
function Same($Actual, $Expected, [string] $What) { if ("$Actual" -ne "$Expected") { throw "$What is '$Actual', expected '$Expected'" } }

function Load-Service {
    Get-ChildItem -LiteralPath $Lhm -Filter *.dll | ForEach-Object { Add-Type -Path $_.FullName }
    $text = Get-Content -LiteralPath (Join-Path $Root 'agentpanel_service.ps1') -Raw
    $lhmDll = Join-Path $Lhm 'LibreHardwareMonitorLib.dll'
    $refs = Invoke-Expression ([regex]::Match($text, '(?s)\$refs = (@\(.*?\))\r?\n\$null').Groups[1].Value)   # the service's own list
    $null = Import-PanelCompiled @((Join-Path $Root 'src\AgentPanelService.cs'), (Join-Path $Root 'src\AgentPanelShare.cs')) 'AgentPanelService' $refs $Build
    $null = Import-PanelCompiled @(Join-Path $PSScriptRoot 'Fakes.cs') 'AgentPanelFakes' ($refs + @('System.Runtime', 'netstandard', 'Microsoft.Win32.Primitives', 'System.ComponentModel.Primitives')) $Build
    $script:S = [AgentPanelService.Service]
    Set-Static $S 'logPath' (Join-Path $dir 'service.log')
}
function Load-Renderer {
    Add-Type -Path (Join-Path $Skia 'SkiaSharp.dll')
    $text = Get-Content -LiteralPath (Join-Path $Root 'agentpanel_display.ps1') -Raw
    $skiaDll = Join-Path $Skia 'SkiaSharp.dll'
    $list = [regex]::Match($text, '(?s)\$refs = (@\(\$skia,.*?\))\r?\n\$dll').Groups[1].Value -replace '\$skia\b', '$skiaDll'
    $null = Import-PanelCompiled (Join-Path $Root 'src\AgentPanelRenderer.cs') 'AgentPanelRenderer' (Invoke-Expression $list) $Build
}
function Set-Static([type] $Type, [string] $Name, $Value) { $Type.GetField($Name, 'NonPublic,Public,Static').SetValue($null, $Value) }
function Get-Static([type] $Type, [string] $Name) { , $Type.GetField($Name, 'NonPublic,Public,Static').GetValue($null) }
function Call([type] $Type, [string] $Name, [object[]] $With = @()) { $Type.GetMethod($Name, [Reflection.BindingFlags]'NonPublic,Public,Static').Invoke($null, $With) }
function Use-Hardware([object[]] $All) { Set-Static $S 'hardware' ([AgentPanelTests.FakeHardware]::List([AgentPanelTests.FakeHardware[]]$All)) }
function New-Cpu { [AgentPanelTests.FakeHardware]::new('testcpu', 'CPU', 'Cpu') }
function New-Gpu { [AgentPanelTests.FakeHardware]::new('gpu-nvidia', 'GPU', 'GpuNvidia') }
function State {
    $text = [Text.Encoding]::UTF8.GetString((Get-Static $S 'stateJson'))
    # read as strictly as the renderer and a browser read it: ConvertFrom-Json alone lets NaN pass
    try { [Text.Json.JsonDocument]::Parse($text).Dispose() } catch { throw 'the state is not valid JSON: every page loses all its values' }
    $text | ConvertFrom-Json -AsHashtable
}
function Sample { $null = Call $S 'Sample' }
function Free-Port { $l = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0); $l.Start(); $p = $l.LocalEndpoint.Port; $l.Stop(); $p }

# A page drawn as the display draws it: its pixels, and the picture kept in the suite's folder to look at.
function Draw($Layout, $Feed, [string] $Page, [string] $Name) {
    $img = [AgentPanel.Program]::RenderPage($Layout, $Feed, $Page, $false)
    $png = $img.Encode([SkiaSharp.SKEncodedImageFormat]::Png, 100).ToArray()
    [IO.File]::WriteAllBytes((Join-Path $dir "$Name.png"), $png)
    [SkiaSharp.SKBitmap]::Decode([byte[]]$png)
}
# Pictures that are compared are drawn within one minute: the pages have a clock.
function Within-Minute([scriptblock] $Body) { while ($true) { $m = Get-Date -Format HHmm; $x = & $Body; if ((Get-Date -Format HHmm) -eq $m) { return $x } } }
function Red-Pixels($Bitmap) {   # the stale mark's colour, #FF3B3B
    $n = 0
    foreach ($p in $Bitmap.Pixels) { if ($p.Red -gt 235 -and $p.Green -lt 90 -and $p.Blue -lt 90) { $n++ } }
    $n
}
$config = @'
{ "language": "en",
  "columns": [
    { "type": "device", "title": "CPU", "load": "lhm:/testcpu/0/load/0", "temperature": "lhm:/testcpu/0/temperature/0", "power": "ext:7",
      "rows": [ { "label": "Row", "source": "ext:5", "unit": " V", "decimals": DECIMALS } ], "fans": [ { "label": "Fan", "source": "ext:0" } ] },
    { "type": "clock_storage" } ],
  "pages": [
    { "id": "hardware", "layout": "columns" },
    { "id": "agents", "layout": "agents", "agents": [ { "name": "A", "left7": "ext:1", "week_left": "ext:2", "reset7": "ext:3" } ], "devices": [] },
    { "id": "corner", "layout": "corners", "areas": { "bottom_left": { "type": "rings", "title": "This PC",
      "items": [ { "label": "CPU", "value": "lhm:/testcpu/0/load/0", "unit": "%" } ] } } } ] }
'@
function New-Config([string] $Name, [string] $Decimals = '0') {
    $file = Join-Path $dir $Name
    Set-Content -LiteralPath $file -Value ($config -creplace 'DECIMALS', $Decimals) -Encoding utf8
    $file
}

# A device that talks to the hub at 127.0.0.1:$port, over the suite's $client.
function Pack([string] $Json) {
    $ms = [IO.MemoryStream]::new(); $z = [IO.Compression.GZipStream]::new($ms, [IO.Compression.CompressionLevel]::Fastest, $true)
    $b = [Text.Encoding]::UTF8.GetBytes($Json); $z.Write($b, 0, $b.Length); $z.Dispose(); , $ms.ToArray()
}
function Send([string] $Path, [string] $Json, [string] $Device = '', [string] $Key = '') {
    $m = [Net.Http.HttpRequestMessage]::new('Post', "http://127.0.0.1:$port/share/$Path"); $m.Content = [Net.Http.ByteArrayContent]::new([byte[]](Pack $Json))
    if ($Device) { $m.Headers.Add('X-AgentPanel-Device', $Device); $m.Headers.Add('X-AgentPanel-Key', $Key) }
    $r = $client.SendAsync($m).GetAwaiter().GetResult(); $body = $null
    if ($r.IsSuccessStatusCode) { $body = [IO.StreamReader]::new([IO.Compression.GZipStream]::new($r.Content.ReadAsStream(), [IO.Compression.CompressionMode]::Decompress)).ReadToEnd() | ConvertFrom-Json -AsHashtable }
    @{ code = [int]$r.StatusCode; body = $body }
}
function New-Code { ([Text.Encoding]::UTF8.GetString($H::Change('/api/share/code', '')) | ConvertFrom-Json).code }
function Pair([string] $Code, [string] $Id = 'laptop') { Send 'pair' "{`"code`":`"$Code`",`"id`":`"$Id`",`"name`":`"Laptop`"}" }
function Push([string] $More = '', [string] $Device = 'laptop', [string] $Key = $script:laptop) { Send 'push' "{`"v`":1,`"name`":`"Laptop`",`"quota`":{},`"values`":{`"cpu.load`":38}$More}" $Device $Key }

switch ($Suite) {
    'sensors' {
        Load-Service
        $cpu = New-Cpu; $gpu = New-Gpu
        Test 'control: the readings of all sensors are in the state' {
            Use-Hardware $cpu, $gpu; Sample
            $got = State
            Same $got.lhm['/testcpu/0/load/0'] 11 'CPU load'; Same $got.lhm['/gpu-nvidia/0/load/0'] 11 'GPU load'
        }
        Test 'one failing sensor does not stop the others' {
            $before = (State).lhm['/testcpu/0/load/0']; $gpu.Mode = 'throw'
            foreach ($i in 1, 2) { try { Sample } catch { } }
            Assert ((State).lhm['/testcpu/0/load/0'] -gt $before) "the CPU reading stood still at $before while the GPU driver failed"
        }
        Test 'the last value of a failing sensor is not shown as current' {
            $got = State
            Assert (-not $got.lhm.ContainsKey('/gpu-nvidia/0/load/0')) "the GPU load is still given as $($got.lhm['/gpu-nvidia/0/load/0'])"
            $me = $got.devices[$got.device].v
            Assert (-not $me.ContainsKey('gpu.load')) "the shared reading gpu.load is still given as $($me['gpu.load'])"
        }
        Test 'a sensor that works again is shown again' {
            $gpu.Mode = 'ok'; Sample; Sample
            Assert ((State).lhm.ContainsKey('/gpu-nvidia/0/load/0')) 'the GPU load did not come back'
        }
        Test 'a sensor without a number is left out' {
            $gpu.Mode = 'text'; Sample
            Assert (-not (State).lhm.ContainsKey('/gpu-nvidia/0/load/0')) 'it is in the state'
            $gpu.Mode = 'ok'
        }

        $hive = [AgentPanelTests.Hive]::Open((Join-Path $dir 'test.hiv'))
        $key = $hive.CreateSubKey('VSB')
        Set-Static $S 'extRoot' $hive; Set-Static $S 'extPath' 'VSB'
        foreach ($case in @('NaN'), @('Infinity'), @('1e999'), @('-1e999'), @('∞')) {
            Test "an external value `"$($case[0])`" does not spoil the whole state" {
                $key.SetValue('ValueRaw1', $case[0]); $key.SetValue('ValueRaw2', '42'); Sample
                $got = State
                Same $got.ext['2'] 42 'the value beside it'; Assert (-not $got.ext.ContainsKey('1')) 'it was taken as a number'
            }
        }
        Test 'text, an empty value and other types are left out' {
            $key.SetValue('ValueRaw1', 'offline'); $key.SetValue('ValueRaw3', ''); $key.SetValue('ValueRaw4', [byte[]](1, 2), 'Binary'); $key.SetValue('ValueRawX', '5'); Sample
            Same (@((State).ext.Keys) -join ',') '2' 'the list of external values'
        }
        Test 'a decimal comma is not read as a thousands separator' {
            $key.SetValue('ValueRaw1', '12,5'); $key.SetValue('ValueRaw3', '1,376'); $key.SetValue('ValueRaw4', '1,234,567.8'); $key.SetValue('ValueRaw5', '0,125'); Sample
            $got = State
            Same $got.ext['1'] 12.5 '"12,5"'; Same $got.ext['3'] 1376 '"1,376"'; Same $got.ext['4'] 1234567.8 '"1,234,567.8"'; Same $got.ext['5'] 0.125 '"0,125"'
        }
        Test 'external values of a source that stopped writing disappear' {
            Assert ($null -ne $S.GetMethod('SetStale')) 'there is no way to notice it: the last values stay for good'
            foreach ($n in $key.GetValueNames()) { $key.DeleteValue($n) }
            $key.SetValue('ValueRaw0', '900'); $key.SetValue('ValueRaw1', '1200'); $key.SetValue('ValueRaw50', '7')
            $S::SetStale('0-2=1;')
            Sample; Assert (-not (State).ext.ContainsKey('0')) 'values nobody was seen to write are shown'
            $key.SetValue('ValueRaw1', '1201'); Sample
            Same (State).ext['0'] 900 'an unchanged value beside a changed one'
            Start-Sleep -Milliseconds 1300; Sample
            $got = State
            Assert (-not $got.ext.ContainsKey('0') -and -not $got.ext.ContainsKey('1')) 'the fan speeds are still shown after the source stopped'
            Same $got.ext['50'] 7 'a value outside the group'
            $key.SetValue('ValueRaw1', '1202'); Sample
            Same (State).ext['1'] 1202 'the value after the source came back'
        }
        Test 'the service starts although a sensor fails at once' {
            $gpu.Mode = 'throw'; Set-Static $S 'samples' 0
            $S::Start((Free-Port)); Start-Sleep -Milliseconds 300
            Assert ((State).lhm.ContainsKey('/testcpu/0/load/0')) 'no reading of the CPU'
        }
    }

    'remote' {
        Load-Service
        Use-Hardware @(New-Cpu); Set-Static $S 'extPath' ''; Set-Static $S 'elevated' $true
        $silent = [AgentPanelTests.SilentServer]::new()
        [AgentPanelService.Share]::Setup('member', 'me', 'Me', '', "http://127.0.0.1:$($silent.Port)", '+', 8832, $dir, $dir)
        $port = Free-Port
        $S::Start($port); [AgentPanelService.Share]::Start()
        $url = "http://127.0.0.1:$port/"
        $client = [Net.Http.HttpClient]::new(); $client.Timeout = [TimeSpan]::FromSeconds(40)
        Test 'pairing with a hub that never answers does not hold up the panel' {
            $m = [Net.Http.HttpRequestMessage]::new('Post', "${url}api/share/join"); $m.Headers.Add('X-AgentPanel', '1'); $m.Content = [Net.Http.StringContent]::new('{"code":"ABCD2345"}')
            $pairing = $client.SendAsync($m); Start-Sleep -Milliseconds 700
            Assert ($silent.Count -ge 1) 'the test hub was not reached'
            $sw = [Diagnostics.Stopwatch]::StartNew()
            try { $null = Invoke-RestMethod "${url}api/state" -TimeoutSec 3 } catch { throw "no state for $([Math]::Round($sw.Elapsed.TotalSeconds, 1)) s while the pairing waited" }
            Assert (-not $pairing.IsCompleted) 'the pairing had ended before the check'
        }
        Test 'a stuck remote does not stop the readings of this computer' {
            $a = (State).t; Start-Sleep -Milliseconds 2200
            Assert ((State).t -gt $a) 'the state stood still'
        }
        Test 'sharing without token counting on any device leaves the state readable' {
            Call ([AgentPanelService.Usage]) 'BuildJson'; Start-Sleep -Milliseconds 1500
            Same (State).usage.ready $false 'usage.ready'
        }
        Test 'the settings page can read a configuration with comments' {
            $file = Join-Path $dir 'commented.json'
            Set-Content -LiteralPath $file -Value "{ // a comment`n `"language`": `"en`", /* another */ `"columns`": [ ], }" -Encoding utf8
            $S::SetPaths($file, $dir, (Join-Path $Root 'web'))
            $text = $client.GetStringAsync("${url}api/config").GetAwaiter().GetResult()
            try { $doc = [Text.Json.JsonDocument]::Parse($text) } catch { throw 'the page gets text its JSON.parse refuses: the settings window shows only an error' }
            Same $doc.RootElement.GetProperty('language').GetString() 'en' 'the language'
        }
    }

    'peer' {
        # what one device tells another about the age of its readings
        Load-Service
        $H = [AgentPanelService.Share]
        $H::Setup('hub', 'hub', 'Hub', '', '', '127.0.0.1', 8832, $dir, $dir)
        function Receive([string] $Age) {
            $doc = [Text.Json.JsonDocument]::Parse("{`"name`":`"Peer`",`"quota`":{},`"values`":{`"cpu.load`":38,`"disk.c.used`":40}$Age}")
            $null = Call $H 'Push' @('peer', $doc.RootElement)
            $sb = [Text.StringBuilder]::new('{"x":1'); $H::AppendState($sb)
            ("$sb}" | ConvertFrom-Json -AsHashtable).devices.peer
        }
        Test 'control: readings just made are shown as online' { $p = Receive ',"age":300'; Same $p.online 1 'online'; Same $p.v['cpu.load'] 38 'the CPU load' }
        Test 'control: a device that does not tell the age (an older version) counts as current' { Same (Receive '').online 1 'online' }
        Test 'a device whose readings stand still is not shown as online' { Same (Receive ',"age":20000').online 0 'online' }
        Test 'after a minute its old readings are gone, its used space stays' {
            $p = Receive ',"age":70000'
            Assert (-not $p.v.ContainsKey('cpu.load')) "the CPU load of 70 s ago is still given as $($p.v['cpu.load'])"
            Same $p.v['disk.c.used'] 40 'the used space'
        }
        Test 'a device sends the age of its readings along' {
            $own = [Collections.Generic.Dictionary[string, double]]::new(); $own['cpu.load'] = 38
            $H::SetOwn($own, [Collections.Generic.Dictionary[string, double]]::new()); Start-Sleep -Milliseconds 1500
            $port = Free-Port
            $listener = [Net.HttpListener]::new(); $listener.Prefixes.Add("http://127.0.0.1:$port/"); $listener.Start()
            Set-Static $H 'memberKey' 'k'
            $pending = $listener.GetContextAsync()
            $push = [Delegate]::CreateDelegate([Func[string, long, long]], $H.GetMethod('PushOnce', [Reflection.BindingFlags]'NonPublic,Static'))
            $sent = [Threading.Tasks.Task]::Run([Action][AgentPanelTests.Later]::Call($push, "http://127.0.0.1:$port", 0))
            $c = $pending.GetAwaiter().GetResult()
            $z = [IO.StreamReader]::new([IO.Compression.GZipStream]::new($c.Request.InputStream, [IO.Compression.CompressionMode]::Decompress))
            $body = $z.ReadToEnd() | ConvertFrom-Json -AsHashtable
            $c.Response.StatusCode = 500; $c.Response.Close(); try { $sent.Wait() } catch { }; $listener.Stop()
            Assert ($body.ContainsKey('age')) 'it sends old readings without a word about their age'
            Assert ($body.age -ge 1400 -and $body.age -lt 20000) "the age sent is $($body.age) ms"
        }
    }

    'hang' {
        Load-Service; Load-Renderer
        $cpu = New-Cpu
        Use-Hardware @($cpu); Set-Static $S 'extPath' ''; Set-Static $S 'elevated' $true
        [AgentPanelService.Share]::Setup('off', 'me', 'Me', '', '', '+', 8832, $dir, $dir)
        $port = Free-Port
        $S::Start($port)
        $url = "http://127.0.0.1:$port/"
        $layout = [AgentPanel.Layout]::Load((New-Config 'hang.json'))
        $feed = [AgentPanel.Feed]::new($url, [string[]]@()); $feed.Start()
        Start-Sleep -Milliseconds 2500
        Test 'control: fresh data carries no stale mark' {
            foreach ($p in 'hardware', 'agents', 'corner') { Same (Red-Pixels (Draw $layout $feed $p "$p-fresh")) 0 "red pixels on page $p" }
        }
        # from here on the sensor hangs, as a driver can; the web server goes on answering
        $cpu.Mode = 'hang'; Start-Sleep -Seconds 8
        Test 'control: the service still answers while its sensor hangs' { Assert ((Invoke-RestMethod "${url}api/state" -TimeoutSec 5).t -gt 0) 'no answer' }
        foreach ($p in 'hardware', 'agents', 'corner') {
            Test "values that no longer change are marked as stale (page $p)" {
                $n = Red-Pixels (Draw $layout $feed $p "$p-hung")
                Assert ($n -gt 20) "nothing on the page tells that its values are 7 s old ($n red pixels)"
            }
        }
        Test 'after a minute without new data the old values are gone' {
            $f = [AgentPanel.Feed].GetField('ForgetSeconds')
            Assert ($null -ne $f) 'the last values stay on the page for good'
            $f.SetValue($null, [double]6)
            foreach ($p in 'hardware', 'agents', 'corner') { $null = Draw $layout $feed $p "$p-forgotten" }
            Assert ($null -eq $feed.Shown.Get('lhm:/testcpu/0/load/0')) 'the old CPU load is still drawn'
        }
    }

    'down' {
        # the whole service gone: the picture a person sees
        Load-Service; Load-Renderer
        $port = Free-Port
        $listener = [Net.HttpListener]::new(); $listener.Prefixes.Add("http://127.0.0.1:$port/"); $listener.Start()
        $layout = [AgentPanel.Layout]::Load((New-Config 'down.json'))
        $feed = [AgentPanel.Feed]::new("http://127.0.0.1:$port/", [string[]]@())
        $pending = $listener.GetContextAsync()
        $poll = [Threading.Tasks.Task]::Run([Func[bool]]$feed.PollOnce)
        $c = $pending.GetAwaiter().GetResult()
        $body = [Text.Encoding]::UTF8.GetBytes('{"t":5,"elevated":true,"lhm":{"/testcpu/0/load/0":38,"/testcpu/0/temperature/0":60},"ext":{"1":81}}')
        $c.Response.OutputStream.Write($body, 0, $body.Length); $c.Response.Close(); $null = $poll.GetAwaiter().GetResult()
        $listener.Stop()
        Start-Sleep -Milliseconds 5500
        foreach ($p in 'hardware', 'agents', 'corner') {
            Test "a stopped service is told on the page ($p)" { Assert ((Red-Pixels (Draw $layout $feed $p "$p-down")) -gt 20) 'no mark on the page' }
        }
    }

    'usage' {
        Load-Service
        $U = [AgentPanelService.Usage]
        $codex = Join-Path $dir 'codex'; $claude = Join-Path $dir 'claude'; $data = Join-Path $dir 'data'
        $day = Get-Date
        $sessions = New-Item -ItemType Directory -Force -Path (Join-Path $codex ('{0:yyyy}\{0:MM}\{0:dd}' -f $day))
        $locked = New-Item -ItemType Directory -Force -Path (Join-Path $codex 'locked')
        New-Item -ItemType Directory -Force -Path $claude | Out-Null
        $now = [DateTimeOffset]::UtcNow
        $at = { param($t) $t.ToString('yyyy-MM-ddTHH:mm:ss.fffZ') }
        Set-Content -LiteralPath (Join-Path $sessions 'rollout-1.jsonl') -Value ('{"timestamp":"' + (& $at $now) + '","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":100,"cached_input_tokens":40,"output_tokens":20,"total_tokens":120}}}}')
        Set-Content -LiteralPath (Join-Path $claude 'a.jsonl') -Value ('{"type":"assistant","timestamp":"' + (& $at $now) + '","sessionId":"s","requestId":"r","message":{"id":"m","usage":{"input_tokens":5,"output_tokens":7}}}')
        $me = [Security.Principal.WindowsIdentity]::GetCurrent().Name
        & icacls $locked.FullName /deny "${me}:(OI)(CI)(RX)" | Out-Null
        try {
            $U::Start($data, $codex, $claude, '', '', '', 31)
            # until the first scan has ended: on a busy computer it takes longer than a few seconds
            foreach ($i in 1..150) { $j = $U::Json | ConvertFrom-Json; if ($j.ready) { break }; Start-Sleep -Milliseconds 200 }
            Test 'one unreadable log folder does not stop the counting' {
                Same $j.claude.d7 12 'the Claude total'; Same $j.codex.d7 120 'the Codex total'
                Assert $j.ready 'the totals are never declared ready'
            }
        } finally { & icacls $locked.FullName /remove:d $me | Out-Null }
        Test 'at midnight "today" starts again; the week still has yesterday' {
            $b = (Get-Static $U 'data').Buckets['codex']; $b.Clear()
            $midnight = [DateTimeOffset]::new([DateTime]::Today).ToUnixTimeSeconds()
            $b[[long][Math]::Floor($midnight / 600) - 1] = [long[]](50, 50, 0, 0)
            $b[[long][Math]::Floor($midnight / 600)] = [long[]](8, 8, 0, 0)
            $b[[long][Math]::Floor($now.AddDays(-7).ToUnixTimeSeconds() / 600) - 2] = [long[]](1000, 1000, 0, 0)
            Call $U 'Publish'; Call $U 'BuildJson'
            $j = $U::Json | ConvertFrom-Json
            Same $j.codex.today 8 'today'; Same $j.codex.d7 58 'the last 7 days'; Same $j.codex.d30 1058 'the last 30 days'
        }
        Test 'a weekly quota whose reset has passed counts as full, with its next reset ahead' {
            $r = [AgentPanelService.QuotaRecord]::new(); $r.At = $now.AddDays(-9).ToUnixTimeSeconds()
            $r.W['week'] = [double[]](0.9, $now.AddDays(-8).ToUnixTimeSeconds())
            $v = [AgentPanelService.Quota]::Values($r)
            Same $v['week.left'] 100 'left'
            Assert ($v['week.hours'] -gt 0 -and $v['week.hours'] -le 168) "the next reset is in $($v['week.hours']) h"
            Same $v['at'] $r.At 'the time of the record'
        }
        Test 'a quota record from the future is refused' {
            $r = [AgentPanelService.QuotaRecord]::new(); $r.At = $now.AddDays(1).ToUnixTimeSeconds(); $r.W['week'] = [double[]](0.1, $r.At)
            Assert (-not [AgentPanelService.Quota]::Offer('test', $r)) 'it was taken'
        }
        Test 'readings of a device that went away disappear after a minute' {
            $peer = [AgentPanelService.Share+Peer]::new(); $peer.Name = 'Server'; $peer.Seen = $now.AddMinutes(-2).ToUnixTimeMilliseconds()
            $peer.V['cpu.load'] = 77; $peer.V['disk.c.used'] = 40
            (Get-Static ([AgentPanelService.Share]) 'data').Peers['server'] = $peer
            Assert ($null -eq [AgentPanelService.Share]::Value('device:server/cpu.load')) 'its old CPU load is still given'
            Same ([AgentPanelService.Share]::Value('device:server/disk.c.used')) 40 'its used space'
        }
    }

    'draw' {
        Load-Renderer
        $layout = [AgentPanel.Layout]::Load((New-Config 'draw.json'))
        function Feed([string] $State) {
            $f = Join-Path $dir 'state.json'; Set-Content -LiteralPath $f -Value $State -Encoding utf8
            $x = [AgentPanel.Feed]::new('http://127.0.0.1:1', [string[]]@()); $x.LoadFile($f); $x
        }
        $soon = [DateTimeOffset]::UtcNow.AddDays(2).ToUnixTimeSeconds()
        Test 'a disabled reset notice removes the button and leaves the quota source intact' {
            $file = New-Config 'optional-notice.json'
            $draft = Get-Content $file -Raw | ConvertFrom-Json -AsHashtable
            $card = $draft.pages[1].agents[0]
            $card.reset_notice = @{handle='example';label='Test';enabled=$false}
            $draft | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $file
            $a = [AgentPanel.Layout]::Load($file).Pages[1].Agents[0]
            Assert ($null -eq $a.Notice -and $a.Left7 -eq 'ext:1') 'notice still active or quota lost'
            $card.reset_notice.enabled = $true
            $draft | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $file
            Same ([AgentPanel.Layout]::Load($file).Pages[1].Agents[0].Notice.Handle) 'example' 'notice restored'
        }
        Test 'the notice button is bounded and the post link expires independently of quota' {
            $p = [AgentPanel.PageDef]::new(); $p.Kind = 'agents'
            $a = [AgentPanel.AgentDef]::new()
            $a.Notice = [AgentPanel.ResetNotice]@{ Handle='example'; Label='Example'; High='ext:1'; Low='ext:2'; Posted='ext:3'; Deadline='ext:4'; Checked='ext:5'; Status='ext:6' }
            $p.Agents.Add($a)
            $now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
            $f = Feed ('{"t":1,"ext":{"1":1234567890,"2":123,"3":' + ($now-100) + ',"4":' + ($now+100) + ',"5":' + $now + ',"6":1}}')
            $panel = [AgentPanel.Panel]::new($layout,$f)
            $panel.GetType().GetField('st','Instance,NonPublic').SetValue($panel,$f.Shown)
            Same ($panel.NoticeUrl($p,60,192)) 'https://x.com/example/status/1234567890000000123' 'button'
            Assert (!$panel.NoticeUrl($p,60,150)) 'weekly bar is clickable'
            Assert (!$panel.NoticeUrl($p,100,192)) 'click beyond avatar'
            $a.Notice.Wide = $true
            Same ($panel.NoticeUrl($p,140,192)) 'https://x.com/example/status/1234567890000000123' 'wide button right edge'
            Assert (!$panel.NoticeUrl($p,145,192)) 'countdown itself is clickable'
            Assert (!$panel.NoticeUrl($p,110,165)) 'wide button extends into weekly bar'
            Same ($a.Notice.Read($f.Shown,$now+100).Item1) 'https://x.com/example' 'expired'
            $f.Shown.Ext['5'] = $now-10801
            Same ($panel.NoticeUrl($p,60,192)) 'https://x.com/example' 'stale'
            Assert (![AgentPanel.ResetNotice]::ValidHandle('other/path')) 'unsafe handle accepted'
        }
        Test 'control: a complete state draws every page' {
            foreach ($p in 'hardware', 'agents', 'corner') { $null = Draw $layout (Feed "{`"t`":1,`"elevated`":true,`"lhm`":{`"/testcpu/0/load/0`":38,`"/testcpu/0/temperature/0`":60},`"ext`":{`"0`":900,`"1`":81,`"2`":40,`"3`":$soon,`"5`":1.1,`"7`":65}}") $p "$p-full" }
        }
        Test 'an empty state draws every page' { foreach ($p in 'hardware', 'agents', 'corner') { $null = Draw $layout (Feed '{}') $p "$p-empty" } }
        Test 'text instead of numbers draws like missing values' {
            $a, $b = Within-Minute { (Draw $layout (Feed '{"elevated":true,"lhm":{"/testcpu/0/load/0":"busy"},"ext":{"5":"n/a","1":null,"3":true}}') 'agents' 'agents-text'),
                (Draw $layout (Feed '{"elevated":true}') 'agents' 'agents-none') }
            Assert ([Linq.Enumerable]::SequenceEqual([byte[]]$a.Bytes, [byte[]]$b.Bytes)) 'the pages differ'
        }
        foreach ($case in @('in milliseconds', "${soon}000"), @('far too large', '1e18'), @('negative', '-1e15')) {
            Test "a reset time $($case[0]) does not end the renderer" { $null = Draw $layout (Feed "{`"elevated`":true,`"ext`":{`"1`":81,`"3`":$($case[1])}}") 'agents' 'agents-reset' }
        }
        Test 'a reset time given from now is ahead' {
            $f = Feed '{"ext":{"3":3600,"5":3600},"quota":{"codex":{"week.reset":7200}},"from_now":["ext:3","quota:codex/week.reset"]}'
            $now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
            Assert ([Math]::Abs($f.Current.Get('ext:3') - $now - 3600) -lt 5) "ext:3 is $($f.Current.Get('ext:3'))"
            Assert ([Math]::Abs($f.Current.Get('quota:codex/week.reset') - $now - 7200) -lt 5) 'the Codex reset'
            Same $f.Current.Get('ext:5') 3600 'a value not listed'
        }
        Test 'the example shows a value for everything it names' {
            $file = Join-Path $Root 'config.example.json'; $text = Get-Content -LiteralPath $file -Raw
            $x = [AgentPanel.Feed]::new('http://127.0.0.1:1', [string[]]@()); $x.LoadFile((Join-Path $Root 'examples/demo_state.json'))
            $names = [regex]::Matches(($text -replace '(?m)^\s*//.*$', ''), '"((lhm|ext|device|quota):[^"]+)"') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
            Assert ($names.Count -gt 30) "only $($names.Count) sources found"
            $gone = @($names | Where-Object { $null -eq $x.Current.Get($_) })
            Same ($gone -join ', ') '' 'the sources without a value'
            $l = [AgentPanel.Layout]::Load($file)
            Same (@($l.Pages | ForEach-Object Kind) -join ',') 'agents,columns,corners' 'its pages'
            $p = @($l.Pages)[0]
            $missing = @($p.Agents | Where-Object { -not $x.Current.UsageRate.ContainsKey($_.ChartUsage) -or -not $x.Series.ContainsKey($_.ChartSeries) })
            Same $missing.Count 0 'the agents without a chart'
            foreach ($page in 'agents', 'hardware', 'wallpaper') { $null = Draw $l $x $page "example-$page" }
        }
        Test 'the first layout has cards for the desktop' {
            foreach ($name in 'config.starter.json', 'config.example.json') {
                $cards = [AgentPanel.Layout]::Load((Join-Path $Root $name)).Desktop.Cards.Count
                Assert ($cards -gt 0) "$name has none: choosing a screen under Display mode, Desktop cards, shows nothing"
            }
        }
        Test 'too many decimals in the configuration do not end the renderer' {
            $l = [AgentPanel.Layout]::Load((New-Config 'decimals.json' '40'))
            $null = Draw $l (Feed '{"elevated":true,"ext":{"5":1.1}}') 'hardware' 'hardware-decimals'
        }
    }

    'gaps' {
        # numbers from this computer's own sources: old, wrong, half written, from another window
        Load-Service
        $U = [AgentPanelService.Usage]; $Q = [AgentPanelService.Quota]; $H = [AgentPanelService.Share]
        $H::Setup('off', 'me', 'Me', '', '', '+', 8832, $dir, $dir)
        $now = [DateTimeOffset]::UtcNow
        $cpu = New-Cpu; $gpu = New-Gpu
        Use-Hardware @($cpu, $gpu)
        $hive = [AgentPanelTests.Hive]::Open((Join-Path $dir 'test.hiv')); $key = $hive.CreateSubKey('VSB')
        Set-Static $S 'extRoot' $hive; Set-Static $S 'extPath' 'VSB'

        Test 'a stopped source takes its first and its last value with it' {
            foreach ($i in 10, 11, 12) { $key.SetValue("ValueRaw$i", "$i") }
            $S::SetStale('10-12=1e9;'); Sample   # longer than any computer has been on
            Same (@((State).ext.Keys) -join ',') '' 'the values shown before the source was seen to write'
            foreach ($i in 12, 10) {
                $S::SetStale('10-12=600;'); Sample; $key.SetValue("ValueRaw$i", "$($i + 0.5)"); Sample
                Same (State).ext.Count 3 "the values shown after $i has changed"
            }
        }
        Test 'an infinite sensor value does not spoil the whole state' {
            $gpu.Value = [float]::PositiveInfinity; Sample
            Assert (-not (State).lhm.ContainsKey('/gpu-nvidia/0/load/0')) 'it is in the state'
            $gpu.Value = 10
        }
        Test 'a power of 0 W, as without the driver, is no reading' {
            $cpu.Power = [float]65; Set-Static $S 'samples' 0; Sample
            Same (State).devices.me.v['cpu.power'] 65 'control: the power'
            $cpu.Power = [float]0; Sample
            Assert (-not (State).devices.me.v.ContainsKey('cpu.power')) 'it is shown as 0 W'
        }
        Test 'a failing sensor is not recorded in the chart' {
            Assert ($null -ne (Call $S 'LhmValue' @('/gpu-nvidia/0/load/0'))) 'control: it has a value'
            $gpu.Mode = 'throw'; Sample
            Assert ($null -eq (Call $S 'LhmValue' @('/gpu-nvidia/0/load/0'))) 'its last value goes on being recorded'
            $gpu.Mode = 'ok'; Sample
        }

        # --- token counting: one file at a time, with what the program would find in it
        $at = { param($t) $t.ToString('yyyy-MM-ddTHH:mm:ss.fffZ') }
        function Total([string] $Provider) {   # total, input, output, cache read, over all time
            $sum = [long[]]::new(4)
            foreach ($a in (Get-Static $U 'data').Buckets[$Provider].Values) { foreach ($i in 0..3) { $sum[$i] += $a[$i] } }
            $sum -join ','
        }
        function Scan([string] $File, [bool] $Codex) { $null = Call $U 'ScanFile' @($File, $Codex) }
        function Codex-Line([long] $In, [long] $Cached, [long] $Out, [string] $More = '') {
            '{"timestamp":"' + (& $at $now) + '","payload":{"type":"token_count"' + $More + ',"info":{"total_token_usage":{"input_tokens":' + $In + ',"cached_input_tokens":' + $Cached + ',"output_tokens":' + $Out + ',"total_tokens":' + ($In + $Out) + '}}}}'
        }
        function Claude-Line([string] $Id, [int] $In, [int] $Create, [int] $Read, [int] $Out, [string] $Session = 's') {
            '{"type":"assistant","timestamp":"' + (& $at $now) + '","sessionId":"' + $Session + '","requestId":"r' + $Id + '","message":{"id":"m' + $Id + '","usage":{"input_tokens":' + $In + ',"cache_creation_input_tokens":' + $Create + ',"cache_read_input_tokens":' + $Read + ',"output_tokens":' + $Out + '}}}'
        }
        $n = "`n"
        Test 'Codex: the running total of a session is counted once, a new session in the file from zero' {
            $f = Join-Path $dir 'c1.jsonl'
            [IO.File]::WriteAllText($f, (Codex-Line 100 40 20) + $n + (Codex-Line 100 40 20) + $n + (Codex-Line 150 60 30) + $n + (Codex-Line 10 4 5) + $n)
            Scan $f $true
            Same (Total 'codex') '195,96,35,64' 'total, input, output, cache read'
        }
        Test 'Claude: a message written in several lines is counted once, with its last numbers' {
            $f = Join-Path $dir 'k1.jsonl'
            [IO.File]::WriteAllText($f, (Claude-Line 1 10 3 100 1) + $n + (Claude-Line 1 10 3 100 1) + $n + (Claude-Line 1 10 3 100 50) + $n + (Claude-Line 2 1 0 0 1) + $n)
            Scan $f $false
            Same (Total 'claude') '165,14,51,100' 'total, input with cache creation, output, cache read'
        }
        Test 'Claude: a second login has a row of its own' {
            (Get-Static $U 'data').Buckets['work'] = [Collections.Generic.Dictionary[long, long[]]]::new()
            (Get-Static $U 'sessionProvider')['w'] = 'work'
            $f = Join-Path $dir 'k2.jsonl'; [IO.File]::WriteAllText($f, (Claude-Line 3 7 0 0 2 'w') + $n); Scan $f $false
            Same (Total 'work') '9,7,2,0' 'the row of the login'; Same (Total 'claude') '174,21,53,100' 'Claude altogether'
        }
        Test 'a line still being written is counted when it is whole' {
            $f = Join-Path $dir 'k3.jsonl'; $line = Claude-Line 4 1000 0 0 0
            [IO.File]::WriteAllText($f, (Claude-Line 5 1 0 0 0) + $n + $line.Substring(0, 60)); Scan $f $false
            [IO.File]::AppendAllText($f, $line.Substring(60) + $n); Scan $f $false; Scan $f $false
            Same (Total 'claude') '1175,1022,53,100' 'Claude altogether'
        }
        Test 'a log that was written anew is read from its start' {
            $f = Join-Path $dir 'k4.jsonl'; [IO.File]::WriteAllText($f, (Claude-Line 6 1 0 0 0) + $n + (Claude-Line 7 1 0 0 0) + $n); Scan $f $false
            [IO.File]::WriteAllText($f, (Claude-Line 8 5000 0 0 0) + $n); Scan $f $false
            Same (Total 'claude') '6177,6024,53,100' 'Claude altogether'
        }
        Test 'Antigravity: only the new steps of a conversation are counted' {
            $f = Join-Path $dir 'a.db'; $t = $now.ToUnixTimeSeconds()
            [AgentPanelTests.Conversation]::Add($f, 1, $t, 10, 5, 100); [AgentPanelTests.Conversation]::Add($f, 2, $t, 1, 1, 0)
            $null = Call $U 'ScanAntigravity' @([string]$f, [long]1)
            Same (Total 'antigravity') '117,11,6,100' 'total, input, output, cache read'
            [AgentPanelTests.Conversation]::Add($f, 3, $t, 0, 1000, 0)
            $null = Call $U 'ScanAntigravity' @([string]$f, [long]2)
            Same (Total 'antigravity') '1117,11,1006,100' 'after one more step'
        }
        Test 'the last 7 and 30 days end where they should, the chart ends with these ten minutes' {
            $b = (Get-Static $U 'data').Buckets['codex']; $b.Clear()
            $k = [long][Math]::Floor([DateTimeOffset]::UtcNow.ToUnixTimeSeconds() / 600)
            foreach ($x in @(($k - 143), 1), @(($k - 144), 2), @(($k - 7 * 144 + 1), 10), @(($k - 7 * 144 - 1), 100), @(($k - 30 * 144 + 1), 1000), @(($k - 30 * 144 - 1), 10000), @($k, 7)) { $b[[long]$x[0]] = [long[]]($x[1], 0, 0, 0) }
            Call $U 'Publish'; Call $U 'BuildJson'; $j = ($U::Json | ConvertFrom-Json).codex
            $k2 = [long][Math]::Floor([DateTimeOffset]::UtcNow.ToUnixTimeSeconds() / 600)
            if ($k2 -ne $k) { return }   # ten minutes ended in between: the next run tells
            Same $j.d7 20 'the last 7 days'; Same $j.d30 1120 'the last 30 days'
            Same $j.rate24h.Count 144 'the points of the chart'; Same $j.rate24h[143] 7 'its last point'; Same $j.rate24h[0] 1 'its first point'
        }

        # --- quota
        function Limits([string] $Primary, [string] $Secondary, [string] $Id = 'codex') { ',"rate_limits":{"limit_id":"' + $Id + '","primary":' + $Primary + ',"secondary":' + $Secondary + '}' }
        function Window([int] $Minutes, [double] $Used) { '{"window_minutes":' + $Minutes + ',"used_percent":' + $Used + ',"resets_at":' + $now.AddHours(2).ToUnixTimeSeconds() + '}' }
        function Offer-Line([string] $Name, $When, [string] $More) {
            $f = Join-Path $dir $Name; [IO.File]::WriteAllText($f, '{"timestamp":"' + (& $at $When) + '","payload":{"type":"token_count"' + $More + '}}' + $n); Scan $f $true
            $Q::All()['codex']
        }
        Test 'Codex quota: the two windows are told apart by their length, whichever comes first' {
            $r = Offer-Line 'q1.jsonl' $now.AddMinutes(-10) (Limits (Window 300 25) (Window 10080 60))
            Same $r.W['five'][0] 0.25 'used of the 5-hour window'; Same $r.W['week'][0] 0.6 'used of the week'
            $r = Offer-Line 'q2.jsonl' $now.AddMinutes(-9) (Limits (Window 10080 61) 'null')
            Same $r.W['week'][0] 0.61 'used of the week, alone'; Assert (-not $r.W.ContainsKey('five')) 'a 5-hour window that is not there'
        }
        Test 'Codex quota: an older line, another limit and a wrong clock change nothing' {
            $r = Offer-Line 'q3.jsonl' $now.AddMinutes(-30) (Limits (Window 10080 5) 'null'); Same $r.W['week'][0] 0.61 'after an older line'
            Same (Get-Static $U 'data').CodexQuota.W['week'][0] 0.61 'what is kept for the next start, after an older line'
            $r = Offer-Line 'q4.jsonl' $now.AddMinutes(-5) (Limits (Window 10080 6) 'null' 'codex_other'); Same $r.W['week'][0] 0.61 'after another limit'
            $null = Offer-Line 'q5.jsonl' $now.AddHours(5) (Limits (Window 10080 7) 'null')
            $r = Offer-Line 'q6.jsonl' $now.AddMinutes(-1) (Limits (Window 10080 62) 'null'); Same $r.W['week'][0] 0.62 'the newest one, after a line from the future'
            Same (Get-Static $U 'data').CodexQuota.W['week'][0] 0.62 'what is kept for the next start'
        }
        function Record([DateTimeOffset] $When, [string] $Window, [double] $Used, [DateTimeOffset] $Reset) {
            $r = [AgentPanelService.QuotaRecord]::new(); $r.At = $When.ToUnixTimeSeconds(); $r.W[$Window] = [double[]]($Used, $Reset.ToUnixTimeSeconds()); $r
        }
        Test 'what is left, and the time left, of a running window' {
            $v = $Q::Values((Record $now 'five' 0.3 ([DateTimeOffset]::UtcNow.AddMinutes(150))))
            Same ([Math]::Round($v['five.left'], 3)) 70 'left'; Assert ([Math]::Abs($v['five.time'] - 50) -lt 0.5) "time left: $($v['five.time']) %"
            Assert ([Math]::Abs($v['five.hours'] - 2.5) -lt 0.02) "hours: $($v['five.hours'])"
        }
        Test 'after a reset the window is full' { Same $Q::Values((Record $now.AddHours(-7) 'five' 0.9 $now.AddHours(-6)))['five.left'] 100 'left' }
        Test 'more than all used is nothing left, not less than nothing' { Same $Q::Values((Record $now 'week' 1.04 $now.AddDays(2)))['week.left'] 0 'left' }
        Test 'of two records the newer one stays, in either order' {
            foreach ($first in 1, 2) {
                $a = Record $now.AddMinutes(-$first) "week" (0.1 * $first) $now.AddDays(1); $b = Record $now.AddMinutes($first - 3) 'week' (0.1 * (3 - $first)) $now.AddDays(1)
                $null = $Q::Offer("order$first", $a); $null = $Q::Offer("order$first", $b)
                Same ([Math]::Round($Q::All()["order$first"].W['week'][0], 3)) 0.1 "used, order $first"
            }
        }
        Test 'a second account has a quota of its own' {
            (Get-Static $H 'accounts')['codex'] = 'work'; (Get-Static $H 'accounts')['claude'] = 'main'
            try { Same $H::Key('codex') 'codex.work' 'the key of the account'; Same $H::Key('claude') 'claude' 'the key of the main one' } finally { (Get-Static $H 'accounts').Clear() }
        }

        # --- the 24-hour chart
        Test 'the recorded minutes stand at their time after a restart' {
            $M = [AgentPanelService.Series]
            $min = [long][Math]::Floor([DateTimeOffset]::UtcNow.ToUnixTimeSeconds() / 60)
            [IO.File]::WriteAllText((Join-Path $dir 'series.json'), "{`"step`":60,`"end`":$(($min - 3) * 60),`"data`":{`"ext:1`":[1,2,3]}}")
            $M::Start($dir, 'ext:1')
            $last = Get-Static $M 'lastMinute'; $late = $last - $min   # a minute may have ended in between
            $v = (Get-Static $M 'data')['ext:1']
            Same (@($v[(1439 - 5 - $late)..(1439 - 3 - $late)]) -join ',') '1,2,3' 'three minutes, the last of them three minutes ago'
            Assert ($null -eq $v[1439] -and $null -eq $v[1438 - $late]) 'the minutes without a service are filled'
            # five minutes later
            Set-Static $M 'lastMinute' ([long]($last - 5))
            $e = [Collections.Generic.Dictionary[string, double]]::new(); $e['1'] = 9
            $moved = [long][Math]::Floor([DateTimeOffset]::UtcNow.ToUnixTimeSeconds() / 60) - $last + 5
            $M::Offer([Func[string, Nullable[double]]] { param($id) $null }, $e)
            $moved2 = (Get-Static $M 'lastMinute') - $last + 5
            $v = (Get-Static $M 'data')['ext:1']
            Same $v[1439] 9 'this minute'; Same (@($v[(1439 - 3 - $late - $moved2)..(1439 - 1)] | Where-Object { $null -ne $_ }) -join ',') '3' 'the old points between the gap'
            Same $v[1439 - 3 - $late - $moved2] 3 'the last old minute, moved by the time that passed'
        }
    }

    'gapshare' {
        # two devices: who gets in, and whose numbers go where
        Load-Service
        $H = [AgentPanelService.Share]; $U = [AgentPanelService.Usage]
        Set-Static $S 'elevated' $true
        $port = Free-Port
        $H::Setup('hub', 'hub', 'Hub', '', '', '127.0.0.1', $port, $dir, $dir); $H::Start()
        $client = [Net.Http.HttpClient]::new(); $client.Timeout = [TimeSpan]::FromSeconds(20)
        Test 'a pairing code lets one device in, once' {
            $code = New-Code; $r = Pair $code
            Same $r.code 200 'the answer to the right code'; $script:laptop = $r.body.key
            Same (Pair $code 'other').code 403 'the answer to the same code again'
        }
        Test 'five wrong codes end the pairing' {
            $code = New-Code; foreach ($i in 1..5) { Same (Pair 'WRONG234').code 403 'the answer to a wrong code' }
            Same (Pair $code 'other').code 403 'the answer to the right code after five wrong ones'
        }
        Test 'a pairing code is worth nothing after its time' {
            $code = New-Code; Set-Static $H 'codeUntil' ([DateTime]::UtcNow.AddSeconds(-1)); Same (Pair $code 'other').code 403 'the answer'
        }
        Test 'no device can take the name of the hub' { Same (Pair (New-Code) 'hub').code 403 'the answer' }
        Test 'only a paired device with its own key gets in' {
            Same (Push).code 200 'control: the paired device'; Same (Push -Key 'x').code 401 'the answer to a wrong key'
            Same (Push -Key '').code 401 'the answer without a key'; Same (Push -Device 'stranger').code 401 'the answer to an unknown device'
        }
        Test 'a number too large for a computer does not spoil the state' {
            $soon = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
            $null = Send 'push' "{`"v`":1,`"name`":`"Laptop`",`"quota`":{`"claude`":{`"at`":$soon,`"from`":`"laptop`",`"w`":{`"week`":[0.5,1e999]}}},`"values`":{`"cpu.load`":1e999,`"gpu.load`":5}}" 'laptop' $laptop
            $sb = [Text.StringBuilder]::new('{"x":1'); $H::AppendState($sb)
            try { [Text.Json.JsonDocument]::Parse("$sb}").Dispose() } catch { throw 'the state is not valid JSON: every page loses all its values' }
            Same ("$sb}" | ConvertFrom-Json -AsHashtable).devices.laptop.v['gpu.load'] 5 'the value beside it'
        }

        # token usage: buckets of ten minutes, sent whole once and then only from the oldest changed one
        $k = [long][Math]::Floor([DateTimeOffset]::UtcNow.ToUnixTimeSeconds() / 600)
        function Usage-Part([long] $Rev, [long] $From, [string] $Rows, [string] $Epoch = 'e1') { ",`"usage`":{`"epoch`":`"$Epoch`",`"rev`":$Rev,`"from`":$From,`"b`":{`"codex`":[$Rows]}}" }
        Test 'a part of the usage is refused while the rest is missing' {
            $r = Push (Usage-Part 2 $k "[$k,5,1,1,3]")
            Assert $r.body.ContainsKey('usage_need') 'the hub took it for the whole'
        }
        Test 'a partial update keeps the older buckets and replaces the newer ones' {
            $null = Push (Usage-Part 1 0 "[$($k - 50),100,60,30,10],[$k,5,1,1,3]")
            $r = Push (Usage-Part 2 $k "[$k,7,2,2,3]"); Same $r.body.usage_ack 2 'the revision the hub holds'
            $b = $H::OtherUsage()[0]['codex']
            Same ($b[$k - 50] -join ',') '100,60,30,10' 'the older bucket'; Same ($b[$k] -join ',') '7,2,2,3' 'the newer bucket'
        }
        Test 'the hub counts the tokens of all devices, all four numbers of them' {
            (Get-Static $U 'data').Buckets['codex'][$k] = [long[]](1000, 500, 300, 200); Call $U 'Publish'; $U::Rebuild()
            $j = ($U::Json | ConvertFrom-Json).codex
            Same $j.d7 1107 'the last 7 days'
            $today = [DateTimeOffset]::new([DateTime]::Today).ToUnixTimeSeconds() / 600
            if ($k - 50 -lt $today) { Same "$($j.today),$($j.today_in),$($j.today_out),$($j.today_cache)" '1007,502,302,203' 'today, in, out, cache' }
            else { Same "$($j.today),$($j.today_in),$($j.today_out),$($j.today_cache)" '1107,562,332,213' 'today, in, out, cache' }
        }
        Test 'a device does not get its own tokens back as those of others' {
            $r = Push ',"have":""'
            Same (@($r.body.usage.b.codex | ForEach-Object { $_[1] }) -join ',') '1000' 'the totals of the others'
        }
        Test 'the hub tells the age of its own readings' {
            Set-Static $H 'ownAt' ([Environment]::TickCount64 - 40000); $r = Push
            Assert ($r.body.devices.hub.age -ge 40000) "an age of $($r.body.devices.hub.age) ms for readings 40 s old"
        }
        Test 'a removed device does not get in any more' {
            $null = $H::Change('/api/share/remove', '{"id":"laptop"}'); Same (Push).code 401 'the answer'
        }

        # the other side: this device as a member, the test as its hub
        $hubPort = Free-Port
        $listener = [Net.HttpListener]::new(); $listener.Prefixes.Add("http://127.0.0.1:$hubPort/"); $listener.Start()
        Set-Static $H 'memberKey' 'k'; Set-Static $H 'Id' 'me'
        $push = [Delegate]::CreateDelegate([Func[string, long, long]], $H.GetMethod('PushOnce', [Reflection.BindingFlags]'NonPublic,Static'))
        function Answer([string] $Reply, [long] $Acked) {
            $pending = $listener.GetContextAsync()
            $sent = [Threading.Tasks.Task[long]]::Run([AgentPanelTests.Later]::Result($push, "http://127.0.0.1:$hubPort", $Acked))
            $c = $pending.GetAwaiter().GetResult(); $b = [byte[]](Pack $Reply)
            $c.Response.ContentLength64 = $b.Length; $c.Response.OutputStream.Write($b, 0, $b.Length); $c.Response.Close()
            $sent.GetAwaiter().GetResult()
        }
        Test 'a member keeps the age of what the hub tells it, and leaves itself out' {
            $null = Answer '{"v":1,"quota":{},"devices":{"pc":{"name":"PC","age":30000,"values":{"cpu.load":1}},"nas":{"name":"NAS","age":0,"values":{"cpu.load":2}},"me":{"name":"Me","age":0,"values":{"cpu.load":3}}}}' 0
            Same (@((Get-Static $H 'data').Peers.Keys | Sort-Object) -join ',') 'nas,pc' 'the other devices'
            $sb = [Text.StringBuilder]::new('{"x":1'); $H::AppendState($sb); $d = ("$sb}" | ConvertFrom-Json -AsHashtable).devices
            Same $d.pc.online 0 'online, for readings of 30 s ago'; Same $d.nas.online 1 'online, for new readings'
        }
        Test 'a hub that lost its data is sent everything again' {
            Same (Answer '{"v":1,"quota":{},"devices":{},"usage_need":true}' 5) 0 'the revision the hub is thought to hold'
            Same (Answer '{"v":1,"quota":{},"devices":{},"usage_ack":7}' 5) 7 'control: after an acknowledgement'
        }
        $listener.Stop()
    }

    'gapweb' {
        # who may read and change what, over http
        Load-Service
        Use-Hardware @(New-Cpu); Set-Static $S 'extPath' ''; Set-Static $S 'elevated' $true
        [AgentPanelService.Share]::Setup('off', 'me', 'Me', '', '', '+', 8832, $dir, $dir)
        $file = Join-Path $dir 'config.json'; [IO.File]::WriteAllText($file, '{"language":"en","columns":[]}')
        $S::SetPaths($file, $dir, (Join-Path $Root 'web'))
        $port = Free-Port; $S::Start($port)
        $client = [Net.Http.HttpClient]::new(); $client.Timeout = [TimeSpan]::FromSeconds(8)
        function Ask([string] $Method, [string] $Url, [hashtable] $Headers = @{}, [string] $Body) {
            $m = [Net.Http.HttpRequestMessage]::new($Method, $Url); foreach ($h in $Headers.Keys) { $null = $m.Headers.TryAddWithoutValidation($h, [string]$Headers[$h]) }
            if ($Body) { $m.Content = [Net.Http.StringContent]::new($Body) }
            try { [int]$client.SendAsync($m).GetAwaiter().GetResult().StatusCode } catch { 'no answer' }
        }
        $save = "http://127.0.0.1:$port/api/config"
        Test 'a website or a request without the header cannot save a configuration' {
            Same (Ask 'Post' $save @{ 'X-AgentPanel' = '1'; Origin = 'https://example.org' } '{"language":"zh-CN"}') 403 'the answer to a website'
            Same (Ask 'Post' $save @{} '{"language":"zh-CN"}') 403 'the answer without the header'
            Same ([IO.File]::ReadAllText($file)) '{"language":"en","columns":[]}' 'the configuration'
        }
        Test 'a broken configuration is refused, the good one stays' {
            Same (Ask 'Post' $save @{ 'X-AgentPanel' = '1' } '{"language":') 400 'the answer'
            Same ([IO.File]::ReadAllText($file)) '{"language":"en","columns":[]}' 'the configuration'
        }
        Test 'the configuration before the last change is kept' {
            Same (Ask 'Post' $save @{ 'X-AgentPanel' = '1'; Origin = "http://127.0.0.1:$port" } '{"language":"zh-CN"}') 200 'the answer to the settings page'
            Same ([IO.File]::ReadAllText($file)) '{"language":"zh-CN"}' 'the configuration'; Same ([IO.File]::ReadAllText("$file.bak")) '{"language":"en","columns":[]}' 'the copy'
        }

        $mine = @{ 'X-AgentPanel' = '1'; Origin = "http://127.0.0.1:$port" }
        Test 'a posted configuration cannot say where the service loads its programs from' {
            $own = '{"language":"en","paths":{"lhm":"C:/own","build":"C:/own-build"}}'
            foreach ($case in '"paths":{"lhm":"C:/other"}', '"Paths":{"LHM":"C:/other"}', '"paths":{"lhm":"C:/own"},"PATHS":{"lhm":"C:/other"}', '"record":[]') {
                [IO.File]::WriteAllText($file, $own); Same (Ask 'Post' $save $mine "{$case,`"language`":`"zh-CN`"}") 200 "the answer to $case"
                $c = Get-PanelConfig $file; Same "$($c.paths.lhm) $($c.paths.build)" 'C:\own C:\own-build' "the folders after $case"; Same $c.language 'zh-CN' 'control: the setting beside it'
            }
            [IO.File]::WriteAllText($file, '{"language":"en"}'); Same (Ask 'Post' $save $mine '{"paths":{"lhm":"C:/other"},"language":"zh-CN"}') 200 'the answer when the file names no folder'
            Assert (-not ([IO.File]::ReadAllText($file) -match 'other')) 'the folder was taken'; Same (Get-PanelConfig $file).language 'zh-CN' 'control: the setting beside it'
            [IO.File]::WriteAllText($file, '{"language":"zh-CN"}')
        }
        Test 'a website that lets its own name point to this computer reads nothing' {
            foreach ($u in '/api/remote', '/api/state', '/api/config', '/settings', '/m/api/state') {
                foreach ($name in "evil.example:$port", 'evil.example', '127.0.0.1.evil.example', "127.0.0.1:$($port + 1)") { Same (Ask 'Get' "http://127.0.0.1:$port$u" @{ Host = $name }) 403 "$u asked for as $name" }
                foreach ($name in "127.0.0.1:$port", "localhost:$port", "LocalHost:$port") { Same (Ask 'Get' "http://127.0.0.1:$port$u" @{ Host = $name }) 200 "control: $u asked for as $name" }
            }
        }
        Test 'the firewall is not opened for a port the phone page does not have' {
            # the order in the source: the real netsh must not run in a test, and the listener needs administrator rights
            $text = [IO.File]::ReadAllText((Join-Path $Root 'src/AgentPanelService.cs')); $from = $text.IndexOf('static byte[] SetRemote'); $starts = $text.IndexOf('StartRemote(port', $from); $opens = $text.IndexOf('firewall add rule', $from)
            Assert ($from -gt 0 -and $starts -gt $from -and $opens -gt $starts) "the rule is asked for before the page has its port"
        }
        Test 'two changes of the configuration wait for each other' {
            $lock = Get-Static $S 'changeLock'; $m = [Net.Http.HttpRequestMessage]::new('Post', $save); $m.Headers.Add('X-AgentPanel', '1'); $m.Content = [Net.Http.StringContent]::new('{"language":"zh-CN","second":1}')
            [Threading.Monitor]::Enter($lock)   # the first change is still at work
            try { $second = $client.SendAsync($m); $early = $second.Wait(1500); Same ([IO.File]::ReadAllText($file)) '{"language":"zh-CN"}' 'the configuration during the first change' } finally { [Threading.Monitor]::Exit($lock) }
            Assert (-not $early) 'the second change did not wait'; Same ([int]$second.GetAwaiter().GetResult().StatusCode) 200 'the answer afterwards'
            Same ([IO.File]::ReadAllText($file)) '{"language":"zh-CN","second":1}' 'the configuration afterwards'; [IO.File]::WriteAllText($file, '{"language":"zh-CN"}')
        }

        Test 'a request that is far too large changes nothing' {
            Same (Ask 'Post' $save @{ 'X-AgentPanel' = '1' } ('{"language":"en"' + ' ' * 2100000 + '}')) 400 'the answer'; Same ([IO.File]::ReadAllText($file)) '{"language":"zh-CN"}' 'the configuration'
        }
        function Phone-Layout([string] $Pages) { Set-Static $S 'remotePages' $Pages; Set-Static $S 'layoutJson' $null; [Text.Encoding]::UTF8.GetString([byte[]](Call $S 'LayoutJson')) | ConvertFrom-Json -AsHashtable }
        Test 'the phone gets its pages and nothing else of the configuration' {
            [IO.File]::WriteAllText($file, '{"language":"en","columns":[],"share":{"hub":"http://192.0.2.1"},"remote":{"enabled":true},"paths":{},"pages":[{"id":"a"},{"id":"b","enabled":false},{"id":"c"}]}')
            $l = Phone-Layout ''; Same (@($l.Keys | Sort-Object) -join ',') 'columns,language,pages' 'what is sent'; Same (@($l.pages.id) -join ',') 'a,c' 'the pages: one is switched off'
            Same (@((Phone-Layout 'c, b').pages.id) -join ',') 'c' 'the pages chosen for the phone, one of them switched off'
        }

        # the phone listener's own handler, behind a listener of the test: the real one needs administrator rights
        $phone = Free-Port
        $listener = [Net.HttpListener]::new(); $listener.Prefixes.Add("http://127.0.0.1:$phone/"); $listener.Start()
        [AgentPanelTests.Later]::Serve($listener, $S.GetMethod('HandleRemote', [Reflection.BindingFlags]'NonPublic,Static'))
        $p = "http://127.0.0.1:$phone"
        Test 'the phone page gives its data only with the key' {
            Set-Static $S 'remoteKey' 'a-key-of-the-test-0123'
            Same (Ask 'Get' "$p/m") 200 'control: the page itself'
            foreach ($u in 'state', 'layout', 'series') {
                Same (Ask 'Get' "$p/m/api/$u") 401 "$u without a key"; Same (Ask 'Get' "$p/m/api/$u" @{ 'X-AgentPanel-Key' = 'a-key-of-the-test-0124' }) 401 "$u with a wrong key"
                Same (Ask 'Get' "$p/m/api/$u" @{ 'X-AgentPanel-Key' = 'a-key-of-the-test-0123' }) 200 "control: $u with the key"
            }
        }
        Test 'without a key of its own the phone page gives nothing' { Set-Static $S 'remoteKey' ''; Same (Ask 'Get' "$p/m/api/state") 401 'the answer' }
        Test 'the phone listener has nothing of the computer''s own pages, and takes no change' {
            Set-Static $S 'remoteKey' 'a-key-of-the-test-0123'; $k = @{ 'X-AgentPanel-Key' = 'a-key-of-the-test-0123'; 'X-AgentPanel' = '1' }
            foreach ($u in '/settings', '/api/config', '/api/remote', '/api/state') { Same (Ask 'Get' "$p$u" $k) 404 $u }
            Same (Ask 'Post' "$p/api/config" $k '{}') 405 'a change'
        }
        $listener.Stop()
        Test 'the pages still get their data after many requests, failed ones among them' {
            foreach ($i in 1..40) { Same (Ask 'Get' "http://127.0.0.1:$port/api/state") 200 "the answer to request $i" }
            [IO.File]::Move($file, "$file.away")   # without its file a request for the configuration breaks off
            try { foreach ($i in 1..20) { Same (Ask 'Get' $save) 'no answer' "control: request $i for a missing file" } } finally { [IO.File]::Move("$file.away", $file) }
            foreach ($i in 41..60) { Same (Ask 'Get' "http://127.0.0.1:$port/api/state") 200 "the answer after the failed ones, to request $i" }
        }
    }

    'gapdraw' {
        # the right number in the right place
        Load-Renderer
        $text = '{ "language": "en", "columns": [ { "type": "device", "title": "CPU", "load": "ext:20", "temperature": "ext:21", "power": "ext:7", "rows": [ { "label": "Row", "source": "ext:5" } ], "fans": [ { "label": "Fan", "source": "ext:30" } ] } ],
            "pages": [ { "id": "hardware", "layout": "columns" }, { "id": "agents", "layout": "agents", "agents": [ { "name": "A", "left7": "ext:1", "left5": "ext:9", "chart": { "series": "ext:1" } } ], "devices": [] } ] }'
        $file = Join-Path $dir 'gapdraw.json'; Set-Content -LiteralPath $file -Value $text -Encoding utf8
        $layout = [AgentPanel.Layout]::Load($file)
        $f = Join-Path $dir 'state.json'
        function Feed([string] $Ext, [string] $More = '') {
            Set-Content -LiteralPath $f -Value "{`"elevated`":true,`"ext`":{$Ext}$More}" -Encoding utf8
            $x = [AgentPanel.Feed]::new('http://127.0.0.1:1', [string[]]@()); $x.LoadFile($f); $x
        }
        function Differ($A, $B, [int] $X0 = 0, [int] $Y0 = 0, [int] $X1 = 0, [int] $Y1 = 0) {   # pixels that differ inside a part of the page
            if (-not $X1) { $X1 = $A.Width; $Y1 = $A.Height }
            $pa = $A.Pixels; $pb = $B.Pixels; $n = 0
            for ($y = $Y0; $y -lt $Y1; $y++) { for ($x = $X0; $x -lt $X1; $x++) { $i = $y * $A.Width + $x; if ($pa[$i] -ne $pb[$i]) { $n++ } } }
            $n
        }
        Test 'token counts are written with the right letter' {
            $type = [AgentPanel.Program].Assembly.GetTypes() | Where-Object { $_.GetMethod('Tok', [Reflection.BindingFlags]'NonPublic,Static') } | Select-Object -First 1
            Same (@(629, 1234, 629000, 2500000, 129000000, 4460000000 | ForEach-Object { Call $type 'Tok' @([double]$_) }) -join ' ') '629 1.2K 629K 2.5M 129M 4.46B' 'the counts'
        }
        Test 'the big figure of a card is what is left of the week' {
            # AgentCard(0) is 372 wide from x = 16; the figure stands at its right edge, y 12 to 66
            $a = Draw $layout (Feed '"1":81,"9":30') 'agents' 'big-a'; $b = Draw $layout (Feed '"1":81,"9":55') 'agents' 'big-b'; $c = Draw $layout (Feed '"1":22,"9":30') 'agents' 'big-c'
            Same (Differ $a $b 260 14 372 62) 0 'pixels of the figure that follow the 5-hour value'
            Assert ((Differ $a $c 260 14 372 62) -gt 100) 'the figure does not follow the weekly value'
        }
        Test 'a missing value does not look like a zero' {
            foreach ($i in 5, 7, 21, 30) {   # the fan has no unit: there only the figure tells
                $all = '"5":0,"7":0,"20":5,"21":0,"30":0'; $a = Draw $layout (Feed $all) 'hardware' "zero-$i"; $b = Draw $layout (Feed ($all -replace ",?`"$i`":0", '' -replace '^,', '')) 'hardware' "none-$i"
                Assert ((Differ $a $b) -gt 5) "ext:$i missing is drawn as 0"
            }
        }
        Test 'after a minute without new data the chart is gone too' {
            $old = { param($series)
                $x = Feed '"1":81' $series; $x.Fixed = $false; [AgentPanel.Feed].GetField('newAt', [Reflection.BindingFlags]'NonPublic,Instance').SetValue($x, [long]([Environment]::TickCount64 - 70000)); $x }
            $points = (1..50) -join ','
            $a, $b = Within-Minute { (Draw $layout (& $old ",`"series`":{`"ext:1`":[$points]}") 'agents' 'chart-old'), (Draw $layout (& $old '') 'agents' 'chart-none') }
            Same (Differ $a $b) 0 'pixels of the old chart'
            $c = Draw $layout (Feed '"1":81' ",`"series`":{`"ext:1`":[$points]}") 'agents' 'chart-new'; $d = Draw $layout (Feed '"1":81') 'agents' 'chart-new-none'
            Assert ((Differ $c $d) -gt 100) 'control: a new chart is not drawn'
        }
    }

    'again' {
        # the hub after a restart, a device that was removed, and what a member sends
        Load-Service
        $H = [AgentPanelService.Share]; $U = [AgentPanelService.Usage]; $Q = [AgentPanelService.Quota]
        Set-Static $S 'elevated' $true
        $port = Free-Port
        $H::Setup('hub', 'hub', 'Hub', '', '', '127.0.0.1', $port, $dir, $dir); $H::Start()
        $client = [Net.Http.HttpClient]::new(); $client.Timeout = [TimeSpan]::FromSeconds(20)
        function Restart-Hub {   # as after a new start: nothing in memory but what the files hold
            foreach ($f in 'paired', 'data') { Set-Static $H $f ([Activator]::CreateInstance($H.GetField($f, 'NonPublic,Static').FieldType)) }
            (Get-Static $Q 'all').Clear()
            $H::Setup('hub', 'hub', 'Hub', '', '', '127.0.0.1', $port, $dir, $dir)
        }
        $k = [long][Math]::Floor([DateTimeOffset]::UtcNow.ToUnixTimeSeconds() / 600); $at = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
        $script:laptop = (Pair (New-Code)).body.key
        Test 'a paired device, its tokens and its quota are there after a restart of the hub' {
            $r = Send 'push' "{`"v`":1,`"name`":`"Laptop`",`"values`":{},`"quota`":{`"claude`":{`"at`":$at,`"from`":`"laptop`",`"w`":{`"week`":[0.4,$($at + 86400)]}}},`"usage`":{`"epoch`":`"e1`",`"rev`":1,`"from`":0,`"b`":{`"codex`":[[$k,100,60,30,10]]}}}" 'laptop' $laptop
            Same $r.code 200 'control: the first push'
            Call $H 'SaveState'; Restart-Hub
            Same $H::OtherUsage().Count 1 'the devices whose tokens are held'; Same ($H::OtherUsage()[0]['codex'][$k] -join ',') '100,60,30,10' 'the tokens'
            Same ([Math]::Round($Q::Values($Q::All()['claude'])['week.left'], 1)) 60 'the quota'
            Same (Push).code 200 'the answer to the device'
        }
        Test 'a removed device takes its tokens out of the sum, and stays out after a restart of the hub' {
            $U::Rebuild(); Same ($U::Json | ConvertFrom-Json).codex.d7 100 'control: the last 7 days with it'
            $null = $H::Change('/api/share/remove', '{"id":"laptop"}')
            Same ([long]($U::Json | ConvertFrom-Json).codex.d7) 0 'the last 7 days without it'
            Restart-Hub; Same (Push).code 401 'the answer after a restart'
        }
        Test 'a small request that unpacks into too much is refused' {
            $script:laptop = (Pair (New-Code)).body.key; Same (Push).code 200 'control: a request of the usual size'
            Same (Push (' ' * 33000000)).code 400 'the answer to 33 MB, packed into a few kB'
        }

        # the other side: this device as a member, the test as its hub
        $hubPort = Free-Port
        $listener = [Net.HttpListener]::new(); $listener.Prefixes.Add("http://127.0.0.1:$hubPort/"); $listener.Start()
        Set-Static $H 'memberKey' 'k'; Set-Static $H 'Id' 'me'
        $pushOnce = [Delegate]::CreateDelegate([Func[string, long, long]], $H.GetMethod('PushOnce', [Reflection.BindingFlags]'NonPublic,Static'))
        function Sent([long] $Acked) {   # what the member sends when the hub is thought to hold revision $Acked
            $pending = $listener.GetContextAsync()
            $task = [Threading.Tasks.Task[long]]::Run([AgentPanelTests.Later]::Result($pushOnce, "http://127.0.0.1:$hubPort", $Acked))
            $c = $pending.GetAwaiter().GetResult()
            $text = [IO.StreamReader]::new([IO.Compression.GZipStream]::new($c.Request.InputStream, [IO.Compression.CompressionMode]::Decompress)).ReadToEnd()
            $b = [byte[]](Pack '{"v":1,"quota":{},"devices":{}}'); $c.Response.ContentLength64 = $b.Length; $c.Response.OutputStream.Write($b, 0, $b.Length); $c.Response.Close()
            $null = $task.GetAwaiter().GetResult(); $text | ConvertFrom-Json -AsHashtable
        }
        Test 'a member sends its tokens whole, then only what is new, then nothing' {
            $b = (Get-Static $U 'data').Buckets['codex']; $b.Clear(); $b[$k - 9] = [long[]](7, 4, 2, 1); $b[$k] = [long[]](50, 30, 15, 5)
            Set-Static $U 'touched' ([long]0); Call $U 'Publish'; $rev = Get-Static $U 'snapRev'
            $m = Sent 0; Same $m.usage.from 0 'the first part starts at'; Same (@($m.usage.b.codex | ForEach-Object { $_[1] } | Sort-Object) -join ',') '7,50' 'its totals'
            $b[$k] = [long[]](80, 40, 30, 10); Set-Static $U 'touched' ([long]$k); Call $U 'Publish'
            $m = Sent $rev; Same (@($m.usage.b.codex | ForEach-Object { $_ -join ',' }) -join ' ') "$k,80,40,30,10" 'what is sent after a change'
            $m = Sent ($rev + 1); Assert (-not $m.ContainsKey('usage')) 'tokens the hub has are sent again'; Same $m.usage_at.rev ($rev + 1) 'the revision named'
        }
        $listener.Stop()
    }

    'scans' {
        # the log folders, read more than once
        Load-Service
        $U = [AgentPanelService.Usage]; $Q = [AgentPanelService.Quota]; $H = [AgentPanelService.Share]
        $H::Setup('off', 'me', 'Me', '', '', '+', 8832, $dir, $dir)
        $now = [DateTimeOffset]::UtcNow; $stamp = $now.ToString('yyyy-MM-ddTHH:mm:ss.fffZ')
        $logs = @{}; foreach ($n in 'codex', 'claude1', 'claude2', 'ag') { $logs[$n] = (New-Item -ItemType Directory -Path (Join-Path $dir $n)).FullName }
        Set-Static $U 'codexRoot' $logs.codex; Set-Static $U 'agRoot' $logs.ag; Set-Static $U 'claudeRoots' ([string[]]($logs.claude1, $logs.claude2)); Set-Static $U 'stateFile' (Join-Path $dir 'usage_state.json')
        function Codex([long] $In) { '{"timestamp":"' + $stamp + '","payload":{"type":"token_count","rate_limits":{"limit_id":"codex","primary":{"window_minutes":10080,"used_percent":35,"resets_at":' + $now.AddDays(2).ToUnixTimeSeconds() + '},"secondary":null},"info":{"total_token_usage":{"input_tokens":' + $In + ',"cached_input_tokens":0,"output_tokens":20,"total_tokens":' + ($In + 20) + '}}}}' + "`n" }
        function Claude([string] $Id, [int] $In, [string] $Type = 'assistant') { '{"type":"' + $Type + '","timestamp":"' + $stamp + '","sessionId":"s","requestId":"r' + $Id + '","message":{"id":"m' + $Id + '","usage":{"input_tokens":' + $In + ',"output_tokens":2}}}' + "`n" }
        function Round { $null = Call $U 'ScanAll'; $null = Call $U 'Prune' }
        function Sums { @('codex', 'claude', 'antigravity' | ForEach-Object { $sum = 0; foreach ($a in (Get-Static $U 'data').Buckets[$_].Values) { $sum += $a[0] }; $sum }) -join ',' }
        [IO.File]::WriteAllText((Join-Path $logs.codex 'rollout-1.jsonl'), (Codex 100)); [IO.File]::WriteAllText((Join-Path $logs.claude1 'a.jsonl'), (Claude 1 10)); [IO.File]::WriteAllText((Join-Path $logs.claude2 'b.jsonl'), (Claude 2 30))
        $db = Join-Path $logs.ag 'c.db'; [AgentPanelTests.Conversation]::Add($db, 1, $now.ToUnixTimeSeconds(), 10, 5, 100)

        Test 'every log folder is read, and a log read again counts nothing twice' {
            Round; Same (Sums) '120,44,115' 'Codex, Claude in two folders, Antigravity'
            foreach ($i in 1..3) { Round }; Same (Sums) '120,44,115' 'the same after three more rounds'
            [IO.File]::AppendAllText((Join-Path $logs.codex 'rollout-1.jsonl'), (Codex 130)); Round; Same (Sums) '150,44,115' 'after 30 more tokens'
        }
        Test 'a log folder that is away for a while is not counted again when it is back' {
            foreach ($n in 'codex', 'ag') { [IO.Directory]::Move($logs[$n], "$($logs[$n])-away") }
            Round; Same (Sums) '150,44,115' 'while the folders are away'
            foreach ($n in 'codex', 'ag') { [IO.Directory]::Move("$($logs[$n])-away", $logs[$n]) }
            Round; Same (Sums) '150,44,115' 'when they are back'
        }
        Test 'a deleted log is forgotten, its tokens are not' {
            $f = Join-Path $logs.claude2 'gone.jsonl'; [IO.File]::WriteAllText($f, (Claude 3 5)); Round; [IO.File]::Delete($f); Round
            Assert (-not (Get-Static $U 'data').Files.ContainsKey($f)) 'its place is still kept'; Same (Sums) '150,51,115' 'the totals'
        }
        Test 'the last steps of an Antigravity conversation that is still open are read' {
            # an open conversation has its newest steps beside the database, whose own time stands still
            $was = [IO.File]::GetLastWriteTimeUtc($db); [AgentPanelTests.Conversation]::Add($db, 2, $now.ToUnixTimeSeconds(), 0, 40, 0); [IO.File]::SetLastWriteTimeUtc($db, $was)
            [IO.File]::WriteAllBytes("$db-wal", [byte[]]::new(0)); [IO.File]::SetLastWriteTimeUtc("$db-wal", $was.AddSeconds(5))
            Round; Same (Sums) '150,51,155' 'the totals'
        }
        Test 'only the answers of the model count, not another line that carries a usage' {
            [IO.File]::WriteAllText((Join-Path $logs.claude1 'other.jsonl'), (Claude 4 1000 'progress') + (Claude 5 1000 'user') + (Claude 6 1)); Round; Same (Sums) '150,54,155' 'the totals'
        }
        Test 'an answer that is written again into a later log counts once' {
            foreach ($i in 1, 2) { [IO.File]::WriteAllText((Join-Path $logs.claude1 "continued$i.jsonl"), (Claude 1 10)); Round }; Same (Sums) '150,54,155' 'the totals'
        }
        Test 'the day still ends when a scan fails' {
            $roots = Get-Static $U 'claudeRoots'; $log = Join-Path $dir 'service.log'
            $null = Call $U 'Publish'
            try { Set-Static $U 'claudeRoots' $null; $U::Json = 'as of yesterday'; $null = Call $U 'ScanOnce' } finally { Set-Static $U 'claudeRoots' $roots }
            Assert ((Get-Content -LiteralPath $log -Raw) -match 'usage scan failed') 'control: the scan did not fail'; Same ($U::Json | ConvertFrom-Json).codex.today 150 'the tokens of today'
        }
        Test 'days inside the kept time stay, older ones go' {
            $b = (Get-Static $U 'data').Buckets['codex']; $days = 1, 5, 29, 40
            foreach ($d in $days) { $b[[long][Math]::Floor($now.AddDays(-$d).ToUnixTimeSeconds() / 600)] = [long[]](1000, 0, 0, 0) }
            Round; Same (Sums) '3150,54,155' 'three of the four days'
        }
        Test 'the quota is found in the newest logs when none was kept' {
            (Get-Static $U 'data').CodexQuota = $null; (Get-Static $Q 'all').Clear(); Call $U 'CodexQuotaFromTails'
            Assert $Q::All().ContainsKey('codex') 'there is none'; Same ([Math]::Round($Q::Values($Q::All()['codex'])['week.left'], 1)) 65 'left of the week'
        }
        Test 'the counts are there after a restart, and the logs are not counted again' {
            Call $U 'Save'; Set-Static $U 'data' ([AgentPanelService.Usage+StateData]::new()); (Get-Static $U 'claudeSeen').Clear()
            $U::Start($dir, $logs.codex, "$($logs.claude1);$($logs.claude2)", $logs.ag, '', '', 31)
            foreach ($i in 1..150) { $j = $U::Json | ConvertFrom-Json; if ($j.ready) { break }; Start-Sleep -Milliseconds 200 }
            Assert $j.ready 'the first scan did not end'; Same "$($j.codex.d30),$($j.claude.d30),$($j.antigravity.d30)" '3150,54,155' 'the last 30 days'
        }
    }

    'later' {
        # readings after the first seconds, the speed of the network, names with quotes, the 24-hour file
        Load-Service
        $H = [AgentPanelService.Share]; $H::Setup('off', 'me', 'Me', '', '', '+', 8832, $dir, $dir); Set-Static $S 'extPath' ''
        $cpu = New-Cpu; $disk = [AgentPanelTests.FakeHardware]::new('nvme', 'A "fast" disk \ no. 1', 'Storage')
        Use-Hardware $cpu, $disk; Sample
        Test 'a disk is read again when its time has come, not before' {
            $first = (State).lhm['/nvme/0/temperature/0']; Sample; Same (State).lhm['/nvme/0/temperature/0'] $first 'a second later'
            Set-Static $S 'lastStorage' ([DateTime]::MinValue); Sample; Same (State).lhm['/nvme/0/temperature/0'] ($first + 1) 'after its time'
        }
        Test 'a sensor that appears later is shown' {
            Use-Hardware $cpu, $disk, (New-Gpu); Set-Static $S 'samples' 60; Sample
            Assert ((State).lhm.ContainsKey('/gpu-nvidia/0/load/0')) 'it is not in the state'
        }
        Test 'quotes and backslashes in a name do not spoil the list of sensors' {
            $text = [Text.Encoding]::UTF8.GetString([byte[]](Call $S 'SensorsJson'))
            try { $list = $text | ConvertFrom-Json } catch { throw 'the list is not valid JSON' }
            Assert (@($list.hardware) -contains 'A "fast" disk \ no. 1') "the name is $(@($list.hardware | Select-Object -Unique) -join ' | ')"
        }
        Test 'the network speed is in bits, not in bytes' {
            $R = $S.Assembly.GetType('AgentPanelService.Readings'); $v = [Collections.Generic.Dictionary[string, double]]::new()
            $null = Call $R 'Network' @(, $v)
            if ($null -eq (Get-Static $R 'nic')) { return }   # no network on this computer
            Set-Static $R 'rx' ([long]((Get-Static $R 'rx') - 1000000000)); Set-Static $R 'netAt' ([DateTime]::UtcNow.AddSeconds(-10)); $v.Clear()   # 1 GB in 10 s
            $null = Call $R 'Network' @(, $v); Assert ($v['net.down'] -gt 700 -and $v['net.down'] -lt 1100) "800 Mbit/s are given as $($v['net.down'])"
        }
        Test 'the time left of a window runs down, not up' {
            $r = [AgentPanelService.QuotaRecord]::new(); $r.At = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds(); $r.W['five'] = [double[]](0.1, [DateTimeOffset]::UtcNow.AddHours(4).ToUnixTimeSeconds())
            Assert ([Math]::Abs([AgentPanelService.Quota]::Values($r)['five.time'] - 80) -lt 0.5) "4 of 5 hours are $([AgentPanelService.Quota]::Values($r)['five.time']) %"
        }
        Test 'the 24-hour chart is written to its file' {
            $M = [AgentPanelService.Series]; $M::Start($dir, 'ext:1'); Set-Static $M 'SaveEvery' 1; Set-Static $M 'lastMinute' ([long]((Get-Static $M 'lastMinute') - 1))
            $e = [Collections.Generic.Dictionary[string, double]]::new(); $e['1'] = 9; $M::Offer([Func[string, Nullable[double]]] { param($id) $null }, $e)
            $f = Join-Path $dir 'series.json'; Assert (Test-Path $f) 'there is no file'; Same (Get-Content -LiteralPath $f -Raw | ConvertFrom-Json).data.'ext:1'[-1] 9 'its last point'
        }
    }

    'tray' {
        # what the tray says about the service: its own check, with an icon that is never shown and answers the test gives
        Load-Service
        Add-Type -AssemblyName System.Windows.Forms, System.Drawing
        $list = [regex]::Match((Get-Content -LiteralPath (Join-Path $Root 'agentpanel_display.ps1') -Raw), '(?s)if \(\$Watch\) \{\s*\$refs = (@\(.*?\))\r?\n').Groups[1].Value
        $null = Import-PanelCompiled (Join-Path $Root 'src\AgentPanelControl.cs') 'AgentPanelControl' (Invoke-Expression $list) $Build
        $C = [AgentPanelControl.Control]; $port = Free-Port
        $listener = [Net.HttpListener]::new(); $listener.Prefixes.Add("http://127.0.0.1:$port/"); $listener.Start(); $service = [AgentPanelTests.Answers]::new($listener)
        $values = @{ url = "http://127.0.0.1:$port"; configPath = (New-Config 'config.json'); pauseFile = (Join-Path $dir 'display.off'); displayLog = (Join-Path $dir 'display.log'); T = (Get-Static $C 'En')
                     tray = [Windows.Forms.NotifyIcon]::new(); header = [Windows.Forms.ToolStripLabel]::new(); pauseItem = [Windows.Forms.ToolStripMenuItem]::new() }
        foreach ($n in $values.Keys) { Set-Static $C $n $values[$n] }
        function Tray { $null = Call $C 'UpdateStatus'; $values.header.Text -replace ':.*' }
        function Seconds-Later([int] $N) { Set-Static $C 'lastData' ([long]((Get-Static $C 'lastData') - 1000 * $N)) }
        Test 'the tray says when the service gives the same reading again and again' {
            $service.Text = '{"t":1,"elevated":true}'; Same (Tray) $values.T.starting 'control: live data, the panel not started'
            Seconds-Later 6; Same (Tray) 'No data' 'six seconds with the same reading'
            $service.Text = '{"t":2,"elevated":true}'; Same (Tray) $values.T.starting 'a new reading'
        }
        Test 'the tray says when the service is gone' { $service.Text = $null; Same (Tray) $values.T.starting 'control: the first moment'; Seconds-Later 6; Same (Tray) 'No data' 'six seconds later' }
        Test 'the tray says when the service has no administrator rights' { $service.Text = '{"t":3,"elevated":false}'; Same (Tray) ($values.T.notelevated -replace ':.*') 'the tray' }
          Test 'left click lists enabled pages and the current selection without replacing the full menu' {
              $pagePath = Join-Path $dir 'page.txt'
              Set-Static $C 'pageFile' $pagePath
              Set-Content -LiteralPath $values.configPath -Value '{"pages":[{"id":"one","title":"A","layout":"agents","hotkey":"Ctrl+1"},{"id":"hidden","enabled":false},{"id":"two","title":"B","layout":"corners"}]}'
              $null = Call $C 'LoadPages'
              $quick = [Windows.Forms.ContextMenuStrip]::new()
              try {
                  $null = Call $C 'FillQuickMenu' @($quick)
                  $null = Call $C 'RefreshQuickMenu' @($quick)
                  Same $quick.Items[0].ShortcutKeyDisplayString 'Ctrl+1' 'shortcut'
                  Assert $quick.Items[0].Checked 'wrong initial page'
                  Same $quick.Items[1].Text 'B' 'disabled page leaked'
                  $quick.Items[1].PerformClick()
                  $null = Call $C 'RefreshQuickMenu' @($quick)
                  Same (Get-Content -LiteralPath $pagePath) 'two' 'page selection'
                  Assert $quick.Items[1].Checked 'selection did not follow the page'
                  Set-Content -LiteralPath $values.pauseFile -Value ''
                  $null = Call $C 'RefreshQuickMenu' @($quick)
                  Same $quick.Items[3].Text $values.T.resume 'paused action'
                  $null = Call $C 'FillQuickMenu' @($quick)
                  Same $quick.Items.Count 6 'duplicate menu items'
                  $full = Call $C 'BuildMenu'
                  Assert ($full.Items.Text -contains $values.T.modes -and $full.Items.Text -contains $values.T.trouble -and $full.Items.Text -contains $values.T.exit) 'right-click actions missing'
                  $full.Dispose()
              } finally { $quick.Dispose() }
          }
          $listener.Stop(); $values.tray.Dispose()
    }

    'install' {
        $starter = Join-Path $Root 'config.starter.json'
        Test 'without a bar screen a new user gets the desktop cards' {
            New-PanelConfig $starter (Join-Path $dir 'none.json') $false
            $c = Get-PanelConfig (Join-Path $dir 'none.json')
            Assert $c.desktop.enabled 'nothing would show: no panel and no cards'; Assert (@($c.desktop.cards).Count -gt 0) 'no cards'
        }
        Test 'with a bar screen the first layout is the starter as it is' {
            New-PanelConfig $starter (Join-Path $dir 'bar.json') $true
            Same (Get-Content (Join-Path $dir 'bar.json') -Raw) (Get-Content $starter -Raw) 'the configuration'
        }
        Test 'the screens can be asked for' { Assert ((Test-BarScreen) -is [bool]) 'no answer' }
    }

    'start' {
        # the real script, with a storage service that fails; not elevated, a port and folders of its own
        $port = Free-Port
        $file = Join-Path $dir 'config.json'
        @{ port = $port; columns = @(); external = @{ registry_key = 'HKCU\SOFTWARE\AgentPanelTestsNoSuchKey' }
           sensors = @{ skip_hardware = @('Cpu', 'GpuNvidia', 'GpuAmd', 'GpuIntel', 'Memory', 'Storage') }
           paths = @{ lhm = $Lhm; skia = $Skia; build = $Build; logs = $dir; data = (Join-Path $dir 'data') } } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $file -Encoding utf8
        $script = Join-Path $Root 'agentpanel_service.ps1'
        $p = Start-Process pwsh -PassThru -WindowStyle Hidden -ArgumentList '-NoLogo', '-NoProfile', '-NonInteractive', '-Command',
            "`"function global:Get-Partition { throw 'the storage service does not answer' }; & '$script' -Config '$file'`""
        try {
            $answer = $null
            for ($i = 0; $i -lt 60 -and -not $answer -and -not $p.HasExited; $i++) {
                Start-Sleep -Milliseconds 500
                try { $answer = Invoke-RestMethod "http://127.0.0.1:$port/api/state" -TimeoutSec 2 } catch { }
            }
            Test 'the service starts although the disks cannot be listed' {
                $log = Join-Path $dir 'service.log'
                Assert ($null -ne $answer) "no answer; its log ends: $(if (Test-Path $log) { Get-Content $log -Tail 1 })"
            }
        } finally { if (-not $p.HasExited) { $p.Kill() } }
    }
}
