// Agent Panel control: the tray icon, and the watcher that keeps the renderer running.
// Runs in the process of the "display" scheduled task (agentpanel_display.ps1 -Watch), compiled by Add-Type there.
//
// Watch (every 10 s): unless display.off exists in the log folder, start the renderer (pwsh -File
// agentpanel_display.ps1) once the data service answers, and restart it when it exits, waiting longer
// after each failure.
// Status (every 2 s): the icon's dot and tooltip say whether the panel is fine:
//   green   data fresh, service elevated, renderer running
//   amber   renderer starting, or service not elevated (no temperatures)
//   red     no data from the service for 5 s
//   grey    paused (display.off), or switched to the alternate panel program
// Menu: the pages (when the configuration has more than one), pause / resume, restart renderer, restart
// service (UAC), preview snapshot, open logs, switch to the alternate panel program and back (UAC, only
// when one is configured), exit.
// Pages: each page's "hotkey" (e.g. "Ctrl+Alt+2") and "next_page_hotkey" are registered as global
// hotkeys; choosing a page writes its id to page.txt in the log folder, which the renderer watches.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AgentPanelControl
{
    public static class Control
    {
        static string url, scriptsDir, logDir, pauseFile, displayLog, pwsh, configPath, altName, altProcess;
        static NotifyIcon tray;
        static Process renderer;
        static int failures;
        static DateTime nextStart = DateTime.MinValue;
        static readonly HttpClient http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
        static DateTime lastData = DateTime.MinValue;
        static bool lastElevated = true;
        static ToolStripMenuItem pauseItem, switchItem, header;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static Dictionary<string, string> T;

        static readonly Dictionary<string, string> En = new Dictionary<string, string>
        {
            ["tip"] = "Agent Panel: {0}", ["alt"] = "switched to {0}", ["paused"] = "display paused",
            ["nodata"] = "no data: the data service does not answer", ["notelevated"] = "data service not elevated: no temperatures or disks",
            ["starting"] = "renderer starting", ["ok"] = "running",
            ["pause"] = "Pause display", ["resume"] = "Resume display", ["restartRenderer"] = "Restart renderer",
            ["restartService"] = "Restart data service (admin)", ["preview"] = "Preview snapshot", ["logs"] = "Open log folder",
            ["toAlt"] = "Switch to {0} (admin)", ["back"] = "Back to Agent Panel (admin)", ["exit"] = "Exit (starts again at next sign-in)",
            ["pages"] = "Page", ["next"] = "Next page", ["settings"] = "Settings…",
        };
        static readonly Dictionary<string, string> ZhCn = new Dictionary<string, string>
        {
            ["pages"] = "页面", ["next"] = "下一页", ["settings"] = "设置…",
            ["tip"] = "Agent Panel：{0}", ["alt"] = "已切换到 {0}", ["paused"] = "已暂停显示",
            ["nodata"] = "没有数据：数据服务没有响应", ["notelevated"] = "数据服务没有提权：缺温度和磁盘",
            ["starting"] = "渲染器正在启动", ["ok"] = "正常",
            ["pause"] = "暂停显示", ["resume"] = "恢复显示", ["restartRenderer"] = "重启渲染器",
            ["restartService"] = "重启数据服务（需要管理员）", ["preview"] = "预览截图", ["logs"] = "打开日志文件夹",
            ["toAlt"] = "切换到 {0}（需要管理员）", ["back"] = "切回 Agent Panel（需要管理员）", ["exit"] = "退出（关掉面板，下次登录再启动）",
        };

        static void Log(string m)
        {
            try { File.AppendAllText(displayLog, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", Inv) + "  " + m + Environment.NewLine); }
            catch { }
        }

        // ------------------------------------------------------------------ pages and hotkeys
        sealed class PageInfo { public string Id = "", Title = "", Hotkey = ""; }
        static readonly List<PageInfo> pages = new List<PageInfo>();
        static string nextHotkey = "", pageFile;
        static ToolStripMenuItem pagesItem;
        static HotkeyWindow hotkeys;
        // The layouts the renderer can draw; a page of any other layout is left out.
        static readonly HashSet<string> SupportedLayouts = new HashSet<string> { "columns", "corners", "agents" };

        static void LoadPages()
        {
            pages.Clear();
            try
            {
                var opts = new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true };
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(configPath), opts);
                var root = doc.RootElement;
                string S(System.Text.Json.JsonElement e, string n) =>
                    e.TryGetProperty(n, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : "";
                nextHotkey = S(root, "next_page_hotkey");
                if (root.TryGetProperty("pages", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var p in arr.EnumerateArray())
                    {
                        bool enabled = !(p.TryGetProperty("enabled", out var en) && en.ValueKind == System.Text.Json.JsonValueKind.False);
                        var layout = S(p, "layout"); if (layout.Length == 0) layout = "columns";
                        if (enabled && SupportedLayouts.Contains(layout))
                            pages.Add(new PageInfo { Id = S(p, "id"), Title = S(p, "title"), Hotkey = S(p, "hotkey") });
                    }
            }
            catch (Exception ex) { Log("pages not read: " + ex.Message); }
        }

        static string CurrentPage()
        {
            try { var id = File.Exists(pageFile) ? File.ReadAllText(pageFile).Trim() : ""; if (pages.Exists(p => p.Id == id)) return id; } catch { }
            return pages.Count > 0 ? pages[0].Id : "";
        }

        static void SetPage(string id, string how)
        {
            try
            {
                var tmp = pageFile + ".tmp";
                File.WriteAllText(tmp, id);
                File.Move(tmp, pageFile, true);
                Log("page " + id + " (" + how + ")");
            }
            catch (Exception ex) { Log("page not set: " + ex.Message); }
            RefreshPageChecks();
        }

        static void NextPage(string how)
        {
            if (pages.Count == 0) return;
            int i = pages.FindIndex(p => p.Id == CurrentPage());
            SetPage(pages[(i + 1) % pages.Count].Id, how);
        }

        static ToolStripSeparator pagesSep;
        // The "Page" submenu: one item per page (ticked: the one shown), then "Next page". Hidden with one page.
        static void RebuildPagesMenu()
        {
            if (pagesItem == null) return;
            pagesItem.DropDownItems.Clear();
            foreach (var p in pages)
            {
                var id = p.Id;
                pagesItem.DropDownItems.Add(new ToolStripMenuItem(p.Title.Length > 0 ? p.Title : p.Id, null, (s, e) => SetPage(id, "menu"))
                    { Tag = id, ShortcutKeyDisplayString = p.Hotkey });
            }
            pagesItem.DropDownItems.Add(new ToolStripSeparator());
            pagesItem.DropDownItems.Add(new ToolStripMenuItem(T["next"], null, (s, e) => NextPage("menu")) { ShortcutKeyDisplayString = nextHotkey });
            pagesItem.Visible = pages.Count > 1;
            RefreshPageChecks();
        }

        static void RefreshPageChecks()
        {
            if (pagesItem == null) return;
            var cur = CurrentPage();
            foreach (ToolStripItem it in pagesItem.DropDownItems)
                if (it is ToolStripMenuItem m && m.Tag is string id) m.Checked = id == cur;
        }

        // "Ctrl+Alt+2" -> (modifiers, virtual key); false when the text names no key.
        static bool ParseHotkey(string text, out uint mods, out uint vk)
        {
            mods = 0; vk = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            foreach (var raw in text.Split('+'))
            {
                var part = raw.Trim();
                switch (part.ToLowerInvariant())
                {
                    case "ctrl": case "control": mods |= 0x2; continue;
                    case "alt": mods |= 0x1; continue;
                    case "shift": mods |= 0x4; continue;
                    case "win": mods |= 0x8; continue;
                }
                if (part.Length == 1 && char.IsDigit(part[0])) { vk = (uint)part[0]; continue; }
                if (Enum.TryParse<Keys>(part, true, out var k)) { vk = (uint)k; continue; }
                return false;
            }
            return vk != 0;
        }

        // A message-only window that receives WM_HOTKEY for the registered hotkeys.
        sealed class HotkeyWindow : NativeWindow, IDisposable
        {
            [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);
            [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);
            readonly Dictionary<int, Action> actions = new Dictionary<int, Action>();
            public HotkeyWindow() { CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); }   // HWND_MESSAGE
            public bool Add(string text, Action act)
            {
                if (!ParseHotkey(text, out var mods, out var vk)) { Log("hotkey not understood: " + text); return false; }
                int id = actions.Count + 1;
                if (!RegisterHotKey(Handle, id, mods | 0x4000, vk)) { Log("hotkey taken by another program: " + text); return false; }   // MOD_NOREPEAT
                actions[id] = act;
                return true;
            }
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0312 && actions.TryGetValue(m.WParam.ToInt32(), out var act)) { try { act(); } catch (Exception ex) { Log("hotkey failed: " + ex.Message); } }
                base.WndProc(ref m);
            }
            public void Dispose() { foreach (var id in actions.Keys) UnregisterHotKey(Handle, id); DestroyHandle(); }
        }

        static void RegisterPageHotkeys()
        {
            if (pages.Count < 2) return;
            hotkeys = new HotkeyWindow();
            var done = new List<string>();
            foreach (var p in pages)
            {
                var id = p.Id;
                if (p.Hotkey.Length > 0 && hotkeys.Add(p.Hotkey, () => SetPage(id, "hotkey " + p.Hotkey))) done.Add(p.Hotkey);
            }
            if (nextHotkey.Length > 0 && hotkeys.Add(nextHotkey, () => NextPage("hotkey " + nextHotkey))) done.Add(nextHotkey);
            Log("hotkeys registered: " + (done.Count > 0 ? string.Join(", ", done) : "none"));
        }

        static bool Paused => File.Exists(pauseFile);
        static bool HasAlt => !string.IsNullOrEmpty(altName);
        static bool AltRunning => HasAlt && !string.IsNullOrEmpty(altProcess) && Process.GetProcessesByName(altProcess).Length > 0;

        // alternateName / alternateProcess: another panel program the menu can switch to (empty: none).
        public static int Run(string serviceUrl, string scripts, string logs, string pwshPath, string config,
                              string language, string alternateName, string alternateProcess)
        {
            url = serviceUrl.TrimEnd('/');
            scriptsDir = scripts; logDir = logs; pwsh = pwshPath; configPath = config;
            altName = alternateName ?? ""; altProcess = alternateProcess ?? "";
            T = string.Equals(language, "zh-CN", StringComparison.OrdinalIgnoreCase) ? ZhCn : En;
            pauseFile = Path.Combine(logDir, "display.off");
            displayLog = Path.Combine(logDir, "display.log");
            pageFile = Path.Combine(logDir, "page.txt");
            using var mutex = new Mutex(false, @"Local\AgentPanelDisplay", out _);
            if (!mutex.WaitOne(0)) { Log("another display controller is running; exiting"); return 0; }
            int code = 0;
            var t = new Thread(() =>
            {
                try
                {
                    Application.EnableVisualStyles();
                    LoadPages();
                    BuildTray();
                    RegisterPageHotkeys();
                    var watch = new System.Windows.Forms.Timer { Interval = 10000 };
                    watch.Tick += (s, e) => Watch();
                    var status = new System.Windows.Forms.Timer { Interval = 2000 };
                    status.Tick += (s, e) => UpdateStatus();
                    Log("display controller started (tray), config " + configPath);
                    Watch(); UpdateStatus();
                    watch.Start(); status.Start();
                    Application.Run();
                }
                catch (Exception ex) { Log("fatal: " + ex); code = 1; }
                finally { hotkeys?.Dispose(); if (tray != null) { tray.Visible = false; tray.Dispose(); } }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start(); t.Join();
            return code;
        }

        // ------------------------------------------------------------------ watch
        static void Watch()
        {
            try
            {
                if (Paused)
                {
                    if (renderer != null)
                    {
                        if (!renderer.HasExited) { renderer.Kill(); Log("paused: renderer stopped"); }
                        GiveWallpaperBack("paused");
                    }
                    renderer = null;
                    return;
                }
                if (renderer != null && !renderer.HasExited)
                {
                    if (failures > 0 && (DateTime.Now - renderer.StartTime).TotalMinutes > 10) failures = 0;
                    return;
                }
                if (renderer != null)
                {
                    if (renderer.ExitCode == 3) { Log("renderer restarting with the changed configuration"); nextStart = DateTime.MinValue; }
                    else
                    {
                        Log("renderer exited with code " + renderer.ExitCode.ToString(Inv));
                        failures++;
                        nextStart = DateTime.Now.AddSeconds(Math.Min(60, 5 * failures));
                        GiveWallpaperBack("renderer exited");
                    }
                    renderer = null;
                }
                if (DateTime.Now < nextStart || !ServiceAnswers()) return;
                renderer = StartScript("renderer");
                Log("renderer started, pid " + renderer.Id.ToString(Inv));
            }
            catch (Exception ex) { Log("watch error: " + ex.Message); }
        }

        static bool ServiceAnswers()
        {
            try { http.GetStringAsync(url + "/api/state").GetAwaiter().GetResult(); return true; } catch { return false; }
        }

        // agentpanel_display.ps1 in a hidden child process, with this controller's configuration.
        static Process StartScript(string what, params string[] extra)
        {
            var psi = new ProcessStartInfo(pwsh) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                                      "-File", Path.Combine(scriptsDir, "agentpanel_display.ps1"), "-Config", configPath })
                psi.ArgumentList.Add(a);
            foreach (var a in extra) psi.ArgumentList.Add(a);
            return Process.Start(psi);
        }

        static void StopRenderer()
        {
            if (renderer != null && !renderer.HasExited) { try { renderer.Kill(); } catch { } }
            // also a renderer this controller did not start (an older controller's, or one started by hand)
            foreach (var p in Process.GetProcessesByName("pwsh"))
            {
                try
                {
                    var cmd = CommandLineOf(p.Id);
                    if (cmd != null && cmd.Contains("agentpanel_display.ps1") && !cmd.Contains("-Watch") && !cmd.Contains("-Png")
                        && p.Id != Environment.ProcessId) p.Kill();
                }
                catch { }
            }
        }

        static string CommandLineOf(int pid)
        {
            using var s = new System.Management.ManagementObjectSearcher("SELECT CommandLine FROM Win32_Process WHERE ProcessId = " + pid.ToString(Inv));
            foreach (System.Management.ManagementObject o in s.Get()) return o["CommandLine"] as string;
            return null;
        }

        // ------------------------------------------------------------------ status
        // The configuration was saved (settings page, or by hand): read the pages again, rebuild the menu's
        // page list and the hotkeys. The renderer restarts by itself.
        static DateTime configStamp;
        static void CheckConfig()
        {
            DateTime t;
            try { t = File.GetLastWriteTimeUtc(configPath); } catch { return; }
            if (configStamp == default) { configStamp = t; return; }
            if (t == configStamp) return;
            configStamp = t;
            Log("configuration changed: reloading pages and hotkeys");
            LoadPages();
            hotkeys?.Dispose(); hotkeys = null;
            RegisterPageHotkeys();
            RebuildPagesMenu();
            Watch();
        }

        static void UpdateStatus()
        {
            CheckConfig();
            string state; Color color;
            bool alt = Paused && AltRunning;
            if (!Paused)
            {
                try
                {
                    var json = http.GetStringAsync(url + "/api/state").GetAwaiter().GetResult();
                    lastData = DateTime.Now;
                    lastElevated = !json.Contains("\"elevated\":false");
                }
                catch { }
            }
            bool fresh = (DateTime.Now - lastData).TotalSeconds <= 5;
            bool rendering = renderer != null && !renderer.HasExited;
            var grey = Color.FromArgb(140, 144, 166); var red = Color.FromArgb(255, 59, 59);
            var amber = Color.FromArgb(255, 160, 61); var green = Color.FromArgb(74, 222, 128);
            if (alt) { state = string.Format(T["alt"], altName); color = grey; }
            else if (Paused) { state = T["paused"]; color = grey; }
            else if (!fresh) { state = T["nodata"]; color = red; }
            else if (!lastElevated) { state = T["notelevated"]; color = amber; }
            else if (!rendering) { state = T["starting"]; color = amber; }
            else { state = T["ok"]; color = green; }

            SetIcon(color);
            var tip = string.Format(T["tip"], state);
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            header.Text = "Agent Panel — " + state;
            pauseItem.Text = Paused ? T["resume"] : T["pause"];
            pauseItem.Enabled = !alt;
            if (switchItem != null) switchItem.Text = alt ? T["back"] : string.Format(T["toAlt"], altName);
        }

        static Color iconColor = Color.Empty;
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
        static void SetIcon(Color c)
        {
            if (c == iconColor) return;
            iconColor = c;
            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using var body = new SolidBrush(Color.FromArgb(255, 30, 26, 46));
                using var path = new System.Drawing.Drawing2D.GraphicsPath();
                path.AddArc(1, 6, 8, 8, 180, 90); path.AddArc(23, 6, 8, 8, 270, 90);
                path.AddArc(23, 18, 8, 8, 0, 90); path.AddArc(1, 18, 8, 8, 90, 90); path.CloseFigure();
                g.FillPath(body, path);
                using var edge = new Pen(Color.FromArgb(255, 111, 168, 255), 2);
                g.DrawPath(edge, path);
                using var dot = new SolidBrush(c);
                g.FillEllipse(dot, 11, 11, 10, 10);
            }
            var h = bmp.GetHicon();
            var old = tray.Icon;
            tray.Icon = (Icon)Icon.FromHandle(h).Clone();
            DestroyIcon(h);
            old?.Dispose();
        }

        // ------------------------------------------------------------------ menu
        static void BuildTray()
        {
            var menu = new ContextMenuStrip();
            header = new ToolStripMenuItem("Agent Panel") { Enabled = false };
            menu.Items.Add(header);
            menu.Items.Add(new ToolStripSeparator());
            pagesItem = new ToolStripMenuItem(T["pages"]);
            pagesItem.DropDownOpening += (s, e) => RefreshPageChecks();
            pagesSep = new ToolStripSeparator();
            menu.Items.Add(pagesItem);
            menu.Items.Add(new ToolStripMenuItem(T["settings"], null, (s, e) => Open(url + "/settings")));
            menu.Items.Add(pagesSep);
            RebuildPagesMenu();
            pauseItem = new ToolStripMenuItem(T["pause"], null, (s, e) => TogglePause());
            menu.Items.Add(pauseItem);
            menu.Items.Add(new ToolStripMenuItem(T["restartRenderer"], null, (s, e) => RestartRenderer()));
            menu.Items.Add(new ToolStripMenuItem(T["restartService"], null, (s, e) => Elevated("restart_service.ps1")));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(T["preview"], null, (s, e) => Preview()));
            menu.Items.Add(new ToolStripMenuItem(T["logs"], null, (s, e) => Open(logDir)));
            if (HasAlt)
            {
                menu.Items.Add(new ToolStripSeparator());
                switchItem = new ToolStripMenuItem(string.Format(T["toAlt"], altName), null, (s, e) => Switch());
                menu.Items.Add(switchItem);
            }
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(T["exit"], null, (s, e) => Exit()));
            tray = new NotifyIcon { ContextMenuStrip = menu, Text = "Agent Panel", Visible = true };
            SetIcon(Color.FromArgb(255, 160, 61));
            tray.DoubleClick += (s, e) => Preview();
        }

        static void TogglePause()
        {
            try
            {
                if (Paused) { File.Delete(pauseFile); nextStart = DateTime.MinValue; failures = 0; Log("resumed from the tray"); }
                else { File.WriteAllText(pauseFile, ""); Log("paused from the tray"); }
                Watch(); UpdateStatus();
            }
            catch (Exception ex) { Log("pause toggle failed: " + ex.Message); }
        }

        static void RestartRenderer()
        {
            Log("renderer restart from the tray");
            StopRenderer();
            renderer = null; failures = 0; nextStart = DateTime.MinValue;
            Watch();
        }

        // The running renderer saves its current frame when asked (preview.request); with no renderer
        // running, a one-off render from the service is made instead. Then the PNG is opened.
        static void Preview()
        {
            var png = Path.Combine(logDir, "preview.png");
            var asked = DateTime.UtcNow;
            bool live = renderer != null && !renderer.HasExited;
            Task.Run(() =>
            {
                try
                {
                    if (live) File.WriteAllText(Path.Combine(logDir, "preview.request"), "");
                    else StartScript("preview", "-Png", png, "-Polls", "1").WaitForExit(30000);
                }
                catch (Exception ex) { Log("preview failed: " + ex.Message); return; }
                for (int i = 0; i < 50; i++)
                {
                    if (File.Exists(png) && File.GetLastWriteTimeUtc(png) >= asked.AddSeconds(-1)) { Open(png); return; }
                    Thread.Sleep(100);
                }
                Log("preview: no snapshot after 5 s");
            });
        }

        static void Switch()
        {
            bool back = Paused && AltRunning;
            if (!back)
            {
                // pause first (no elevation needed), so the watcher does not restart the renderer meanwhile;
                // if the UAC prompt is declined, the panel simply stays paused
                try { File.WriteAllText(pauseFile, ""); } catch { }
                StopRenderer();
            }
            Elevated("switch_panel.ps1", "-To", back ? "AgentPanel" : "Alternate");
        }

        // Run one of the elevated helper scripts; Windows asks for consent (UAC).
        static void Elevated(string script, params string[] extra)
        {
            try
            {
                var args = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + Path.Combine(scriptsDir, script) + "\"" +
                           " -Config \"" + configPath + "\"" + (extra.Length > 0 ? " " + string.Join(" ", extra) : "");
                Process.Start(new ProcessStartInfo(pwsh, args) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
                Log("ran elevated: " + script + " " + string.Join(" ", extra));
            }
            catch (Exception ex) { Log("elevated " + script + " not run: " + ex.Message); }   // UAC declined
        }

        static void Open(string target)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch (Exception ex) { Log("open failed: " + ex.Message); }
        }

        static void Exit()
        {
            Log("exit from the tray");
            StopRenderer();
            GiveWallpaperBack("exit");
            Application.ExitThread();
        }

        // The renderer closes Wallpaper Engine's wallpaper on the bar screen while a full-screen page covers it
        // (config "wallpaper_engine"). When the renderer is stopped (pause, switch to the alternate panel, exit)
        // or dies, it cannot open it again itself, so the controller does: the screen is never left without one.
        static void GiveWallpaperBack(string why)
        {
            try
            {
                var opts = new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true };
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(configPath), opts);
                if (!doc.RootElement.TryGetProperty("wallpaper_engine", out var we) || we.ValueKind != System.Text.Json.JsonValueKind.Object) return;
                string Str(string n) => we.TryGetProperty(n, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : "";
                string exe = Str("exe"), playlist = Str("playlist"), file = Str("file");
                int monitor = we.TryGetProperty("monitor", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.Number ? m.GetInt32() : -1;
                string target = playlist.Length > 0 ? playlist : file;
                if (exe.Length == 0 || monitor < 0 || target.Length == 0) return;
                foreach (char c in target) if (c < 32 || c >= 127) return;   // the renderer does not use such a name either
                int running = 0;
                foreach (var name in new[] { "wallpaper64", "wallpaper32" })
                    foreach (var p in Process.GetProcessesByName(name)) { running++; p.Dispose(); }
                if (running == 0) return;   // a -control command would start Wallpaper Engine
                var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in playlist.Length > 0
                         ? new[] { "-control", "openPlaylist", "-playlist", playlist, "-monitor", monitor.ToString(Inv) }
                         : new[] { "-control", "openWallpaper", "-file", file, "-monitor", monitor.ToString(Inv) })
                    psi.ArgumentList.Add(a);
                Process.Start(psi)?.Dispose();
                Log($"wallpaper engine: wallpaper given back on monitor {monitor} ({why})");
            }
            catch (Exception ex) { Log("wallpaper engine: wallpaper not given back: " + ex.Message); }
        }
    }
}
