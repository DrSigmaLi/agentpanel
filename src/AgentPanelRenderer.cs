// Agent Panel renderer: draws the 1920x480 panel with SkiaSharp into a borderless WinForms window on the
// bar screen, from the data service's /api/state. Compiled at start by agentpanel_display.ps1 (Add-Type),
// no SDK needed.
//
// The layout is data: the "columns" of the configuration file, drawn left to right. Three column types:
//   rings          262 px: a title, up to four ring gauges in a 2x2 grid, up to two bar rows below
//   device         368 px: a CPU or GPU card: load ring with temperature, power, three bar rows,
//                  a temperature history graph, and either up to three small fans or a graphics-card fan
//   clock_storage  298 px: the date and time, and one row per disk the service reports
// A value is named by a source string: "lhm:<LibreHardwareMonitor sensor id>" or "ext:<index>" (an
// external value from the registry).
//
// Drawing: one 1920x480 Bgra8888 frame buffer shared by a SKBitmap and a System.Drawing.Bitmap (zero
// copy). The static layer (background, ribbons, frosted cards) is built once. Everything but the fans is
// redrawn 10 times a second; the fan regions alone 30 times a second, and only those rectangles are
// repainted on the window.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;
using SkiaSharp;

namespace AgentPanel
{
    // ---------------------------------------------------------------------- language
    // The panel's own words (not the titles and labels of the configuration, which are drawn as written) in
    // English or Chinese, and dates in each one's way: "Friday · 18 Dec 2026" / "周五 · 2026年12月18日".
    // "language": "en", "zh-CN", or "auto" (the default): Chinese when Windows' display language is Chinese.
    public static class Lang
    {
        public static bool Zh { get; private set; }
        static readonly Dictionary<string, (string en, string zh)> W = new Dictionary<string, (string, string)>
        {
            ["left7"] = ("7-day left", "7 天剩余"), ["h5"] = ("5 h", "5 小时"), ["d7"] = ("7 d", "7 天"), ["d30"] = ("30 d", "30 天"),
            ["nodata"] = ("no data", "无数据"), ["no5h"] = ("no 5 h window", "无 5 小时窗口"),
            ["used"] = ("used {0}%", "已用 {0}%"), ["resets"] = (" · resets {0}", " · {0} 重置"),
            ["collecting"] = ("collecting…", "正在收集…"), ["peak"] = ("peak ", "峰值 "),
            ["today"] = ("Today", "今天"), ["in"] = ("in", "输入"), ["out"] = ("out", "输出"), ["cache"] = ("cache", "缓存"),
            ["notelevated"] = ("not elevated", "未提权"), ["offline"] = ("offline", "离线"),
            ["fans"] = ("Fans", "风扇"), ["storage"] = ("Storage", "存储"),
            ["left"] = ("{0}% left", "剩余 {0}%"), ["used24"] = ("{0}% used in 24 h", "24 小时用掉 {0}%"),
            ["tokens24"] = ("{0} tokens · 24 h", "24 小时 {0} token"), ["peakrate"] = ("peak {0} / 10 min", "峰值 {0} / 10 分钟"),
            ["ago24"] = ("24 h ago", "24 小时前"), ["ago12"] = ("12 h ago", "12 小时前"), ["now"] = ("now", "现在"),
            ["readago"] = ("last updated {0} ago", "上次更新：{0}前"),
            ["retry"] = ("Retrying", "更新失败，重试中"),
            ["signin"] = ("Sign in again", "请重新登录"),
            ["limited"] = ("Rate limited", "请求受限，等待中"),
            ["paused"] = ("Refresh paused", "自动续期已暂停"),
        };
        // A length of time in its two largest units: "2 h 45 min", "3 d 4 h".
        public static string Age(double seconds)
        {
            long m = (long)Math.Max(0, seconds / 60), h = m / 60, d = h / 24;
            string N(long n, string en, string zh) => n.ToString(CultureInfo.InvariantCulture) + " " + (Zh ? zh : en);
            if (d > 0) return N(d, "d", "天") + (h % 24 > 0 ? " " + N(h % 24, "h", "小时") : "");
            if (h > 0) return N(h, "h", "小时") + (m % 60 > 0 ? " " + N(m % 60, "min", "分钟") : "");
            return N(m, "min", "分钟");
        }
        static readonly string[] ZhDays = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };
        static readonly CultureInfo EnGb = CultureInfo.GetCultureInfo("en-GB");

        // "auto" or nothing: Windows' display language decides.
        public static string Resolve(string language)
        {
            if (string.IsNullOrEmpty(language) || language.Equals("auto", StringComparison.OrdinalIgnoreCase))
                return CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-CN" : "en";
            return language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-CN" : "en";
        }
        public static void Set(string language) => Zh = Resolve(language) == "zh-CN";
        public static string Get(string key) => W.TryGetValue(key, out var w) ? (Zh ? w.zh : w.en) : key;
        public static string Weekday(DateTime d) => Zh ? ZhDays[(int)d.DayOfWeek] : d.ToString("dddd", EnGb);
        public static string ShortWeekday(DateTime d) => Zh ? ZhDays[(int)d.DayOfWeek] : d.ToString("ddd", EnGb);
        public static string Date(DateTime d, bool year) =>
            Zh ? (year ? d.Year.ToString(CultureInfo.InvariantCulture) + "年" : "") + d.Month.ToString(CultureInfo.InvariantCulture) + "月" + d.Day.ToString(CultureInfo.InvariantCulture) + "日"
               : d.ToString(year ? "d MMM yyyy" : "d MMM", EnGb);
    }

    public sealed class State
    {
        public Dictionary<string, double> Lhm = new Dictionary<string, double>();
        public Dictionary<string, double> Ext = new Dictionary<string, double>();
        public List<(string label, string id)> Disks = new List<(string, string)>();
        public bool Elevated = true;
        public double T;   // when the service made it, Unix ms
        // "usage": numbers as "claude.today" (source "usage:claude.today"), and each provider's rate24h
        public Dictionary<string, double> Usage = new Dictionary<string, double>();
        public Dictionary<string, double[]> UsageRate = new Dictionary<string, double[]>();
        // "devices" and "quota", under their source names: "device:<id>/<reading>", "quota:<key>/<name>"
        public Dictionary<string, double> Shared = new Dictionary<string, double>();

        public static State Parse(JsonElement r)
        {
            var s = new State();
            if (r.TryGetProperty("t", out var t) && t.ValueKind == JsonValueKind.Number) s.T = t.GetDouble();
            var self = r.TryGetProperty("device", out var me) && me.ValueKind == JsonValueKind.String ? me.GetString() : null;   // also "device:self/..."
            if (r.TryGetProperty("lhm", out var l) && l.ValueKind == JsonValueKind.Object)
                foreach (var p in l.EnumerateObject()) if (p.Value.ValueKind == JsonValueKind.Number) s.Lhm[p.Name] = p.Value.GetDouble();
            if (r.TryGetProperty("ext", out var v) && v.ValueKind == JsonValueKind.Object)
                foreach (var p in v.EnumerateObject()) if (p.Value.ValueKind == JsonValueKind.Number) s.Ext[p.Name] = p.Value.GetDouble();
            if (r.TryGetProperty("disks", out var d) && d.ValueKind == JsonValueKind.Array)
                foreach (var e in d.EnumerateArray())
                    s.Disks.Add((e.GetProperty("label").GetString() ?? "", e.GetProperty("id").GetString() ?? ""));
            if (r.TryGetProperty("elevated", out var el) && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False))
                s.Elevated = el.GetBoolean();
            if (r.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                foreach (var prov in u.EnumerateObject())
                {
                    if (prov.Value.ValueKind != JsonValueKind.Object) continue;
                    foreach (var f in prov.Value.EnumerateObject())
                    {
                        if (f.Value.ValueKind == JsonValueKind.Number) s.Usage[prov.Name + "." + f.Name] = f.Value.GetDouble();
                        else if (f.Value.ValueKind == JsonValueKind.Array && f.Name == "rate24h")
                            s.UsageRate[prov.Name] = f.Value.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? x.GetDouble() : 0).ToArray();
                    }
                }
            if (r.TryGetProperty("devices", out var dv) && dv.ValueKind == JsonValueKind.Object)
                foreach (var dev in dv.EnumerateObject())
                {
                    if (dev.Value.ValueKind != JsonValueKind.Object) continue;
                    void Put(string name, double value)
                    {
                        s.Shared["device:" + dev.Name + "/" + name] = value;
                        if (dev.Name == self) s.Shared["device:self/" + name] = value;
                    }
                    foreach (var f in dev.Value.EnumerateObject()) if (f.Value.ValueKind == JsonValueKind.Number) Put(f.Name, f.Value.GetDouble());
                    if (dev.Value.TryGetProperty("v", out var vals) && vals.ValueKind == JsonValueKind.Object)
                        foreach (var f in vals.EnumerateObject()) if (f.Value.ValueKind == JsonValueKind.Number) Put(f.Name, f.Value.GetDouble());
                }
            if (r.TryGetProperty("quota", out var qt) && qt.ValueKind == JsonValueKind.Object)
                foreach (var k in qt.EnumerateObject())
                    if (k.Value.ValueKind == JsonValueKind.Object)
                        foreach (var f in k.Value.EnumerateObject()) if (f.Value.ValueKind == JsonValueKind.Number) s.Shared["quota:" + k.Name + "/" + f.Name] = f.Value.GetDouble();
            return s;
        }

        // The value a source string names, or null.
        public double? Get(string src)
        {
            if (string.IsNullOrEmpty(src)) return null;
            if (src.StartsWith("lhm:", StringComparison.Ordinal)) return Lhm.TryGetValue(src.Substring(4), out var a) ? a : (double?)null;
            if (src.StartsWith("ext:", StringComparison.Ordinal)) return Ext.TryGetValue(src.Substring(4), out var b) ? b : (double?)null;
            if (src.StartsWith("usage:", StringComparison.Ordinal)) return Usage.TryGetValue(src.Substring(6), out var c) ? c : (double?)null;
            return Shared.TryGetValue(src, out var e) ? e : (double?)null;
        }
    }

    // ---------------------------------------------------------------------- layout
    public sealed class Cell
    {
        public string Label = "", Value, Ring, InnerRing, Unit = "", Inner = "", Style = "";
        public string SubText = "", SubSource, SubUnit = "", SubMissing = "";
        public int Decimals, SubDecimals;
        public double Min, Max = 100;
        public bool SubFaint;
        public SKColor? LabelColor;
    }
    public sealed class BarRow { public string Label = "", Used, Read, Write; }
    public sealed class Row { public string Label = "", Source, Unit = ""; public int Decimals; public double Min, Max = 100, Divide = 1; }
    public sealed class Fan { public string Label = "", Source; }

    public sealed class Column
    {
        public string Type, Title = "", Offline, Load, Temperature, Power, History, CardFan;
        public int X, Width;
        public Cell[] Cells = new Cell[4];
        public List<BarRow> Bars = new List<BarRow>();
        public List<Row> Rows = new List<Row>();
        public List<Fan> Fans = new List<Fan>();
    }

    // A page: what the bar screen shows. "columns" is the full-screen panel of the configuration's
    // "columns"; "corners" hides the panel (so the desktop wallpaper shows, e.g. Wallpaper Engine's) and
    // draws up to four small transparent areas in the screen's corners. Pages are switched by writing a
    // page id to page.txt in the log folder (the tray controller does that, from its menu and hotkeys).
    public sealed class PageDef
    {
        public string Id = "", Title = "", Hotkey = "", Kind = "columns";
        public bool Enabled = true;
        public readonly Dictionary<string, AreaDef> Areas = new Dictionary<string, AreaDef>();
        public readonly List<AgentDef> Agents = new List<AgentDef>();
        public readonly List<FooterDef> Footers = new List<FooterDef>();
        public readonly List<DeviceDef> Devices = new List<DeviceDef>();
        public static readonly string[] Corners = { "top_left", "top_right", "bottom_left", "bottom_right" };
        public static bool Supported(string kind) => kind == "columns" || kind == "corners" || kind == "agents";
    }
    // One corner area: "empty" (no window), "clock", or "rings" (a title and up to four rings).
    public sealed class AreaDef
    {
        public string Type = "empty", Title = "";
        public readonly List<RingItem> Items = new List<RingItem>();
    }
    // A ring in a corner area: "value" fills it (min..max) and is printed in it; style "quota" colours it
    // red (empty) to green (full); "sub" is a temperature appended to the label ("CPU 69°").
    public sealed class RingItem
    {
        public string Label = "", Value, Unit = "", Style = "", Sub, SubUnit = "°";
        public int Decimals, SubDecimals;
        public double Min, Max = 100, Divide = 1;   // Divide: the number shown is value / Divide (min and max stay raw)
    }

    // A public announcement is a deadline, independent of every account quota and reset.
    public sealed class ResetNotice
    {
        public string Handle, Label, Posted, Deadline, High, Low, Checked, Status;
        public SKImage Avatar;
        public bool Wide;
        public static bool ValidHandle(string s) => !string.IsNullOrEmpty(s) && s.Length <= 15 &&
            s.All(c => c == '_' || c >= '0' && c <= '9' || c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z');

        public (string Url, string Detail, string Clock, double Fraction) Read(State state, long now)
        {
            var profile = "https://x.com/" + Handle;
            double status = state.Get(Status) ?? 0;
            double check = state.Get(Checked) ?? 0;
            string no = Lang.Zh ? "暂无已核实预告" : "No verified announcement";
            if (check > 0 && (now - check > 10800 || check > now + 60)) status = 5;
            if (status == 1 && check > 0)
            {
                double at = state.Get(Posted) ?? 0, due = state.Get(Deadline) ?? 0;
                double hi = state.Get(High) ?? -1, lo = state.Get(Low) ?? -1;
                if (at >= 946684800 && at <= now && due > at && due - at <= 259200 && due < 4102444800
                    && hi >= 100000000 && hi < 100000000000 && lo >= 0 && lo < 1000000000
                    && hi == Math.Truncate(hi) && lo == Math.Truncate(lo))
                {
                    if (due <= now) status = 2;
                    else
                    {
                        var id = hi.ToString("0", CultureInfo.InvariantCulture) + lo.ToString("000000000", CultureInfo.InvariantCulture);
                        var local = DateTimeOffset.FromUnixTimeSeconds((long)due).ToLocalTime().ToString("MM/dd HH:mm", CultureInfo.InvariantCulture);
                        long s = (long)due - now;
                        string clock = $"{s / 3600:00}:{s / 60 % 60:00}:{s % 60:00}";
                        return (profile + "/status/" + id, Lang.Zh ? $"最晚 {local} · 待账号确认" : $"By {local} · account pending",
                                clock, (due - now) / (due - at));
                    }
                }
            }
            string detail = status switch {
                2 => Lang.Zh ? "已过截止时间 · 待账号确认" : "Deadline passed · account pending",
                3 => Lang.Zh ? "预告已取消或调整" : "Cancelled or revised",
                4 => Lang.Zh ? "账号额度已回升" : "Account quota increased",
                5 => Lang.Zh ? "来源已过期 · 暂无已核实预告" : "Source stale · no verified notice",
                _ => no
            };
            return (profile, detail, "", 0);
        }
    }

    // Agent cards use quota and time-left sources, plus a recorded series or per-provider usage chart.
    public sealed class AgentDef
    {
        public ResetNotice Notice;
        public string Name = "", Org = "", Left7, WeekLeft, Reset7, Left5, Window5, Reset5;
        // a third bar: a quota of its own (Claude's Fable weekly limit, Antigravity's Claude and GPT bucket);
        // ExtraHours: the length of its window, for the time mark (default a week)
        public string ExtraLabel, ExtraLeft, ExtraReset;
        public double ExtraHours = 168;
        // "read_at": when the quota was last read (Unix s). Past "read_max_minutes" the card says how long ago.
        public string ReadAt, ReadStatus;
        public double ReadMaxMinutes = 15;
        public string ChartSeries, ChartUsage, ChartTitle = "", ChartUsageLabel;
        public bool ChartInvert;
    }
    // A footer spans the cards From..To: a provider's token usage, or a row of values.
    public sealed class FooterDef
    {
        public int From, To;
        public string Title = "", Usage;
        public bool Detail;
        public readonly List<RingItem> Items = new List<RingItem>();
    }
    public sealed class DeviceDef
    {
        public string Name = "", Sub = "";
        public readonly List<RingItem> Rings = new List<RingItem>();
    }

    // Wallpaper Engine on the bar screen (config "wallpaper_engine": { "exe", "monitor", "playlist" or "file" }).
    // Its command line pauses only all monitors at once, and its own "pause while another application is
    // maximized / fullscreen" does not count the panel's window (measured 2026-12-18). So while a full-screen
    // page covers the bar screen its wallpaper is closed on that one monitor (freeing GPU and video memory),
    // and it is opened again for a corners page, and whenever the panel stops showing.
    public sealed class WallpaperEngine
    {
        public string Exe = "", Playlist = "", File = "";
        public int Monitor = -1;
        // Its command line loses a non-ASCII playlist name or path (measured 2026-12-18: openPlaylist with a
        // Chinese name exits 5 and opens nothing, an ASCII name works), so such a setting is not used at all:
        // closing a wallpaper that cannot be opened again would leave the screen without one.
        static bool Ascii(string s) => s.All(c => c >= 32 && c < 127);
        string Target => Playlist.Length > 0 ? Playlist : File;
        public bool Configured => Exe.Length > 0 && Monitor >= 0 && Target.Length > 0 && Ascii(Target);
        bool? shown;
        bool warned;
        int wePid;
        DateTime nextCheck = DateTime.MinValue;

        // Wallpaper Engine's main process (the oldest wallpaper64/32; a -control call runs a short-lived second one).
        static int MainPid()
        {
            var all = System.Diagnostics.Process.GetProcessesByName("wallpaper64").Concat(System.Diagnostics.Process.GetProcessesByName("wallpaper32")).ToList();
            int pid = 0; var oldest = DateTime.MaxValue;
            foreach (var p in all)
            {
                try { if (p.StartTime < oldest) { oldest = p.StartTime; pid = p.Id; } } catch { }
                p.Dispose();
            }
            return pid;
        }

        // show: open the playlist (or file) on the monitor; false: close the wallpaper there. Sent on a change,
        // and again when Wallpaper Engine has restarted (it then loads its saved wallpapers); nothing is sent
        // while it is not running, since a command would start it. Called often: checks at most every 30 s
        // when nothing changed.
        public void Show(bool show, Action<string> log, bool force = false)
        {
            if (!Configured)
            {
                if (!warned && Exe.Length > 0 && Target.Length > 0 && !Ascii(Target))
                    log?.Invoke("wallpaper engine: not used, its command line cannot take the non-ASCII name '" + Target + "': give the playlist an ASCII name");
                warned = true;
                return;
            }
            var now = DateTime.UtcNow;
            if (!force && now < nextCheck && (shown == null || shown == show)) return;
            nextCheck = now.AddSeconds(30);
            int pid = MainPid();
            if (pid == 0) { if (shown != null) log?.Invoke("wallpaper engine not running"); shown = null; wePid = 0; return; }
            if (!force && shown == show && pid == wePid) return;
            if (shown != null && pid != wePid) log?.Invoke("wallpaper engine restarted");
            shown = show; wePid = pid;
            var args = new List<string> { "-control" };
            if (!show) args.AddRange(new[] { "closeWallpaper", "-monitor", Monitor.ToString(CultureInfo.InvariantCulture) });
            else if (Playlist.Length > 0) args.AddRange(new[] { "openPlaylist", "-playlist", Playlist, "-monitor", Monitor.ToString(CultureInfo.InvariantCulture) });
            else args.AddRange(new[] { "openWallpaper", "-file", File, "-monitor", Monitor.ToString(CultureInfo.InvariantCulture) });
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(Exe) { UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in args) psi.ArgumentList.Add(a);
                System.Diagnostics.Process.Start(psi)?.Dispose();
                log?.Invoke("wallpaper engine: " + string.Join(" ", args));
            }
            catch (Exception ex) { log?.Invoke("wallpaper engine command failed: " + ex.Message); }
        }
    }

    // Desktop mode: cards (each like a corner area: rings or a clock) on an ordinary screen, the main one by
    // default, above other windows and click-through. Screen: "primary", a 1-based number in the order Windows
    // lists the screens, or a device name such as \\.\DISPLAY2. Scale 0: the screen's own DPI scale.
    // Arrangements ("arrange"), all inside the screen's working area (clear of the taskbar):
    //   corners  each card in its "corner" (top_left, top_right, bottom_left, bottom_right); cards sharing a
    //            corner stack inward from it; a card without one takes the next free corner
    //   group    all cards together at group.at (one of the nine anchors), stacked group.direction
    //            ("vertical" or "horizontal"), in list order
    //   free     each card at its anchor "at" plus x, y: the distance in px from the anchor's edges (for a
    //            centre anchor, the signed shift from the centre), before scaling
    // The settings page reproduces Positions in JavaScript (web/settings.html, arrangeCards): change both.
    public sealed class DesktopCard
    {
        public AreaDef Area = new AreaDef();
        public string Corner = "", At = "bottom_right";
        public double X = 12, Y = 12;
    }
    public sealed class DesktopDef
    {
        public bool Enabled, HideWhenFullscreen = true, Backdrop = true;
        public string Screen = "primary", Hotkey = "", Arrange = "corners", GroupAt = "bottom_right", GroupDirection = "vertical";
        public double Scale;
        public int Margin = 12, Gap = 8;
        public readonly List<DesktopCard> Cards = new List<DesktopCard>();
        public const int CardW = 380, CardH = 120;
        public static readonly string[] Anchors = { "top_left", "top", "top_right", "left", "center", "right", "bottom_left", "bottom", "bottom_right" };
        static readonly string[] FreeOrder = { "bottom_right", "bottom_left", "top_right", "top_left" };

        // Where one w x h block goes at an anchor inside a W x H area, m from the edges (centre anchors: centred).
        static (double x, double y) Place(string at, double W, double H, double w, double h, double m)
        {
            double x = at.EndsWith("left") || at == "left" ? m : at.EndsWith("right") || at == "right" ? W - m - w : (W - w) / 2;
            double y = at.StartsWith("top") ? m : at.StartsWith("bottom") ? H - m - h : (H - h) / 2;
            return (x, y);
        }

        public static bool Shown(DesktopCard c) => c.Area.Type != "empty";

        // The cards' top-left corners in pixels, relative to the working area (W x H pixels), at `scale`;
        // one entry per card, in list order. An empty card takes no place: its entry is (NaN, NaN).
        public List<(double x, double y)> Positions(double W, double H, double scale)
        {
            double cw = CardW * scale, ch = CardH * scale, m = Margin * scale, g = Gap * scale;
            var pos = new List<(double, double)>();
            var none = (double.NaN, double.NaN);
            int n = Cards.Count(Shown);
            if (Arrange == "group")
            {
                bool vert = GroupDirection != "horizontal";
                double bw = vert ? cw : n * cw + Math.Max(0, n - 1) * g, bh = vert ? n * ch + Math.Max(0, n - 1) * g : ch;
                var (bx, by) = Place(GroupAt, W, H, bw, bh, m);
                int i = 0;
                foreach (var c in Cards)
                {
                    if (!Shown(c)) { pos.Add(none); continue; }
                    pos.Add(vert ? (bx, by + i * (ch + g)) : (bx + i * (cw + g), by));
                    i++;
                }
                return pos;
            }
            if (Arrange == "free")
            {
                foreach (var c in Cards)
                {
                    if (!Shown(c)) { pos.Add(none); continue; }
                    var (x, y) = Place(c.At, W, H, cw, ch, 0);
                    x += (c.At.EndsWith("right") || c.At == "right" ? -1 : 1) * c.X * scale;
                    y += (c.At.StartsWith("bottom") ? -1 : 1) * c.Y * scale;
                    pos.Add((Math.Max(0, Math.Min(W - cw, x)), Math.Max(0, Math.Min(H - ch, y))));
                }
                return pos;
            }
            // corners
            var corners = new List<string>();
            var used = new HashSet<string>(Cards.Where(Shown).Select(c => c.Corner).Where(c => PageDef.Corners.Contains(c)));
            int next = 0;
            foreach (var c in Cards)
            {
                if (!Shown(c)) { corners.Add(null); continue; }
                var k = PageDef.Corners.Contains(c.Corner) ? c.Corner : null;
                if (k == null) { k = FreeOrder.FirstOrDefault(f => !used.Contains(f)) ?? FreeOrder[next++ % 4]; used.Add(k); }
                corners.Add(k);
            }
            var count = new Dictionary<string, int>();
            foreach (var k in corners)
            {
                if (k == null) { pos.Add(none); continue; }
                count.TryGetValue(k, out var i); count[k] = i + 1;
                var (x, y) = Place(k, W, H, cw, ch, m);
                y += (k.StartsWith("bottom") ? -1 : 1) * i * (ch + g);
                pos.Add((x, y));
            }
            return pos;
        }
    }

    public sealed class Layout
    {
        public readonly List<Column> Columns = new List<Column>();
        public readonly List<PageDef> Pages = new List<PageDef>();
        public readonly WallpaperEngine Wallpaper = new WallpaperEngine();
        public readonly DesktopDef Desktop = new DesktopDef();
        // "panel": { "screen": "auto" | n | "\\.\DISPLAYn" | "off" }: the screen the full-screen panel covers
        public string PanelScreen = "auto";
        public string Language = "auto";
        static readonly Dictionary<string, int> Widths = new Dictionary<string, int> { ["rings"] = 262, ["device"] = 368, ["clock_storage"] = 298 };

        static string S(JsonElement e, string n, string d = null) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : d;
        static double D(JsonElement e, string n, double d) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : d;
        static bool B(JsonElement e, string n) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
        static IEnumerable<JsonElement> A(JsonElement e, string n) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();
        static SKColor? Color(string s) => string.IsNullOrEmpty(s) ? (SKColor?)null : SKColor.Parse(s);

        public static Layout Load(string path)
        {
            var opts = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            using var doc = JsonDocument.Parse(File.ReadAllText(path), opts);
            var layout = new Layout();
            int n = 0;
            foreach (var c in A(doc.RootElement, "columns"))
            {
                n++;
                var col = new Column { Type = S(c, "type", ""), Title = S(c, "title", "") };
                if (!Widths.TryGetValue(col.Type, out col.Width))
                    throw new InvalidDataException($"column {n}: unknown type '{col.Type}' (rings, device, clock_storage)");
                col.X = (int)D(c, "x", -1);
                if (col.Type == "rings")
                {
                    col.Offline = S(c, "offline");
                    int i = 0;
                    foreach (var e in A(c, "cells"))
                    {
                        if (i >= 4) break;
                        col.Cells[i++] = e.ValueKind == JsonValueKind.Object ? ParseCell(e) : null;
                    }
                    foreach (var e in A(c, "bars").Take(2))
                        col.Bars.Add(new BarRow { Label = S(e, "label", ""), Used = S(e, "used"), Read = S(e, "read"), Write = S(e, "write") });
                }
                else if (col.Type == "device")
                {
                    col.Load = S(c, "load"); col.Temperature = S(c, "temperature"); col.Power = S(c, "power");
                    col.History = S(c, "history", col.Temperature);
                    col.CardFan = S(c, "card_fan");
                    foreach (var e in A(c, "rows").Take(3))
                        col.Rows.Add(new Row { Label = S(e, "label", ""), Source = S(e, "source"), Unit = S(e, "unit", ""),
                            Decimals = (int)D(e, "decimals", 0), Min = D(e, "min", 0), Max = D(e, "max", 100), Divide = D(e, "divide", 1) });
                    if (col.CardFan == null)
                        foreach (var e in A(c, "fans").Take(3)) col.Fans.Add(new Fan { Label = S(e, "label", ""), Source = S(e, "source") });
                }
                layout.Columns.Add(col);
            }
            LoadPages(doc.RootElement, layout);
            LoadDesktop(doc.RootElement, layout);
            layout.Language = S(doc.RootElement, "language", "auto");
            if (doc.RootElement.TryGetProperty("panel", out var pn) && pn.ValueKind == JsonValueKind.Object && pn.TryGetProperty("screen", out var ps))
                layout.PanelScreen = ps.ValueKind == JsonValueKind.Number ? ps.GetInt32().ToString(CultureInfo.InvariantCulture)
                                   : ps.ValueKind == JsonValueKind.String ? ps.GetString() : "auto";
            if (doc.RootElement.TryGetProperty("wallpaper_engine", out var we) && we.ValueKind == JsonValueKind.Object)
            {
                layout.Wallpaper.Exe = S(we, "exe", ""); layout.Wallpaper.Monitor = (int)D(we, "monitor", -1);
                layout.Wallpaper.Playlist = S(we, "playlist", ""); layout.Wallpaper.File = S(we, "file", "");
            }
            if (layout.Columns.Count == 0 && layout.Pages.Any(p => p.Kind == "columns" && p.Enabled))
                throw new InvalidDataException("the configuration has no columns");
            // Columns without an "x": with none given, spread evenly between 16 px margins; otherwise each
            // placed 14 px after the one before.
            var cols = layout.Columns;
            if (cols.All(c => c.X < 0))
            {
                double gap = cols.Count > 1 ? (double)(Panel.W - 32 - cols.Sum(c => c.Width)) / (cols.Count - 1) : 0;
                double x = 16;
                foreach (var col in cols) { col.X = (int)Math.Round(x); x += col.Width + gap; }
            }
            else
                for (int i = 0; i < cols.Count; i++)
                    if (cols[i].X < 0) cols[i].X = i == 0 ? 16 : cols[i - 1].X + cols[i - 1].Width + 14;
            return layout;
        }

        // "areas": { top_left, top_right, bottom_left, bottom_right: { type, title, items } } of a corners page
        // or of "desktop".
        static void ParseAreas(JsonElement owner, Dictionary<string, AreaDef> into)
        {
            if (!owner.TryGetProperty("areas", out var areas) || areas.ValueKind != JsonValueKind.Object) return;
            foreach (var name in PageDef.Corners)
            {
                if (!areas.TryGetProperty(name, out var a) || a.ValueKind != JsonValueKind.Object) continue;
                var area = new AreaDef { Type = S(a, "type", "empty"), Title = S(a, "title", "") };
                foreach (var it in A(a, "items").Take(4)) area.Items.Add(ParseRing(it));
                into[name] = area;
            }
        }

        // "desktop": { enabled, screen, hotkey, arrange, group: { at, direction }, cards: [ { type, title, items,
        // corner, at, x, y } ], hide_when_fullscreen, backdrop, scale, margin, gap }. Without "cards": its
        // "areas" (as a corners page's, each in its corner), else those of the corners page named by "page",
        // else of the first corners page.
        static void LoadDesktop(JsonElement root, Layout layout)
        {
            var d = layout.Desktop;
            if (!root.TryGetProperty("desktop", out var e) || e.ValueKind != JsonValueKind.Object) return;
            d.Enabled = B(e, "enabled");
            if (e.TryGetProperty("screen", out var sc))
                d.Screen = sc.ValueKind == JsonValueKind.Number ? sc.GetInt32().ToString(CultureInfo.InvariantCulture)
                         : sc.ValueKind == JsonValueKind.String ? sc.GetString() : "primary";
            d.Hotkey = S(e, "hotkey", "");
            d.HideWhenFullscreen = !(e.TryGetProperty("hide_when_fullscreen", out var hf) && hf.ValueKind == JsonValueKind.False);
            d.Backdrop = !(e.TryGetProperty("backdrop", out var bd) && bd.ValueKind == JsonValueKind.False);
            d.Scale = D(e, "scale", 0);
            d.Margin = (int)D(e, "margin", 12);
            d.Gap = (int)D(e, "gap", 8);
            d.Arrange = S(e, "arrange", "corners");
            if (d.Arrange != "group" && d.Arrange != "free") d.Arrange = "corners";
            if (e.TryGetProperty("group", out var gr) && gr.ValueKind == JsonValueKind.Object)
            {
                d.GroupAt = S(gr, "at", "bottom_right"); d.GroupDirection = S(gr, "direction", "vertical");
            }
            if (!DesktopDef.Anchors.Contains(d.GroupAt)) d.GroupAt = "bottom_right";
            if (e.TryGetProperty("cards", out var cards) && cards.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in cards.EnumerateArray())
                {
                    if (c.ValueKind != JsonValueKind.Object) continue;
                    var card = new DesktopCard { Corner = S(c, "corner", ""), At = S(c, "at", "bottom_right"), X = D(c, "x", 12), Y = D(c, "y", 12) };
                    if (!DesktopDef.Anchors.Contains(card.At)) card.At = "bottom_right";
                    card.Area.Type = S(c, "type", "empty"); card.Area.Title = S(c, "title", "");
                    foreach (var it in A(c, "items").Take(4)) card.Area.Items.Add(ParseRing(it));
                    d.Cards.Add(card);
                }
                return;
            }
            var areas = new Dictionary<string, AreaDef>();
            ParseAreas(e, areas);
            if (areas.Count == 0)
            {
                var pageId = S(e, "page", "");
                var src = layout.Pages.FirstOrDefault(p => p.Kind == "corners" && (pageId.Length == 0 || p.Id == pageId));
                if (src != null) foreach (var kv in src.Areas) areas[kv.Key] = kv.Value;
            }
            foreach (var name in PageDef.Corners)
                if (areas.TryGetValue(name, out var a)) d.Cards.Add(new DesktopCard { Area = a, Corner = name, At = name });
        }

        // "pages": [ { id, title, hotkey, layout, enabled, areas } ]. Without it there is one page: the columns.
        static void LoadPages(JsonElement root, Layout layout)
        {
            int n = 0;
            foreach (var p in A(root, "pages"))
            {
                n++;
                var page = new PageDef
                {
                    Id = S(p, "id", "page" + n), Title = S(p, "title", ""), Hotkey = S(p, "hotkey", ""),
                    Kind = S(p, "layout", "columns"),
                    Enabled = !(p.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.False),
                };
                if (page.Kind == "corners") ParseAreas(p, page.Areas);
                if (page.Kind == "agents")
                {
                    foreach (var g in A(p, "agents").Take(4))
                    {
                        var ag = new AgentDef
                        {
                            Name = S(g, "name", ""), Org = S(g, "org", ""), Left7 = S(g, "left7"), WeekLeft = S(g, "week_left"),
                            Reset7 = S(g, "reset7"), Left5 = S(g, "left5"), Window5 = S(g, "window5"), Reset5 = S(g, "reset5"),
                            ReadAt = S(g, "read_at"), ReadStatus = S(g, "read_status"), ReadMaxMinutes = D(g, "read_max_minutes", 15),
                        };
                        if (g.TryGetProperty("chart", out var ch) && ch.ValueKind == JsonValueKind.Object)
                        {
                            ag.ChartSeries = S(ch, "series"); ag.ChartUsage = S(ch, "usage"); ag.ChartTitle = S(ch, "title", "");
                            ag.ChartInvert = B(ch, "invert"); ag.ChartUsageLabel = S(ch, "usage_label");
                        }
                        if (g.TryGetProperty("extra", out var ex) && ex.ValueKind == JsonValueKind.Object)
                        {
                            ag.ExtraLabel = S(ex, "label", ""); ag.ExtraLeft = S(ex, "left"); ag.ExtraReset = S(ex, "reset");
                            ag.ExtraHours = D(ex, "hours", 168);
                        }
                        if (ag.ExtraLeft == null && g.TryGetProperty("reset_notice", out var rn) &&
                            rn.ValueKind == JsonValueKind.Object &&
                            !(rn.TryGetProperty("enabled", out var showNotice) && showNotice.ValueKind == JsonValueKind.False) &&
                            ResetNotice.ValidHandle(S(rn, "handle")))
                        {
                            string handle = S(rn, "handle");
                            var notice = new ResetNotice { Handle = handle, Label = S(rn, "label", handle), Wide = B(rn, "avatar_wide"),
                                Posted = S(rn, "posted"), Deadline = S(rn, "deadline"), High = S(rn, "post_high"),
                                Low = S(rn, "post_low"), Checked = S(rn, "checked"), Status = S(rn, "status") };
                            string photo = S(rn, "avatar", "");
                            if (photo.Length > 0 && photo.Length < 100000)
                                try { notice.Avatar = SKImage.FromEncodedData(Convert.FromBase64String(photo)); }
                                catch (Exception) { } // invalid or unavailable photo: use the X mark
                            ag.Notice = notice;
                        }
                        page.Agents.Add(ag);
                    }
                    foreach (var f in A(p, "footers"))
                    {
                        var ft = new FooterDef { From = (int)D(f, "from", 0), To = (int)D(f, "to", 0), Title = S(f, "title", ""),
                                                 Usage = S(f, "usage"), Detail = B(f, "detail") };
                        foreach (var it in A(f, "items").Take(4)) ft.Items.Add(ParseRing(it));
                        page.Footers.Add(ft);
                    }
                    // up to three devices and 12 rings in all (three rows of four fill the column)
                    int ringsLeft = 12;
                    foreach (var d in A(p, "devices").Take(3))
                    {
                        var dev = new DeviceDef { Name = S(d, "name", ""), Sub = S(d, "sub", "") };
                        foreach (var it in A(d, "rings").Take(ringsLeft)) dev.Rings.Add(ParseRing(it));
                        ringsLeft -= dev.Rings.Count;
                        page.Devices.Add(dev);
                    }
                }
                layout.Pages.Add(page);
            }
            if (layout.Pages.Count == 0) layout.Pages.Add(new PageDef { Id = "panel", Kind = "columns" });
        }

        static RingItem ParseRing(JsonElement it) => new RingItem
        {
            Label = S(it, "label", ""), Value = S(it, "value"), Unit = S(it, "unit", ""), Style = S(it, "style", ""),
            Sub = S(it, "sub"), SubUnit = S(it, "sub_unit", "°"), SubDecimals = (int)D(it, "sub_decimals", 0),
            Decimals = (int)D(it, "decimals", 0), Min = D(it, "min", 0), Max = D(it, "max", 100), Divide = D(it, "divide", 1),
        };

        static Cell ParseCell(JsonElement e)
        {
            var cell = new Cell
            {
                Label = S(e, "label", ""), Value = S(e, "value"), Unit = S(e, "unit", ""), Inner = S(e, "inner", ""),
                Style = S(e, "style", ""), InnerRing = S(e, "inner_ring"), Decimals = (int)D(e, "decimals", 0),
                Min = D(e, "min", 0), Max = D(e, "max", 100), SubFaint = B(e, "sub_faint"), LabelColor = Color(S(e, "label_color")),
            };
            cell.Ring = S(e, "ring", cell.Value);
            if (e.TryGetProperty("sub", out var sub))
            {
                if (sub.ValueKind == JsonValueKind.String) cell.SubText = sub.GetString();
                else if (sub.ValueKind == JsonValueKind.Object)
                {
                    cell.SubSource = S(sub, "source"); cell.SubUnit = S(sub, "unit", "");
                    cell.SubDecimals = (int)D(sub, "decimals", 0); cell.SubMissing = S(sub, "missing", "");
                }
            }
            return cell;
        }

        // Every source a device column graphs.
        public IEnumerable<string> HistorySources => Columns.Where(c => c.Type == "device" && c.History != null).Select(c => c.History).Distinct();
    }

    // ---------------------------------------------------------------------- data
    // Polls the data service once a second on a background thread, or holds a fixed state read from a file.
    public sealed class Feed
    {
        readonly string url;
        // No proxy: the service is on 127.0.0.1, and the system proxy's auto-detection can stall a first request.
        readonly HttpClient http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
        public volatile State Current;
        public bool Fixed;
        // How old the data is. An answer alone does not make it new: when a sensor hangs, the service goes on answering
        // with its last state, whose time then stands still. Counted in ticks, so setting the clock changes nothing.
        double lastT = double.NaN;
        long newAt = -1;
        public double Age { get { long at = Interlocked.Read(ref newAt); return Fixed ? 0 : at < 0 ? double.MaxValue : (Environment.TickCount64 - at) / 1000.0; } }
        public bool Stale => Age > 5;
        // After this long without new data the last values are not drawn any more, not even as stale.
        public static double ForgetSeconds = 60;
        public bool Forgotten => Age > ForgetSeconds;
        public State Shown => Forgotten ? new State() : Current ?? new State();
        public readonly Dictionary<string, List<double>> History = new Dictionary<string, List<double>>();
        public readonly object Lock = new object();
        const int HistMax = 200;

        public Feed(string baseUrl, IEnumerable<string> historySources)
        {
            url = baseUrl.TrimEnd('/') + "/api/state";
            seriesUrl = baseUrl.TrimEnd('/') + "/api/series";
            foreach (var s in historySources) History[s] = new List<double>();
        }

        public bool PollOnce()
        {
            try
            {
                using var doc = JsonDocument.Parse(http.GetStringAsync(url).GetAwaiter().GetResult());
                var s = State.Parse(doc.RootElement);
                lock (Lock)
                {
                    Current = s;
                    if (s.T == lastT) return true;   // answered, with the state it had before
                    lastT = s.T; Interlocked.Exchange(ref newAt, Environment.TickCount64);
                    foreach (var kv in History)
                    {
                        var v = s.Get(kv.Key);
                        if (v == null) continue;
                        kv.Value.Add(v.Value); if (kv.Value.Count > HistMax) kv.Value.RemoveAt(0);
                    }
                }
                return true;
            }
            catch { return false; }
        }

        // A state file is /api/state's JSON, plus an optional "history": { source: [values] } and "from_now": the sources
        // (reset times) whose value is given in seconds from now, so that a stored example does not grow old.
        public void LoadFile(string path)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;
            lock (Lock)
            {
                var s = State.Parse(r);
                if (r.TryGetProperty("from_now", out var fn) && fn.ValueKind == JsonValueKind.Array)
                    foreach (var x in fn.EnumerateArray())
                    {
                        var src = x.GetString() ?? "";
                        var from = src.StartsWith("ext:", StringComparison.Ordinal) ? s.Ext : s.Shared;
                        var key = from == s.Ext ? src.Substring(4) : src;
                        if (from.TryGetValue(key, out var sec)) from[key] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + sec;
                    }
                Current = s;
                Fixed = true;
                if (r.TryGetProperty("history", out var h) && h.ValueKind == JsonValueKind.Object)
                    foreach (var p in h.EnumerateObject())
                        if (History.TryGetValue(p.Name, out var list))
                            foreach (var x in p.Value.EnumerateArray()) if (x.ValueKind == JsonValueKind.Number) list.Add(x.GetDouble());
            }
            // "series": recorded sources as /api/series gives them (one value a minute, oldest first, null: none)
            if (r.TryGetProperty("series", out var sr) && sr.ValueKind == JsonValueKind.Object)
            {
                var d = new Dictionary<string, double?[]>();
                foreach (var p in sr.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.Array)
                        d[p.Name] = p.Value.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? x.GetDouble() : (double?)null).ToArray();
                Series = d;
            }
        }

        // /api/series: one value a minute for 24 h per recorded source, oldest first (null: none).
        public volatile Dictionary<string, double?[]> Series = new Dictionary<string, double?[]>();
        readonly string seriesUrl;
        public void PollSeries()
        {
            try
            {
                using var doc = JsonDocument.Parse(http.GetStringAsync(seriesUrl).GetAwaiter().GetResult());
                var d = new Dictionary<string, double?[]>();
                foreach (var p in doc.RootElement.GetProperty("data").EnumerateObject())
                    d[p.Name] = p.Value.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? x.GetDouble() : (double?)null).ToArray();
                Series = d;
            }
            catch { }
        }

        public void Start()
        {
            var t = new Thread(() =>
            {
                var nextSeries = DateTime.MinValue;
                while (true)
                {
                    PollOnce();
                    if (!Fixed && DateTime.UtcNow >= nextSeries) { PollSeries(); nextSeries = DateTime.UtcNow.AddSeconds(60); }
                    Thread.Sleep(1000);
                }
            }) { IsBackground = true, Name = "feed" };
            t.Start();
        }
    }

    // ---------------------------------------------------------------------- drawing
    public sealed class Panel
    {
        public const int W = 1920, H = 480;
        const string Family = "Segoe UI Variable Display";
        static readonly SKColor White = SKColor.Parse("#FFFFFF"), Dim = SKColor.Parse("#B9BDD0"),
            Faint = SKColor.Parse("#8C90A6"), Light = SKColor.Parse("#D6D9E6");
        static readonly SKColor[] Grad = { SKColor.Parse("#3D7BFF"), SKColor.Parse("#FF9F43"), SKColor.Parse("#FF4FA3") };
        static readonly SKColor[] Quota = { SKColor.Parse("#FF4D4D"), SKColor.Parse("#FFC53D"), SKColor.Parse("#4ADE80") };
        static readonly SKColor[] Read = { SKColor.Parse("#2F6BFF"), SKColor.Parse("#4F8DFF"), SKColor.Parse("#8FC1FF") };
        static readonly SKColor[] Write = { SKColor.Parse("#FF9F43"), SKColor.Parse("#FF7A6B"), SKColor.Parse("#FF4FA3") };
        static readonly SKColor Track = new SKColor(255, 255, 255, 36);
        static readonly double[] TempBands = { 40, 47, 54, 61, 68, 75, 82, 89 };
        static readonly SKColor[] TempColors = { SKColor.Parse("#4F7DFF"), SKColor.Parse("#4FA8FF"), SKColor.Parse("#4FD2F2"),
            SKColor.Parse("#6FE0B0"), SKColor.Parse("#B8E05A"), SKColor.Parse("#FFD23D"), SKColor.Parse("#FFA03D"),
            SKColor.Parse("#FF6A3D"), SKColor.Parse("#FF3B3B") };
        const double FanDegPerRpmS = 0.25;
        // Text is placed by the top of its box: the baseline sits 0.7758 em below that top for this font,
        // then 0.25 em further down (bold 0.33 em), matched against a browser rendering of the same layout.
        const float TopToBaseline = 0.7758f;

        readonly Layout layout;
        readonly Feed feed;
        State st = new State();
        SKCanvas c;
        SKImage background;
        readonly Dictionary<string, double> shown = new Dictionary<string, double>();
        readonly Dictionary<string, double> fanAngle = new Dictionary<string, double>();
        readonly Dictionary<int, SKTypeface> faces = new Dictionary<int, SKTypeface>();
        readonly Dictionary<(int, float), SKFont> fonts = new Dictionary<(int, float), SKFont>();
        double dt, fanDt;
        Dictionary<string, List<double>> hist = new Dictionary<string, List<double>>();
        static readonly CultureInfo EnGb = CultureInfo.GetCultureInfo("en-GB");

        // Regions the fan layer repaints: each device column's small fans or graphics card.
        public readonly SKRectI[] FanRects;

        public Panel(Layout layout, Feed feed)
        {
            this.layout = layout; this.feed = feed;
            Lang.Set(layout.Language);
            FanRects = layout.Columns.Where(c => c.Type == "device" && (c.CardFan != null || c.Fans.Count > 0))
                .Select(c => c.CardFan != null ? new SKRectI(c.X + 180, 258, c.X + 354, 310) : new SKRectI(c.X + 190, 258, c.X + 346, 306))
                .ToArray();
        }

        double? V(string src) => st.Get(src);
        static double Clamp01(double t) => Math.Max(0, Math.Min(1, t));
        static double Frac(double? v, double min, double max) => v == null || max <= min ? 0 : Clamp01((v.Value - min) / (max - min));
        static string Fmt(double? v, int prec) => v == null ? "–" : F(v.Value, prec);
        // Rounded first and +0.0 added, so a value that rounds to zero prints "0", never "-0".
        static string F(double v, int prec) { prec = Math.Clamp(prec, 0, 10); return (Math.Round(v, prec) + 0.0).ToString("F" + prec, CultureInfo.InvariantCulture); }
        // A reset time given as Unix seconds; null for one that cannot be (before 2000 or after 2100: milliseconds, say).
        static double? UnixTime(double? s) => s >= 946684800 && s <= 4102444800 ? s : null;

        double Ease(string key, double target)
        {
            double cur = shown.TryGetValue(key, out var v) ? v : target;
            double next = cur + (target - cur) * Math.Min(1, dt * 6);
            shown[key] = next;
            return next;
        }

        // cjk: Segoe UI Variable has no Chinese, Japanese or Korean glyphs and Skia does not fall back by
        // itself, so text holding such characters is drawn in Microsoft YaHei UI.
        const string CjkFamily = "Microsoft YaHei UI";
        SKFont Font(int weight, float size, bool cjk = false)
        {
            int key = cjk ? -weight : weight;
            if (fonts.TryGetValue((key, size), out var f)) return f;
            if (!faces.TryGetValue(key, out var tf))
            {
                tf = SKTypeface.FromFamilyName(cjk ? CjkFamily : Family, (SKFontStyleWeight)weight, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
                faces[key] = tf;
            }
            f = new SKFont(tf, size) { Edging = SKFontEdging.Antialias, Subpixel = true, Hinting = SKFontHinting.None };
            fonts[(key, size)] = f;
            return f;
        }
        static bool HasCjk(string s) { foreach (var ch in s) if (ch >= 0x2E80) return true; return false; }

        readonly SKPaint fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        readonly SKPaint stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };

        // Text whose box top is at y.
        void Text(string s, float x, float y, float size, SKColor color, int weight = 400, string align = "left")
        {
            var font = Font(weight, size, HasCjk(s));
            float w = font.MeasureText(s);
            if (align == "center") x -= w / 2; else if (align == "right") x -= w;
            fill.Shader = null; fill.Color = color;
            c.DrawText(s, x, y + size * (TopToBaseline + (weight >= 700 ? 0.33f : 0.25f)), font, fill);
        }

        static SKColor TempColor(double? v)
        {
            if (v == null) return Faint;
            int k = 0; while (k < TempBands.Length && v.Value >= TempBands[k]) k++;
            return TempColors[k];
        }

        // A 300-degree ring starting at the lower left: track, then the filled arc with a sweep gradient.
        const float Start = 120f, Sweep = 300f;
        void Ring(float x, float y, float size, float sw, double f, SKColor[] palette = null, SKColor? solid = null, bool track = true, SKColor? trackColor = null)
        {
            palette ??= Grad;
            float pad = sw / 2 + 1, r = (size - 2 * pad) / 2, cx = x + size / 2, cy = y + size / 2;
            var rect = new SKRect(cx - r, cy - r, cx + r, cy + r);
            stroke.StrokeWidth = sw; stroke.StrokeCap = SKStrokeCap.Round; stroke.Shader = null;
            if (track)
            {
                stroke.Color = trackColor ?? Track;
                using var tp = new SKPath(); tp.AddArc(rect, Start, Sweep); c.DrawPath(tp, stroke);
            }
            if (f <= 0.001) return;
            if (solid.HasValue) { stroke.Color = solid.Value; }
            else
            {
                float e = 300f / 360f;
                stroke.Color = SKColors.White;
                stroke.Shader = SKShader.CreateSweepGradient(new SKPoint(cx, cy),
                    new[] { palette[0], palette[1], palette[2], palette[2], palette[0], palette[0] },
                    new[] { 0f, e / 2, e, e + 0.02f, 0.98f, 1f }, SKMatrix.CreateRotationDegrees(Start, cx, cy));
            }
            using var p = new SKPath(); p.AddArc(rect, Start, (float)(Sweep * f)); c.DrawPath(p, stroke);
            stroke.Shader?.Dispose(); stroke.Shader = null;
        }

        // solid: one colour for the fill (a countdown bar's quota colour) instead of the gradient
        void Bar(float x, float y, float w, float h, double f, SKColor[] palette = null, SKColor? solid = null)
        {
            palette ??= Grad;
            fill.Shader = null; fill.Color = Track;
            c.DrawRoundRect(new SKRect(x, y, x + w - 1, y + h - 1), (h - 1) / 2, (h - 1) / 2, fill);
            if (f <= 0.001) return;
            float fw = (float)Math.Max(h, f * (w - 1));
            if (solid != null)
            {
                fill.Color = solid.Value;
                c.DrawRoundRect(new SKRect(x, y, x + fw, y + h - 1), (h - 1) / 2, (h - 1) / 2, fill);
                return;
            }
            fill.Color = SKColors.White;
            fill.Shader = SKShader.CreateLinearGradient(new SKPoint(x, 0), new SKPoint(x + w + 1, 0), palette, new[] { 0f, 0.5f, 1f }, SKShaderTileMode.Clamp);
            c.DrawRoundRect(new SKRect(x, y, x + fw, y + h - 1), (h - 1) / 2, (h - 1) / 2, fill);
            fill.Shader.Dispose(); fill.Shader = null;
        }

        // ------------------------------------------------------------------ fans
        void Fan(float cx, float cy, float r, double angle, double alpha, string part)
        {
            float rh = r * 0.30f, ro = r * 0.86f;
            if (part == "under")
            {
                stroke.Shader = null; stroke.Color = new SKColor(255, 255, 255, 90); stroke.StrokeWidth = r * 0.08f;
                c.DrawCircle(cx, cy, r, stroke);
                return;
            }
            if (part == "over")
            {
                fill.Shader = null; fill.Color = SKColor.Parse("#232633"); c.DrawCircle(cx, cy, rh, fill);
                stroke.Shader = null; stroke.Color = SKColor.Parse("#6FA8FF"); stroke.StrokeWidth = r * 0.06f;
                c.DrawCircle(cx, cy, rh * 0.6f, stroke);
                return;
            }
            fill.Shader = null; fill.Color = new SKColor(156, 195, 255, (byte)(235 * alpha));
            for (int k = 0; k < 7; k++)
            {
                double t = (angle + k * 360.0 / 7) * Math.PI / 180;
                SKPoint P(double rad, double deg) => new SKPoint((float)(cx + rad * Math.Cos(t + deg * Math.PI / 180)), (float)(cy + rad * Math.Sin(t + deg * Math.PI / 180)));
                using var p = new SKPath();
                p.MoveTo(P(rh, -14));
                p.CubicTo(P(r * 0.55, -4), P(r * 0.78, 8), P(ro, 30));
                p.CubicTo(P(r * 0.70, 30), P(r * 0.48, 22), P(rh, 18));
                p.Close();
                c.DrawPath(p, fill);
            }
        }
        (double a, double blur) Spin(string key, double? rpm)
        {
            double speed = (rpm == null || rpm < 50) ? 0 : rpm.Value * FanDegPerRpmS;
            double a = ((fanAngle.TryGetValue(key, out var v) ? v : 0) + speed * fanDt) % 360;
            fanAngle[key] = a;
            return (a, speed / 25);
        }
        void FanParts(Action<double, double, string> draw, string key, double? rpm)
        {
            var (a, blur) = Spin(key, rpm);
            draw(a, 1, "under");
            if (blur <= 0) draw(a, 1, "blades");
            else for (int s = 0; s < 4; s++) draw(a + s * blur / 4, 0.4, "blades");
            draw(a, 1, "over");
        }
        void SingleFan(string key, float x, float y, float size, double? rpm)
        {
            float r = size / 2 - 3;
            FanParts((a, al, part) => Fan(x + size / 2, y + size / 2, r, a, al, part), key, rpm);
        }
        void GraphicsCard(string key, float x, float y, float w, float h, double? rpm)
        {
            float r = (h - 20) / 2;
            var body = new SKRect(x + 2, y + 6, x + w - 2, y + h - 6);
            fill.Color = SKColors.White;
            fill.Shader = SKShader.CreateLinearGradient(new SKPoint(0, y + 6), new SKPoint(0, y + h - 6),
                new[] { SKColor.Parse("#303444"), SKColor.Parse("#1A1C26") }, null, SKShaderTileMode.Clamp);
            c.DrawRoundRect(body, 12, 12, fill); fill.Shader.Dispose(); fill.Shader = null;
            stroke.Shader = null; stroke.Color = SKColor.Parse("#444A62"); stroke.StrokeWidth = 2;
            c.DrawRoundRect(body, 12, 12, stroke);
            fill.Shader = SKShader.CreateLinearGradient(new SKPoint(x + 16, 0), new SKPoint(x + w - 16, 0),
                new[] { Grad[0], Grad[2] }, null, SKShaderTileMode.Clamp);
            c.DrawRect(new SKRect(x + 16, y + 9, x + w - 16, y + 12), fill); fill.Shader.Dispose(); fill.Shader = null;
            FanParts((a, al, part) => { foreach (var fx in new[] { 0.18f, 0.50f, 0.82f }) Fan(x + w * fx, y + h / 2 + 2, r, a, al, part); }, key, rpm);
        }

        // ------------------------------------------------------------------ cells
        // Number and unit centred as one block on (cx, cy). A one-digit percentage gets a % as large as
        // the digit; otherwise the unit is smaller and sits on the same baseline.
        void RingNumber(float cx, float cy, string num, string unit = "", float size = 26, float unitSize = 15, SKColor? color = null, string inner = "")
        {
            if (unit == "%" && num.Length == 1) unitSize = size;
            var fNum = Font(700, size); var fUnit = Font(700, unitSize); var fInner = Font(400, 13);
            float wNum = fNum.MeasureText(num);
            fNum.MeasureText("0", out SKRect zero);
            float capNum = -zero.Top;
            float wUnit = unit.Length > 0 ? fUnit.MeasureText(unit) : 0;
            float gap = unit.Length > 0 && unitSize < size ? 1 : 0;
            float block = capNum, innerAsc = 0, innerGap = 0;
            if (inner.Length > 0)
            {
                fInner.MeasureText(inner, out SKRect ib);
                innerAsc = -ib.Top; innerGap = 7;
                block += innerGap + innerAsc + ib.Bottom;
            }
            float left = cx - (wNum + gap + wUnit) / 2;
            float b = cy - block / 2 + capNum;
            fill.Shader = null; fill.Color = color ?? White;
            c.DrawText(num, left, b, fNum, fill);
            if (unit.Length > 0) c.DrawText(unit, left + wNum + gap, b, fUnit, fill);
            if (inner.Length > 0)
            {
                fill.Color = Faint;
                c.DrawText(inner, cx - fInner.MeasureText(inner) / 2, b + innerGap + innerAsc, fInner, fill);
            }
        }

        void DrawCell(string key, Cell cell, float x, float y)
        {
            float cx = x + 50;
            var v = V(cell.Value);
            Ring(x, y, 100, 10, Ease(key + "r", Frac(V(cell.Ring), cell.Min, cell.Max)), cell.Style == "quota" ? Quota : null);
            if (cell.InnerRing != null)
                Ring(x + 14, y + 14, 72, 5, Ease(key + "i", Frac(V(cell.InnerRing), 0, 100)), solid: new SKColor(235, 238, 255, 230), track: false);
            RingNumber(cx, y + 50, Fmt(v, cell.Decimals), v == null ? "" : cell.Unit, inner: cell.Inner);
            Text(cell.Label, cx, y + 104, 17, cell.LabelColor ?? White, 600, "center");
            string sub = cell.SubText;
            if (cell.SubSource != null) { var s = V(cell.SubSource); sub = s == null ? cell.SubMissing : F(s.Value, cell.SubDecimals) + cell.SubUnit; }
            if (sub.Length > 0) Text(sub, cx, y + 129, 15, cell.SubFaint ? Faint : Dim, 400, "center");
        }

        void Graph(int gx, int gy, int gw, int gh, List<double> data)
        {
            if (data == null || data.Count < 2) return;
            double lo = data.Min(), hi = data.Max();
            if (hi - lo < 1) { lo -= 0.5; hi += 0.5; }
            Text(F(hi, 0), gx + 8, gy + 4, 16, Dim);
            Text(F(lo, 0), gx + 8, gy + gh - 25, 16, Dim);
            float x1 = gx + gw - 14, x0 = gx + 44, y0 = gy + 4, h = gh - 8;
            int n = Math.Min(data.Count, (int)Math.Floor((x1 - x0) / 2) + 1);
            using var p = new SKPath();
            for (int k = 0; k < n; k++)
            {
                double v = data[data.Count - 1 - k];
                float px = x1 - 2 * k, py = (float)(y0 + h - (v - lo) / (hi - lo) * h);
                if (k == 0) p.MoveTo(px, py); else p.LineTo(px, py);
            }
            stroke.Shader = null; stroke.Color = SKColor.Parse("#5B8CFF"); stroke.StrokeWidth = 2;
            stroke.StrokeCap = SKStrokeCap.Round; stroke.StrokeJoin = SKStrokeJoin.Round;
            c.DrawPath(p, stroke);
        }

        // ------------------------------------------------------------------ columns
        void DrawRings(int n, Column col)
        {
            int x = col.X;
            Text(col.Title, x + 20, 24, 24, White, 500);
            if (col.Offline != null && V(col.Offline) == 0) Text(Lang.Get("offline"), x + 242, 30, 15, SKColor.Parse("#FF6A3D"), 400, "right");
            var at = new[] { (x + 20, 86), (x + 142, 86), (x + 20, 262), (x + 142, 262) };
            for (int i = 0; i < 4; i++)
                if (col.Cells[i] != null) DrawCell("c" + n + "." + i, col.Cells[i], at[i].Item1, at[i].Item2);
            float y = 404;
            int b = 0;
            foreach (var row in col.Bars)
            {
                string key = "c" + n + ".b" + b++;
                Text(row.Label, x + 20, y, 15, Light, 600);
                Bar(x + 48, y + 4, 148, 8, Ease(key + "u", Frac(V(row.Used), 0, 100)));
                Bar(x + 48, y + 15, 72, 5, Ease(key + "r", Frac(V(row.Read), 0, 100)), Read);
                Bar(x + 124, y + 15, 72, 5, Ease(key + "w", Frac(V(row.Write), 0, 100)), Write);
                var u = V(row.Used);
                Text(u == null ? "–" : F(u.Value, 0) + "%", x + 242, y - 1, 16, White, 400, "right");
                y += 30;
            }
        }

        void DrawDevice(int n, Column col)
        {
            int x0 = col.X;
            string key = "c" + n + ".";
            float barX = x0 + 184, barW = 166;
            Text(col.Title, x0 + 20, 24, 24, White, 500);
            Ring(x0 + 16, 84, 150, 13, Ease(key + "load", Frac(V(col.Load), 0, 100)));
            var t = V(col.Temperature);
            RingNumber(x0 + 16 + 75, 84 + 75, Fmt(t, 0), t == null ? "" : "°C", 38, 38, TempColor(t));
            var p = V(col.Power);
            Text(p == null ? "–" : F(p.Value, 1) + " W", x0 + 16 + 75, 248, 28, White, 400, "center");
            float y = 92;
            int i = 0;
            foreach (var r in col.Rows)
            {
                var v = V(r.Source);
                Text(r.Label, barX, y, 16, Dim);
                Text(v == null ? "–" : F(v.Value / r.Divide, r.Decimals) + r.Unit, barX + barW, y - 2, 18, White, 400, "right");
                Bar(barX, y + 27, barW, 10, Ease(key + "row" + i++, Frac(v, r.Min, r.Max)));
                y += 60;
            }
            Graph(x0 + 20, 350, 328, 96, col.History != null && hist.TryGetValue(col.History, out var data) ? data : null);
            if (col.CardFan != null)
            {
                var rpm = V(col.CardFan);
                Text(Lang.Get("fans"), x0 + 184, 310, 16, Dim);
                Text(rpm == null ? "–" : F(rpm.Value, 0) + " RPM", x0 + 350, 308, 18, White, 400, "right");
            }
            for (int k = 0; k < col.Fans.Count; k++)
            {
                float cx = x0 + 184 + 28 + 55 * k;
                Text(Fmt(V(col.Fans[k].Source), 0), cx, 305, 14, White, 700, "center");
                Text(col.Fans[k].Label, cx, 324, 11, Faint, 400, "center");
            }
        }

        void DrawClockStorage(Column col)
        {
            int xr = col.X;
            var d = DateTime.Now;
            Text(Lang.Weekday(d), xr + 22, 17, 20, Light);
            Text(Lang.Date(d, !Lang.Zh), xr + 22, 43, 20, Light);
            Text(d.ToString("HH:mm", EnGb), xr + 276, 15, 44, White, 400, "right");
            var disks = st.Disks;
            int y, step;
            if (disks.Count <= 4) { Text(Lang.Get("storage"), xr + 22, 102, 26, White, 500); y = 150; step = 78; }
            else if (disks.Count == 5) { y = 112; step = 70; }
            else { y = 108; step = 352 / disks.Count; }
            foreach (var (label, id) in disks)
            {
                double? used = st.Get("lhm:" + id + "/load/0"), temp = st.Get("lhm:" + id + "/temperature/0");
                Text(label, xr + 22, y, 17, Dim);
                if (temp != null) Text(F(temp.Value, 0) + "°C", xr + 206, y + 1, 16, Dim, 400, "right");
                Text(used == null ? "–" : F(used.Value, 0) + "%", xr + 276, y - 1, 20, White, 400, "right");
                Bar(xr + 22, y + 30, 254, 10, Ease(id + "u", Frac(used, 0, 100)));
                Bar(xr + 22, y + 43, 125, 10, Ease(id + "r", Frac(st.Get("lhm:" + id + "/load/51"), 0, 100)), Read);
                Bar(xr + 151, y + 43, 125, 10, Ease(id + "w", Frac(st.Get("lhm:" + id + "/load/52"), 0, 100)), Write);
                y += step;
            }
        }

        // ------------------------------------------------------------------ agents page (layout "agents")
        // Four 372 x 372 agent cards from x 16, 384 apart; a 66 px footer row under them; a 352 px
        // column on the right with the clock and up to three devices (TokenMaster's way of showing a quota:
        // a big "left" number, and per window a bar of the share used with a mark at the time elapsed).
        public static SKRect AgentCard(int i) => new SKRect(16 + i * 384, 16, 16 + i * 384 + 372, 388);
        const int DevX = 1552;
        readonly Dictionary<string, SKImage> pageBackgrounds = new Dictionary<string, SKImage>();

        SKImage AgentsBackground(PageDef p)
        {
            if (pageBackgrounds.TryGetValue(p.Id, out var img)) return img;
            var cards = new List<SKRect>();
            var boxes = new List<SKRect>();
            for (int i = 0; i < p.Agents.Count; i++)
            {
                var r = AgentCard(i);
                cards.Add(r);
                boxes.Add(new SKRect(r.Left + 20, ChartTop, r.Right - 20, 372));
            }
            foreach (var f in p.Footers)
                cards.Add(new SKRect(AgentCard(f.From).Left, 398, AgentCard(Math.Max(f.From, f.To)).Right, 464));
            cards.Add(new SKRect(DevX, 16, DevX + 352, 464));
            img = BuildBackground(cards, boxes);
            pageBackgrounds[p.Id] = img;
            return img;
        }

        // Token counts: 32.9M, 129M, 4.46B, 629K.
        static string Tok(double v)
        {
            if (v >= 1e9) return F(v / 1e9, v >= 1e11 ? 0 : v >= 1e10 ? 1 : 2) + "B";
            if (v >= 1e6) return F(v / 1e6, v >= 1e8 ? 0 : 1) + "M";
            if (v >= 1e3) return F(v / 1e3, v >= 1e5 ? 0 : 1) + "K";
            return F(v, 0);
        }

        public void DrawAgentsInk(SKCanvas canvas, PageDef p, double dtSec)
        {
            c = canvas; dt = dtSec;
            Dictionary<string, double?[]> series;
            lock (feed.Lock) st = feed.Shown;
            series = feed.Forgotten ? new Dictionary<string, double?[]>() : feed.Series;
            c.DrawImage(AgentsBackground(p), 0, 0);
            for (int i = 0; i < p.Agents.Count; i++) DrawAgentCard(i, p.Agents[i], series);
            foreach (var f in p.Footers) DrawFooter(f);
            DrawDeviceColumn(p);
            DrawHealth();
            DrawToast();
        }

        // Card layout: the name with the big 7-day figure on the same line, three countdown bars (5 h; 7 d, the
        // main one, drawn thick; an extra quota), the chart below them.
        public const float ChartTop = 226;

        void DrawAgentCard(int i, AgentDef a, Dictionary<string, double?[]> series)
        {
            var r = AgentCard(i);
            float x0 = r.Left + 20, w = 332;
            Text(a.Name, x0, 24, 24, White, 500);
            if (a.Org.Length > 0) Text(a.Org, x0 + Font(500, 24, HasCjk(a.Name)).MeasureText(a.Name) + 10, 33, 14, Faint);
            var l7 = V(a.Left7);
            Text(l7 == null ? "–" : F(l7.Value, 0) + "%", x0 + w, 12, 46, l7 == null ? Faint : QuotaColor(l7.Value / 100), 700, "right");
            WindowRow(Lang.Get("h5"), x0, 72, w, V(a.Left5), V(a.Window5), UnixTime(V(a.Reset5)), false, "a" + i + "5", Lang.Get("no5h"));
            WindowRow(Lang.Get("d7"), x0, 118, w, l7, V(a.WeekLeft), UnixTime(V(a.Reset7)), true, "a" + i + "7", Lang.Get("nodata"), 18);
            if (a.ExtraLeft != null)
            {
                var reset = UnixTime(V(a.ExtraReset));
                double? timeLeft = null;
                if (reset != null && a.ExtraHours > 0)
                    timeLeft = Clamp01((reset.Value - DateTimeOffset.UtcNow.ToUnixTimeSeconds()) / (a.ExtraHours * 3600)) * 100;
                WindowRow(a.ExtraLabel ?? "", x0, 172, w, V(a.ExtraLeft), timeLeft, reset, true, "a" + i + "x", Lang.Get("nodata"));
            }
            else if (a.Notice != null) DrawNotice(i, a.Notice);
            DrawAgentChart(x0, ChartTop, w, 372 - ChartTop, a, series);
            DrawAge(x0, 53, V(a.ReadAt), a.ReadMaxMinutes, V(a.ReadStatus));
        }

        public static SKRect NoticeButton(int i, bool wide = false)
        {
            float x = AgentCard(i).Left + 20;
            return wide ? new SKRect(x, 166, x + 108, 220) : new SKRect(x, 168, x + 48, 216);
        }

        public string NoticeUrl(PageDef page, float x, float y)
        {
            if (page?.Kind != "agents") return null;
            for (int i = 0; i < page.Agents.Count; i++)
                if (page.Agents[i].Notice is ResetNotice n && NoticeButton(i, n.Wide).Contains(x, y))
                    return n.Read(st, DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Url;
            return null;
        }

        void DrawNotice(int i, ResetNotice notice)
        {
            var r = NoticeButton(i, notice.Wide);
            var v = notice.Read(st, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var accent = v.Clock.Length > 0 ? Read[2] : Dim;
            fill.Shader = null; fill.Color = accent;
            if (notice.Wide && notice.Avatar != null)
            {
                c.DrawImage(notice.Avatar, r, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            }
            else if (notice.Avatar != null)
            {
                c.DrawCircle(r.MidX, r.MidY, 22, fill);
                using var path = new SKPath();
                path.AddCircle(r.MidX, r.MidY, 20);
                c.Save();
                c.ClipPath(path, SKClipOperation.Intersect, true);
                c.DrawImage(notice.Avatar, new SKRect(r.Left + 4, r.Top + 4, r.Right - 4, r.Bottom - 4),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
                c.Restore();
            }
            else
            {
                c.DrawCircle(r.MidX, r.MidY, 22, fill);
                Text("X", r.MidX, r.Top + 12, 19, SKColors.Black, 700, "center");
            }
            float x = r.Right + (notice.Wide ? 10 : 9), w = r.Left + 332 - x;
            string label = notice.Label + (v.Clock.Length == 0 ? " ↗" : (Lang.Zh ? " · 预告 ↗" : " · Forecast ↗"));
            Text(label, x, 166, 15, accent, 600);
            Text(v.Clock, x + w, 164, 18, White, 700, "right");
            Bar(x, 188, w, 7, v.Fraction, solid: Read[2]);
            Text(v.Detail, x, 198, 13, Dim, 500);
        }

        // A status can explain a missing reading even before the first success.
        void DrawAge(float x, float y, double? readAt, double maxMinutes, double? status)
        {
            string note = status switch {
                1 => Lang.Get("retry"), 2 => Lang.Get("signin"), 3 => Lang.Get("limited"),
                4 => Lang.Get("paused"), _ => ""
            };
            var seconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - readAt;
            if (seconds >= maxMinutes * 60)
            {
                string age = Lang.Age(seconds.Value);
                note = note.Length == 0 ? string.Format(Lang.Get("readago"), age)
                    : note + " · " + age + (Lang.Zh ? "前" : " ago");
            }
            if (note.Length == 0) return;
            fill.Shader = null; fill.Color = Quota[1];
            c.DrawCircle(x + 4, y + 9, 4, fill);
            Text(note, x + 14, y, 13, Quota[1], 600);
        }

        // A countdown bar: its length is the share of the quota left, shrinking as it is used, coloured from green
        // (full) through amber to red (empty); the white mark is the share of the window's time left, so a bar
        // reaching past its mark means the quota is lasting longer than the time. thick: the bar's height.
        void WindowRow(string label, float x, float y, float w, double? left, double? timeLeft, double? reset, bool weekday, string key, string empty, float thick = 10)
        {
            Text(label, x, y, 16, Light, 600);
            string info;
            if (left == null) info = empty;
            else
            {
                info = string.Format(Lang.Get("left"), F(left.Value, 0));
                if (reset != null)
                {
                    var t = DateTimeOffset.FromUnixTimeSeconds((long)reset.Value).ToLocalTime();
                    info += string.Format(Lang.Get("resets"), weekday ? Lang.ShortWeekday(t.DateTime) + " " + t.ToString("HH:mm", EnGb) : t.ToString("HH:mm", EnGb));
                }
            }
            Text(info, x + w, y + 2, 14, left == null ? Faint : Dim, 400, "right");
            double f = left == null ? 0 : Clamp01(left.Value / 100);
            Bar(x, y + 24, w, thick, Ease(key, f), solid: QuotaColor(f));
            if (left != null && timeLeft != null)
            {
                float mx = x + (float)(Clamp01(timeLeft.Value / 100) * (w - 1)), mb = y + 24 + thick + 6;
                fill.Shader = null; fill.Color = new SKColor(0, 0, 0, 120);
                c.DrawRoundRect(new SKRect(mx - 2, y + 18, mx + 2, mb), 2, 2, fill);
                fill.Color = White;
                c.DrawRoundRect(new SKRect(mx - 1, y + 19, mx + 1, mb - 1), 1, 1, fill);
            }
        }

        // ------------------------------------------------------------------ usage chart (after TokenMaster)
        // TokenMaster's way (its TokenRateChart.cs): one plot, three series on their own
        // scales over a dotted 6 x 5 grid. Quota left: green, fixed 0-100 %, the line broken where the quota
        // was refilled (a rise of more than 2 points) or data is missing. Token rate: a faint violet area under a
        // grey line, scaled so its peak sits at 80 % of the height. Cumulative tokens: blue, scaled the same way.
        // Monotone curves, so a line never overshoots its points. Header: quota used in the 24 h (green) left,
        // tokens in the 24 h (blue) right; the time along the bottom.
        static readonly SKColor ChartQuota = new SKColor(75, 205, 143), ChartToken = new SKColor(92, 175, 232),
            ChartRateLine = new SKColor(142, 153, 169, 150), ChartRateFill = new SKColor(158, 149, 207, 46),
            ChartGrid = new SKColor(176, 188, 201, 48);

        void DrawAgentChart(float x, float y, float w, float h, AgentDef a, Dictionary<string, double?[]> series)
        {
            double?[] quota = null;
            if (a.ChartSeries != null && series != null && series.TryGetValue(a.ChartSeries, out var arr) && arr.Count(v => v != null) >= 2)
                quota = a.ChartInvert ? arr.Select(v => v == null ? (double?)null : 100 - v.Value).ToArray() : arr;
            double[] rate = null;
            if (a.ChartUsage != null && st.UsageRate.TryGetValue(a.ChartUsage, out var rr) && rr.Any(v => v > 0)) rate = rr;

            var plot = new SKRect(x + 10, y + 26, x + w - 10, y + h - 18);
            // header: quota used over the 24 h, and tokens over the 24 h
            if (quota != null)
            {
                double used = 0; double? prev = null;
                foreach (var v in quota) { if (v != null) { if (prev != null && v < prev) used += prev.Value - v.Value; prev = v; } }
                Text(string.Format(Lang.Get("used24"), F(used, 0)), x + 10, y + 6, 12, ChartQuota, 600);
            }
            else if (a.ChartTitle.Length > 0) Text(a.ChartTitle, x + 10, y + 6, 12, Faint);
            double total = rate?.Sum() ?? 0;
            if (rate != null)
                Text(string.Format(a.ChartUsageLabel ?? Lang.Get("tokens24"), Tok(total)), x + w - 10, y + 6, 12, ChartToken, 600, "right");

            // grid
            stroke.Shader = null; stroke.Color = ChartGrid; stroke.StrokeWidth = 1;
            using (var dots = SKPathEffect.CreateDash(new[] { 1f, 3f }, 0))
            {
                stroke.PathEffect = dots;
                for (int k = 0; k <= 5; k++) { float gy = plot.Top + plot.Height * k / 5; c.DrawLine(plot.Left, gy, plot.Right, gy, stroke); }
                for (int k = 0; k <= 6; k++) { float gx = plot.Left + plot.Width * k / 6; c.DrawLine(gx, plot.Top, gx, plot.Bottom, stroke); }
                stroke.PathEffect = null;
            }
            // time along the bottom: 24 h ago, 12 h ago, now
            Text(Lang.Get("ago24"), plot.Left, plot.Bottom + 3, 10, Faint);
            Text(Lang.Get("ago12"), plot.MidX, plot.Bottom + 3, 10, Faint, 400, "center");
            Text(Lang.Get("now"), plot.Right, plot.Bottom + 3, 10, Faint, 400, "right");

            if (quota == null && rate == null)
            {
                Text(a.ChartSeries != null || a.ChartUsage != null ? Lang.Get("collecting") : "", plot.MidX, plot.MidY - 8, 13, Faint, 400, "center");
                return;
            }
            c.Save();
            c.ClipRect(plot);
            if (rate != null)
            {
                // token rate: area and thin line, peak at 80 % of the height
                double peak = rate.Max();
                var pts = rate.Select((v, k) => new SKPoint(plot.Left + plot.Width * k / Math.Max(1, rate.Length - 1),
                                                           plot.Bottom - (float)(Clamp01(v / (peak / 0.8)) * plot.Height))).ToList();
                using (var curve = Monotone(pts))
                using (var area = new SKPath(curve))
                {
                    area.LineTo(pts[pts.Count - 1].X, plot.Bottom); area.LineTo(pts[0].X, plot.Bottom); area.Close();
                    fill.Shader = null; fill.Color = ChartRateFill; c.DrawPath(area, fill);
                    Line(curve, ChartRateLine, 1.1f);
                }
                Text(string.Format(Lang.Get("peakrate"), Tok(peak)), plot.Left + 3, plot.Top + 2, 10, Faint);
                // cumulative tokens
                double run = 0;
                var cum = rate.Select((v, k) => { run += v; return new SKPoint(plot.Left + plot.Width * k / Math.Max(1, rate.Length - 1), 0); }).ToList();
                run = 0;
                for (int k = 0; k < rate.Length; k++) { run += rate[k]; cum[k] = new SKPoint(cum[k].X, plot.Bottom - (float)(Clamp01(run / (Math.Max(1, total) / 0.8)) * plot.Height)); }
                using (var curve = Monotone(cum)) Line(curve, ChartToken, 1.6f);
            }
            if (quota != null)
            {
                // quota left: 0-100 %, a pixel column at most per point, broken at gaps and at a refill
                int n = quota.Length, step = Math.Max(1, (int)Math.Floor(n / plot.Width));
                var seg = new List<SKPoint>();
                double? last = null;
                void Flush() { if (seg.Count >= 2) using (var curve = Monotone(seg)) Line(curve, ChartQuota, 1.8f); seg.Clear(); }
                for (int k = 0; k < n; k += step)
                {
                    double? v = null;
                    for (int j = k; j < Math.Min(n, k + step); j++) if (quota[j] != null) v = quota[j];
                    if (v == null) { Flush(); last = null; continue; }
                    if (last != null && v - last > 2) Flush();
                    seg.Add(new SKPoint(plot.Left + plot.Width * k / Math.Max(1, n - 1), plot.Bottom - (float)(Clamp01(v.Value / 100) * (plot.Height - 4))));
                    last = v;
                }
                Flush();
            }
            c.Restore();
        }

        void Line(SKPath path, SKColor color, float width)
        {
            stroke.Shader = null; stroke.PathEffect = null; stroke.Color = color; stroke.StrokeWidth = width;
            stroke.StrokeCap = SKStrokeCap.Round; stroke.StrokeJoin = SKStrokeJoin.Round;
            c.DrawPath(path, stroke);
        }

        // A monotone cubic through the points (Fritsch-Carlson), so the curve never swings past them.
        static SKPath Monotone(List<SKPoint> p)
        {
            var path = new SKPath();
            int n = p.Count;
            if (n == 0) return path;
            path.MoveTo(p[0]);
            if (n == 1) return path;
            var d = new float[n - 1];
            for (int i = 0; i < n - 1; i++) { float dx = p[i + 1].X - p[i].X; d[i] = dx == 0 ? 0 : (p[i + 1].Y - p[i].Y) / dx; }
            var m = new float[n];
            m[0] = d[0]; m[n - 1] = d[n - 2];
            for (int i = 1; i < n - 1; i++) m[i] = d[i - 1] * d[i] <= 0 ? 0 : (d[i - 1] + d[i]) / 2;
            for (int i = 0; i < n - 1; i++)
            {
                if (d[i] == 0) { m[i] = 0; m[i + 1] = 0; continue; }
                float a = m[i] / d[i], b = m[i + 1] / d[i], s = a * a + b * b;
                if (s > 9) { float t = 3 / (float)Math.Sqrt(s); m[i] = t * a * d[i]; m[i + 1] = t * b * d[i]; }
            }
            for (int i = 0; i < n - 1; i++)
            {
                float dx = (p[i + 1].X - p[i].X) / 3;
                path.CubicTo(p[i].X + dx, p[i].Y + m[i] * dx, p[i + 1].X - dx, p[i + 1].Y - m[i + 1] * dx, p[i + 1].X, p[i + 1].Y);
            }
            return path;
        }


        // A footer's values are a table: columns of FooterCol px with FooterGap px between them, three to a card's
        // 332 px, each column's label at its left edge and its value right-aligned to its right edge, so every card's
        // columns have the same edges whatever the numbers. Without a title the row is centred in the footer box.
        const float FooterGap = 16, FooterCol = (332 - 2 * FooterGap) / 3;

        void DrawFooter(FooterDef f)
        {
            float x0 = AgentCard(f.From).Left + 20, y = 398;
            bool titled = !string.IsNullOrEmpty(f.Title);
            if (titled) Text(f.Title, x0, y + 8, 12, Faint);
            float by = titled ? y + 27 : y + 21;
            int slot = 0;
            void Put(float yy, string label, string value, float vsize, int vweight)
            {
                float sx = x0 + (FooterCol + FooterGap) * slot++, right = sx + FooterCol;
                float lw = label.Length > 0 ? Font(400, 15, HasCjk(label)).MeasureText(label) + 6 : 0;
                while (vsize > 13 && lw + Font(vweight, vsize, HasCjk(value)).MeasureText(value) > FooterCol) vsize -= 1;
                if (label.Length > 0) Text(label, sx, yy + (vsize - 15) * 0.7f, 15, Dim);
                Text(value, right, yy, vsize, White, vweight, "right");
            }
            if (f.Usage != null)
            {
                double? U(string k) => st.Get("usage:" + f.Usage + "." + k);
                string T(string k) { var v = U(k); return v == null ? "–" : Tok(v.Value); }
                Put(by, Lang.Get("today"), T("today"), 19, 700);
                Put(by, Lang.Get("d7"), T("d7"), 19, 700);
                Put(by, Lang.Get("d30"), T("d30"), 19, 700);
                if (f.Detail)
                {
                    Put(by + 3, Lang.Get("in"), T("today_in"), 15, 400);
                    Put(by + 3, Lang.Get("out"), T("today_out"), 15, 400);
                    Put(by + 3, Lang.Get("cache"), T("today_cache"), 15, 400);
                }
            }
            else
                foreach (var it in f.Items)
                {
                    var v = V(it.Value);
                    Put(by + 1, it.Label, v == null ? "–" : F(v.Value, it.Decimals) + it.Unit, 17, 700);
                }
        }

        // The right column: the clock, then each device as its name and up to four 60 px rings.
        void DrawDeviceColumn(PageDef p)
        {
            int x = DevX;
            var d = DateTime.Now;
            Text(Lang.Weekday(d) + " · " + Lang.Date(d, false), x + 20, 22, 16, Light);
            Text(d.ToString("HH:mm", EnGb), x + 332, 12, 36, White, 400, "right");
            // Each device: its name, then its rings four to a row (up to 12 rings in all). The rows share the height
            // under the clock, so 12 rings in three rows fill the column; with fewer they keep the 60 px size.
            const float Top = 74, Bottom = 464, Head = 26, Sep = 14;
            int rows = p.Devices.Sum(dv => (dv.Rings.Count + 3) / 4);
            float rowH = Math.Min(104, (Bottom - Top - p.Devices.Count * Head - Math.Max(0, p.Devices.Count - 1) * Sep) / Math.Max(1, rows));
            float size = Math.Min(60, rowH - 40);
            float y = Top;
            for (int i = 0; i < p.Devices.Count; i++)
            {
                var dev = p.Devices[i];
                if (i > 0) { y += Sep; fill.Shader = null; fill.Color = new SKColor(255, 255, 255, 26); c.DrawRect(new SKRect(x + 12, y - 10, x + 340, y - 9), fill); }
                Text(dev.Name, x + 20, y, 16, White, 600);
                if (dev.Sub.Length > 0) Text(dev.Sub, x + 20 + Font(600, 16, HasCjk(dev.Name)).MeasureText(dev.Name) + 6, y + 3, 12, Faint);
                y += Head;
                for (int k = 0; k < dev.Rings.Count; k++)
                {
                    var ri = dev.Rings[k];
                    float cx = x + 20 + 30 + (k % 4) * 82, ry = y + (k / 4) * rowH, rx = cx - size / 2;
                    var v = V(ri.Value);
                    double f = Ease("d" + i + "." + k, Frac(v, ri.Min, ri.Max));
                    if (ri.Style == "quota") Ring(rx, ry, size, 6, f, solid: QuotaColor(f));
                    else Ring(rx, ry, size, 6, f);
                    RingNumber(cx, ry + size / 2, Fmt(v / ri.Divide, ri.Decimals), v == null ? "" : ri.Unit, size >= 56 ? 15 : 14, 10);
                    Text(ri.Label, cx, ry + size + 2, 12, Light, 400, "center");
                    if (ri.Sub != null) { var s = V(ri.Sub); if (s != null) Text(F(s.Value, ri.SubDecimals) + ri.SubUnit, cx, ry + size + 18, 11, Faint, 400, "center"); }
                }
                y += (dev.Rings.Count + 3) / 4 * rowH;
            }
        }

        // ------------------------------------------------------------------ corner areas (pages of layout "corners")
        // The quota colour of a ring: red (empty) through amber to green (full), as the quota rings' gradient.
        static SKColor QuotaColor(double frac)
        {
            double t = Clamp01(frac);
            SKColor a = t < 0.5 ? Quota[0] : Quota[1], b = t < 0.5 ? Quota[1] : Quota[2];
            double u = t < 0.5 ? t / 0.5 : (t - 0.5) / 0.5;
            byte L(byte p, byte q) => (byte)Math.Round(p + (q - p) * u);
            return new SKColor(L(a.Red, b.Red), L(a.Green, b.Green), L(a.Blue, b.Blue));
        }
        static readonly SKColor OverlayTrack = new SKColor(255, 255, 255, 56), OverlayText = new SKColor(255, 255, 255, 220);

        // One corner area into a transparent w x h canvas: no background, a soft drop shadow under every
        // mark so it reads on any wallpaper. rightSide right-aligns the clock. backdrop: a dark rounded card
        // under it (desktop mode, where windows of any colour lie behind). A red dot in its top right corner, and
        // "no data" beside it, while the data is stale.
        public void DrawCorner(SKCanvas canvas, AreaDef a, bool rightSide, int w, int h, bool backdrop = false)
        {
            c = canvas; dt = 1;
            lock (feed.Lock) st = feed.Shown;
            c.Clear(SKColors.Transparent);
            if (backdrop)
            {
                var card = new SKRect(0.5f, 0.5f, w - 0.5f, h - 0.5f);
                fill.Shader = null; fill.Color = new SKColor(16, 17, 21, 214);
                c.DrawRoundRect(card, 16, 16, fill);
                stroke.Shader = null; stroke.Color = new SKColor(255, 255, 255, 22); stroke.StrokeWidth = 1;
                c.DrawRoundRect(card, 16, 16, stroke);
            }
            using var shadow = new SKPaint { ImageFilter = SKImageFilter.CreateDropShadow(0, 1, 1.6f, 1.6f, new SKColor(0, 0, 0, 200)) };
            c.SaveLayer(shadow);
            if (a.Type == "clock")
            {
                var d = DateTime.Now;
                string time = d.ToString("HH:mm", EnGb), date = Lang.Weekday(d) + " · " + Lang.Date(d, true);
                if (rightSide) { Text(time, w - 24, 12, 54, White, 300, "right"); Text(date, w - 26, 80, 16, OverlayText, 400, "right"); }
                else { Text(time, 24, 12, 54, White, 300); Text(date, 28, 80, 16, OverlayText); }
            }
            else if (a.Type == "rings")
            {
                if (a.Title.Length > 0) Text(a.Title, 20, 10, 13, OverlayText, 600);
                int n = Math.Min(4, a.Items.Count);
                float gw = n * 64 + (n - 1) * 12, x = (w - gw) / 2, y = 24;
                foreach (var it in a.Items.Take(4))
                {
                    var v = V(it.Value);
                    double f = Frac(v, it.Min, it.Max);
                    if (it.Style == "quota") Ring(x, y, 64, 5, f, solid: QuotaColor(f), trackColor: OverlayTrack);
                    else Ring(x, y, 64, 5, f, trackColor: OverlayTrack);
                    RingNumber(x + 32, y + 32, Fmt(v / it.Divide, it.Decimals), v == null ? "" : it.Unit, 17, 11);
                    string label = it.Label;
                    if (it.Sub != null) { var s = V(it.Sub); if (s != null) label += " " + F(s.Value, it.SubDecimals) + it.SubUnit; }
                    Text(label, x + 32, y + 68, 12, OverlayText, 400, "center");
                    x += 76;
                }
            }
            if (feed.Stale)
            {
                fill.Shader = null; fill.Color = SKColor.Parse("#FF3B3B"); c.DrawCircle(w - 14, 14, 4, fill);
                if (a.Type != "clock") Text(Lang.Get("nodata"), w - 24, 4, 12, SKColor.Parse("#FF6A6A"), 600, "right");
            }
            c.Restore();
        }

        // ------------------------------------------------------------------ page label
        // After a page switch, "2 / 3  Hardware" at the bottom centre for 1.5 s, fading over the last 0.5 s.
        string toast; DateTime toastUntil;
        public void ShowToast(string text) { toast = text; toastUntil = DateTime.UtcNow.AddSeconds(1.5); }
        void DrawToast()
        {
            if (toast == null) return;
            double left = (toastUntil - DateTime.UtcNow).TotalSeconds;
            if (left <= 0) { toast = null; return; }
            byte alpha = (byte)(255 * Math.Min(1, left / 0.5));
            var font = Font(600, 16, HasCjk(toast));
            float w = font.MeasureText(toast) + 32, x = (W - w) / 2, y = 440;
            fill.Shader = null; fill.Color = new SKColor(14, 12, 24, (byte)(alpha * 0.8));
            c.DrawRoundRect(new SKRect(x, y, x + w, y + 32), 16, 16, fill);
            Text(toast, W / 2f, y + 3, 16, new SKColor(255, 255, 255, alpha), 600, "center");
        }

        // A red dot and a word in the top right corner when the data is stale or the service is not elevated.
        void DrawHealth()
        {
            string msg = feed.Stale ? Lang.Get("nodata") : (!st.Elevated ? Lang.Get("notelevated") : "");
            if (msg.Length == 0) return;
            var side = layout.Columns.LastOrDefault(c => c.Type == "clock_storage");
            float right = side != null ? side.X + 290 : W - 30;
            fill.Shader = null; fill.Color = SKColor.Parse("#FF3B3B");
            c.DrawCircle(right, 26, 4, fill);
            Text(msg, right - 8, 66, 12, SKColor.Parse("#FF6A6A"), 400, "right");
        }

        // ------------------------------------------------------------------ static layer
        // Background gradients, blurred ribbons, frosted cards and graph boxes, drawn once.
        IEnumerable<SKRect> Cards()
        {
            foreach (var col in layout.Columns)
            {
                if (col.Type == "clock_storage")
                {
                    yield return new SKRect(col.X, 16, col.X + col.Width, 16 + 64);
                    yield return new SKRect(col.X, 94, col.X + col.Width, 94 + 370);
                }
                else yield return new SKRect(col.X, 16, col.X + col.Width, 16 + 448);
            }
        }

        public SKImage BuildBackground() => BuildBackground(Cards().ToList(),
            layout.Columns.Where(c => c.Type == "device").Select(col => new SKRect(col.X + 20, 350, col.X + 20 + 328, 350 + 96)).ToList());

        public SKImage BuildBackground(List<SKRect> cards, List<SKRect> boxes)
        {
            var info = new SKImageInfo(W, H, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surf = SKSurface.Create(info);
            var k = surf.Canvas;
            k.Clear(SKColor.Parse("#120f1c"));
            // Radial glows, top layer first in this list: drawn from the last.
            var glows = new (double rx, double ry, double px, double py, SKColor col)[] {
                (620, 340, 0.10, 1.08, new SKColor(255, 128, 64, 204)),
                (900, 420, 0.44, -0.14, new SKColor(124, 64, 255, 217)),
                (700, 420, 0.86, 1.00, new SKColor(18, 176, 186, 191)),
                (560, 300, 0.64, 0.55, new SKColor(255, 72, 160, 115)),
                (520, 280, 0.99, -0.04, new SKColor(80, 120, 255, 166)),
                (480, 260, 0.28, 0.60, new SKColor(60, 100, 255, 89)),
            };
            for (int i = glows.Length - 1; i >= 0; i--)
            {
                var g = glows[i];
                using var p = new SKPaint { IsAntialias = true };
                p.Shader = SKShader.CreateRadialGradient(new SKPoint(0, 0), 1f, new[] { g.col, g.col.WithAlpha(0) },
                    new[] { 0f, i == 1 ? 0.72f : 0.70f }, SKShaderTileMode.Clamp,
                    SKMatrix.CreateScaleTranslation((float)g.rx, (float)g.ry, (float)(g.px * W), (float)(g.py * H)));
                k.DrawRect(new SKRect(0, 0, W, H), p);
            }
            // Ribbons, blurred 2 px
            using (var layer = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(2, 2) })
            {
                k.SaveLayer(layer);
                Ribbon(k, "M-40 360 C 380 200 760 470 1180 300 C 1600 130 1720 120 1980 240", 80, 0.95f, true, true);
                Ribbon(k, "M-40 400 C 420 260 820 500 1240 340 C 1660 180 1760 170 1980 290", 16, 0.9f, true, false);
                Ribbon(k, "M600 -20 C 900 160 1300 40 1980 380", 100, 0.85f, false, false);
                k.Restore();
            }
            // Card shadows (0 8px 28px rgba(0,0,0,.35)), painted outside each card only
            foreach (var rect in cards)
            {
                var rr = new SKRoundRect(rect, 16);
                k.Save();
                k.ClipRoundRect(rr, SKClipOperation.Difference, true);
                using var sp = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 89), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 14) };
                var sr = rr.Rect; sr.Offset(0, 8);
                k.DrawRoundRect(new SKRoundRect(sr, 16), sp);
                k.Restore();
            }
            // Frosted cards: backdrop blur 26 px and saturation 1.3, then the card's own fill, inset highlight, border
            float s = 1.3f;
            var sat = new float[] {
                0.213f + 0.787f * s, 0.715f - 0.715f * s, 0.072f - 0.072f * s, 0, 0,
                0.213f - 0.213f * s, 0.715f + 0.285f * s, 0.072f - 0.072f * s, 0, 0,
                0.213f - 0.213f * s, 0.715f - 0.715f * s, 0.072f + 0.928f * s, 0, 0,
                0, 0, 0, 1, 0 };
            foreach (var rect in cards)
            {
                var rr = new SKRoundRect(rect, 16);
                using var backdrop = surf.Snapshot();
                k.Save();
                k.ClipRoundRect(rr, SKClipOperation.Intersect, true);
                using (var bp = new SKPaint { ImageFilter = SKImageFilter.CreateColorFilter(SKColorFilter.CreateColorMatrix(sat),
                           SKImageFilter.CreateBlur(26, 26, SKShaderTileMode.Clamp)) })
                    k.DrawImage(backdrop, 0, 0, bp);
                using (var cf = new SKPaint { IsAntialias = true, Color = new SKColor(14, 12, 24, 107) }) k.DrawRect(rect, cf);
                using (var hl = new SKPaint { IsAntialias = true, Color = new SKColor(255, 255, 255, 15) })
                using (var crescent = new SKPath())
                {
                    crescent.AddRoundRect(rr);
                    var lower = new SKRect(rect.Left, rect.Top + 1, rect.Right, rect.Bottom + 1);
                    using var low = new SKPath(); low.AddRoundRect(new SKRoundRect(lower, 16));
                    using var diff = crescent.Op(low, SKPathOp.Difference);
                    if (diff != null) k.DrawPath(diff, hl);
                }
                k.Restore();
                using var border = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1, Color = new SKColor(255, 255, 255, 31) };
                var inner = rect; inner.Inflate(-0.5f, -0.5f);
                k.DrawRoundRect(new SKRoundRect(inner, 15.5f), border);
            }
            foreach (var rect in boxes)
            {
                using var gp = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 71) };
                k.DrawRoundRect(rect, 10, 10, gp);
                using var border = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1, Color = new SKColor(255, 255, 255, 31) };
                var inner = rect; inner.Inflate(-0.5f, -0.5f);
                k.DrawRoundRect(inner, 9.5f, 9.5f, border);
            }
            return surf.Snapshot();
        }

        // One ribbon: stroke gradient across the path's bounding box.
        static void Ribbon(SKCanvas k, string d, float width, float opacity, bool r1, bool round)
        {
            using var path = SKPath.ParseSvgPathData(d);
            var b = path.TightBounds;
            SKColor[] cols; float[] pos;
            if (r1)
            {
                cols = new[] { Col("#3D7BFF", 0), Col("#7B5CFF", .55f * opacity), Col("#FF4FA3", .45f * opacity), Col("#FF9F43", 0) };
                pos = new[] { 0f, .35f, .7f, 1f };
            }
            else
            {
                cols = new[] { Col("#12B0BA", 0), Col("#12B0BA", .45f * opacity), Col("#3D7BFF", 0) };
                pos = new[] { 0f, .5f, 1f };
            }
            using var p = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = width,
                StrokeCap = round ? SKStrokeCap.Round : SKStrokeCap.Butt,
                Shader = SKShader.CreateLinearGradient(new SKPoint(b.Left, 0), new SKPoint(b.Right, 0), cols, pos, SKShaderTileMode.Clamp) };
            k.DrawPath(path, p);
        }
        static SKColor Col(string hex, float a) => SKColor.Parse(hex).WithAlpha((byte)Math.Round(255 * a));

        // ------------------------------------------------------------------ frames
        public void Init() { background = BuildBackground(); }

        // Everything: background, values, fans. dtSec drives the easing.
        public void DrawInk(SKCanvas canvas, double dtSec)
        {
            c = canvas; dt = dtSec;
            lock (feed.Lock)
            {
                st = feed.Shown;
                hist = feed.Forgotten ? new Dictionary<string, List<double>>() : feed.History.ToDictionary(kv => kv.Key, kv => kv.Value.ToList());
            }
            c.DrawImage(background, 0, 0);
            for (int n = 0; n < layout.Columns.Count; n++)
            {
                var col = layout.Columns[n];
                if (col.Type == "rings") DrawRings(n, col);
                else if (col.Type == "device") DrawDevice(n, col);
                else DrawClockStorage(col);
            }
            DrawHealth();
            DrawFanLayer(0);
            DrawToast();
        }

        // Only the fan regions: background under them, then the fans turned by dtSec.
        public void DrawFans(SKCanvas canvas, double dtSec)
        {
            c = canvas;
            foreach (var r in FanRects)
            {
                c.Save(); c.ClipRect(r);
                c.DrawImage(background, 0, 0);
                c.Restore();
            }
            DrawFanLayer(dtSec);
        }

        void DrawFanLayer(double dtSec)
        {
            fanDt = dtSec;
            for (int n = 0; n < layout.Columns.Count; n++)
            {
                var col = layout.Columns[n];
                if (col.Type != "device") continue;
                if (col.CardFan != null) GraphicsCard("c" + n + ".card", col.X + 184, 262, 166, 44, V(col.CardFan));
                for (int i = 0; i < col.Fans.Count; i++)
                    SingleFan("c" + n + ".f" + i, col.X + 184 + 28 + 55 * i - 20, 262, 40, V(col.Fans[i].Source));
            }
        }
    }

    // ---------------------------------------------------------------------- corner windows
    // A small click-through window drawn with per-pixel alpha (UpdateLayeredWindow): Skia draws straight
    // into a top-down 32-bit DIB, which is premultiplied BGRA as UpdateLayeredWindow wants it.
    public sealed class CornerWindow : Form
    {
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int CX, CY; }
        [StructLayout(LayoutKind.Sequential)] struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
        [StructLayout(LayoutKind.Sequential)] struct BITMAPINFOHEADER
        {
            public int biSize, biWidth, biHeight; public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        }
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, ref POINT pt, ref SIZE size, IntPtr src, ref POINT srcPt, int key, ref BLENDFUNCTION blend, int flags);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);

        public readonly string Corner;
        public readonly int AreaW, AreaH;            // pixels on the screen
        public readonly int LogicalW, LogicalH;      // the canvas's units (AreaW = LogicalW * scale)
        public readonly float Scale;
        readonly bool topmost;
        readonly IntPtr memDc, dib, oldObj;
        readonly SKBitmap bmp;
        public readonly SKCanvas Canvas;
        public System.Drawing.Point ScreenPos;

        // w x h in canvas units, drawn at `scale` pixels per unit (a desktop at 150 % uses 1.5); topmost keeps
        // it above other windows (desktop mode).
        public CornerWindow(string corner, int w, int h, float scale = 1, bool topmost = false)
        {
            Corner = corner; LogicalW = w; LogicalH = h; Scale = scale; this.topmost = topmost;
            w = (int)Math.Round(w * scale); h = (int)Math.Round(h * scale);
            AreaW = w; AreaH = h;
            Text = "Agent Panel " + corner;
            FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; ShowInTaskbar = false;
            Size = new System.Drawing.Size(w, h);
            memDc = CreateCompatibleDC(IntPtr.Zero);
            var bi = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
            dib = CreateDIBSection(memDc, ref bi, 0, out var bits, IntPtr.Zero, 0);
            oldObj = SelectObject(memDc, dib);
            bmp = new SKBitmap();
            bmp.InstallPixels(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul), bits, w * 4);
            Canvas = new SKCanvas(bmp);
            if (scale != 1) Canvas.Scale(scale);
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80000;       // WS_EX_LAYERED
                cp.ExStyle |= 0x20;          // WS_EX_TRANSPARENT: clicks go through to what is below
                cp.ExStyle |= 0x80;          // WS_EX_TOOLWINDOW: not in Alt-Tab
                cp.ExStyle |= 0x08000000;    // WS_EX_NOACTIVATE
                if (topmost) cp.ExStyle |= 0x8;   // WS_EX_TOPMOST
                return cp;
            }
        }

        // Push the canvas to the screen at ScreenPos; alpha below 255 fades the whole window.
        public void Present(byte alpha = 255)
        {
            Canvas.Flush();
            var screen = GetDC(IntPtr.Zero);
            try
            {
                var pt = new POINT { X = ScreenPos.X, Y = ScreenPos.Y };
                var size = new SIZE { CX = AreaW, CY = AreaH };
                var src = new POINT();
                var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = alpha, AlphaFormat = 1 };
                UpdateLayeredWindow(Handle, screen, ref pt, ref size, memDc, ref src, 0, ref blend, 2);   // ULW_ALPHA
            }
            finally { ReleaseDC(IntPtr.Zero, screen); }
        }

        public SKImage Snapshot() => SKImage.FromBitmap(bmp);

        protected override void Dispose(bool disposing)
        {
            if (disposing) { Canvas.Dispose(); bmp.Dispose(); }
            SelectObject(memDc, oldObj); DeleteObject(dib); DeleteDC(memDc);
            base.Dispose(disposing);
        }
    }

    // ---------------------------------------------------------------------- desktop mode
    // The desktop cards on an ordinary screen's working area (clear of the taskbar), placed by
    // DesktopDef.Positions, one click-through window each, above other windows. Checked 5 times a second,
    // redrawn once a second: hidden while desktop.off exists in the log folder (the tray's toggle and hotkey
    // write it), while the screen is missing, and, with hide_when_fullscreen, while a full-screen window (a
    // game, a video) is in front on that screen. A card under the mouse fades almost out, so what lies below
    // it can be read.
    public sealed class DesktopOverlay : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr hmon, int type, out uint dpiX, out uint dpiY);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        readonly Panel panel;
        readonly DesktopDef def;
        readonly string offFile;
        readonly Action<string> log;
        readonly List<(CornerWindow w, DesktopCard card)> windows = new List<(CornerWindow, DesktopCard)>();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 200 };
        string screenName; float scale; string why = "";
        System.Drawing.Rectangle workNow;
        List<(double x, double y)> placed = new List<(double, double)>();
        DateTime lastDraw = DateTime.MinValue;

        public DesktopOverlay(Panel panel, DesktopDef def, string offFile, Action<string> log)
        {
            this.panel = panel; this.def = def; this.offFile = offFile; this.log = log;
            timer.Tick += (s, e) => { try { Tick(); } catch (Exception ex) { log("desktop: " + ex.Message); } };
            log($"desktop mode on: screen {def.Screen}, {def.Cards.Count(DesktopDef.Shown)} cards, arranged {def.Arrange}");
        }

        // The screens as the settings page needs them (to draw the chosen screen and place cards on it), into
        // screens.json in the log folder; the data service serves it as /api/screens.
        public static void WriteScreens(string path, Action<string> log)
        {
            try
            {
                var sb = new StringBuilder("[");
                var all = Screen.AllScreens;
                for (int i = 0; i < all.Length; i++)
                {
                    var s = all[i]; var b = s.Bounds; var w = s.WorkingArea;
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"number\":").Append(i + 1).Append(",\"name\":").Append(JsonSerializer.Serialize(s.DeviceName))
                      .Append(",\"primary\":").Append(s.Primary ? "true" : "false")
                      .Append(",\"bounds\":[").Append(b.X).Append(',').Append(b.Y).Append(',').Append(b.Width).Append(',').Append(b.Height).Append(']')
                      .Append(",\"work\":[").Append(w.X).Append(',').Append(w.Y).Append(',').Append(w.Width).Append(',').Append(w.Height).Append(']')
                      .Append(",\"scale\":").Append(DpiScale(s).ToString("0.###", CultureInfo.InvariantCulture)).Append('}');
                }
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, sb.Append(']').ToString());
                File.Move(tmp, path, true);
            }
            catch (Exception ex) { log("screens.json not written: " + ex.Message); }
        }

        public void Start() { Tick(); timer.Start(); }

        Screen FindScreen()
        {
            var all = Screen.AllScreens;
            var s = def.Screen ?? "primary";
            if (s.Length == 0 || s.Equals("primary", StringComparison.OrdinalIgnoreCase)) return Screen.PrimaryScreen;
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return n >= 1 && n <= all.Length ? all[n - 1] : null;
            return all.FirstOrDefault(x => x.DeviceName.Equals(s, StringComparison.OrdinalIgnoreCase));
        }

        static float DpiScale(Screen s)
        {
            try
            {
                var c = s.Bounds;
                var mon = MonitorFromPoint(new POINT { X = c.X + c.Width / 2, Y = c.Y + c.Height / 2 }, 2);   // MONITOR_DEFAULTTONEAREST
                if (GetDpiForMonitor(mon, 0, out var dx, out _) == 0 && dx > 0) return dx / 96f;            // MDT_EFFECTIVE_DPI
            }
            catch { }
            return 1;
        }

        // A window in front that covers the whole screen (not the desktop or the taskbar).
        static bool FullscreenOn(Screen s)
        {
            var h = GetForegroundWindow();
            if (h == IntPtr.Zero || !GetWindowRect(h, out var r)) return false;
            var cls = new StringBuilder(64);
            GetClassName(h, cls, cls.Capacity);
            var name = cls.ToString();
            if (name == "Progman" || name == "WorkerW" || name == "Shell_TrayWnd" || name == "Shell_SecondaryTrayWnd") return false;
            var b = s.Bounds;
            return r.Left <= b.Left && r.Top <= b.Top && r.Right >= b.Right && r.Bottom >= b.Bottom;
        }

        void Hide(string reason)
        {
            foreach (var (w, _) in windows) if (w.Visible) w.Hide();
            if (why != reason) { why = reason; log("desktop: hidden (" + reason + ")"); }
        }

        void Tick()
        {
            if (File.Exists(offFile)) { Hide("turned off"); return; }
            var screen = FindScreen();
            if (screen == null) { Hide("no screen " + def.Screen); return; }
            if (def.HideWhenFullscreen && FullscreenOn(screen)) { Hide("full-screen window"); return; }
            float sc = def.Scale > 0 ? (float)def.Scale : DpiScale(screen);
            var wa = screen.WorkingArea;
            if (windows.Count == 0 || screen.DeviceName != screenName || Math.Abs(sc - scale) > 0.01 || wa != workNow)
            {
                if (windows.Count == 0 || screen.DeviceName != screenName || Math.Abs(sc - scale) > 0.01)
                {
                    foreach (var (w, _) in windows) { w.Hide(); w.Dispose(); }
                    windows.Clear();
                    for (int i = 0; i < def.Cards.Count; i++)
                        if (DesktopDef.Shown(def.Cards[i]))
                            windows.Add((new CornerWindow("card" + i, DesktopDef.CardW, DesktopDef.CardH, sc, topmost: true), def.Cards[i]));
                    log($"desktop: {windows.Count} cards on {screen.DeviceName} at scale {sc:0.##}, arranged {def.Arrange}");
                }
                screenName = screen.DeviceName; scale = sc; workNow = wa;
                var all = def.Positions(wa.Width, wa.Height, sc);
                placed = def.Cards.Select((c, i) => all[i]).ToList();
            }
            bool redraw = (DateTime.UtcNow - lastDraw).TotalSeconds >= 0.95;
            if (redraw) lastDraw = DateTime.UtcNow;
            var mouse = Cursor.Position;
            foreach (var (w, card) in windows)
            {
                var p = placed[def.Cards.IndexOf(card)];
                int x = wa.Left + (int)Math.Round(p.x), y = wa.Top + (int)Math.Round(p.y);
                w.ScreenPos = new System.Drawing.Point(x, y);
                // a clock in the right half of the screen is right-aligned in its card
                bool right = p.x + w.AreaW / 2.0 > wa.Width / 2.0;
                if (redraw || !w.Visible) panel.DrawCorner(w.Canvas, card.Area, right, w.LogicalW, w.LogicalH, def.Backdrop);
                if (!w.Visible) w.Show();
                // under the mouse it fades almost out, so what lies below can be seen (clicks already pass through)
                bool hover = new System.Drawing.Rectangle(x, y, w.AreaW, w.AreaH).Contains(mouse);
                w.Present(hover ? (byte)36 : (byte)255);
                // stay above windows that were made topmost after this one (SWP_NOMOVE|NOSIZE|NOACTIVATE)
                SetWindowPos(w.Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0013);
            }
            if (why != "") { why = ""; log("desktop: shown"); }
        }

        public void Dispose()
        {
            timer.Stop(); timer.Dispose();
            foreach (var (w, _) in windows) { w.Hide(); w.Dispose(); }
            windows.Clear();
        }
    }

    // ---------------------------------------------------------------------- window
    public sealed class PanelForm : Form
    {
        readonly Panel panel;
        readonly Layout layout;
        readonly SKBitmap fb;
        readonly System.Drawing.Bitmap gdi;
        readonly SKCanvas canvas;
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 33 };
        readonly System.Windows.Forms.Timer place = new System.Windows.Forms.Timer { Interval = 5000 };
        readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        double lastInk = -1, lastFan, lastRequestCheck, lastCorners = -10;
        readonly Action<string> log;
        readonly string previewRequest, previewPng, pageFile;
        public const int AreaW = 380, AreaH = 120;
        PageDef page;
        readonly List<CornerWindow> corners = new List<CornerWindow>();
        Screen screenNow;
        DesktopOverlay desktop;
        readonly string desktopOff, screensFile;

        readonly Feed feed;
        readonly string configPath;
        readonly DateTime configStamp;
        DateTime badStamp;
        public bool ReloadRequested;

        public PanelForm(Panel panel, Layout layout, Feed feed, string configPath, Action<string> log, string logDir)
        {
            this.panel = panel; this.layout = layout; this.log = log; this.feed = feed; this.configPath = configPath;
            configStamp = File.GetLastWriteTimeUtc(configPath);
            previewRequest = Path.Combine(logDir, "preview.request");
            previewPng = Path.Combine(logDir, "preview.png");
            pageFile = Path.Combine(logDir, "page.txt");
            desktopOff = Path.Combine(logDir, "desktop.off");
            Text = "Agent Panel";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            BackColor = System.Drawing.Color.FromArgb(18, 15, 28);
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
            fb = new SKBitmap(new SKImageInfo(Panel.W, Panel.H, SKColorType.Bgra8888, SKAlphaType.Premul));
            gdi = new System.Drawing.Bitmap(Panel.W, Panel.H, fb.RowBytes, System.Drawing.Imaging.PixelFormat.Format32bppPArgb, fb.GetPixels());
            canvas = new SKCanvas(fb);
            tick.Tick += (s, e) => Frame();
            place.Tick += (s, e) => { Place(); if (page != null) layout.Wallpaper.Show(OnCorners, log); };
            screensFile = Path.Combine(logDir, "screens.json");
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (s, e) =>
            { log("display settings changed"); Place(); DesktopOverlay.WriteScreens(screensFile, log); };
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80;          // WS_EX_TOOLWINDOW: not in Alt-Tab
                cp.ExStyle |= 0x08000000;    // WS_EX_NOACTIVATE: never takes focus
                return cp;
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            SetPage(ReadPageId(), false);
            Place();
            Frame();
            tick.Start(); place.Start();
            DesktopOverlay.WriteScreens(screensFile, log);
            if (layout.Desktop.Enabled)
            {
                desktop = new DesktopOverlay(panel, layout.Desktop, desktopOff, log);
                desktop.Start();
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            desktop?.Dispose();
            base.OnFormClosed(e);
        }

        // ------------------------------------------------------------------ pages
        // Pages this renderer can show, in order: enabled, of a supported layout.
        List<PageDef> Usable => layout.Pages.Where(p => p.Enabled && PageDef.Supported(p.Kind)).ToList();
        bool OnCorners => page != null && page.Kind == "corners";

        string ReadPageId()
        {
            try { return File.Exists(pageFile) ? File.ReadAllText(pageFile).Trim() : ""; } catch { return ""; }
        }

        // Show page `id` (or the first usable page if there is no such page).
        void SetPage(string id, bool announce)
        {
            var usable = Usable;
            var next = usable.FirstOrDefault(p => p.Id == id) ?? usable.FirstOrDefault() ?? layout.Pages[0];
            if (page == next) return;
            page = next;
            log($"page {page.Id} ({page.Kind})");
            layout.Wallpaper.Show(page.Kind == "corners", log);
            foreach (var w in corners) { w.Hide(); w.Dispose(); }
            corners.Clear();
            if (OnCorners)
            {
                foreach (var name in PageDef.Corners)
                    if (page.Areas.TryGetValue(name, out var a) && a.Type != "empty")
                        corners.Add(new CornerWindow(name, AreaW, AreaH));
                lastCorners = -10;
            }
            else if (announce)
            {
                int i = usable.IndexOf(page);
                panel.ShowToast($"{i + 1} / {usable.Count}  {(page.Title.Length > 0 ? page.Title : page.Id)}");
            }
            Place();
        }

        // The screen the panel covers ("panel.screen"): "auto" the 1920x480 one, a 1-based number in the order
        // Windows lists the screens, a device name such as \\.\DISPLAY3, or "off" for none.
        Screen PanelScreen()
        {
            var s = layout.PanelScreen ?? "auto";
            var all = Screen.AllScreens;
            if (s.Equals("off", StringComparison.OrdinalIgnoreCase)) return null;
            if (s.Length == 0 || s.Equals("auto", StringComparison.OrdinalIgnoreCase))
                return all.FirstOrDefault(x => x.Bounds.Width == Panel.W && x.Bounds.Height == Panel.H);
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return n >= 1 && n <= all.Length ? all[n - 1] : null;
            return all.FirstOrDefault(x => x.DeviceName.Equals(s, StringComparison.OrdinalIgnoreCase));
        }

        // Where the 1920x480 frame goes in the window: the whole window on a 1920x480 screen; on any other,
        // scaled to the screen's width (or height, whichever fits) and centred, the rest black.
        System.Drawing.Rectangle dest = new System.Drawing.Rectangle(0, 0, Panel.W, Panel.H);
        bool Scaled => dest.Width != Panel.W || dest.Height != Panel.H || dest.X != 0 || dest.Y != 0;
        System.Drawing.Rectangle ToWindow(System.Drawing.Rectangle r)
        {
            if (!Scaled) return r;
            double k = (double)dest.Width / Panel.W;
            return System.Drawing.Rectangle.Inflate(new System.Drawing.Rectangle(dest.X + (int)(r.X * k), dest.Y + (int)(r.Y * k), (int)Math.Ceiling(r.Width * k), (int)Math.Ceiling(r.Height * k)), 2, 2);
        }

        // Cover the panel's screen with the panel, or place the corner windows on it; hide everything when
        // there is no such screen (not attached, or "off").
        void Place()
        {
            var screen = PanelScreen();
            screenNow = screen;
            if (screen == null)
            {
                if (Visible) { Hide(); log("panel screen " + layout.PanelScreen + " not there (or off): hidden"); }
                foreach (var w in corners) w.Hide();
                return;
            }
            var b = screen.Bounds;
            if (OnCorners)
            {
                if (Visible) Hide();
                foreach (var w in corners)
                {
                    int x = w.Corner.EndsWith("left") ? b.X : b.Right - AreaW, y = w.Corner.StartsWith("top") ? b.Y : b.Bottom - AreaH;
                    w.ScreenPos = new System.Drawing.Point(x, y);
                    if (!w.Visible) w.Show();
                    w.Present();
                }
                return;
            }
            if (Bounds != b)
            {
                Bounds = b;
                double k = Math.Min((double)b.Width / Panel.W, (double)b.Height / Panel.H);
                int w = (int)Math.Round(Panel.W * k), h = (int)Math.Round(Panel.H * k);
                dest = new System.Drawing.Rectangle((b.Width - w) / 2, (b.Height - h) / 2, w, h);
                log($"placed on {screen.DeviceName} at {b.X},{b.Y}" + (Scaled ? $", drawn at {w}x{h}" : ""));
                Invalidate();
            }
            if (!Visible) Show();
        }

        void DrawCorners()
        {
            foreach (var w in corners)
            {
                panel.DrawCorner(w.Canvas, page.Areas[w.Corner], w.Corner.EndsWith("right"), AreaW, AreaH);
                if (w.Visible) w.Present();
            }
        }

        void Frame()
        {
            double now = clock.Elapsed.TotalSeconds;
            if (now - lastRequestCheck >= 0.5)
            {
                lastRequestCheck = now;
                var id = ReadPageId();
                if (id.Length > 0 && (page == null || id != page.Id)) SetPage(id, true);
                SavePreviewIfAsked();
                // The configuration was saved (settings page, or by hand): start again with it. The
                // controller restarts a renderer that exits with code 3 at once.
                var stamp = File.GetLastWriteTimeUtc(configPath);
                if (stamp != configStamp && stamp != badStamp && !ReloadRequested)
                {
                    try
                    {
                        AgentPanel.Layout.Load(configPath);   // only a configuration that loads is worth a restart
                        log("configuration changed: restarting");
                        ReloadRequested = true;
                        Application.Exit();
                        return;
                    }
                    catch (Exception ex) { badStamp = stamp; log("configuration changed but does not load, kept the old one: " + ex.Message); }
                }
            }
            // no bar screen (a machine that uses desktop mode alone, or the screen is off): nothing to draw here
            if (screenNow == null) return;
            if (OnCorners)
            {
                // nothing moves on a corners page: once a second is enough
                if (now - lastCorners >= 1) { lastCorners = now; DrawCorners(); }
                return;
            }
            if (page != null && page.Kind == "agents")
            {
                // no fans here: the whole page 10 times a second (the bars glide)
                if (lastInk < 0 || now - lastInk >= 0.098)
                {
                    panel.DrawAgentsInk(canvas, page, lastInk < 0 ? 1 : now - lastInk);
                    lastInk = now;
                    canvas.Flush();
                    Invalidate();
                }
                return;
            }
            if (lastInk < 0 || now - lastInk >= 0.098)
            {
                panel.DrawInk(canvas, lastInk < 0 ? 1 : now - lastInk);
                lastInk = now; lastFan = now;
                canvas.Flush();
                Invalidate();
            }
            else
            {
                panel.DrawFans(canvas, now - lastFan);
                lastFan = now;
                canvas.Flush();
                foreach (var r in panel.FanRects) Invalidate(ToWindow(new System.Drawing.Rectangle(r.Left, r.Top, r.Width, r.Height)));
            }
        }

        // The tray's "preview" writes preview.request; the current frame is then saved as preview.png.
        void SavePreviewIfAsked()
        {
            if (!File.Exists(previewRequest)) return;
            try
            {
                // An empty request (the tray's snapshot) saves what is on the screen; "<page id>\n<config file>"
                // (the settings page) draws that page offscreen from that configuration.
                var req = File.ReadAllText(previewRequest).Split('\n');
                File.Delete(previewRequest);
                string reqPage = req[0].Trim(), reqConfig = req.Length > 1 ? req[1].Trim() : "";
                using var img = reqPage.Length > 0 || reqConfig.Length > 0
                    ? Program.RenderPage(reqConfig.Length > 0 ? AgentPanel.Layout.Load(reqConfig) : layout, feed, reqPage)
                    : OnCorners ? Program.ComposeCorners(corners.Select(w => (w.Corner, w.Snapshot()))) : SKImage.FromPixels(fb.PeekPixels());
                using var data = img.Encode(SKEncodedImageFormat.Png, 100);
                var tmp = previewPng + ".tmp";
                File.WriteAllBytes(tmp, data.ToArray());
                File.Move(tmp, previewPng, true);
            }
            catch (Exception ex) { log("preview failed: " + ex.Message); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            var r = e.ClipRectangle;
            if (!Scaled)
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                g.DrawImage(gdi, r, r, System.Drawing.GraphicsUnit.Pixel);
                return;
            }
            // another screen: the frame scaled into `dest`, black around it
            using (var black = new System.Drawing.SolidBrush(System.Drawing.Color.Black))
            {
                var bars = new System.Drawing.Region(r);
                bars.Exclude(dest);
                g.FillRegion(black, bars);
                bars.Dispose();
            }
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.DrawImage(gdi, dest, new System.Drawing.Rectangle(0, 0, Panel.W, Panel.H), System.Drawing.GraphicsUnit.Pixel);
        }

        string NoticeAt(System.Drawing.Point pos)
        {
            if (dest.Width <= 0 || dest.Height <= 0 || !dest.Contains(pos)) return null;
            return panel.NoticeUrl(page, (pos.X - dest.Left) * (float)Panel.W / dest.Width,
                (pos.Y - dest.Top) * (float)Panel.H / dest.Height);
        }

        bool cursorHidden;
        void UpdateCursor(bool hide)
        {
            if (hide == cursorHidden) return;
            if (hide) Cursor.Hide(); else Cursor.Show();
            cursorHidden = hide;
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            bool button = NoticeAt(e.Location) != null;
            Cursor = button ? Cursors.Hand : Cursors.Default;
            UpdateCursor(!button);
            base.OnMouseMove(e);
        }
        protected override void OnMouseLeave(EventArgs e) { UpdateCursor(false); base.OnMouseLeave(e); }
        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left || NoticeAt(e.Location) is not string url) return;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
            catch (Exception ex) { log("could not open announcement: " + ex.GetType().Name); }
        }
    }

    public static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        static string logPath;
        static void Log(string m)
        {
            try { File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " + m + Environment.NewLine); }
            catch { }
        }

        // Run the window until it is closed or the process ends. Returns the exit code.
        public static int Run(string url, string configPath, string log)
        {
            logPath = log;
            int code = 0;
            var t = new Thread(() =>
            {
                try
                {
                    SetProcessDpiAwarenessContext(new IntPtr(-4));   // per-monitor v2: one panel pixel = one screen pixel
                    Application.EnableVisualStyles();
                    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var layout = Layout.Load(configPath);
                    var feed = new Feed(url, layout.HistorySources);
                    bool ok = feed.PollOnce();
                    long tPoll = sw.ElapsedMilliseconds;
                    feed.Start();
                    var panel = new Panel(layout, feed);
                    panel.Init();
                    Log($"renderer started ({layout.Columns.Count} columns, {layout.Pages.Count} pages, first poll {(ok ? "ok" : "failed")} {tPoll} ms, background {sw.ElapsedMilliseconds - tPoll} ms)");
                    var form = new PanelForm(panel, layout, feed, configPath, Log, Path.GetDirectoryName(log));
                    Application.Run(form);
                    if (form.ReloadRequested) code = 3;
                    else layout.Wallpaper.Show(true, Log, force: true);   // the panel is gone: give the screen its wallpaper back
                }
                catch (Exception ex) { Log("fatal: " + ex); code = 1; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start(); t.Join();
            return code;
        }

        // One frame to a PNG, without a window: from the service (polled `polls` times, a second apart),
        // or from a state file when statePath is given. pageId picks the page (default: the first usable);
        // a corners page is drawn over a neutral stand-in for the wallpaper, or over nothing (transparent) for
        // compositing into another picture.
        public static void RenderPng(string url, string configPath, string statePath, string path, int polls, string pageId = "", bool transparent = false)
        {
            var layout = Layout.Load(configPath);
            var feed = new Feed(url, layout.HistorySources);
            if (!string.IsNullOrEmpty(statePath)) feed.LoadFile(statePath);
            else for (int i = 0; i < polls; i++) { feed.PollOnce(); if (i < polls - 1) Thread.Sleep(1000); }
            if (string.IsNullOrEmpty(statePath)) feed.PollSeries();
            using (var img = RenderPage(layout, feed, pageId, transparent))
            using (var data = img.Encode(SKEncodedImageFormat.Png, 100))
                File.WriteAllBytes(path, data.ToArray());
        }

        // One page of a layout drawn offscreen (a corners page over a stand-in for the wallpaper): for -Png
        // and for the settings page's preview. pageId "" or unknown: the first usable page. transparent: a corners
        // page's areas over nothing instead of the stand-in.
        public static SKImage RenderPage(Layout layout, Feed feed, string pageId, bool transparent = false)
        {
            var panel = new Panel(layout, feed);
            var usable = layout.Pages.Where(p => p.Enabled && PageDef.Supported(p.Kind)).ToList();
            var page = layout.Pages.FirstOrDefault(p => p.Id == pageId) ?? usable.FirstOrDefault() ?? layout.Pages[0];
            SKImage img;
            if (page.Kind == "corners")
            {
                var parts = new List<(string, SKImage)>();
                foreach (var name in PageDef.Corners)
                {
                    if (!page.Areas.TryGetValue(name, out var a) || a.Type == "empty") continue;
                    using var bmpA = new SKBitmap(new SKImageInfo(PanelForm.AreaW, PanelForm.AreaH, SKColorType.Bgra8888, SKAlphaType.Premul));
                    using (var cv = new SKCanvas(bmpA)) { panel.DrawCorner(cv, a, name.EndsWith("right"), PanelForm.AreaW, PanelForm.AreaH); cv.Flush(); }
                    parts.Add((name, SKImage.FromBitmap(bmpA)));
                }
                img = ComposeCorners(parts, transparent);
            }
            else if (page.Kind == "agents")
            {
                using var bmp = new SKBitmap(new SKImageInfo(Panel.W, Panel.H, SKColorType.Bgra8888, SKAlphaType.Premul));
                using (var cv = new SKCanvas(bmp)) { panel.DrawAgentsInk(cv, page, 1); cv.Flush(); }
                img = SKImage.FromBitmap(bmp);
            }
            else
            {
                panel.Init();
                using var bmp = new SKBitmap(new SKImageInfo(Panel.W, Panel.H, SKColorType.Bgra8888, SKAlphaType.Premul));
                using (var cv = new SKCanvas(bmp)) { panel.DrawInk(cv, 1); cv.Flush(); }
                img = SKImage.FromBitmap(bmp);
            }
            return img;
        }

        // The corner areas of a corners page laid over a neutral stand-in for the wallpaper (previews only), or over
        // nothing when transparent.
        public static SKImage ComposeCorners(IEnumerable<(string corner, SKImage image)> parts, bool transparent = false)
        {
            using var surf = SKSurface.Create(new SKImageInfo(Panel.W, Panel.H, SKColorType.Bgra8888, SKAlphaType.Premul));
            var k = surf.Canvas;
            k.Clear(SKColors.Transparent);
            if (!transparent)
            using (var bg = new SKPaint())
            {
                bg.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(Panel.W, Panel.H),
                    new[] { SKColor.Parse("#1B2A44"), SKColor.Parse("#5A2F5E"), SKColor.Parse("#3A1F3D") }, null, SKShaderTileMode.Clamp);
                k.DrawRect(new SKRect(0, 0, Panel.W, Panel.H), bg);
            }
            foreach (var (corner, image) in parts)
            {
                using (image)
                {
                    float x = corner.EndsWith("left") ? 0 : Panel.W - PanelForm.AreaW, y = corner.StartsWith("top") ? 0 : Panel.H - PanelForm.AreaH;
                    k.DrawImage(image, x, y);
                }
            }
            return surf.Snapshot();
        }
    }
}
