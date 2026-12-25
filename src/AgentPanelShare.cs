// Agent Panel data service, the part about devices and accounts; compiled together with AgentPanelService.cs.
//
//   Readings  this device's hardware under plain names (cpu.load, gpu.temp, disk.c.used ...), so a layout
//             can show another device without knowing its sensor ids; this device is also "device:self/..."
//   Quota     the newest quota record of each account, whichever device it was made on
//   Share     several devices, one set of data: members push to a hub, the hub merges and answers with the
//             merged data (configuration "share", off by default)
//
// What /api/state gains:
//   "device": this device's id
//   "devices": { id: { "name", "online", "age" (s), "v": { reading: value } } }     sources "device:<id>/<reading>"
//   "quota":  { key: { "week.left", "week.time", "week.reset", "week.hours", "five.left", ..., "at" } }
//             sources "quota:<key>/<name>"; key = the provider ("codex"), or "<provider>.<account>" for an
//             account the configuration names in share.accounts
// "usage" then counts every device's tokens.
//
// Between devices only numbers, names and times travel: no credential, no text of a conversation, no path.
//   POST /share/pair  { code, id, name } -> { key }: a one-time code, made on the hub, buys a device its own key
//   POST /share/push  headers X-AgentPanel-Device and X-AgentPanel-Key. A device can write only its own data.
//     request   { v, name, values, age, quota, usage?, usage_at, have }     age: of the values, ms (left out: 0)
//     reply     { v, usage_need | usage_ack, devices, quota, usage? }
//   Token usage is sent as 10-minute buckets from the oldest one that changed ("from"), and only when it
//   changed; "usage_at" says what the hub should already hold, so a hub that lost it asks for all of it.
// On 127.0.0.1 only: GET /api/share; POST /api/share/code, /join { hub, code }, /remove { id }.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using LibreHardwareMonitor.Hardware;

namespace AgentPanelService
{
    // ---------------------------------------------------------------------- readings
    static class Readings
    {
        static readonly Dictionary<string, (ISensor sensor, double divide)> picked = new Dictionary<string, (ISensor, double)>();
        static NetworkInterface nic;
        static DateTime nicAt = DateTime.MinValue, netAt = DateTime.MinValue, spaceAt = DateTime.MinValue;
        static long rx, tx;
        static readonly Dictionary<string, double> space = new Dictionary<string, double>();
        static List<PerformanceCounter> zones;
        // The drive letters on a physical disk ("C:"). Only these are asked for their space: a mounted cloud drive
        // or network share can take seconds to answer, and the sampler would wait for it.
        public static HashSet<string> Letters = new HashSet<string>();

        // Choose the sensors; called when the sensor list is rebuilt.
        public static void Pick(List<IHardware> hardware)
        {
            picked.Clear();
            var cpu = hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
            if (cpu != null)
            {
                Take("cpu.load", cpu, SensorType.Load, 1, "CPU Total");
                Take("cpu.temp", cpu, SensorType.Temperature, 1, "Core (Tctl/Tdie)", "CPU Package", "Core (Tctl)", "Core Max");
                Take("cpu.power", cpu, SensorType.Power, 1, "Package", "CPU Package");
            }
            var gpu = hardware.FirstOrDefault(h => h.HardwareType == HardwareType.GpuNvidia) ?? hardware.FirstOrDefault(h => h.HardwareType == HardwareType.GpuAmd)
                      ?? hardware.FirstOrDefault(h => h.HardwareType == HardwareType.GpuIntel);
            if (gpu != null)
            {
                Take("gpu.load", gpu, SensorType.Load, 1, "GPU Core", "D3D 3D");
                Take("gpu.temp", gpu, SensorType.Temperature, 1, "GPU Core");
                Take("gpu.power", gpu, SensorType.Power, 1, "GPU Package", "GPU Core");
                Take("gpu.mem_used", gpu, SensorType.SmallData, 1024, "GPU Memory Used", "D3D Dedicated Memory Used");
                Take("gpu.mem_total", gpu, SensorType.SmallData, 1024, "GPU Memory Total");
            }
            foreach (var h in hardware.Where(h => h.HardwareType == HardwareType.Memory && h.Identifier.ToString() == "/ram"))
            {
                Take("ram.load", h, SensorType.Load, 1, "Memory");
                Take("ram.used", h, SensorType.Data, 1, "Memory Used");
            }
        }

        static void Take(string name, IHardware h, SensorType type, double divide, params string[] names)
        {
            foreach (var n in names)
            {
                var s = h.Sensors.FirstOrDefault(x => x.SensorType == type && x.Name == n && x.Value.HasValue && !float.IsNaN(x.Value.Value));
                if (s != null) { picked[name] = (s, divide); return; }
            }
        }

        // diskActivity: drive letter -> { read busy %, write busy % }.
        public static Dictionary<string, double> Now(Dictionary<string, double[]> diskActivity)
        {
            var v = new Dictionary<string, double>();
            foreach (var kv in picked)
            {
                if (Service.Failing(kv.Value.sensor.Identifier.ToString())) continue;
                var x = kv.Value.sensor.Value;
                if (x.HasValue && !float.IsNaN(x.Value) && !float.IsInfinity(x.Value)) v[kv.Key] = x.Value / kv.Value.divide;
            }
            // no CPU sensor (it needs a driver): the warmest ACPI thermal zone, the firmware's reading
            if (!v.TryGetValue("cpu.temp", out var temp) || temp <= 0) { v.Remove("cpu.temp"); try { var z = Zone(); if (z > 0) v["cpu.temp"] = z; } catch { } }
            if (v.TryGetValue("cpu.power", out var pw) && pw <= 0) v.Remove("cpu.power");   // the same driver missing
            if (v.TryGetValue("gpu.mem_used", out var mu) && v.TryGetValue("gpu.mem_total", out var mt) && mt > 0) v["gpu.mem"] = mu / mt * 100;
            try { Network(v); } catch { nic = null; }
            if ((DateTime.UtcNow - spaceAt).TotalSeconds >= 30)
            {
                spaceAt = DateTime.UtcNow;
                space.Clear();
                foreach (var d in DriveInfo.GetDrives())
                    try { if (Letters.Contains(d.Name.Substring(0, 2)) && d.IsReady && d.TotalSize > 0) space[char.ToLowerInvariant(d.Name[0]).ToString()] = (d.TotalSize - d.TotalFreeSpace) * 100.0 / d.TotalSize; } catch { }
            }
            foreach (var kv in space) v["disk." + kv.Key + ".used"] = kv.Value;
            foreach (var kv in diskActivity) { v["disk." + kv.Key + ".read"] = kv.Value[0]; v["disk." + kv.Key + ".write"] = kv.Value[1]; }
            return v;
        }

        static double Zone()
        {
            if (zones == null)
            {
                zones = new List<PerformanceCounter>();
                if (PerformanceCounterCategory.Exists("Thermal Zone Information"))
                    foreach (var i in new PerformanceCounterCategory("Thermal Zone Information").GetInstanceNames())
                        zones.Add(new PerformanceCounter("Thermal Zone Information", "Temperature", i, true));
            }
            double max = 0;
            foreach (var z in zones) max = Math.Max(max, z.NextValue());
            return max > 0 ? max - 273.15 : 0;
        }

        // The physical adapter with a gateway: bytes a second as Mbps, and as % of its link speed.
        static void Network(Dictionary<string, double> v)
        {
            var now = DateTime.UtcNow;
            if (nic == null || (now - nicAt).TotalSeconds >= 60)
            {
                nicAt = now;
                var was = nic?.Id;
                string[] no = { "Hyper-V", "Virtual", "Tailscale", "VPN", "TAP-", "WireGuard", "Loopback" };
                nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up
                    && (n.NetworkInterfaceType == NetworkInterfaceType.Ethernet || n.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet || n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                    && !no.Any(x => n.Description.Contains(x, StringComparison.OrdinalIgnoreCase))
                    && n.GetIPProperties().GatewayAddresses.Count > 0);
                if (nic?.Id != was) netAt = DateTime.MinValue;
            }
            if (nic == null) return;
            var st = nic.GetIPStatistics();
            double dt = (now - netAt).TotalSeconds;
            if (netAt != DateTime.MinValue && dt > 0 && st.BytesReceived >= rx && st.BytesSent >= tx)
            {
                double down = (st.BytesReceived - rx) * 8 / dt, up = (st.BytesSent - tx) * 8 / dt;
                v["net.down"] = down / 1e6; v["net.up"] = up / 1e6;
                if (nic.Speed > 0) { v["net.down_pct"] = Math.Min(100, down * 100 / nic.Speed); v["net.up_pct"] = Math.Min(100, up * 100 / nic.Speed); }
            }
            rx = st.BytesReceived; tx = st.BytesSent; netAt = now;
        }
    }

    // ---------------------------------------------------------------------- quota
    public sealed class QuotaRecord
    {
        public long At;                       // when the record was made, Unix s (the record's own time)
        public string From = "";              // the device it was made on
        public Dictionary<string, double[]> W = new Dictionary<string, double[]>();   // window -> { used 0-1, reset Unix s }
    }

    public static class Quota
    {
        public static readonly Dictionary<string, long> Lengths = new Dictionary<string, long> { ["week"] = 7 * 24 * 3600, ["five"] = 5 * 3600 };
        static readonly Dictionary<string, QuotaRecord> all = new Dictionary<string, QuotaRecord>();

        // The newest record of an account wins, by its own time and not by when it arrived. One from the
        // future (a wrong clock) is refused: it would win for good; so is one with a number too large to write down
        // again (1e999), which would make the whole state unreadable. Returns whether it was taken.
        public static bool Offer(string key, QuotaRecord r)
        {
            if (r == null || r.W == null || r.W.Count == 0 || r.At > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300) return false;
            if (r.W.Values.Any(w => w != null && w.Any(x => !double.IsFinite(x)))) return false;
            lock (all)
            {
                if (all.TryGetValue(key, out var had) && had.At >= r.At) return false;
                all[key] = r;
                return true;
            }
        }
        public static Dictionary<string, QuotaRecord> All() { lock (all) return new Dictionary<string, QuotaRecord>(all); }

        // A record's values now. A window whose reset has passed counts as fully refreshed until a newer record.
        public static Dictionary<string, double> Values(QuotaRecord r)
        {
            double now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
            var v = new Dictionary<string, double> { ["at"] = r.At };
            foreach (var kv in r.W)
            {
                if (kv.Value == null || kv.Value.Length < 2 || !Lengths.TryGetValue(kv.Key, out var len)) continue;
                double left = Math.Clamp(1 - kv.Value[0], 0, 1), reset = kv.Value[1];   // more than all used is nothing left
                if (reset <= now) { left = 1; reset += len * Math.Ceiling((now - reset) / len); }
                v[kv.Key + ".left"] = left * 100;
                v[kv.Key + ".time"] = Math.Clamp((reset - now) / len, 0, 1) * 100;
                v[kv.Key + ".reset"] = reset;
                v[kv.Key + ".hours"] = (reset - now) / 3600;
            }
            return v;
        }
    }

    // ---------------------------------------------------------------------- share
    public static class Share
    {
        public sealed class Peer
        {
            public string Name = "";
            public long Seen;                 // when its readings were made, Unix ms, by this device's clock
            public Dictionary<string, double> V = new Dictionary<string, double>();
        }
        public sealed class PeerUsage
        {
            public string Epoch = "";
            public long Rev;
            public Dictionary<string, Dictionary<long, long[]>> Buckets = new Dictionary<string, Dictionary<long, long[]>>();
        }
        public sealed class Saved
        {
            public Dictionary<string, Peer> Peers = new Dictionary<string, Peer>();
            public Dictionary<string, PeerUsage> Usage = new Dictionary<string, PeerUsage>();
            public Dictionary<string, QuotaRecord> Quota = new Dictionary<string, QuotaRecord>();
        }
        public sealed class Paired { public string Name = "", KeyHash = ""; }

        const string Rest = "*";              // on a member: the usage of all other devices, summed by the hub
        const int OnlineMs = 15000, ForgetMs = 60000, MaxBody = 32_000_000;
        static readonly object gate = new object();
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly JsonSerializerOptions Opts = new JsonSerializerOptions { IncludeFields = true };
        static Saved data = new Saved();
        static Dictionary<string, Paired> paired = new Dictionary<string, Paired>();
        static Dictionary<string, double> own = new Dictionary<string, double>();
        static long ownAt = Environment.TickCount64;   // when "own" was made: stands still while a sensor hangs
        static Dictionary<string, string> accounts = new Dictionary<string, string>();
        static string stateFile = "", keyFile = "", pairedFile = "", hubBind = "+", memberKey = "", lastError = "", hubInUse = "";
        static string[] hubs = Array.Empty<string>();
        static long lastOk;
        static bool dirty, pushing;
        static int hubPort;
        static HttpListener listener;
        static string code = "";
        static DateTime codeUntil;
        static int codeTries;

        public static string Id = "", Name = "", Role = "off";
        public static bool On => Role == "hub" || Role == "member";
        static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        static long OwnAge => Environment.TickCount64 - ownAt;   // ms

        static string CleanId(string s)
        {
            var c = new string((s ?? "").ToLowerInvariant().Where(ch => (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-').ToArray());
            return c.Length > 32 ? c.Substring(0, 32) : c;
        }

        // "codex", or "codex.<account>" when share.accounts names an account other than "main" for it.
        public static string Key(string provider) =>
            accounts.TryGetValue(provider, out var a) && a.Length > 0 && a != "main" ? provider + "." + a : provider;

        // accountList: "<provider>=<account>;..."; hubList: addresses tried in order, ";" between them.
        public static void Setup(string role, string id, string name, string accountList, string hubList, string bind, int port, string dataDir, string logsDir)
        {
            Role = role == "hub" || role == "member" ? role : "off";
            Id = CleanId(string.IsNullOrWhiteSpace(id) ? Environment.MachineName : id);
            if (Id.Length == 0) Id = "this-pc";
            Name = string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name.Trim();
            hubPort = port; hubBind = string.IsNullOrWhiteSpace(bind) ? "+" : bind.Trim();
            hubs = (hubList ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(h => h.TrimEnd('/')).ToArray();
            foreach (var p in (accountList ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            { var kv = p.Split('=', 2, StringSplitOptions.TrimEntries); if (kv.Length == 2) accounts[kv[0]] = CleanId(kv[1]); }
            Directory.CreateDirectory(dataDir);
            stateFile = Path.Combine(dataDir, "share_state.json");
            keyFile = Path.Combine(logsDir, "share_key.txt");
            pairedFile = Path.Combine(logsDir, "share_devices.json");
            if (!On) return;
            try { if (File.Exists(stateFile)) data = JsonSerializer.Deserialize<Saved>(File.ReadAllText(stateFile), Opts) ?? new Saved(); }
            catch (Exception ex) { Service.LogLine("shared data unreadable, starting over: " + ex.Message); data = new Saved(); }
            data.Peers.Remove(Id); data.Usage.Remove(Id);
            if (Role == "hub") data.Usage.Remove(Rest);
            else foreach (var k in data.Usage.Keys.Where(k => k != Rest).ToList()) data.Usage.Remove(k);
            foreach (var kv in data.Quota) Quota.Offer(kv.Key, kv.Value);
            if (Role == "hub" && File.Exists(pairedFile))
                paired = JsonSerializer.Deserialize<Dictionary<string, Paired>>(File.ReadAllText(pairedFile), Opts) ?? paired;
        }

        public static void Start()
        {
            if (Role == "hub") StartHub();
            else if (Role == "member")
            {
                if (File.Exists(keyFile)) memberKey = File.ReadAllText(keyFile).Trim();
                if (memberKey.Length == 0) { lastError = "not paired"; Service.LogLine("sharing: not paired with a hub yet"); }
                StartPushing();
            }
            if (On) new Thread(() => { while (true) { Thread.Sleep(120000); SaveState(); } }) { IsBackground = true, Name = "share-save" }.Start();
        }

        static void SaveState()
        {
            try
            {
                string text;
                lock (gate) { if (!dirty) return; dirty = false; data.Quota = Quota.All(); text = JsonSerializer.Serialize(data, Opts); }
                WriteAtomic(stateFile, text);
            }
            catch (Exception ex) { Service.LogLine("shared data not saved: " + ex.Message); }
        }
        static void WriteAtomic(string path, string text) { var tmp = path + ".tmp"; File.WriteAllText(tmp, text); File.Move(tmp, path, true); }

        // ------------------------------------------------------------------ what this device shows
        // The sampler's readings of this second; ext: the external values, passed on as "ext.<n>".
        public static void SetOwn(Dictionary<string, double> readings, Dictionary<string, double> ext)
        {
            var v = new Dictionary<string, double>(readings);
            foreach (var kv in ext) v["ext." + kv.Key] = kv.Value;
            lock (gate) { own = v; ownAt = Environment.TickCount64; }
        }

        // Readings of a device not heard from for a minute are dropped, all but those that keep their meaning
        // (used space, external values such as a quota): an old CPU load is not the load.
        static IEnumerable<KeyValuePair<string, double>> Shown(Peer p, long age) =>
            age <= ForgetMs ? p.V : p.V.Where(kv => kv.Key.StartsWith("ext.", StringComparison.Ordinal) || kv.Key.EndsWith(".used", StringComparison.Ordinal));

        public static double? Value(string source)
        {
            int slash = source.IndexOf('/');
            if (slash < 0) return null;
            if (source.StartsWith("quota:", StringComparison.Ordinal))
                return Quota.All().TryGetValue(source.Substring(6, slash - 6), out var r) && Quota.Values(r).TryGetValue(source.Substring(slash + 1), out var q) ? q : (double?)null;
            if (!source.StartsWith("device:", StringComparison.Ordinal)) return null;
            string id = source.Substring(7, slash - 7), name = source.Substring(slash + 1);
            lock (gate)
            {
                if (id == Id || id == "self") return own.TryGetValue(name, out var o) ? o : (double?)null;
                if (!data.Peers.TryGetValue(id, out var p)) return null;
                foreach (var kv in Shown(p, NowMs - p.Seen)) if (kv.Key == name) return kv.Value;
            }
            return null;
        }

        static void Num(StringBuilder sb, double v) => sb.Append(Math.Round(v, 3).ToString("R", Inv));

        // The "device", "devices" and "quota" members of /api/state, with a leading comma.
        public static void AppendState(StringBuilder sb)
        {
            sb.Append(",\"device\":\"").Append(Id).Append("\",\"devices\":{");
            bool firstDev = true;
            void Dev(string id, string name, long age, IEnumerable<KeyValuePair<string, double>> v)
            {
                if (!firstDev) sb.Append(','); firstDev = false;
                sb.Append('"').Append(id).Append("\":{\"name\":").Append(JsonSerializer.Serialize(name))
                  .Append(",\"online\":").Append(age <= OnlineMs ? '1' : '0').Append(",\"age\":"); Num(sb, age / 1000.0);
                sb.Append(",\"v\":{");
                bool f = true;
                foreach (var kv in v)
                {
                    if (id == Id && kv.Key.StartsWith("ext.", StringComparison.Ordinal)) continue;   // already in "ext"
                    if (!f) sb.Append(','); f = false;
                    sb.Append(JsonSerializer.Serialize(kv.Key)).Append(':'); Num(sb, kv.Value);
                }
                sb.Append("}}");
            }
            lock (gate)
            {
                Dev(Id, Name, OwnAge, own);
                foreach (var kv in data.Peers) { long age = Math.Max(0, NowMs - kv.Value.Seen); Dev(kv.Key, kv.Value.Name, age, Shown(kv.Value, age)); }
            }
            sb.Append("},\"quota\":{");
            bool first = true;
            foreach (var kv in Quota.All())
            {
                if (!first) sb.Append(','); first = false;
                sb.Append(JsonSerializer.Serialize(kv.Key)).Append(":{");
                bool f = true;
                foreach (var x in Quota.Values(kv.Value)) { if (!f) sb.Append(','); f = false; sb.Append('"').Append(x.Key).Append("\":"); Num(sb, x.Value); }
                sb.Append(",\"from\":").Append(JsonSerializer.Serialize(kv.Value.From)).Append('}');
            }
            sb.Append('}');
        }

        // The token buckets of the other devices, one set per device (or the hub's sum of them).
        public static List<Dictionary<string, Dictionary<long, long[]>>> OtherUsage()
        {
            lock (gate) return data.Usage.Values.Select(u => u.Buckets).ToList();   // replaced as a whole, never changed in place
        }

        // ------------------------------------------------------------------ messages
        static JsonObject QuotaJson()
        {
            var o = new JsonObject();
            foreach (var kv in Quota.All())
            {
                var w = new JsonObject();
                foreach (var x in kv.Value.W) w[x.Key] = new JsonArray(x.Value[0], x.Value[1]);
                o[kv.Key] = new JsonObject { ["at"] = kv.Value.At, ["from"] = kv.Value.From, ["w"] = w };
            }
            return o;
        }
        static bool ReadQuota(JsonElement e)
        {
            bool any = false;
            if (e.ValueKind != JsonValueKind.Object) return false;
            foreach (var p in e.EnumerateObject().Take(50))
            {
                var r = new QuotaRecord { At = p.Value.GetProperty("at").GetInt64(), From = CleanId(p.Value.GetProperty("from").GetString()) };
                foreach (var w in p.Value.GetProperty("w").EnumerateObject())
                    if (Quota.Lengths.ContainsKey(w.Name)) r.W[w.Name] = new[] { w.Value[0].GetDouble(), w.Value[1].GetDouble() };
                if (Quota.Offer(p.Name, r)) any = true;
            }
            return any;
        }
        static JsonObject ValuesJson(IEnumerable<KeyValuePair<string, double>> v)
        {
            var o = new JsonObject();
            foreach (var kv in v) if (!double.IsNaN(kv.Value) && !double.IsInfinity(kv.Value)) o[kv.Key] = Math.Round(kv.Value, 3);
            return o;
        }
        static Dictionary<string, double> ReadValues(JsonElement e)
        {
            var d = new Dictionary<string, double>();
            if (e.ValueKind == JsonValueKind.Object)
                foreach (var p in e.EnumerateObject().Take(1000)) if (p.Value.ValueKind == JsonValueKind.Number && p.Name.Length <= 64 && double.IsFinite(p.Value.GetDouble())) d[p.Name] = p.Value.GetDouble();
            return d;
        }
        // { provider: [ [bucket, total, input, output, cache read], ... ] }, buckets from the given one on
        static JsonObject BucketsJson(Dictionary<string, Dictionary<long, long[]>> b, long from)
        {
            var o = new JsonObject();
            foreach (var p in b)
            {
                var rows = new JsonArray();
                foreach (var kv in p.Value) if (kv.Key >= from) rows.Add(new JsonArray(kv.Key, kv.Value[0], kv.Value[1], kv.Value[2], kv.Value[3]));
                o[p.Key] = rows;
            }
            return o;
        }
        static Dictionary<string, Dictionary<long, long[]>> ReadBuckets(JsonElement e)
        {
            var o = new Dictionary<string, Dictionary<long, long[]>>();
            foreach (var p in e.EnumerateObject().Take(50))
            {
                var d = new Dictionary<long, long[]>();
                foreach (var r in p.Value.EnumerateArray().Take(20000)) d[r[0].GetInt64()] = new[] { r[1].GetInt64(), r[2].GetInt64(), r[3].GetInt64(), r[4].GetInt64() };
                o[p.Name] = d;
            }
            return o;
        }
        static byte[] Pack(JsonObject o)
        {
            using var ms = new MemoryStream();
            using (var z = new GZipStream(ms, CompressionLevel.Fastest, true)) { var b = Encoding.UTF8.GetBytes(o.ToJsonString()); z.Write(b, 0, b.Length); }
            return ms.ToArray();
        }
        static JsonDocument Unpack(Stream s)
        {
            using var z = new GZipStream(s, CompressionMode.Decompress);
            using var ms = new MemoryStream();
            var buf = new byte[65536];
            int n;
            while ((n = z.Read(buf, 0, buf.Length)) > 0) { ms.Write(buf, 0, n); if (ms.Length > MaxBody) throw new InvalidDataException("too large"); }
            return JsonDocument.Parse(ms.ToArray());
        }

        // ------------------------------------------------------------------ hub
        static void StartHub()
        {
            var l = new HttpListener();
            l.Prefixes.Add("http://" + hubBind + ":" + hubPort.ToString(Inv) + "/share/");
            try { l.Start(); }
            catch (Exception ex) { lastError = ex.Message; Service.LogLine("sharing: the hub did not start: " + ex.Message); return; }
            listener = l;
            Service.LogLine("sharing: hub \"" + Id + "\" on port " + hubPort.ToString(Inv) + ", " + paired.Count.ToString(Inv) + " devices paired");
            var slots = new SemaphoreSlim(8);   // a slow device must not hold up the others
            new Thread(() =>
            {
                while (true)
                {
                    HttpListenerContext ctx;
                    try { ctx = l.GetContext(); } catch (Exception ex) { Service.LogLine("sharing: hub stopped: " + ex.Message); return; }
                    slots.Wait();
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try { Hub(ctx); }
                        catch (Exception ex) { try { Service.LogLine("sharing: request refused: " + ex.Message); Reply(ctx, 400, Array.Empty<byte>()); } catch { try { ctx.Response.Abort(); } catch { } } }
                        finally { slots.Release(); }
                    });
                }
            }) { IsBackground = true, Name = "share-hub" }.Start();
        }

        static void Reply(HttpListenerContext ctx, int status, byte[] body)
        {
            var r = ctx.Response;
            r.StatusCode = status; r.ContentType = "application/octet-stream"; r.ContentLength64 = body.Length;
            r.OutputStream.Write(body, 0, body.Length); r.OutputStream.Close();
        }

        static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        static bool Same(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

        static void Hub(HttpListenerContext ctx)
        {
            var q = ctx.Request;
            if (q.HttpMethod != "POST" || q.ContentLength64 <= 0 || q.ContentLength64 > MaxBody) { Reply(ctx, 404, Array.Empty<byte>()); return; }
            if (q.Url.AbsolutePath == "/share/pair") { Reply2(ctx, Pair(Unpack(q.InputStream).RootElement)); return; }
            if (q.Url.AbsolutePath != "/share/push") { Reply(ctx, 404, Array.Empty<byte>()); return; }
            var id = CleanId(q.Headers["X-AgentPanel-Device"]);
            bool ok;
            lock (gate) ok = paired.TryGetValue(id, out var p) && Same(p.KeyHash, Hash(q.Headers["X-AgentPanel-Key"] ?? ""));
            if (!ok) { Reply(ctx, 401, Array.Empty<byte>()); return; }
            using var doc = Unpack(q.InputStream);
            Reply(ctx, 200, Pack(Push(id, doc.RootElement)));
        }
        static void Reply2(HttpListenerContext ctx, JsonObject o) { if (o == null) Reply(ctx, 403, Array.Empty<byte>()); else Reply(ctx, 200, Pack(o)); }

        static string NewCode()
        {
            const string Letters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";   // 32: none that look alike
            lock (gate) { code = RandomNumberGenerator.GetString(Letters, 8); codeUntil = DateTime.UtcNow.AddMinutes(10); codeTries = 0; return code; }
        }

        static JsonObject Pair(JsonElement e)
        {
            var id = CleanId(e.GetProperty("id").GetString());
            var name = e.GetProperty("name").GetString() ?? id;
            if (name.Length > 40) name = name.Substring(0, 40);
            lock (gate)
            {
                if (code.Length == 0 || DateTime.UtcNow > codeUntil) return null;
                if (!Same(code, (e.GetProperty("code").GetString() ?? "").Trim().ToUpperInvariant())) { if (++codeTries >= 5) code = ""; return null; }
                if (id.Length == 0 || id == Id) return null;
                code = "";
                var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                paired[id] = new Paired { Name = name, KeyHash = Hash(key) };
                WriteAtomic(pairedFile, JsonSerializer.Serialize(paired, Opts));
                Service.LogLine("sharing: paired with device \"" + id + "\"");
                return new JsonObject { ["key"] = key, ["hub"] = Id };
            }
        }

        static JsonObject Push(string id, JsonElement e)
        {
            var reply = new JsonObject { ["v"] = 1 };
            bool usageChanged = false;
            if (ReadQuota(e.GetProperty("quota"))) lock (gate) dirty = true;
            lock (gate)
            {
                var name = e.GetProperty("name").GetString() ?? id;
                data.Peers[id] = new Peer { Name = name.Length > 40 ? name.Substring(0, 40) : name, Seen = NowMs - (e.TryGetProperty("age", out var aged) ? Math.Max(0, aged.GetInt64()) : 0), V = ReadValues(e.GetProperty("values")) };
                dirty = true;
                data.Usage.TryGetValue(id, out var had);
                if (e.TryGetProperty("usage", out var u))
                {
                    var epoch = u.GetProperty("epoch").GetString(); long rev = u.GetProperty("rev").GetInt64(), from = u.GetProperty("from").GetInt64();
                    if (from > 0 && (had == null || had.Epoch != epoch)) reply["usage_need"] = true;   // a part of something not held here
                    else
                    {
                        var got = ReadBuckets(u.GetProperty("b"));
                        var next = new PeerUsage { Epoch = epoch, Rev = rev };
                        long cut = DateTimeOffset.UtcNow.AddDays(-Math.Max(31, Usage.Days)).ToUnixTimeSeconds() / 600;
                        foreach (var p in got)
                        {
                            var d = new Dictionary<long, long[]>(p.Value);
                            if (from > 0 && had.Buckets.TryGetValue(p.Key, out var old)) foreach (var kv in old) if (kv.Key < from && kv.Key >= cut) d[kv.Key] = kv.Value;
                            next.Buckets[p.Key] = d;
                        }
                        data.Usage[id] = next;
                        usageChanged = true;
                        reply["usage_ack"] = rev;
                    }
                }
                else if (e.TryGetProperty("usage_at", out var at))
                {
                    if (had == null || had.Epoch != at.GetProperty("epoch").GetString() || had.Rev != at.GetProperty("rev").GetInt64()) reply["usage_need"] = true;
                }
                var devs = new JsonObject { [Id] = new JsonObject { ["name"] = Name, ["age"] = OwnAge, ["values"] = ValuesJson(own) } };
                foreach (var kv in data.Peers)
                    if (kv.Key != id) devs[kv.Key] = new JsonObject { ["name"] = kv.Value.Name, ["age"] = Math.Max(0, NowMs - kv.Value.Seen), ["values"] = ValuesJson(kv.Value.V) };
                reply["devices"] = devs;
            }
            if (usageChanged) Usage.Rebuild();
            reply["quota"] = QuotaJson();
            // the other devices' tokens, summed, when they changed since what the member has
            var (mine, epochMine, revMine) = Usage.Current();
            var sets = new List<Dictionary<string, Dictionary<long, long[]>>> { mine };
            var stamp = new StringBuilder(epochMine).Append(':').Append(revMine.ToString(Inv));
            lock (gate)
                foreach (var kv in data.Usage.OrderBy(k => k.Key, StringComparer.Ordinal))
                    if (kv.Key != id) { sets.Add(kv.Value.Buckets); stamp.Append('|').Append(kv.Key).Append(':').Append(kv.Value.Epoch).Append(':').Append(kv.Value.Rev.ToString(Inv)); }
            var s = stamp.ToString();
            if (!e.TryGetProperty("have", out var have) || have.GetString() != s)
                reply["usage"] = new JsonObject { ["stamp"] = s, ["b"] = BucketsJson(Usage.Sum(sets), 0) };
            return reply;
        }

        // ------------------------------------------------------------------ member
        static readonly HttpClient http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(4), PooledConnectionLifetime = TimeSpan.FromMinutes(10), UseProxy = false }) { Timeout = TimeSpan.FromSeconds(20) };

        static JsonDocument Post(string url, JsonObject body, bool withKey)
        {
            using var m = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(Pack(body)) };
            if (withKey) { m.Headers.Add("X-AgentPanel-Device", Id); m.Headers.Add("X-AgentPanel-Key", memberKey); }
            using var r = http.Send(m);
            if (r.StatusCode == HttpStatusCode.Unauthorized) throw new InvalidOperationException("the hub does not know this device: pair it again");
            if (r.StatusCode == HttpStatusCode.Forbidden) throw new InvalidOperationException("the code is wrong or has expired");
            if (!r.IsSuccessStatusCode) throw new InvalidOperationException("the hub answered " + ((int)r.StatusCode).ToString(Inv));
            using var s = r.Content.ReadAsStream();
            return Unpack(s);
        }

        static void StartPushing()
        {
            lock (gate) { if (pushing) return; pushing = true; }
            new Thread(() =>
            {
                long acked = 0;
                int fails = 0;
                while (true)
                {
                    if (memberKey.Length == 0 || hubs.Length == 0) { Thread.Sleep(2000); continue; }
                    // the address that worked last first, then the others in their order
                    var order = hubInUse.Length > 0 ? new[] { hubInUse }.Concat(hubs.Where(h => h != hubInUse)) : hubs;
                    Exception last = null;
                    foreach (var h in order)
                    {
                        try { acked = PushOnce(h, acked); hubInUse = h; last = null; break; }
                        catch (Exception ex) { last = ex; }
                    }
                    if (last == null)
                    {
                        if (lastError.Length > 0 || lastOk == 0) Service.LogLine("sharing: connected to the hub");
                        lastError = ""; lastOk = NowMs; fails = 0;
                        Thread.Sleep(2000);
                    }
                    else
                    {
                        if (lastError != last.Message) Service.LogLine("sharing: hub not reached: " + last.Message);
                        lastError = last.Message; hubInUse = ""; fails++;
                        Thread.Sleep(Math.Min(30000, 2000 * fails));
                    }
                }
            }) { IsBackground = true, Name = "share-push" }.Start();
        }

        // One push. Returns the revision of this device's token usage the hub now holds (0: none).
        static long PushOnce(string hub, long acked)
        {
            var (buckets, epoch, rev) = Usage.Current();
            var body = new JsonObject { ["v"] = 1, ["name"] = Name, ["quota"] = QuotaJson() };
            string have;
            lock (gate) { body["values"] = ValuesJson(own); body["age"] = OwnAge; have = data.Usage.TryGetValue(Rest, out var r) ? r.Epoch : ""; }
            body["have"] = have;
            if (rev != acked)
            {
                long from = acked == 0 ? 0 : Usage.ChangedSince(acked);
                body["usage"] = new JsonObject { ["epoch"] = epoch, ["rev"] = rev, ["from"] = from, ["b"] = BucketsJson(buckets, from) };
            }
            else body["usage_at"] = new JsonObject { ["epoch"] = epoch, ["rev"] = rev };
            using var doc = Post(hub + "/share/push", body, true);
            var e = doc.RootElement;
            if (e.TryGetProperty("usage_ack", out var ack)) { acked = ack.GetInt64(); Usage.Acknowledged(acked); }
            if (e.TryGetProperty("usage_need", out _)) acked = 0;
            ReadQuota(e.GetProperty("quota"));
            bool usage = false;
            lock (gate)
            {
                var peers = new Dictionary<string, Peer>();
                foreach (var d in e.GetProperty("devices").EnumerateObject())
                {
                    var id = CleanId(d.Name);
                    if (id.Length == 0 || id == Id) continue;
                    peers[id] = new Peer { Name = d.Value.GetProperty("name").GetString() ?? id, Seen = NowMs - d.Value.GetProperty("age").GetInt64(), V = ReadValues(d.Value.GetProperty("values")) };
                }
                data.Peers = peers;
                if (e.TryGetProperty("usage", out var u))
                {
                    data.Usage = new Dictionary<string, PeerUsage> { [Rest] = new PeerUsage { Epoch = u.GetProperty("stamp").GetString() ?? "", Buckets = ReadBuckets(u.GetProperty("b")) } };
                    usage = true;
                }
                dirty = true;
            }
            if (usage) Usage.Rebuild();
            return acked;
        }

        // ------------------------------------------------------------------ /api/share, on 127.0.0.1
        public static byte[] Info()
        {
            var o = new JsonObject { ["role"] = Role, ["id"] = Id, ["name"] = Name, ["port"] = hubPort, ["error"] = lastError };
            var devs = new JsonArray();
            lock (gate)
            {
                o["paired"] = Role == "hub" ? paired.Count : memberKey.Length > 0 ? 1 : 0;
                o["connected"] = Role == "hub" ? listener != null : lastOk > 0 && NowMs - lastOk < OnlineMs;
                foreach (var kv in data.Peers) devs.Add(new JsonObject { ["id"] = kv.Key, ["name"] = kv.Value.Name, ["age"] = Math.Round((NowMs - kv.Value.Seen) / 1000.0, 1) });
            }
            o["devices"] = devs;
            return Encoding.UTF8.GetBytes(o.ToJsonString());
        }

        public static byte[] Change(string path, string body)
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            var e = doc.RootElement;
            switch (path)
            {
                case "/api/share/code":
                    if (Role != "hub") throw new InvalidOperationException("this device is not the hub");
                    return Encoding.UTF8.GetBytes(new JsonObject { ["code"] = NewCode(), ["minutes"] = 10 }.ToJsonString());
                case "/api/share/join":
                    if (Role != "member") throw new InvalidOperationException("share.role is not \"member\"");
                    var given = e.TryGetProperty("hub", out var h) && !string.IsNullOrWhiteSpace(h.GetString()) ? new[] { h.GetString().Trim().TrimEnd('/') } : hubs;
                    if (given.Length == 0) throw new InvalidOperationException("no hub address: set share.hub");
                    Exception last = null;
                    foreach (var url in given)
                    {
                        try
                        {
                            using var r = Post(url + "/share/pair", new JsonObject { ["code"] = e.GetProperty("code").GetString(), ["id"] = Id, ["name"] = Name }, false);
                            var key = r.RootElement.GetProperty("key").GetString();
                            WriteAtomic(keyFile, key);
                            memberKey = key; lastError = "";
                            Service.LogLine("sharing: paired with hub \"" + CleanId(r.RootElement.GetProperty("hub").GetString()) + "\"");
                            return Info();
                        }
                        catch (Exception ex) { last = ex; }
                    }
                    throw last;
                case "/api/share/remove":
                    if (Role != "hub") throw new InvalidOperationException("this device is not the hub");
                    var id = CleanId(e.GetProperty("id").GetString());
                    lock (gate)
                    {
                        if (!paired.Remove(id)) throw new InvalidOperationException("no such device");
                        WriteAtomic(pairedFile, JsonSerializer.Serialize(paired, Opts));
                        data.Peers.Remove(id); data.Usage.Remove(id); dirty = true;
                    }
                    Usage.Rebuild();
                    Service.LogLine("sharing: device \"" + id + "\" removed");
                    return Info();
                default: throw new InvalidOperationException("unknown request");
            }
        }
    }
}
