// Agent Panel data service core: everything that runs every second, compiled by agentpanel_service.ps1
// (Add-Type) instead of interpreted PowerShell.
//
// A sampler thread updates LibreHardwareMonitor and reads the external values from the registry once a
// second and builds the /api/state JSON; an HttpListener thread serves it on 127.0.0.1. The sensor list
// and each sensor's id string are cached, not rebuilt every second. Disks (label, LibreHardwareMonitor
// id) are looked up by the PowerShell host every 5 minutes and handed over with SetDisks.
//
//   GET /api/state    { "t", "elevated", "lhm": { id: value }, "ext": { index: value }, "disks": [ { label, id } ] }
//   GET /api/sensors  [ { "id", "hardware", "name", "type", "value" } ]: every sensor, for writing a layout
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

        // The PhysicalDisk instance of a storage id ends in Windows' disk number: "/hdd/4" is "4 H:".
        static void BuildDiskCounters()
        {
            foreach (var c in diskCounters.Values) { c.read.Dispose(); c.write.Dispose(); }
            diskCounters.Clear();
            var instances = new PerformanceCounterCategory("PhysicalDisk").GetInstanceNames();
            foreach (var h in hardware.Where(h => h.HardwareType == HardwareType.Storage))
            {
                var id = h.Identifier.ToString();
                var num = id.Substring(id.LastIndexOf('/') + 1);
                var inst = instances.FirstOrDefault(i => i.Split(' ')[0] == num);
                if (inst == null) continue;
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
                h.Update();
                foreach (var sub in h.SubHardware) sub.Update();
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
                    if (activity.ContainsKey(id)) continue;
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
            first = true;
            using (var key = extPath.Length > 0 ? extRoot.OpenSubKey(extPath) : null)
            {
                if (key != null)
                    foreach (var name in key.GetValueNames())
                    {
                        if (!name.StartsWith(extPrefix, StringComparison.Ordinal)) continue;
                        var idx = name.Substring(extPrefix.Length);
                        if (idx.Length == 0 || !idx.All(char.IsDigit)) continue;
                        // HWiNFO may write a thousands separator ("1,376")
                        var raw = Convert.ToString(key.GetValue(name), Inv)?.Replace(",", "") ?? "";
                        if (!double.TryParse(raw, NumberStyles.Float, Inv, out var d)) continue;
                        if (!first) sb.Append(','); first = false;
                        Str(sb, idx); sb.Append(':'); sb.Append(d.ToString("R", Inv));
                    }
            }
            sb.Append("},\"disks\":").Append(disksJson).Append('}');
            stateJson = Encoding.UTF8.GetBytes(sb.ToString());

            samples++;
            if (samples == 30)
                Log("update cost over the first 30 samples, total ms (wall / thread CPU): " +
                    string.Join(", ", costMs.Select(kv => kv.Key + " " + kv.Value.ToString("F0", Inv) + " / " + cpuMs[kv.Key].ToString("F0", Inv))));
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

        static void Handle(HttpListenerContext ctx)
        {
            const string Json = "application/json; charset=utf-8";
            switch (ctx.Request.Url.AbsolutePath)
            {
                case "/api/state": Send(ctx, 200, Json, stateJson); break;
                case "/api/sensors": Send(ctx, 200, Json, SensorsJson()); break;
                default: Send(ctx, 404, "text/plain", Encoding.UTF8.GetBytes("not found")); break;
            }
        }

        // Start the sampler and the HTTP server; returns at once (both run on background threads).
        public static void Start(int port)
        {
            Sample();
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
                    try { Handle(ctx); } catch { try { ctx.Response.Abort(); } catch { } }
                }
            }) { IsBackground = true, Name = "http" }.Start();
        }
    }
}
