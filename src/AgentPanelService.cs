// Agent Panel data service core: everything that runs every second, compiled by agentpanel_service.ps1
// (Add-Type) instead of interpreted PowerShell.
//
// A sampler thread updates LibreHardwareMonitor and reads the external values from the registry once a
// second and builds the /api/state JSON; an HttpListener thread serves it on 127.0.0.1. The sensor list
// and each sensor's id string are cached, not rebuilt every second. Disks (label, LibreHardwareMonitor
// id) are looked up by the PowerShell host every 5 minutes and handed over with SetDisks.
//
//   GET /api/state    { "t", "elevated", "lhm": { id: value }, "ext": { index: value }, "disks": [ { label, id } ],
//                       "usage": { "claude": {...}, "codex": {...} },      (usage: when scanning is on, see Usage)
//                       "device", "devices", "quota" }                     (see AgentPanelShare.cs)
//   GET /api/sensors  [ { "id", "hardware", "name", "type", "value" } ]: every sensor, for writing a layout
//   GET /api/series   { "step": 60, "end": unix s, "data": { source: [24 h of values, oldest first, null = none] } }
//                     the sources of the configuration's "record", sampled once a minute (see Series)
// The settings page (served from web\):
//   GET  /settings            the page
//   GET  /api/config          the configuration file, without its comments
//   POST /api/config          replace it (JSON object; the previous file is kept as <file>.bak), except "paths": the
//                             folders the service loads its programs from stay as the file has them (see KeepPaths)
//   POST /api/preview?page=id draw that page from the posted draft configuration: the renderer writes
//                             preview.png in the log folder (it watches preview.request)
//   GET  /api/preview.png, /api/preview.stamp   the drawing and its time (ms)
// Requests that change something must carry "X-AgentPanel: 1" and, when the browser sends an Origin,
// come from this service's own origin, so another web page cannot post to it from the browser.
// Every request must name this computer (Host: 127.0.0.1 or localhost, with the port): see OwnName.
//   GET  /api/screens         the screens as the renderer last saw them (screens.json in the log folder),
//                             for placing desktop cards: [ { number, name, primary, bounds, work, scale } ]
// The phone page (served from web\mobile.html), on 127.0.0.1 and, when remote.enabled, on every
// address of the machine at remote.port (a second listener that serves nothing else and only GET):
//   GET /m                the page (no data in it)
//   GET /m/api/layout     { "language", "columns", "pages" }: the pages it shows, read from the configuration
//                         (only those keys: no paths, tasks or other settings leave the machine)
//   GET /m/api/state, /m/api/series   as /api/state and /api/series
//   GET /api/remote       (127.0.0.1 only) { "enabled", "configured", "port", "key", "addresses", "networks",
//                         "elevated" }: what a device needs ("enabled": listening; "configured": remote.enabled is
//                         set; "networks": each connected network and whether Windows calls it Private or Public)
//   POST /api/remote      { "enabled": bool }: save remote.enabled and open or close the listener and the firewall
//                         rule at once (see SetRemote)
//   GET /api/share, POST /api/share/code, /join, /remove   (127.0.0.1 only) sharing between devices
// On the remote listener every /m/api request must carry the access key in the header "X-AgentPanel-Key".
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

namespace AgentPanelService
{
    public static class Service
    {
        static Computer computer;
        static List<IHardware> hardware;
        static readonly List<(ISensor sensor, string id, string hw)> sensors = new List<(ISensor, string, string)>();
        static readonly object sensorLock = new object();
        static volatile byte[] stateJson = Encoding.UTF8.GetBytes("{}");
        static volatile string disksJson = "[]";
        static bool elevated;
        static string logPath;
        static RegistryKey extRoot = Registry.CurrentUser;
        static string extPath = @"SOFTWARE\HWiNFO64\VSB", extPrefix = "ValueRaw";
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        static void Log(string m)
        {
            try { File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", Inv) + "  " + m + Environment.NewLine); }
            catch { }
        }

        // Open the sensors. Hardware of the types in skipTypes (LibreHardwareMonitor HardwareType names,
        // comma-separated, e.g. "GpuAmd") is opened but never updated: for a device whose driver
        // misbehaves when polled, or one the panel does not show.
        public static string Open(bool isElevated, string log, string skipTypes)
        {
            elevated = isElevated; logPath = log;
            var skip = new HashSet<string>((skipTypes ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                                           StringComparer.OrdinalIgnoreCase);
            computer = new Computer { IsCpuEnabled = true, IsGpuEnabled = true, IsMemoryEnabled = true, IsStorageEnabled = true };
            computer.Open();
            hardware = computer.Hardware.Where(h => !skip.Contains(h.HardwareType.ToString())).ToList();
            return string.Join("; ", hardware.Select(h => h.Identifier + " " + h.Name));
        }

        // Where external values come from: a registry key ("HKCU\..." or "HKLM\...") whose values named
        // <prefix><index> hold numbers. HWiNFO's "Gadget" output (HKCU\SOFTWARE\HWiNFO64\VSB, ValueRaw<n>)
        // is the default; any script can write values there too.
        public static void SetExternal(string key, string prefix)
        {
            var k = key ?? "";
            int slash = k.IndexOf('\\');
            var hive = slash < 0 ? k : k.Substring(0, slash);
            extPath = slash < 0 ? "" : k.Substring(slash + 1);
            extRoot = hive.ToUpperInvariant() switch
            {
                "HKLM" or "HKEY_LOCAL_MACHINE" => Registry.LocalMachine,
                _ => Registry.CurrentUser,
            };
            extPrefix = prefix ?? "";
        }

        public static string[] StorageIds() =>
            hardware.Where(h => h.HardwareType == HardwareType.Storage).Select(h => h.Identifier.ToString()).ToArray();

        // One external value: a finite number, or it is not taken ("NaN" or "1e999" would make the whole state
        // unreadable). HWiNFO may write thousands separators ("1,376"); any other single comma is a decimal comma.
        static readonly System.Text.RegularExpressions.Regex Thousands = new System.Text.RegularExpressions.Regex(@"^[+-]?[1-9]\d{0,2}(,\d{3})+(\.\d*)?$");
        static bool ParseExternal(string raw, out double d)
        {
            raw = (raw ?? "").Trim();
            if (Thousands.IsMatch(raw)) raw = raw.Replace(",", "");
            else if (raw.Count(c => c == ',') == 1 && !raw.Contains('.')) raw = raw.Replace(',', '.');
            return double.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, Inv, out d) && double.IsFinite(d);
        }

        // The registry keeps a value after the program that wrote it has stopped. A group ("external.stale":
        // { "900-965": 600 }) is one source's values: while none of them has changed for so many seconds, or since this
        // service started, the source counts as stopped and its values are left out.
        sealed class StaleGroup { public int From, To; public double Seconds; public string Last; public long ChangedAt = -1; }
        static List<StaleGroup> staleGroups = new List<StaleGroup>();
        // "<from>-<to>=<seconds>;..."; a part that is not understood is logged and ignored.
        public static void SetStale(string groups)
        {
            var list = new List<StaleGroup>();
            foreach (var part in (groups ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var kv = part.Split('=');
                var ends = kv[0].Split('-');
                if (kv.Length == 2 && ends.Length <= 2 && int.TryParse(ends[0], NumberStyles.None, Inv, out var a) && int.TryParse(ends[ends.Length - 1], NumberStyles.None, Inv, out var b)
                    && double.TryParse(kv[1], NumberStyles.Float, Inv, out var s) && s > 0) list.Add(new StaleGroup { From = a, To = b, Seconds = s });
                else Log("external.stale: not understood: " + part);
            }
            staleGroups = list;
        }
        static void DropStale(SortedDictionary<int, double> ext)
        {
            long now = Environment.TickCount64;
            foreach (var g in staleGroups)
            {
                var mine = ext.Where(kv => kv.Key >= g.From && kv.Key <= g.To).ToList();
                var text = string.Join(";", mine.Select(kv => kv.Key.ToString(Inv) + "=" + kv.Value.ToString("R", Inv)));
                if (g.Last != null && text != g.Last) g.ChangedAt = now;
                g.Last = text;
                if (g.ChangedAt < 0 || now - g.ChangedAt > g.Seconds * 1000) foreach (var kv in mine) ext.Remove(kv.Key);
            }
        }

        // JSON array of { label, id }, built by the host.
        public static void SetDisks(string json) { disksJson = string.IsNullOrWhiteSpace(json) ? "[]" : json; rebuildCounters = true; }

        static void RefreshSensorList()
        {
            lock (sensorLock)
            {
                sensors.Clear();
                foreach (var h in hardware)
                {
                    foreach (var s in h.Sensors) sensors.Add((s, s.Identifier.ToString(), h.Name));
                    foreach (var sub in h.SubHardware) foreach (var s in sub.Sensors) sensors.Add((s, s.Identifier.ToString(), sub.Name));
                }
            }
            Readings.Pick(hardware);
        }

        // Per hardware type: Update wall time and this thread's CPU time over the first 30 samples,
        // logged once (cost profile).
        static readonly Dictionary<string, double> costMs = new Dictionary<string, double>(), cpuMs = new Dictionary<string, double>();
        static int samples;

        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern bool GetThreadTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);
        static double ThreadCpuMs() { GetThreadTimes(GetCurrentThread(), out _, out _, out var k, out var u); return (k + u) / 10000.0; }

        // LibreHardwareMonitor's storage update reads every disk's SMART data, a few hundred ms of CPU for
        // five disks. Temperatures and used space change slowly, so storage is updated every
        // StorageSeconds; the read / write activity (ids <disk>/load/51 and /load/52) comes instead from
        // Windows' PhysicalDisk "% Disk Read Time" / "% Disk Write Time" counters, every second.
        public static int StorageSeconds = 30;
        static DateTime lastStorage = DateTime.MinValue;
        static readonly Dictionary<string, (PerformanceCounter read, PerformanceCounter write)> diskCounters =
            new Dictionary<string, (PerformanceCounter, PerformanceCounter)>();
        static volatile bool rebuildCounters = true;
        static readonly Dictionary<string, string> letterDisk = new Dictionary<string, string>();   // "c" -> "/nvme/1"

        // The PhysicalDisk instance of a storage id ends in Windows' disk number: "/hdd/4" is "4 H:".
        static void BuildDiskCounters()
        {
            foreach (var c in diskCounters.Values) { c.read.Dispose(); c.write.Dispose(); }
            diskCounters.Clear(); letterDisk.Clear();
            var instances = new PerformanceCounterCategory("PhysicalDisk").GetInstanceNames();
            Readings.Letters = instances.SelectMany(i => i.Split(' ').Skip(1)).Where(x => x.Length == 2 && x[1] == ':').ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var h in hardware.Where(h => h.HardwareType == HardwareType.Storage))
            {
                var id = h.Identifier.ToString();
                var num = id.Substring(id.LastIndexOf('/') + 1);
                var inst = instances.FirstOrDefault(i => i.Split(' ')[0] == num);
                if (inst == null) continue;
                foreach (var part in inst.Split(' ').Skip(1)) if (part.Length == 2 && part[1] == ':') letterDisk[part.Substring(0, 1).ToLowerInvariant()] = id;
                diskCounters[id] = (new PerformanceCounter("PhysicalDisk", "% Disk Read Time", inst, true),
                                    new PerformanceCounter("PhysicalDisk", "% Disk Write Time", inst, true));
            }
        }

        static void Num(StringBuilder sb, double v) => sb.Append(Math.Round(v, 3).ToString("R", Inv));
        static void Str(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (var ch in s ?? "")
            {
                if (ch == '"' || ch == '\\') sb.Append('\\').Append(ch);
                else if (ch < ' ') sb.Append("\\u").Append(((int)ch).ToString("x4", Inv));
                else sb.Append(ch);
            }
            sb.Append('"');
        }

        // Hardware whose last update failed ("/gpu-nvidia/0/"): its sensors keep their last values, which are left out.
        static readonly HashSet<string> failing = new HashSet<string>();
        internal static bool Failing(string sensorId) => failing.Count > 0 && failing.Any(f => sensorId.StartsWith(f, StringComparison.Ordinal));

        static void Sample()
        {
            var sw = new Stopwatch();
            bool storageDue = (DateTime.UtcNow - lastStorage).TotalSeconds >= StorageSeconds;
            if (storageDue) lastStorage = DateTime.UtcNow;
            foreach (var h in hardware)
            {
                if (h.HardwareType == HardwareType.Storage && !storageDue) continue;
                sw.Restart();
                double cpu0 = ThreadCpuMs();
                var prefix = h.Identifier + "/";
                try
                {
                    h.Update();
                    foreach (var sub in h.SubHardware) sub.Update();
                    if (failing.Remove(prefix)) Log("sensor works again: " + h.Name);
                }
                catch (Exception ex) { if (failing.Add(prefix)) Log("sensor failed, its values are left out: " + h.Name + ": " + ex.Message); }
                if (samples < 30)
                {
                    var k = h.HardwareType.ToString();
                    costMs[k] = (costMs.TryGetValue(k, out var v) ? v : 0) + sw.Elapsed.TotalMilliseconds;
                    cpuMs[k] = (cpuMs.TryGetValue(k, out var c) ? c : 0) + ThreadCpuMs() - cpu0;
                }
            }
            if (rebuildCounters) { rebuildCounters = false; try { BuildDiskCounters(); } catch (Exception ex) { Log("disk counters: " + ex.Message); } }
            var activity = new Dictionary<string, double>();
            foreach (var kv in diskCounters)
            {
                try
                {
                    activity[kv.Key + "/load/51"] = Math.Max(0, Math.Min(100, kv.Value.read.NextValue()));
                    activity[kv.Key + "/load/52"] = Math.Max(0, Math.Min(100, kv.Value.write.NextValue()));
                }
                catch { }
            }
            // Sensors can appear after the first updates (DIMMs, SMART): rebuild the list now and then.
            if (samples < 5 || samples % 60 == 0) RefreshSensorList();

            var sb = new StringBuilder(8192);
            sb.Append("{\"t\":").Append(DateTimeOffset.Now.ToUnixTimeMilliseconds().ToString(Inv));
            sb.Append(",\"elevated\":").Append(elevated ? "true" : "false");
            sb.Append(",\"lhm\":{");
            bool first = true;
            lock (sensorLock)
            {
                foreach (var (s, id, _) in sensors)
                {
                    if (activity.ContainsKey(id) || Failing(id)) continue;
                    var v = s.Value;
                    if (!v.HasValue || float.IsNaN(v.Value) || float.IsInfinity(v.Value)) continue;
                    if (!first) sb.Append(','); first = false;
                    Str(sb, id); sb.Append(':'); Num(sb, v.Value);
                }
            }
            foreach (var kv in activity)
            {
                if (!first) sb.Append(','); first = false;
                Str(sb, kv.Key); sb.Append(':'); Num(sb, kv.Value);
            }
            sb.Append("},\"ext\":{");
            var ext = new SortedDictionary<int, double>();
            using (var key = extPath.Length > 0 ? extRoot.OpenSubKey(extPath) : null)
            {
                if (key != null)
                    foreach (var name in key.GetValueNames())
                    {
                        if (!name.StartsWith(extPrefix, StringComparison.Ordinal)) continue;
                        var idx = name.Substring(extPrefix.Length);
                        if (!int.TryParse(idx, NumberStyles.None, Inv, out var n)) continue;
                        if (ParseExternal(Convert.ToString(key.GetValue(name), Inv), out var d)) ext[n] = d;
                    }
            }
            DropStale(ext);
            var extNow = new Dictionary<string, double>();
            first = true;
            foreach (var kv in ext)
            {
                var idx = kv.Key.ToString(Inv);
                extNow[idx] = kv.Value;
                if (!first) sb.Append(','); first = false;
                Str(sb, idx); sb.Append(':'); sb.Append(kv.Value.ToString("R", Inv));
            }
            sb.Append("},\"disks\":").Append(disksJson);
            if (Usage.Enabled || Share.On) sb.Append(",\"usage\":").Append(Usage.Json);
            var busy = new Dictionary<string, double[]>();
            foreach (var kv in letterDisk)
                if (activity.TryGetValue(kv.Value + "/load/51", out var rd) && activity.TryGetValue(kv.Value + "/load/52", out var wr)) busy[kv.Key] = new[] { rd, wr };
            Share.SetOwn(Readings.Now(busy), extNow);
            Share.AppendState(sb);
            sb.Append('}');
            stateJson = Encoding.UTF8.GetBytes(sb.ToString());
            Series.Offer(LhmValue, extNow);

            samples++;
            if (samples == 30)
                Log("update cost over the first 30 samples, total ms (wall / thread CPU): " +
                    string.Join(", ", costMs.Select(kv => kv.Key + " " + kv.Value.ToString("F0", Inv) + " / " + cpuMs[kv.Key].ToString("F0", Inv))));
        }

        // The current value of one LibreHardwareMonitor sensor, by id (for Series, once a minute).
        static double? LhmValue(string id)
        {
            lock (sensorLock)
                foreach (var (s, sid, _) in sensors)
                    if (sid == id && !Failing(id)) { var v = s.Value; return v.HasValue && !float.IsNaN(v.Value) ? v.Value : (double?)null; }
            return null;
        }

        static byte[] SensorsJson()
        {
            var sb = new StringBuilder(16384).Append('[');
            bool first = true;
            lock (sensorLock)
            {
                foreach (var (s, id, hw) in sensors)
                {
                    if (!first) sb.Append(','); first = false;
                    sb.Append("{\"id\":"); Str(sb, id);
                    sb.Append(",\"hardware\":"); Str(sb, hw);
                    sb.Append(",\"name\":"); Str(sb, s.Name);
                    sb.Append(",\"type\":"); Str(sb, s.SensorType.ToString());
                    sb.Append(",\"value\":");
                    var v = s.Value;
                    if (!v.HasValue || float.IsNaN(v.Value) || float.IsInfinity(v.Value)) sb.Append("null"); else Num(sb, v.Value);
                    sb.Append('}');
                }
            }
            return Encoding.UTF8.GetBytes(sb.Append(']').ToString());
        }

        static void Send(HttpListenerContext ctx, int code, string type, byte[] body)
        {
            var r = ctx.Response;
            r.StatusCode = code; r.ContentType = type;
            r.Headers["Cache-Control"] = "no-store";
            r.ContentLength64 = body.Length;
            r.OutputStream.Write(body, 0, body.Length);
            r.OutputStream.Close();
        }

        // ------------------------------------------------------------------ settings page support
        static string configPath = "", logsDir = "", webDir = "";
        static int servicePort;
        public static void SetPaths(string config, string logs, string web) { configPath = config ?? ""; logsDir = logs ?? ""; webDir = web ?? ""; }

        static bool MayChange(HttpListenerRequest q)
        {
            if (q.Headers["X-AgentPanel"] != "1") return false;
            var origin = q.Headers["Origin"];
            return string.IsNullOrEmpty(origin) || origin == "http://127.0.0.1:" + servicePort.ToString(Inv);
        }

        // A website can let its own name point to 127.0.0.1; the browser then takes the answers for the website's own and
        // lets it read them. The name it asks for gives it away.
        static bool OwnName(HttpListenerRequest q)
        {
            var port = servicePort == 80 ? "" : ":" + servicePort.ToString(Inv);
            var host = q.UserHostName ?? "";
            return host == "127.0.0.1" + port || host.Equals("localhost" + port, StringComparison.OrdinalIgnoreCase);
        }

        static string Body(HttpListenerRequest q)
        {
            if (q.ContentLength64 > 2_000_000) throw new InvalidDataException("too large");
            using var r = new StreamReader(q.InputStream, Encoding.UTF8);
            return r.ReadToEnd();
        }

        // A configuration must be one JSON object (comments and trailing commas allowed, as when read).
        static void CheckConfig(string text)
        {
            var opts = new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true };
            using var doc = System.Text.Json.JsonDocument.Parse(text, opts);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) throw new InvalidDataException("not a JSON object");
        }

        // The configuration as plain JSON: the file may hold comments and trailing commas, which a browser's JSON.parse
        // refuses. A file that is no JSON at all goes out as it is, and the settings page shows the error.
        static byte[] ConfigJson()
        {
            var raw = File.ReadAllText(configPath);
            try
            {
                var opts = new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true };
                using var doc = System.Text.Json.JsonDocument.Parse(raw, opts);
                using var ms = new MemoryStream();
                using (var w = new System.Text.Json.Utf8JsonWriter(ms)) doc.RootElement.WriteTo(w);
                return ms.ToArray();
            }
            catch (System.Text.Json.JsonException) { return Encoding.UTF8.GetBytes(raw); }
        }

        // "paths" names the folders this process, which runs as administrator, loads its DLLs from. Any program on the
        // computer can post a configuration, so the folders are not taken from it: the file keeps the ones it has. The
        // names of settings are read without regard to case, so every spelling counts.
        static string KeepPaths(string text)
        {
            static bool IsPaths(System.Text.Json.JsonProperty p) => p.Name.Equals("paths", StringComparison.OrdinalIgnoreCase);
            var opts = new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true };
            using var now = System.Text.Json.JsonDocument.Parse(File.ReadAllText(configPath), opts);
            using var posted = System.Text.Json.JsonDocument.Parse(text, opts);
            var kept = now.RootElement.EnumerateObject().Where(IsPaths).ToList();
            if (kept.Count == 0 && !posted.RootElement.EnumerateObject().Any(IsPaths)) return text;
            using var ms = new MemoryStream();
            using (var w = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                w.WriteStartObject();
                bool done = false;   // where the posted one stands, else at the end
                void Keep() { if (!done) foreach (var p in kept) p.WriteTo(w); done = true; }
                foreach (var p in posted.RootElement.EnumerateObject()) if (IsPaths(p)) Keep(); else p.WriteTo(w);
                Keep();
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        static void WriteAtomic(string path, string text)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, text);   // UTF-8 without a byte order mark
            File.Move(tmp, path, true);
        }

        static void Handle(HttpListenerContext ctx)
        {
            const string Json = "application/json; charset=utf-8";
            var q = ctx.Request;
            string path = q.Url.AbsolutePath;
            bool post = q.HttpMethod == "POST";
            if (!OwnName(q) || post && !MayChange(q)) { Send(ctx, 403, "text/plain", Encoding.UTF8.GetBytes("forbidden")); return; }
            switch (path)
            {
                case "/api/state": Send(ctx, 200, Json, stateJson); break;
                case "/api/sensors": Send(ctx, 200, Json, SensorsJson()); break;
                case "/api/series": Send(ctx, 200, Json, Series.Json()); break;
                case "/m": case "/m/": case "/m/api/layout": case "/m/api/state": case "/m/api/series":
                    Mobile(ctx, path); break;
                case "/api/remote":
                    if (!post) { Send(ctx, 200, Json, RemoteInfo()); break; }
                    try { Send(ctx, 200, Json, SetRemote(Body(q))); }
                    catch (Exception ex) { Log("phone page switch failed: " + ex.Message); Send(ctx, 400, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(ex.Message)); }
                    break;
                case "/api/share":
                    Send(ctx, 200, Json, Share.Info()); break;
                case "/api/share/code": case "/api/share/join": case "/api/share/remove":
                    if (!post) { Send(ctx, 405, "text/plain", Encoding.UTF8.GetBytes("POST")); break; }
                    try { Send(ctx, 200, Json, Share.Change(path, Body(q))); }
                    catch (Exception ex) { Send(ctx, 400, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(ex.Message)); }
                    break;
                case "/api/screens":
                    var scr = Path.Combine(logsDir, "screens.json");
                    Send(ctx, 200, Json, File.Exists(scr) ? File.ReadAllBytes(scr) : Encoding.UTF8.GetBytes("[]"));
                    break;
                case "/settings":
                case "/settings/":
                    var page = Path.Combine(webDir, "settings.html");
                    if (File.Exists(page)) Send(ctx, 200, "text/html; charset=utf-8", File.ReadAllBytes(page));
                    else Send(ctx, 404, "text/plain", Encoding.UTF8.GetBytes("settings page not installed"));
                    break;
                case "/api/config":
                    if (!post) { Send(ctx, 200, Json, ConfigJson()); break; }
                    try
                    {
                        var text = Body(q);
                        CheckConfig(text);
                        text = KeepPaths(text);
                        File.Copy(configPath, configPath + ".bak", true);
                        WriteAtomic(configPath, text);
                        Log("configuration saved from the settings page");
                        Send(ctx, 200, Json, Encoding.UTF8.GetBytes("{\"ok\":true}"));
                    }
                    catch (Exception ex) { Send(ctx, 400, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(ex.Message)); }
                    break;
                case "/api/preview":
                    if (!post) { Send(ctx, 405, "text/plain", Encoding.UTF8.GetBytes("POST")); break; }
                    try
                    {
                        var text = Body(q);
                        CheckConfig(text);
                        var draft = Path.Combine(logsDir, "preview_config.json");
                        WriteAtomic(draft, text);
                        var pageId = q.QueryString["page"] ?? "";
                        WriteAtomic(Path.Combine(logsDir, "preview.request"), pageId + "\n" + draft);
                        Send(ctx, 200, Json, Encoding.UTF8.GetBytes("{\"ok\":true}"));
                    }
                    catch (Exception ex) { Send(ctx, 400, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(ex.Message)); }
                    break;
                case "/api/preview.png":
                    var png = Path.Combine(logsDir, "preview.png");
                    if (File.Exists(png)) Send(ctx, 200, "image/png", File.ReadAllBytes(png)); else Send(ctx, 404, "text/plain", Encoding.UTF8.GetBytes("none"));
                    break;
                case "/api/preview.stamp":
                    var p2 = Path.Combine(logsDir, "preview.png");
                    long t = File.Exists(p2) ? new DateTimeOffset(File.GetLastWriteTimeUtc(p2)).ToUnixTimeMilliseconds() : 0;
                    Send(ctx, 200, Json, Encoding.UTF8.GetBytes("{\"t\":" + t.ToString(Inv) + "}"));
                    break;
                default: Send(ctx, 404, "text/plain", Encoding.UTF8.GetBytes("not found")); break;
            }
        }

        // ------------------------------------------------------------------ phone page
        static string remoteKey = "", remotePages = "";
        static int remotePort;
        static bool remoteOn, remoteWanted;
        static byte[] layoutJson;
        static DateTime layoutStamp;
        static readonly object layoutLock = new object();

        // The pages the phone page shows: "language", "columns" and the enabled pages (those named in
        // remote.pages, in that order, when it names any), read from the configuration file and cached
        // until the file changes. Nothing else of the configuration is passed on.
        static byte[] LayoutJson()
        {
            lock (layoutLock)
            {
                var stamp = File.GetLastWriteTimeUtc(configPath);
                if (layoutJson != null && stamp == layoutStamp) return layoutJson;
                var opts = new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true };
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(configPath), opts);
                var root = doc.RootElement;
                var want = remotePages.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();
                var pages = new List<System.Text.Json.JsonElement>();
                if (root.TryGetProperty("pages", out var ps) && ps.ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var p in ps.EnumerateArray())
                    {
                        if (p.TryGetProperty("enabled", out var en) && en.ValueKind == System.Text.Json.JsonValueKind.False) continue;
                        pages.Add(p);
                    }
                else
                    using (var d2 = System.Text.Json.JsonDocument.Parse("{\"id\":\"hardware\",\"title\":\"Hardware\",\"layout\":\"columns\"}"))
                        pages.Add(d2.RootElement.Clone());
                string Id(System.Text.Json.JsonElement p) => p.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
                if (want.Count > 0) pages = want.SelectMany(w => pages.Where(p => Id(p) == w)).ToList();
                using var ms = new MemoryStream();
                using (var w = new System.Text.Json.Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteString("language", root.TryGetProperty("language", out var lang) && lang.ValueKind == System.Text.Json.JsonValueKind.String ? lang.GetString() : "auto");
                    w.WritePropertyName("columns");
                    if (root.TryGetProperty("columns", out var cols)) cols.WriteTo(w); else { w.WriteStartArray(); w.WriteEndArray(); }
                    w.WritePropertyName("pages");
                    w.WriteStartArray();
                    foreach (var p in pages) p.WriteTo(w);
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
                layoutJson = ms.ToArray(); layoutStamp = stamp;
                return layoutJson;
            }
        }

        static void Mobile(HttpListenerContext ctx, string path)
        {
            const string Json = "application/json; charset=utf-8";
            var h = ctx.Response.Headers;
            h["X-Content-Type-Options"] = "nosniff";
            h["Referrer-Policy"] = "no-referrer";
            switch (path)
            {
                case "/m": case "/m/":
                    var page = Path.Combine(webDir, "mobile.html");
                    h["Content-Security-Policy"] = "default-src 'self'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src 'self' data:";
                    if (File.Exists(page)) Send(ctx, 200, "text/html; charset=utf-8", File.ReadAllBytes(page));
                    else Send(ctx, 404, "text/plain", Encoding.UTF8.GetBytes("phone page not installed"));
                    break;
                case "/m/api/layout":
                    try { Send(ctx, 200, Json, LayoutJson()); }
                    catch (Exception ex) { Send(ctx, 500, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("configuration: " + ex.Message)); }
                    break;
                case "/m/api/state": Send(ctx, 200, Json, stateJson); break;
                case "/m/api/series": Send(ctx, 200, Json, Series.Json()); break;
            }
        }

        // The remote listener: GET only, the phone page and its data, the data only with the key.
        static void HandleRemote(HttpListenerContext ctx)
        {
            var q = ctx.Request;
            string path = q.Url.AbsolutePath;
            if (q.HttpMethod != "GET" && q.HttpMethod != "HEAD") { Send(ctx, 405, "text/plain", Encoding.UTF8.GetBytes("GET")); return; }
            if (path == "/" ) { ctx.Response.Redirect("/m"); ctx.Response.Close(); return; }
            if (path != "/m" && path != "/m/" && !path.StartsWith("/m/api/", StringComparison.Ordinal))
            { Send(ctx, 404, "text/plain", Encoding.UTF8.GetBytes("not found")); return; }
            if (path.StartsWith("/m/api/", StringComparison.Ordinal))
            {
                var given = Encoding.UTF8.GetBytes(q.Headers["X-AgentPanel-Key"] ?? "");
                var key = Encoding.UTF8.GetBytes(remoteKey);
                if (key.Length == 0 || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(given, key))
                { Send(ctx, 401, "text/plain", Encoding.UTF8.GetBytes("access key required")); return; }
                if (path != "/m/api/layout" && path != "/m/api/state" && path != "/m/api/series")
                { Send(ctx, 404, "text/plain", Encoding.UTF8.GetBytes("not found")); return; }
            }
            Mobile(ctx, path);
        }

        // The machine's IPv4 addresses on interfaces that are up (not loopback): where a device can reach it.
        static List<string> Addresses()
        {
            var list = new List<string>();
            try
            {
                foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                    foreach (var a in ni.GetIPProperties().UnicastAddresses)
                        if (a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                            list.Add(a.Address.ToString());
                }
            }
            catch { }
            return list;
        }

        static byte[] RemoteInfo()
        {
            var sb = new StringBuilder("{\"enabled\":");
            sb.Append(remoteOn ? "true" : "false");
            sb.Append(",\"configured\":").Append(remoteWanted ? "true" : "false");
            sb.Append(",\"port\":").Append(remotePort.ToString(Inv));
            sb.Append(",\"key\":"); Str(sb, remoteOn ? remoteKey : "");
            sb.Append(",\"addresses\":[");
            var addrs = Addresses();
            for (int i = 0; i < addrs.Count; i++) { if (i > 0) sb.Append(','); Str(sb, addrs[i]); }
            sb.Append("],\"networks\":[");
            var nets = Networks();
            for (int i = 0; i < nets.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"name\":"); Str(sb, nets[i].name); sb.Append(",\"category\":"); Str(sb, nets[i].category); sb.Append('}');
            }
            sb.Append("],\"elevated\":").Append(elevated ? "true" : "false");
            return Encoding.UTF8.GetBytes(sb.Append('}').ToString());
        }

        // The connected networks and what Windows calls them (Public, Private, Domain): the firewall rule opens
        // the port on Private networks only, so a phone on a network called Public cannot reach the page.
        static List<(string name, string category)> Networks()
        {
            var list = new List<(string, string)>();
            try
            {
                var t = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"));   // NetworkListManager
                var nlm = Activator.CreateInstance(t);
                var nets = (System.Collections.IEnumerable)t.InvokeMember("GetNetworks", System.Reflection.BindingFlags.InvokeMethod, null, nlm, new object[] { 1 });   // connected
                foreach (var n in nets)
                {
                    var nt = n.GetType();
                    var name = nt.InvokeMember("GetName", System.Reflection.BindingFlags.InvokeMethod, null, n, null) as string ?? "";
                    int cat = Convert.ToInt32(nt.InvokeMember("GetCategory", System.Reflection.BindingFlags.InvokeMethod, null, n, null), Inv);
                    list.Add((name, cat == 1 ? "Private" : cat == 2 ? "Domain" : "Public"));
                }
            }
            catch { }
            return list;
        }

        // ------------------------------------------------------------------ turning the phone page on and off
        // POST /api/remote { "enabled": true|false } from the settings page: remote.enabled is saved in the
        // configuration, and the listener and the firewall rule "Agent Panel phone page" (TCP remote.port, Private
        // networks, local subnet) are opened or closed at once. The service runs elevated, so no UAC prompt.
        const string RuleName = "Agent Panel phone page";
        static HttpListener remoteListener;

        static string Netsh(string args)
        {
            var psi = new ProcessStartInfo("netsh.exe", args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi);
            var o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            return p.ExitCode == 0 ? null : o.Trim();
        }

        static byte[] SetRemote(string body)
        {
            var opts = new System.Text.Json.Nodes.JsonNodeOptions();
            var docOpts = new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true };
            bool on;
            using (var req = System.Text.Json.JsonDocument.Parse(body)) on = req.RootElement.GetProperty("enabled").GetBoolean();
            if (!elevated) throw new InvalidOperationException("the data service is not elevated: it cannot open the firewall");
            var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(configPath), opts, docOpts).AsObject();
            if (root["remote"] is not System.Text.Json.Nodes.JsonObject remote) { remote = new System.Text.Json.Nodes.JsonObject(); root["remote"] = remote; }
            int port = remote["port"] is System.Text.Json.Nodes.JsonValue pv && pv.TryGetValue<int>(out var pi) ? pi : 8831;
            remote["enabled"] = on;
            File.Copy(configPath, configPath + ".bak", true);
            WriteAtomic(configPath, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            remoteWanted = on;
            Netsh("advfirewall firewall delete rule name=\"" + RuleName + "\"");   // fails harmlessly when there is none
            if (on)
            {
                // The port comes from the configuration, which any program can post: it is opened only once this page has it,
                // so that nobody gets the port of another program opened (Remote Desktop, file sharing).
                if (remoteOn && remotePort != port) { try { remoteListener?.Stop(); remoteListener?.Close(); } catch { } remoteListener = null; remoteOn = false; }
                if (!remoteOn)
                {
                    var e = StartRemote(port, LoadKey(Path.Combine(logsDir, "remote_key.txt")));
                    if (e != null) throw new InvalidOperationException("phone page not started: " + e);
                }
                var err = Netsh("advfirewall firewall add rule name=\"" + RuleName + "\" dir=in action=allow protocol=TCP localport=" + port.ToString(Inv)
                                + " profile=private remoteip=localsubnet");
                if (err != null) throw new InvalidOperationException("firewall rule not added: " + err);
                Log("phone page turned on from the settings page");
            }
            else
            {
                try { remoteListener?.Stop(); remoteListener?.Close(); } catch { }
                remoteListener = null; remoteOn = false;
                Log("phone page turned off from the settings page");
            }
            return RemoteInfo();
        }

        // The access key from keyFile, made (24 random bytes, URL-safe base64) when the file is missing.
        public static string LoadKey(string keyFile)
        {
            if (File.Exists(keyFile))
            {
                var k = File.ReadAllText(keyFile).Trim();
                if (k.Length >= 16) return k;
            }
            var b = System.Security.Cryptography.RandomNumberGenerator.GetBytes(24);
            var key = Convert.ToBase64String(b).Replace('+', '-').Replace('/', '_').TrimEnd('=');
            WriteAtomic(keyFile, key);
            Log("made a new access key for the phone page");
            return key;
        }

        // The pages the phone page shows (comma-separated ids; empty = every enabled page), for both listeners.
        public static void SetMobilePages(string pages, bool wanted) { remotePages = pages ?? ""; remoteWanted = wanted; layoutJson = null; }

        // Serve the phone page on every address of the machine at port. Needs the process to be elevated
        // (an HttpListener on "+" needs administrator rights or a URL reservation) and an inbound firewall
        // rule for the port (install.ps1 adds one when remote.enabled). Returns an error, or null.
        public static string StartRemote(int port, string key)
        {
            if (string.IsNullOrEmpty(key) || key.Length < 16) return "no access key";
            remoteKey = key; remotePort = port;
            var listener = new HttpListener();
            listener.Prefixes.Add("http://+:" + port.ToString(Inv) + "/");
            try { listener.Start(); }
            catch (Exception ex) { return ex.Message; }
            remoteListener = listener;
            remoteOn = true;
            Log("phone page listening on port " + port.ToString(Inv) + " of every address");
            new Thread(() =>
            {
                while (true)
                {
                    HttpListenerContext ctx;
                    try { ctx = listener.GetContext(); }
                    catch (Exception ex) { if (remoteListener == listener) { Log("remote listener stopped: " + ex.Message); remoteOn = false; } return; }
                    Answer(ctx, remoteSlots, HandleRemote);
                }
            }) { IsBackground = true, Name = "http-remote" }.Start();
            return null;
        }

        // Requests are answered side by side, a few at a time: one that waits (pairing with a hub that does not answer,
        // a phone that stopped reading, the firewall) must not keep the renderer from its data. Those that change the
        // configuration still go one after another.
        static readonly SemaphoreSlim localSlots = new SemaphoreSlim(16), remoteSlots = new SemaphoreSlim(8);
        static readonly object changeLock = new object();
        static void Answer(HttpListenerContext ctx, SemaphoreSlim slots, Action<HttpListenerContext> handle)
        {
            slots.Wait();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { handle(ctx); } catch { try { ctx.Response.Abort(); } catch { } }
                finally { slots.Release(); }
            });
        }
        static void HandleInTurn(HttpListenerContext ctx)
        {
            if (ctx.Request.HttpMethod == "POST" && !ctx.Request.Url.AbsolutePath.StartsWith("/api/share", StringComparison.Ordinal)) lock (changeLock) Handle(ctx);
            else Handle(ctx);
        }

        // Start the sampler and the HTTP server; returns at once (both run on background threads).
        public static void Start(int port)
        {
            servicePort = port;
            try { Sample(); } catch (Exception ex) { Log("first sample: " + ex.Message); }
            new Thread(() =>
            {
                var next = DateTime.UtcNow;
                int errors = 0;
                while (true)
                {
                    next = next.AddSeconds(1);
                    try { Sample(); errors = 0; }
                    catch (Exception ex) { if (++errors <= 5) Log("sample error: " + ex.Message); }
                    var wait = next - DateTime.UtcNow;
                    if (wait > TimeSpan.Zero) Thread.Sleep(wait); else next = DateTime.UtcNow;
                }
            }) { IsBackground = true, Name = "sampler" }.Start();

            var listener = new HttpListener();
            listener.Prefixes.Add("http://127.0.0.1:" + port.ToString(Inv) + "/");
            listener.Start();
            Log("listening on http://127.0.0.1:" + port.ToString(Inv) + "/");
            new Thread(() =>
            {
                while (true)
                {
                    HttpListenerContext ctx;
                    try { ctx = listener.GetContext(); } catch (Exception ex) { Log("listener stopped: " + ex.Message); return; }
                    Answer(ctx, localSlots, HandleInTurn);
                }
            }) { IsBackground = true, Name = "http" }.Start();
        }

        internal static void LogLine(string m) => Log(m);
    }

    // ---------------------------------------------------------------------- token usage
    // Token usage of Codex, Claude Code and Antigravity from their local session logs, as TokenMaster counts it.
    //
    // The logs are large (2026-12-18: Codex 54 GB, Claude Code 12.6 GB), so the scan is incremental and
    // reads bytes, not text: per file it keeps the offset read up to, and only lines holding a marker
    // ("token_count" for Codex, "usage" in an assistant line for Claude) are parsed. Nothing but token
    // counts and timestamps is read out of a line; no prompt or reply text is kept.
    //   Codex: each token_count event carries the session's cumulative total_token_usage; the usage of a
    //          turn is the difference to the previous event of the same file. input_tokens includes the
    //          cached part: input = input - cached, cache read = cached, output = output_tokens (reasoning
    //          included), total = total_tokens.
    //   Claude: an assistant line's message.usage; the same message (message id + request id) is written
    //          on several lines, so each is counted once, at its largest. input = input + cache creation,
    //          cache read = cache_read_input_tokens, total = all four.
    //          Per login (claude_accounts): the Claude desktop app's session files name the organization each
    //          session ran under; a log line's sessionId is matched to them (see ReadClaudeSessions).
    //   Antigravity: one SQLite database per conversation (~\.gemini\antigravity\conversations\*.db); each
    //          model response is a row of its steps table whose metadata holds the call's usage (see
    //          ScanAntigravity). Read through Windows' own winsqlite3.dll; per database the last step read.
    // Totals are kept per provider in 10-minute buckets for `Days` days, in <dir>\usage_state.json.
    public static class Usage
    {
        public static bool Enabled;
        public static volatile string Json = "{}";
        public static int Days = 31;
        static string stateFile, codexRoot, agRoot, claudeSessions = "";
        static readonly List<string> Providers = new List<string> { "claude", "codex", "antigravity" };
        // Claude per login: the Claude desktop app files each session under <sessions>\<account>\<organization>\
        // local_*.json, whose cliSessionId is the sessionId of the Claude Code log lines. An organization
        // named in claude_accounts gets a provider of its own (counted in "claude" as well).
        static readonly Dictionary<string, string> orgProvider = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, string> sessionProvider = new Dictionary<string, string>();
        static readonly Dictionary<string, long> sessionFileTime = new Dictionary<string, long>();
        static string[] claudeRoots = Array.Empty<string>();
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly System.Text.Json.JsonSerializerOptions JsonOpts = new System.Text.Json.JsonSerializerOptions { IncludeFields = true };

        public sealed class FileState { public long Offset; public long[] Totals; }   // Totals (Codex): input, cached, output, total
        public sealed class StateData
        {
            public Dictionary<string, FileState> Files = new Dictionary<string, FileState>();
            // provider -> 10-minute bucket (unix s / 600) -> { total, input, output, cache read }
            public Dictionary<string, Dictionary<long, long[]>> Buckets = new Dictionary<string, Dictionary<long, long[]>>
                { ["codex"] = new Dictionary<long, long[]>(), ["claude"] = new Dictionary<long, long[]>(), ["antigravity"] = new Dictionary<long, long[]>() };
            public QuotaRecord CodexQuota;   // the newest rate_limits record seen in this device's Codex logs
        }
        static StateData data = new StateData();
        // Claude messages counted in this run: id -> counted { total, input, output, cache }
        static readonly Dictionary<string, long[]> claudeSeen = new Dictionary<string, long[]>();
        static bool firstPassDone;

        // What the sharing part and the JSON read: a copy of the buckets, made after each scan that changed them
        // and never changed afterwards. Rev counts the copies; Epoch names this run, whose revisions these are.
        // A provider goes by its account's key here (Share.Key).
        static readonly object snapLock = new object(), jsonLock = new object();
        static Dictionary<string, Dictionary<long, long[]>> snap = new Dictionary<string, Dictionary<long, long[]>>();
        static long snapRev;
        static readonly string Epoch = Guid.NewGuid().ToString("N");
        static long touched = long.MaxValue;                                          // the oldest bucket changed since the last copy
        static readonly SortedDictionary<long, long> changedFrom = new SortedDictionary<long, long>();   // revision -> the oldest bucket it changed

        static void Publish()
        {
            var s = new Dictionary<string, Dictionary<long, long[]>>();
            foreach (var p in data.Buckets) s[Share.Key(p.Key)] = p.Value.ToDictionary(k => k.Key, k => (long[])k.Value.Clone());
            lock (snapLock) { snap = s; snapRev++; changedFrom[snapRev] = touched; touched = long.MaxValue; if (changedFrom.Count > 5000) changedFrom.Remove(changedFrom.Keys.First()); }
        }
        public static (Dictionary<string, Dictionary<long, long[]>> buckets, string epoch, long rev) Current() { lock (snapLock) return (snap, Epoch, snapRev); }
        // The oldest bucket changed by the revisions after rev; 0 (everything) when one of them is no longer known.
        public static long ChangedSince(long rev)
        {
            lock (snapLock)
            {
                long min = long.MaxValue;
                for (long r = rev + 1; r <= snapRev; r++) { if (!changedFrom.TryGetValue(r, out var k)) return 0; min = Math.Min(min, k); }
                return Math.Max(0, min);
            }
        }
        public static void Acknowledged(long rev) { lock (snapLock) foreach (var k in changedFrom.Keys.Where(k => k <= rev).ToList()) changedFrom.Remove(k); }
        public static Dictionary<string, Dictionary<long, long[]>> Sum(IEnumerable<Dictionary<string, Dictionary<long, long[]>>> sets)
        {
            var o = new Dictionary<string, Dictionary<long, long[]>>();
            foreach (var set in sets)
                foreach (var p in set)
                {
                    if (!o.TryGetValue(p.Key, out var d)) o[p.Key] = d = new Dictionary<long, long[]>();
                    foreach (var kv in p.Value)
                    {
                        if (!d.TryGetValue(kv.Key, out var a)) d[kv.Key] = a = new long[4];
                        for (int i = 0; i < 4; i++) a[i] += kv.Value[i];
                    }
                }
            return o;
        }
        public static void Rebuild() { try { BuildJson(); } catch (Exception ex) { Service.LogLine("usage totals: " + ex.Message); } }

        // claudeAccounts: "<provider>=<organization id>;..." (claudeSessions: the desktop app's session folder).
        public static void Start(string dir, string codex, string claudeDirs, string antigravity, string claudeSessionsDir, string claudeAccounts, int days)
        {
            Enabled = true; Days = days > 0 ? days : 31;
            Directory.CreateDirectory(dir);
            stateFile = Path.Combine(dir, "usage_state.json");
            codexRoot = codex ?? "";
            agRoot = antigravity ?? "";
            claudeSessions = claudeSessionsDir ?? "";
            claudeRoots = (claudeDirs ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var pair in (claudeAccounts ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var kv = pair.Split('=', 2, StringSplitOptions.TrimEntries);
                if (kv.Length == 2 && kv[0].Length > 0 && kv[1].Length > 0 && !Providers.Contains(kv[0])) { orgProvider[kv[1]] = kv[0]; Providers.Add(kv[0]); }
            }
            try { if (File.Exists(stateFile)) data = System.Text.Json.JsonSerializer.Deserialize<StateData>(File.ReadAllText(stateFile), JsonOpts) ?? new StateData(); }
            catch (Exception ex) { Service.LogLine("usage state unreadable, starting over: " + ex.Message); data = new StateData(); }
            // a login provider new to the state: read the Claude logs again from the start, so it gets its history
            if (orgProvider.Values.Any(p => !data.Buckets.ContainsKey(p)))
            {
                Service.LogLine("usage: Claude logins added, reading the Claude logs again");
                data.Buckets["claude"] = new Dictionary<long, long[]>();
                foreach (var p in orgProvider.Values) data.Buckets[p] = new Dictionary<long, long[]>();
                foreach (var f in data.Files.Keys.Where(f => claudeRoots.Any(r => f.StartsWith(r, StringComparison.OrdinalIgnoreCase))).ToList()) data.Files.Remove(f);
            }
            foreach (var p in Providers) if (!data.Buckets.ContainsKey(p)) data.Buckets[p] = new Dictionary<long, long[]>();
            foreach (var p in data.Buckets.Keys.Where(p => !Providers.Contains(p)).ToList()) data.Buckets.Remove(p);   // logins no longer configured
            touched = 0;
            Publish();
            BuildJson();
            if (data.CodexQuota != null) Quota.Offer(Share.Key("codex"), data.CodexQuota);
            new Thread(() =>
            {
                if (data.CodexQuota == null) try { CodexQuotaFromTails(); } catch (Exception ex) { Service.LogLine("codex quota: " + ex.Message); }
                while (true) { ScanOnce(); Thread.Sleep(60000); }
            })   // the first read of a long history steps back for other work; the small reads after it must keep up on a busy machine
            { IsBackground = true, Name = "usage", Priority = data.Files.Count == 0 ? ThreadPriority.BelowNormal : ThreadPriority.Normal }.Start();
        }

        static void ScanOnce()
        {
            var sw = Stopwatch.StartNew();
            try
            {
                long bytes = ScanAll();
                Prune();
                if (touched != long.MaxValue) Publish();
                if (bytes > 0 || !firstPassDone) Save();
                if (!firstPassDone || sw.ElapsedMilliseconds > 5000)
                    Service.LogLine($"usage scan: {bytes / 1048576.0:F0} MB read in {sw.ElapsedMilliseconds / 1000.0:F1} s, {data.Files.Count} files known");
                firstPassDone = true;
                Thread.CurrentThread.Priority = ThreadPriority.Normal;
                BuildJson();
            }
            catch (Exception ex) { Service.LogLine("usage scan failed: " + ex.Message); Rebuild(); }   // "today" must still end at midnight
        }

        // The desktop app's session files of the organizations in claude_accounts: cliSessionId -> provider.
        static void ReadClaudeSessions()
        {
            if (orgProvider.Count == 0 || !Directory.Exists(claudeSessions)) return;
            foreach (var account in Directory.EnumerateDirectories(claudeSessions))
                foreach (var org in Directory.EnumerateDirectories(account))
                {
                    if (!orgProvider.TryGetValue(Path.GetFileName(org), out var prov)) continue;
                    foreach (var f in Directory.EnumerateFiles(org, "*.json"))
                    {
                        long t;
                        try { t = File.GetLastWriteTimeUtc(f).Ticks; } catch { continue; }
                        if (sessionFileTime.TryGetValue(f, out var had) && had == t) continue;
                        sessionFileTime[f] = t;
                        try
                        {
                            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(f));
                            foreach (var key in new[] { "cliSessionId", "lastAssistantCliSessionId" })
                                if (doc.RootElement.TryGetProperty(key, out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String && id.GetString() is string s && s.Length > 0)
                                    sessionProvider[s] = prov;
                        }
                        catch { }
                    }
                }
        }

        // The files under a folder; a subfolder that may not be read is passed over instead of ending the scan.
        static IEnumerable<string> Files(string root, string pattern, bool deep = true) =>
            Directory.EnumerateFiles(root, pattern, new EnumerationOptions { RecurseSubdirectories = deep, IgnoreInaccessible = true, AttributesToSkip = 0, MatchType = MatchType.Win32 });

        static long ScanAll()
        {
            long bytes = 0;
            ReadClaudeSessions();
            var cut = DateTime.Now.AddDays(-Days - 2);
            if (Directory.Exists(codexRoot))
                foreach (var f in Files(codexRoot, "*.jsonl"))
                {
                    // sessions\YYYY\MM\DD\rollout-...: a file not seen before is skipped when its day is past
                    if (!data.Files.ContainsKey(f) && PathDate(f) is DateTime d && d < cut) continue;
                    bytes += ScanFile(f, true);
                }
            foreach (var root in claudeRoots)
                if (Directory.Exists(root))
                    foreach (var f in Files(root, "*.jsonl"))
                    {
                        if (!data.Files.ContainsKey(f) && File.GetLastWriteTime(f) < cut) continue;
                        bytes += ScanFile(f, false);
                    }
            if (Directory.Exists(agRoot))
                foreach (var f in Files(agRoot, "*.db", false))
                {
                    var wal = f + "-wal";
                    var mtime = File.GetLastWriteTimeUtc(f);
                    if (File.Exists(wal)) { var w = File.GetLastWriteTimeUtc(wal); if (w > mtime) mtime = w; }
                    if (!data.Files.ContainsKey(f) && mtime < cut.ToUniversalTime()) continue;
                    bytes += ScanAntigravity(f, mtime.Ticks);
                }
            return bytes;
        }

        // One Antigravity conversation database: the steps after the last one read. A step that is a model
        // response carries, in its metadata (protobuf), field 1 = a Timestamp (1 = unix seconds) and field 9 =
        // the call's usage: 2 = input not served from the cache, 3 = output (9 thinking + 10 reply), 5 = cache
        // read. Offset is the last step index read; Totals[0] the database's write time when it was read.
        static long ScanAntigravity(string path, long mtime)
        {
            if (!data.Files.TryGetValue(path, out var st)) { st = new FileState { Offset = -1 }; data.Files[path] = st; }
            if (st.Totals != null && st.Totals.Length == 1 && st.Totals[0] == mtime) return 0;
            long read = 0;
            try
            {
                using var db = new Sqlite(path);
                foreach (var (idx, meta) in db.Steps(st.Offset))
                {
                    read += meta.Length;
                    if (idx > st.Offset) st.Offset = idx;
                    var u = Pb.Bytes(meta, 9);
                    if (u.IsEmpty) continue;
                    long secs = Pb.Varint(Pb.Bytes(meta, 1), 1);
                    if (secs <= 0) continue;
                    long input = Pb.Varint(u, 2), output = Pb.Varint(u, 3), cache = Pb.Varint(u, 5);
                    if (input + output + cache > 0)
                        Add("antigravity", DateTimeOffset.FromUnixTimeSeconds(secs), input + output + cache, input, output, cache);
                }
                st.Totals = new[] { mtime };
            }
            catch (Exception ex) { if (!firstPassDone) Service.LogLine("antigravity usage: " + Path.GetFileName(path) + ": " + ex.Message); }
            return read;
        }

        // The few protobuf reads the Antigravity scan needs: the first field of a number, as a varint or as bytes.
        static class Pb
        {
            static bool Next(ReadOnlySpan<byte> b, ref int i, out int field, out int wire, out long v, out int start, out int len)
            {
                field = wire = start = len = 0; v = 0;
                if (i >= b.Length) return false;
                ulong key = Read(b, ref i); field = (int)(key >> 3); wire = (int)(key & 7);
                switch (wire)
                {
                    case 0: v = (long)Read(b, ref i); return true;
                    case 1: i += 8; return i <= b.Length;
                    case 5: i += 4; return i <= b.Length;
                    case 2: len = (int)Read(b, ref i); start = i; i += len; return len >= 0 && i <= b.Length;
                    default: return false;
                }
            }
            static ulong Read(ReadOnlySpan<byte> b, ref int i)
            {
                ulong r = 0; int s = 0;
                while (i < b.Length) { byte x = b[i++]; r |= (ulong)(x & 0x7f) << s; s += 7; if ((x & 0x80) == 0 || s > 63) break; }
                return r;
            }
            public static long Varint(ReadOnlySpan<byte> b, int f)
            {
                int i = 0;
                try { while (Next(b, ref i, out var fi, out var w, out var v, out _, out _)) if (fi == f && w == 0) return v; } catch { }
                return 0;
            }
            public static ReadOnlySpan<byte> Bytes(ReadOnlySpan<byte> b, int f)
            {
                int i = 0;
                try { while (Next(b, ref i, out var fi, out var w, out _, out var s, out var n)) if (fi == f && w == 2) return b.Slice(s, n); } catch { }
                return ReadOnlySpan<byte>.Empty;
            }
        }

        // Read-only access to a SQLite file through winsqlite3.dll, which ships with Windows 10 and 11.
        sealed class Sqlite : IDisposable
        {
            const string Dll = "winsqlite3.dll";
            [System.Runtime.InteropServices.DllImport(Dll)] static extern int sqlite3_open_v2(byte[] name, out IntPtr db, int flags, IntPtr vfs);
            [System.Runtime.InteropServices.DllImport(Dll)] static extern int sqlite3_close_v2(IntPtr db);
            [System.Runtime.InteropServices.DllImport(Dll)] static extern int sqlite3_busy_timeout(IntPtr db, int ms);
            [System.Runtime.InteropServices.DllImport(Dll)] static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int n, out IntPtr stmt, IntPtr tail);
            [System.Runtime.InteropServices.DllImport(Dll)] static extern int sqlite3_bind_int64(IntPtr stmt, int i, long v);
            [System.Runtime.InteropServices.DllImport(Dll)] static extern int sqlite3_step(IntPtr stmt);
            [System.Runtime.InteropServices.DllImport(Dll)] static extern long sqlite3_column_int64(IntPtr stmt, int i);
            [System.Runtime.InteropServices.DllImport(Dll)] static extern IntPtr sqlite3_column_blob(IntPtr stmt, int i);
            [System.Runtime.InteropServices.DllImport(Dll)] static extern int sqlite3_column_bytes(IntPtr stmt, int i);
            [System.Runtime.InteropServices.DllImport(Dll)] static extern int sqlite3_finalize(IntPtr stmt);
            [System.Runtime.InteropServices.DllImport(Dll)] static extern IntPtr sqlite3_errmsg(IntPtr db);
            const int ReadOnly = 0x1, Uri = 0x40, Row = 100, Done = 101;
            IntPtr db;

            public Sqlite(string path)
            {
                var uri = "file:///" + path.Replace('\\', '/').Replace("%", "%25").Replace("?", "%3f").Replace("#", "%23") + "?mode=ro";
                if (sqlite3_open_v2(Utf8z(uri), out db, ReadOnly | Uri, IntPtr.Zero) != 0) throw new IOException(Error());
                sqlite3_busy_timeout(db, 2000);
            }
            static byte[] Utf8z(string s) => Encoding.UTF8.GetBytes(s + "\0");
            string Error() => db == IntPtr.Zero ? "open failed" : System.Runtime.InteropServices.Marshal.PtrToStringUTF8(sqlite3_errmsg(db)) ?? "error";

            // (idx, metadata) of the steps after the given index, in order; metadata copied out of SQLite.
            public List<(long, byte[])> Steps(long after)
            {
                var list = new List<(long, byte[])>();
                if (sqlite3_prepare_v2(db, Utf8z("select idx, metadata from steps where idx > ?1 order by idx"), -1, out var stmt, IntPtr.Zero) != 0) throw new IOException(Error());
                try
                {
                    sqlite3_bind_int64(stmt, 1, after);
                    int rc;
                    while ((rc = sqlite3_step(stmt)) == Row)
                    {
                        int n = sqlite3_column_bytes(stmt, 1);
                        var b = new byte[n];
                        if (n > 0) System.Runtime.InteropServices.Marshal.Copy(sqlite3_column_blob(stmt, 1), b, 0, n);
                        list.Add((sqlite3_column_int64(stmt, 0), b));
                    }
                    if (rc != Done) throw new IOException(Error());
                }
                finally { sqlite3_finalize(stmt); }
                return list;
            }
            public void Dispose() { if (db != IntPtr.Zero) { sqlite3_close_v2(db); db = IntPtr.Zero; } }
        }

        static DateTime? PathDate(string f)
        {
            var parts = f.Split(Path.DirectorySeparatorChar);
            for (int i = 0; i + 2 < parts.Length; i++)
                if (parts[i].Length == 4 && int.TryParse(parts[i], out var y) && int.TryParse(parts[i + 1], out var m) && int.TryParse(parts[i + 2], out var dd)
                    && y > 2000 && m >= 1 && m <= 12 && dd >= 1 && dd <= 31)
                    return new DateTime(y, m, dd);
            return null;
        }

        static readonly byte[] CodexMark = Encoding.UTF8.GetBytes("\"token_count\"");
        static readonly byte[] ClaudeMark = Encoding.UTF8.GetBytes("\"usage\"");

        // Read the part of a file written since the last scan; returns the bytes read.
        static long ScanFile(string path, bool codex)
        {
            long len;
            try { len = new FileInfo(path).Length; } catch { return 0; }
            if (!data.Files.TryGetValue(path, out var st)) { st = new FileState(); data.Files[path] = st; }
            if (len < st.Offset) { st.Offset = 0; st.Totals = null; }   // rewritten
            if (len == st.Offset) return 0;
            var mark = codex ? CodexMark : ClaudeMark;
            long read = 0;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
                fs.Seek(st.Offset, SeekOrigin.Begin);
                var buf = new byte[1 << 20];
                int filled = 0;
                while (true)
                {
                    int n = fs.Read(buf, filled, buf.Length - filled);
                    if (n <= 0) break;
                    read += n; filled += n;
                    var span = new ReadOnlySpan<byte>(buf, 0, filled);
                    int lastNl = span.LastIndexOf((byte)'\n');
                    if (lastNl < 0)
                    {
                        // one line longer than the buffer: grow it
                        if (filled == buf.Length) Array.Resize(ref buf, buf.Length * 2);
                        continue;
                    }
                    var whole = span.Slice(0, lastNl + 1);
                    if (whole.IndexOf(mark) >= 0)
                    {
                        int pos = 0;
                        while (pos < whole.Length)
                        {
                            int nl = whole.Slice(pos).IndexOf((byte)'\n');
                            var line = whole.Slice(pos, nl);
                            if (line.IndexOf(mark) >= 0) { try { if (codex) Codex(line, st); else Claude(line); } catch { } }
                            pos += nl + 1;
                        }
                    }
                    st.Offset += lastNl + 1;
                    int rest = filled - (lastNl + 1);
                    Buffer.BlockCopy(buf, lastNl + 1, buf, 0, rest);
                    filled = rest;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            return read;
        }

        static long L(System.Text.Json.JsonElement e, string n) =>
            e.TryGetProperty(n, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetInt64() : 0;

        static void Add(string provider, DateTimeOffset ts, long total, long input, long output, long cache)
        {
            if (ts < DateTimeOffset.UtcNow.AddDays(-Days)) return;
            var b = data.Buckets[provider];
            long key = ts.ToUnixTimeSeconds() / 600;
            if (!b.TryGetValue(key, out var a)) { a = new long[4]; b[key] = a; }
            a[0] += total; a[1] += input; a[2] += output; a[3] += cache;
            if (key < touched) touched = key;
        }

        // The account's quota as a token_count event carries it: payload.rate_limits, whose windows (primary,
        // secondary) are told apart by their length. Other limits (limit_id not "codex") are left alone.
        static void CodexQuota(System.Text.Json.JsonElement root, System.Text.Json.JsonElement payload)
        {
            if (!payload.TryGetProperty("rate_limits", out var rl) || rl.ValueKind != System.Text.Json.JsonValueKind.Object) return;
            if (rl.TryGetProperty("limit_id", out var lid) && lid.ValueKind == System.Text.Json.JsonValueKind.String && lid.GetString() != "codex") return;
            if (!root.TryGetProperty("timestamp", out var tsEl) || !DateTimeOffset.TryParse(tsEl.GetString(), Inv, DateTimeStyles.AssumeUniversal, out var ts)) return;
            var rec = new QuotaRecord { At = ts.ToUnixTimeSeconds(), From = Share.Id };
            // one from a wrong clock would hide every later record
            if (rec.At > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300 || (data.CodexQuota != null && data.CodexQuota.At >= rec.At)) return;
            foreach (var name in new[] { "primary", "secondary" })
            {
                if (!rl.TryGetProperty(name, out var w) || w.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                if (!w.TryGetProperty("used_percent", out var used) || !w.TryGetProperty("resets_at", out var reset)
                    || used.ValueKind != System.Text.Json.JsonValueKind.Number || reset.ValueKind != System.Text.Json.JsonValueKind.Number) continue;
                long minutes = L(w, "window_minutes");
                if (minutes == 10080) rec.W["week"] = new[] { used.GetDouble() / 100, reset.GetDouble() };
                else if (minutes == 300) rec.W["five"] = new[] { used.GetDouble() / 100, reset.GetDouble() };
            }
            if (rec.W.Count == 0) return;
            data.CodexQuota = rec;
            Quota.Offer(Share.Key("codex"), rec);
        }

        // Logs read before the quota was kept: look for its newest record in the ends of the newest files.
        static void CodexQuotaFromTails()
        {
            if (!Directory.Exists(codexRoot)) return;
            foreach (var f in Files(codexRoot, "*.jsonl").Select(f => new FileInfo(f)).OrderByDescending(f => f.LastWriteTimeUtc).Take(10))
            {
                using var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var buf = new byte[(int)Math.Min(2 << 20, fs.Length)];
                fs.Seek(-buf.Length, SeekOrigin.End);
                int n = fs.ReadAtLeast(buf, buf.Length, false);
                foreach (var line in Encoding.UTF8.GetString(buf, 0, n).Split('\n').Reverse().Where(l => l.Contains("\"token_count\"", StringComparison.Ordinal)).Take(20))
                    try
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(line);
                        if (doc.RootElement.TryGetProperty("payload", out var p)) CodexQuota(doc.RootElement, p);
                    }
                    catch (System.Text.Json.JsonException) { }   // the cut first line, or one being written
            }
        }

        static void Codex(ReadOnlySpan<byte> line, FileState st)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(line.ToArray());
            var r = doc.RootElement;
            if (!r.TryGetProperty("payload", out var p) || p.ValueKind != System.Text.Json.JsonValueKind.Object) return;
            CodexQuota(r, p);
            if (!p.TryGetProperty("info", out var info) || info.ValueKind != System.Text.Json.JsonValueKind.Object) return;
            if (!info.TryGetProperty("total_token_usage", out var u)) return;
            if (!r.TryGetProperty("timestamp", out var tsEl) || !DateTimeOffset.TryParse(tsEl.GetString(), Inv, DateTimeStyles.AssumeUniversal, out var ts)) return;
            var now = new[] { L(u, "input_tokens"), L(u, "cached_input_tokens"), L(u, "output_tokens"), L(u, "total_tokens") };
            var prev = st.Totals ?? new long[4];
            var d = new long[4];
            bool reset = false;
            for (int i = 0; i < 4; i++) { d[i] = now[i] - prev[i]; if (d[i] < 0) reset = true; }
            if (reset) d = now;   // a new session in the same file: count from zero
            st.Totals = now;
            if (d[3] <= 0) return;
            Add("codex", ts, d[3], d[0] - d[1], d[2], d[1]);
        }

        static void Claude(ReadOnlySpan<byte> line)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(line.ToArray());
            var r = doc.RootElement;
            if (!r.TryGetProperty("type", out var t) || t.GetString() != "assistant") return;
            if (!r.TryGetProperty("message", out var m) || !m.TryGetProperty("usage", out var u)) return;
            if (!r.TryGetProperty("timestamp", out var tsEl) || !DateTimeOffset.TryParse(tsEl.GetString(), Inv, DateTimeStyles.AssumeUniversal, out var ts)) return;
            string id = (m.TryGetProperty("id", out var mid) ? mid.GetString() : "") + "|" + (r.TryGetProperty("requestId", out var rid) ? rid.GetString() : "");
            long input = L(u, "input_tokens") + L(u, "cache_creation_input_tokens"), cache = L(u, "cache_read_input_tokens"), output = L(u, "output_tokens");
            var now = new[] { input + cache + output, input, output, cache };
            string login = r.TryGetProperty("sessionId", out var sid) && sid.ValueKind == System.Text.Json.JsonValueKind.String
                && sessionProvider.TryGetValue(sid.GetString() ?? "", out var lp) ? lp : null;
            if (id.Length > 1 && claudeSeen.TryGetValue(id, out var had))
            {
                var d = new long[4];
                bool more = false;
                for (int i = 0; i < 4; i++) { d[i] = Math.Max(0, now[i] - had[i]); if (d[i] > 0) more = true; had[i] = Math.Max(had[i], now[i]); }
                if (more) AddClaude(login, ts, d);
                return;
            }
            if (id.Length > 1) claudeSeen[id] = (long[])now.Clone();
            if (now[0] > 0) AddClaude(login, ts, now);
        }

        static void AddClaude(string login, DateTimeOffset ts, long[] d)
        {
            Add("claude", ts, d[0], d[1], d[2], d[3]);
            if (login != null) Add(login, ts, d[0], d[1], d[2], d[3]);
        }

        static void Prune()
        {
            long cut = DateTimeOffset.UtcNow.AddDays(-Days).ToUnixTimeSeconds() / 600;
            foreach (var b in data.Buckets.Values)
                foreach (var k in b.Keys.Where(k => k < cut).ToList()) b.Remove(k);
            // a folder that is away (a drive not connected) comes back: its files keep their place, or all of it would be counted again
            var away = claudeRoots.Append(codexRoot).Append(agRoot).Where(r => r.Length > 0 && !Directory.Exists(r)).ToList();
            foreach (var f in data.Files.Keys.Where(f => !File.Exists(f) && !away.Any(r => f.StartsWith(r, StringComparison.OrdinalIgnoreCase))).ToList()) data.Files.Remove(f);
            if (claudeSeen.Count > 400000) claudeSeen.Clear();
        }

        static void Save()
        {
            var tmp = stateFile + ".tmp";
            File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(data, JsonOpts));
            File.Move(tmp, stateFile, true);
        }

        // { "<provider>": { today, d7, d30, today_in, today_out, today_cache, rate24h: [144 totals, oldest first] }, "ready" }
        static void BuildJson()
        {
          lock (jsonLock)
          {
            var others = Share.OtherUsage();
            var mine = Current().buckets;
            var total = others.Count == 0 ? mine : Sum(others.Prepend(mine));
            var sb = new StringBuilder("{");
            long nowKey = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 600;
            long todayKey = new DateTimeOffset(DateTime.Today).ToUnixTimeSeconds() / 600;
            long k7 = nowKey - 7 * 144, k30 = nowKey - 30 * 144;
            bool first = true;
            foreach (var p in Providers.Select(Share.Key).Concat(total.Keys).Distinct().ToList())
            {
                if (!total.TryGetValue(p, out var b)) continue;
                if (p == "antigravity" && b.Count == 0 && !Directory.Exists(agRoot)) continue;
                long today = 0, d7 = 0, d30 = 0, tin = 0, tout = 0, tcache = 0;
                foreach (var kv in b)
                {
                    if (kv.Key > k30) d30 += kv.Value[0];
                    if (kv.Key > k7) d7 += kv.Value[0];
                    if (kv.Key >= todayKey) { today += kv.Value[0]; tin += kv.Value[1]; tout += kv.Value[2]; tcache += kv.Value[3]; }
                }
                if (!first) sb.Append(','); first = false;
                sb.Append(System.Text.Json.JsonSerializer.Serialize(p)).Append(":{\"today\":").Append(today.ToString(Inv)).Append(",\"d7\":").Append(d7.ToString(Inv))
                  .Append(",\"d30\":").Append(d30.ToString(Inv)).Append(",\"today_in\":").Append(tin.ToString(Inv))
                  .Append(",\"today_out\":").Append(tout.ToString(Inv)).Append(",\"today_cache\":").Append(tcache.ToString(Inv)).Append(",\"rate24h\":[");
                for (long k = nowKey - 143; k <= nowKey; k++)
                {
                    if (k > nowKey - 143) sb.Append(',');
                    sb.Append((b.TryGetValue(k, out var a) ? a[0] : 0).ToString(Inv));
                }
                sb.Append("]}");
            }
            sb.Append(first ? "\"ready\":" : ",\"ready\":").Append(firstPassDone ? "true" : "false").Append('}');
            Json = sb.ToString();
          }
        }
    }

    // ---------------------------------------------------------------------- minute series
    // The sources of the configuration's "record" ("ext:944", "lhm:<id>"), sampled once a minute and
    // kept for 24 hours in <dir>\series.json, for charts that outlive a restart.
    public static class Series
    {
        const int Keep = 1440;
        static int SaveEvery = 5;   // minutes
        static string file;
        static string[] sources = Array.Empty<string>();
        static readonly Dictionary<string, double?[]> data = new Dictionary<string, double?[]>();
        static long lastMinute = -1;
        static readonly object gate = new object();
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static void Start(string dir, string sourceList)
        {
            sources = (sourceList ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (sources.Length == 0) return;
            Directory.CreateDirectory(dir);
            file = Path.Combine(dir, "series.json");
            long nowMin = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
            foreach (var s in sources) data[s] = new double?[Keep];
            try
            {
                if (File.Exists(file))
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
                    long end = doc.RootElement.GetProperty("end").GetInt64() / 60;
                    foreach (var p in doc.RootElement.GetProperty("data").EnumerateObject())
                    {
                        if (!data.TryGetValue(p.Name, out var arr)) continue;
                        var vals = p.Value.EnumerateArray().ToArray();
                        for (int i = 0; i < vals.Length; i++)
                        {
                            long minute = end - (vals.Length - 1 - i);
                            long slot = minute - (nowMin - Keep + 1);
                            if (slot >= 0 && slot < Keep && vals[i].ValueKind == System.Text.Json.JsonValueKind.Number) arr[slot] = vals[i].GetDouble();
                        }
                    }
                }
            }
            catch (Exception ex) { Service.LogLine("series file unreadable, starting over: " + ex.Message); }
            lastMinute = nowMin;
        }

        // Called every second by the sampler; takes a sample when a new minute has begun.
        public static void Offer(Func<string, double?> lhm, Dictionary<string, double> ext)
        {
            if (sources.Length == 0) return;
            long nowMin = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
            if (nowMin == lastMinute) return;
            lock (gate)
            {
                int shift = (int)Math.Min(Keep, Math.Max(1, nowMin - lastMinute));
                foreach (var s in sources)
                {
                    var arr = data[s];
                    Array.Copy(arr, shift, arr, 0, Keep - shift);
                    for (int i = Keep - shift; i < Keep; i++) arr[i] = null;
                    double? v = s.StartsWith("ext:", StringComparison.Ordinal) ? (ext.TryGetValue(s.Substring(4), out var e) ? e : (double?)null)
                              : s.StartsWith("lhm:", StringComparison.Ordinal) ? lhm(s.Substring(4)) : Share.Value(s);
                    arr[Keep - 1] = v;
                }
                lastMinute = nowMin;
                if (nowMin % SaveEvery == 0) { try { File.WriteAllBytes(file + ".tmp", Build(nowMin)); File.Move(file + ".tmp", file, true); } catch { } }
            }
        }

        static byte[] Build(long nowMin)
        {
            var sb = new StringBuilder("{\"step\":60,\"end\":").Append((nowMin * 60).ToString(Inv)).Append(",\"data\":{");
            bool first = true;
            foreach (var kv in data)
            {
                if (!first) sb.Append(','); first = false;
                sb.Append('"').Append(kv.Key).Append("\":[");
                for (int i = 0; i < Keep; i++)
                {
                    if (i > 0) sb.Append(',');
                    var v = kv.Value[i];
                    sb.Append(v.HasValue ? Math.Round(v.Value, 2).ToString("R", Inv) : "null");
                }
                sb.Append(']');
            }
            return Encoding.UTF8.GetBytes(sb.Append("}}").ToString());
        }

        public static byte[] Json() { lock (gate) return Build(lastMinute < 0 ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60 : lastMinute); }
    }
}
