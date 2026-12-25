// Stand-ins for the tests: sensors that do what a test tells them, a registry of its own, and a server that never answers.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace AgentPanelTests
{
    // One piece of hardware with one load and one temperature sensor. Mode: "ok" counts the value up at every update,
    // "throw" fails, "hang" never returns, "text" gives no number.
    public sealed class FakeHardware : IHardware
    {
        sealed class Sensor : ISensor
        {
            public FakeHardware Of;
            public IControl Control => null;
            public IHardware Hardware => Of;
            public Identifier Identifier { get; set; }
            public int Index => 0;
            public bool IsDefaultHidden => false;
            public float? Max => null;
            public float? Min => null;
            public string Name { get; set; }
            public IReadOnlyList<IParameter> Parameters => Array.Empty<IParameter>();
            public SensorType SensorType { get; set; }
            public float? Value => Of.Mode == "text" ? (float?)null : SensorType == SensorType.Power ? Of.Power : Of.Value;
            public IEnumerable<SensorValue> Values => Array.Empty<SensorValue>();
            public TimeSpan ValuesTimeWindow { get; set; }
            public void ResetMin() { }
            public void ResetMax() { }
            public void ClearValues() { }
            public void Accept(IVisitor visitor) { }
            public void Traverse(IVisitor visitor) { }
        }

        public volatile string Mode = "ok";
        public float Value = 10;
        public float? Power;   // none unless a test gives one

        public FakeHardware(string kind, string name, HardwareType type)
        {
            Identifier = new Identifier(kind, "0"); Name = name; HardwareType = type;
            bool cpu = type == HardwareType.Cpu;
            Sensors = new ISensor[] {
                new Sensor { Of = this, Identifier = new Identifier(kind, "0", "load", "0"), SensorType = SensorType.Load, Name = cpu ? "CPU Total" : "GPU Core" },
                new Sensor { Of = this, Identifier = new Identifier(kind, "0", "temperature", "0"), SensorType = SensorType.Temperature, Name = cpu ? "CPU Package" : "GPU Core" },
                new Sensor { Of = this, Identifier = new Identifier(kind, "0", "power", "0"), SensorType = SensorType.Power, Name = cpu ? "CPU Package" : "GPU Package" } };
        }
        public HardwareType HardwareType { get; }
        public Identifier Identifier { get; }
        public string Name { get; set; }
        public IHardware Parent => null;
        public ISensor[] Sensors { get; }
        public IHardware[] SubHardware => Array.Empty<IHardware>();
        public IDictionary<string, string> Properties => new Dictionary<string, string>();
        public string GetReport() => "";
        public event SensorEventHandler SensorAdded { add { } remove { } }
        public event SensorEventHandler SensorRemoved { add { } remove { } }
        public void Accept(IVisitor visitor) { }
        public void Traverse(IVisitor visitor) { }
        public void Update()
        {
            if (Mode == "throw") throw new InvalidOperationException("driver gone");
            if (Mode == "hang") Thread.Sleep(Timeout.Infinite);
            Value += 1;
        }
        public static List<IHardware> List(params FakeHardware[] all) => new List<IHardware>(all);
    }

    // A registry hive in a file of the test folder: the real registry is not touched.
    public static class Hive
    {
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int RegLoadAppKeyW(string file, out SafeRegistryHandle key, int access, int options, int reserved);
        public static RegistryKey Open(string file)
        {
            int rc = RegLoadAppKeyW(file, out var h, 0xF003F, 1, 0);   // KEY_ALL_ACCESS, REG_PROCESS_APPKEY
            if (rc != 0) throw new System.ComponentModel.Win32Exception(rc);
            return RegistryKey.FromHandle(h);
        }
    }

    // Takes connections on 127.0.0.1 and never says a word: a remote that is reachable and stuck.
    public sealed class SilentServer
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly List<TcpClient> held = new List<TcpClient>();
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public int Count { get { lock (held) return held.Count; } }
        public SilentServer()
        {
            listener.Start();
            new Thread(() => { while (true) { var c = listener.AcceptTcpClient(); lock (held) held.Add(c); } }) { IsBackground = true }.Start();
        }
    }

    // The data service as the tray sees it: gives Text to every request; none while Text is null.
    public sealed class Answers
    {
        public volatile string Text;
        public Answers(HttpListener l) =>
            new Thread(() => { while (true) { HttpListenerContext c; try { c = l.GetContext(); } catch { return; }
                if (Text == null) { c.Response.Abort(); continue; }
                var b = System.Text.Encoding.UTF8.GetBytes(Text); c.Response.ContentLength64 = b.Length; c.Response.OutputStream.Write(b, 0, b.Length); c.Response.Close(); } }) { IsBackground = true }.Start();
    }

    // A call for another thread: a PowerShell script block cannot run there.
    public static class Later
    {
        public static Action Call(Func<string, long, long> f, string a, long b) => () => f(a, b);
        public static Func<long> Result(Func<string, long, long> f, string a, long b) => () => f(a, b);
        // Give every request of a listener to a private static method of the service.
        public static void Serve(HttpListener l, System.Reflection.MethodInfo handler) =>
            new Thread(() => { while (true) { HttpListenerContext c; try { c = l.GetContext(); } catch { return; } try { handler.Invoke(null, new object[] { c }); } catch { } try { c.Response.Close(); } catch { } } }) { IsBackground = true }.Start();
    }

    // An Antigravity conversation database with the columns and the message fields the service reads, written through
    // Windows' own SQLite: step idx, metadata (protobuf) { 1: { 1: seconds }, 9: { 2: input, 3: output, 5: cache read } }.
    public static class Conversation
    {
        [DllImport("winsqlite3.dll")] static extern int sqlite3_open_v2(byte[] name, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll")] static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr call, IntPtr arg, out IntPtr error);
        [DllImport("winsqlite3.dll")] static extern int sqlite3_close_v2(IntPtr db);
        static byte[] Z(string s) => System.Text.Encoding.UTF8.GetBytes(s + "\0");
        static IEnumerable<byte> Varint(long v) { ulong u = (ulong)v; while (u > 127) { yield return (byte)(u | 128); u >>= 7; } yield return (byte)u; }
        static List<byte> Number(List<byte> to, int field, long v) { to.AddRange(Varint(field << 3)); to.AddRange(Varint(v)); return to; }
        static List<byte> Block(List<byte> to, int field, List<byte> inner) { to.AddRange(Varint(field << 3 | 2)); to.AddRange(Varint(inner.Count)); to.AddRange(inner); return to; }
        public static void Add(string file, long idx, long seconds, long input, long output, long cache)
        {
            var usage = Number(Number(Number(new List<byte>(), 2, input), 3, output), 5, cache);
            var meta = Block(Block(new List<byte>(), 1, Number(new List<byte>(), 1, seconds)), 9, usage);
            if (sqlite3_open_v2(Z(file), out var db, 6, IntPtr.Zero) != 0) throw new InvalidOperationException("no database");   // read, write, create
            int rc = sqlite3_exec(db, Z("create table if not exists steps (idx integer primary key, metadata blob); insert into steps values (" + idx + ", x'" + Convert.ToHexString(meta.ToArray()) + "')"), IntPtr.Zero, IntPtr.Zero, out _);
            sqlite3_close_v2(db);
            if (rc != 0) throw new InvalidOperationException("sqlite " + rc);
        }
    }
}
