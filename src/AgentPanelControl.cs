// Agent Panel control: the tray icon, and the watcher that keeps the renderer running.
// Runs in the process of the "display" scheduled task (agentpanel_display.ps1 -Watch), compiled by Add-Type there.
//
// Watch (every 10 s): unless display.off exists in the log folder, start the renderer (pwsh -File
// agentpanel_display.ps1) once the data service answers, and restart it when it exits, waiting longer
// after each failure.
// Status (every 2 s): the icon's dot, its tooltip and the menu's first line say whether the panel is fine:
//   green   data fresh, service elevated, renderer running
//   amber   renderer starting, or service not elevated (no temperatures)
//   red     no data from the service for 5 s
//   grey    paused (display.off)
// Left click: enabled pages, configured desktop cards, pause/resume and settings.
// Right click: the status line, settings, pages, display modes,
// Pause / Resume; Troubleshoot (restart the panel, restart the data service with UAC, save the current
// frame, open the log folder); Quit.
// Settings: a window of its own (agentpanel_display.ps1 -Settings, WebView2) when the WebView2 DLLs are in
// paths.webview2, else the default browser.
// Pages: each page's "hotkey" (e.g. "Ctrl+Alt+2") and "next_page_hotkey" are registered as global
// hotkeys; choosing a page writes its id to page.txt in the log folder, which the renderer watches.
// Desktop mode: "Show on desktop" and desktop.hotkey create or remove desktop.off there, likewise.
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
        static string url, scriptsDir, logDir, pauseFile, displayLog, pwsh, configPath, webview2Dir;
        static NotifyIcon tray;
        static ContextMenuStrip quickMenu;
        static Process renderer;
        static int failures;
        static DateTime nextStart = DateTime.MinValue;
        static readonly HttpClient http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
        static long lastData = -1;      // when the state last was a new one (ticks): see Feed.Age in the renderer
        static string lastStamp = "";
        static bool lastElevated = true;
        static ToolStripMenuItem pauseItem;
        static ToolStripLabel header;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static Dictionary<string, string> T;

        static readonly Dictionary<string, string> En = new Dictionary<string, string>
        {
            ["tip"] = "Agent Panel: {0}", ["paused"] = "Paused",
            ["nodata"] = "No data: the data service does not answer, or a sensor hangs", ["notelevated"] = "Data service not elevated: no temperatures",
            ["starting"] = "Starting…", ["ok"] = "Running",
            ["settings"] = "Open settings", ["pages"] = "Page", ["next"] = "Next page",
            ["modes"] = "Display mode", ["modePanel"] = "Full-screen panel", ["modeDesk"] = "Desktop cards", ["modePhone"] = "Other devices",
            ["screen"] = "Screen {0}", ["primary"] = "main", ["off"] = "Off", ["hidden"] = "hidden by hotkey", ["phone"] = "Phone or tablet…",
            ["pause"] = "Pause display", ["resume"] = "Resume display",
            ["trouble"] = "Troubleshoot", ["restartRenderer"] = "Restart the panel", ["restartService"] = "Restart the data service (admin)",
            ["preview"] = "Save the current frame", ["logs"] = "Open the log folder", ["exit"] = "Quit Agent Panel",
        };
        static readonly Dictionary<string, string> ZhCn = new Dictionary<string, string>
        {
            ["tip"] = "Agent Panel：{0}", ["paused"] = "已暂停",
            ["nodata"] = "没有数据：数据服务没有响应，或有传感器卡住", ["notelevated"] = "数据服务没有提权：缺温度数据",
            ["starting"] = "正在启动…", ["ok"] = "运行正常",
            ["settings"] = "打开设置", ["pages"] = "页面", ["next"] = "下一页",
            ["modes"] = "显示方式", ["modePanel"] = "全屏面板", ["modeDesk"] = "桌面卡片", ["modePhone"] = "其他设备",
            ["screen"] = "屏幕 {0}", ["primary"] = "主屏", ["off"] = "不显示", ["hidden"] = "已用快捷键隐藏", ["phone"] = "手机 / 平板…",
            ["pause"] = "暂停显示", ["resume"] = "恢复显示",
            ["trouble"] = "故障排除", ["restartRenderer"] = "重新启动面板", ["restartService"] = "重新启动数据服务（需要管理员）",
            ["preview"] = "保存当前画面", ["logs"] = "打开日志文件夹", ["exit"] = "退出 Agent Panel",
        };

        static void Log(string m)
        {
            try { File.AppendAllText(displayLog, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", Inv) + "  " + m + Environment.NewLine); }
            catch { }
        }

        // ------------------------------------------------------------------ pages and hotkeys
        sealed class PageInfo { public string Id = "", Title = "", Hotkey = ""; }
        static readonly List<PageInfo> pages = new List<PageInfo>();
        static string nextHotkey = "", pageFile, configLanguage = "";
        static ToolStripMenuItem pagesItem;
        static HotkeyWindow hotkeys;
        // Desktop cards ("desktop" in the configuration): shown unless desktop.off exists in the log folder, which
        // the configured hotkey creates and removes for a moment's peace; the renderer watches it. Which screen,
        // or none, is chosen in "Display mode".
        static bool desktopEnabled;
        static string desktopHotkey = "", desktopOff;
        static bool DesktopShown => !File.Exists(desktopOff);
        static void ToggleDesktop(string how)
        {
            try
            {
                if (DesktopShown) File.WriteAllText(desktopOff, ""); else File.Delete(desktopOff);
                Log("desktop " + (DesktopShown ? "shown" : "hidden") + " (" + how + ")");
            }
            catch (Exception ex) { Log("desktop toggle failed: " + ex.Message); }
        }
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
                configLanguage = S(root, "language");
                desktopEnabled = false; desktopHotkey = "";
                if (root.TryGetProperty("desktop", out var dk) && dk.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    desktopEnabled = dk.TryGetProperty("enabled", out var de) && de.ValueKind == System.Text.Json.JsonValueKind.True;
                    desktopHotkey = S(dk, "hotkey");
                }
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
            Modern.Apply(pagesItem.DropDown);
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
            bool desk = desktopEnabled && desktopHotkey.Length > 0;
            if (pages.Count < 2 && !desk) return;
            hotkeys = new HotkeyWindow();
            var done = new List<string>();
            if (pages.Count >= 2)
            {
                foreach (var p in pages)
                {
                    var id = p.Id;
                    if (p.Hotkey.Length > 0 && hotkeys.Add(p.Hotkey, () => SetPage(id, "hotkey " + p.Hotkey))) done.Add(p.Hotkey);
                }
                if (nextHotkey.Length > 0 && hotkeys.Add(nextHotkey, () => NextPage("hotkey " + nextHotkey))) done.Add(nextHotkey);
            }
            if (desk && hotkeys.Add(desktopHotkey, () => ToggleDesktop("hotkey " + desktopHotkey))) done.Add(desktopHotkey);
            Log("hotkeys registered: " + (done.Count > 0 ? string.Join(", ", done) : "none"));
        }

        static bool Paused => File.Exists(pauseFile);

        // webview2: the folder with the WebView2 DLLs (paths.webview2), for the settings window.
        public static int Run(string serviceUrl, string scripts, string logs, string pwshPath, string config,
                              string language, string webview2)
        {
            url = serviceUrl.TrimEnd('/');
            scriptsDir = scripts; logDir = logs; pwsh = pwshPath; configPath = config; webview2Dir = webview2 ?? "";
            T = Words(language);
            pauseFile = Path.Combine(logDir, "display.off");
            displayLog = Path.Combine(logDir, "display.log");
            pageFile = Path.Combine(logDir, "page.txt");
            desktopOff = Path.Combine(logDir, "desktop.off");
            using var mutex = new Mutex(false, @"Local\AgentPanelDisplay", out _);
            if (!mutex.WaitOne(0)) { Log("another display controller is running; exiting"); return 0; }
            int code = 0;
            var t = new Thread(() =>
            {
                try
                {
                    // per-monitor DPI: screen sizes in the Display mode menu are real pixels, and the menu is sharp
                    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                    Application.EnableVisualStyles();
                    LoadPages();
                    BuildTray();
                    RegisterPageHotkeys();
                    var watch = new System.Windows.Forms.Timer { Interval = 10000 };
                    watch.Tick += (s, e) => Watch();
                    var status = new System.Windows.Forms.Timer { Interval = 2000 };
                    status.Tick += (s, e) => UpdateStatus();
                    Log("display controller started (tray), config " + configPath);
                    StopRenderer();   // one a previous controller left running (it was ended, or crashed)
                    Watch(); UpdateStatus();
                    watch.Start(); status.Start();
                    Application.Run();
                }
                catch (Exception ex) { Log("fatal: " + ex); code = 1; }
                finally { hotkeys?.Dispose(); quickMenu?.Dispose(); if (tray != null) { tray.Visible = false; tray.Dispose(); } }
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
            // also a renderer this controller did not start (an older controller's, or one started by hand);
            // one WMI query for all of them (one per process took 45 s on a machine with many pwsh processes)
            try
            {
                using var s = new System.Management.ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'pwsh.exe'");
                foreach (System.Management.ManagementObject o in s.Get())
                {
                    var cmd = o["CommandLine"] as string;
                    int pid = Convert.ToInt32(o["ProcessId"], Inv);
                    if (cmd != null && cmd.Contains("agentpanel_display.ps1") && !cmd.Contains("-Watch") && !cmd.Contains("-Png")
                        && !cmd.Contains("-Settings") && pid != Environment.ProcessId)
                        try { Process.GetProcessById(pid).Kill(); } catch { }
                }
            }
            catch (Exception ex) { Log("stray renderer check failed: " + ex.Message); }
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
            var words = Words(configLanguage);
            if (words != T)
            {
                // another language: the whole menu again, in it
                T = words;
                var old = tray.ContextMenuStrip;
                tray.ContextMenuStrip = BuildMenu();
                old?.Dispose();
                Log("menu language: " + (T == ZhCn ? "zh-CN" : "en"));
            }
            else RebuildPagesMenu();
            quickMenu?.Close();
            if (quickMenu != null) FillQuickMenu(quickMenu);
            Watch();
        }

        static void UpdateStatus()
        {
            CheckConfig();
            string state; Color color;
            if (!Paused)
            {
                try
                {
                    var json = http.GetStringAsync(url + "/api/state").GetAwaiter().GetResult();
                    var stamp = System.Text.RegularExpressions.Regex.Match(json, "\"t\":(\\d+)").Value;
                    if (stamp != lastStamp) { lastStamp = stamp; lastData = Environment.TickCount64; }
                    lastElevated = !json.Contains("\"elevated\":false");
                }
                catch { }
            }
            bool fresh = lastData >= 0 && Environment.TickCount64 - lastData <= 5000;
            bool rendering = renderer != null && !renderer.HasExited;
            var grey = Color.FromArgb(140, 144, 166); var red = Color.FromArgb(255, 59, 59);
            var amber = Color.FromArgb(255, 160, 61); var green = Color.FromArgb(74, 222, 128);
            if (Paused) { state = T["paused"]; color = grey; }
            else if (!fresh) { state = T["nodata"]; color = red; }
            else if (!lastElevated) { state = T["notelevated"]; color = amber; }
            else if (!rendering) { state = T["starting"]; color = amber; }
            else { state = T["ok"]; color = green; }

            SetIcon(color);
            var tip = string.Format(T["tip"], state);
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            header.Text = state;
            header.Image = Dot(color);
            pauseItem.Text = Paused ? T["resume"] : T["pause"];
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
        static readonly Dictionary<int, Bitmap> dots = new Dictionary<int, Bitmap>();
        static Bitmap Dot(Color c)
        {
            if (dots.TryGetValue(c.ToArgb(), out var b)) return b;
            b = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var br = new SolidBrush(c);
                g.FillEllipse(br, 4, 4, 8, 8);
            }
            return dots[c.ToArgb()] = b;
        }

        static void BuildTray()
        {
            tray = new NotifyIcon { ContextMenuStrip = BuildMenu(), Text = "Agent Panel", Visible = true };
            SetIcon(Color.FromArgb(255, 160, 61));
            quickMenu = new ContextMenuStrip { ShowImageMargin = true };
            FillQuickMenu(quickMenu);
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowQuickMenu(); };
        }

        static void FillQuickMenu(ContextMenuStrip menu)
        {
            while (menu.Items.Count > 0) menu.Items[0].Dispose();
            foreach (var p in pages)
            {
                var id = p.Id;
                var name = (p.Title.Length > 0 ? p.Title : id).Replace("&", "&&");
                menu.Items.Add(new ToolStripMenuItem(name, null, (s, e) =>
                {
                    SetPage(id, "quick menu");
                    if (Paused) TogglePause();
                }) { Tag = p, ShortcutKeyDisplayString = p.Hotkey });
            }
            if (pages.Count > 0) menu.Items.Add(new ToolStripSeparator());
            if (desktopEnabled)
                menu.Items.Add(new ToolStripMenuItem(T["modeDesk"], null, (s, e) => ToggleDesktop("quick menu"))
                    { Tag = "desktop", ShortcutKeyDisplayString = desktopHotkey });
            menu.Items.Add(new ToolStripMenuItem(T["pause"], null, (s, e) => TogglePause()) { Tag = "pause" });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(T["settings"], null, (s, e) => OpenSettings()));
            Modern.Apply(menu);
        }

        static void RefreshQuickMenu(ContextMenuStrip menu)
        {
            var current = CurrentPage();
            bool paused = Paused;
            foreach (ToolStripItem item in menu.Items)
            {
                if (item is not ToolStripMenuItem m) continue;
                if (m.Tag is PageInfo p) m.Checked = !paused && p.Id == current;
                else if (m.Tag as string == "desktop") { m.Checked = !paused && DesktopShown; m.Enabled = !paused; }
                else if (m.Tag as string == "pause") m.Text = paused ? T["resume"] : T["pause"];
            }
        }

        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
        static void ShowQuickMenu()
        {
            if (quickMenu.Visible) { quickMenu.Close(); return; }
            RefreshQuickMenu(quickMenu);
            var point = Cursor.Position;
            var area = Screen.FromPoint(point).WorkingArea;
            quickMenu.Show(point, point.Y > area.Top + area.Height / 2
                ? ToolStripDropDownDirection.AboveLeft : ToolStripDropDownDirection.BelowLeft);
            // Let a click outside the popup dismiss it even when the app has no main window.
            if (quickMenu.Visible) SetForegroundWindow(quickMenu.Handle);
        }

        // The menu, in the language of T; built again when the configuration's language changes.
        static ContextMenuStrip BuildMenu()
        {
            var menu = new ContextMenuStrip { ShowImageMargin = true };
            // status: what the icon's dot means, in words
            header = new ToolStripLabel(T["starting"]) { ImageAlign = ContentAlignment.MiddleLeft, TextImageRelation = TextImageRelation.ImageBeforeText };
            menu.Items.Add(header);
            menu.Items.Add(new ToolStripSeparator());
            // the everyday items
            var settings = new ToolStripMenuItem(T["settings"], null, (s, e) => OpenSettings());
            settings.Font = new Font(Modern.MenuFont, FontStyle.Bold);
            menu.Items.Add(settings);
            pagesItem = new ToolStripMenuItem(T["pages"]);
            pagesItem.DropDownOpening += (s, e) => RefreshPageChecks();
            menu.Items.Add(pagesItem);
            RebuildPagesMenu();
            var modes = new ToolStripMenuItem(T["modes"]);
            modes.DropDownItems.Add(new ToolStripLabel("…"));   // so the arrow shows; filled when it opens
            modes.DropDownOpening += (s, e) => BuildModesMenu(modes);
            menu.Items.Add(modes);
            pauseItem = new ToolStripMenuItem(T["pause"], null, (s, e) => TogglePause());
            menu.Items.Add(pauseItem);
            menu.Items.Add(new ToolStripSeparator());
            // what is wanted only when something is wrong
            var trouble = new ToolStripMenuItem(T["trouble"]);
            trouble.DropDownItems.Add(new ToolStripMenuItem(T["restartRenderer"], null, (s, e) => RestartRenderer()));
            trouble.DropDownItems.Add(new ToolStripMenuItem(T["restartService"], null, (s, e) => Elevated("restart_service.ps1")));
            trouble.DropDownItems.Add(new ToolStripSeparator());
            trouble.DropDownItems.Add(new ToolStripMenuItem(T["preview"], null, (s, e) => Preview()));
            trouble.DropDownItems.Add(new ToolStripMenuItem(T["logs"], null, (s, e) => Open(logDir)));
            menu.Items.Add(trouble);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(T["exit"], null, (s, e) => Exit()));
            Modern.Apply(menu);
            return menu;
        }

        // "language": "zh-CN", "en", or "auto" / none: Chinese when Windows' display language is Chinese.
        static Dictionary<string, string> Words(string language)
        {
            bool zh = string.IsNullOrEmpty(language) || language.Equals("auto", StringComparison.OrdinalIgnoreCase)
                ? CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                : language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            return zh ? ZhCn : En;
        }

        // The settings in a window of their own (a separate process, so WebView2's memory is given back when it
        // closes; it brings an open window to the front instead of opening a second); without the WebView2
        // DLLs, in the default browser.
        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);
        // section: a tab of the settings page to open at ("phone", "desktop"), or "" for the first page.
        static void OpenSettings(string section = "")
        {
            bool webview = webview2Dir.Length > 0 && File.Exists(Path.Combine(webview2Dir, "Microsoft.Web.WebView2.WinForms.dll"));
            if (!webview) { Open(url + "/settings" + (section.Length > 0 ? "#" + section : "")); return; }
            AllowSetForegroundWindow(-1);   // ASFW_ANY: the new window (or the open one it brings up) may take the foreground
            try { StartScript("settings", "-Settings", "-Section", section.Length > 0 ? section : "-"); Log("settings window opened " + section); }
            catch (Exception ex) { Log("settings window failed, opening the browser: " + ex.Message); Open(url + "/settings"); }
        }

        // ------------------------------------------------------------------ display mode
        // Where the panel shows, chosen in "Display mode": the full-screen panel on one screen (or none), the
        // desktop cards on one screen (or none), and phones and tablets (the settings window's phone tab, which
        // turns the phone page on and shows a QR code). Each choice is saved in the configuration
        // ("panel.screen", "desktop.enabled" / "desktop.screen"); the renderer restarts with it within seconds.
        static System.Text.Json.Nodes.JsonObject ReadConfigNode()
        {
            var docOpts = new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true };
            return System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(configPath), new System.Text.Json.Nodes.JsonNodeOptions(), docOpts).AsObject();
        }

        static void WriteConfigNode(System.Text.Json.Nodes.JsonObject root, string what)
        {
            try
            {
                File.Copy(configPath, configPath + ".bak", true);
                var tmp = configPath + ".tmp";
                File.WriteAllText(tmp, root.ToJsonString(new System.Text.Json.JsonSerializerOptions
                    { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                File.Move(tmp, configPath, true);
                Log("display mode: " + what);
            }
            catch (Exception ex) { Log("display mode not saved: " + ex.Message); }
        }

        static System.Text.Json.Nodes.JsonObject Section(System.Text.Json.Nodes.JsonObject root, string name)
        {
            if (root[name] is System.Text.Json.Nodes.JsonObject o) return o;
            o = new System.Text.Json.Nodes.JsonObject(); root[name] = o; return o;
        }

        static string Str(System.Text.Json.Nodes.JsonNode n, string dflt) =>
            n is System.Text.Json.Nodes.JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.TryGetValue<int>(out var i) ? i.ToString(Inv) : dflt) : dflt;

        // The 1-based number of the screen a setting names ("primary", "auto", a number, a device name), or 0.
        static int ScreenNumber(string s, bool autoIsBar)
        {
            var all = Screen.AllScreens;
            if (s.Equals("off", StringComparison.OrdinalIgnoreCase)) return 0;
            if (int.TryParse(s, NumberStyles.Integer, Inv, out var n)) return n >= 1 && n <= all.Length ? n : 0;
            for (int i = 0; i < all.Length; i++)
            {
                var sc = all[i];
                if (s.Equals(sc.DeviceName, StringComparison.OrdinalIgnoreCase)) return i + 1;
                if (!autoIsBar && (s.Length == 0 || s.Equals("primary", StringComparison.OrdinalIgnoreCase)) && sc.Primary) return i + 1;
                if (autoIsBar && (s.Length == 0 || s.Equals("auto", StringComparison.OrdinalIgnoreCase)) && sc.Bounds.Width == 1920 && sc.Bounds.Height == 480) return i + 1;
            }
            return 0;
        }

        static string ScreenLabel(int n, Screen s) =>
            string.Format(T["screen"], n) + " · " + s.Bounds.Width.ToString(Inv) + "×" + s.Bounds.Height.ToString(Inv) + (s.Primary ? " · " + T["primary"] : "");

        static void BuildModesMenu(ToolStripMenuItem modes)
        {
            var dd = modes.DropDownItems;
            dd.Clear();
            System.Text.Json.Nodes.JsonObject root;
            try { root = ReadConfigNode(); } catch (Exception ex) { Log("display mode: configuration not read: " + ex.Message); return; }
            var all = Screen.AllScreens;
            var panel = root["panel"] as System.Text.Json.Nodes.JsonObject;
            int panelOn = ScreenNumber(Str(panel?["screen"], "auto"), true);
            var desk = root["desktop"] as System.Text.Json.Nodes.JsonObject;
            bool deskEnabled = desk?["enabled"] is System.Text.Json.Nodes.JsonValue de && de.TryGetValue<bool>(out var b) && b;
            int deskOn = deskEnabled ? ScreenNumber(Str(desk?["screen"], "primary"), false) : 0;
            var remote = root["remote"] as System.Text.Json.Nodes.JsonObject;
            bool phoneOn = remote?["enabled"] is System.Text.Json.Nodes.JsonValue re && re.TryGetValue<bool>(out var rb) && rb;

            // the full-screen panel
            dd.Add(new ToolStripLabel(T["modePanel"]));
            for (int i = 0; i < all.Length; i++)
            {
                int n = i + 1;
                dd.Add(new ToolStripMenuItem(ScreenLabel(n, all[i]), null, (s, e) =>
                {
                    var r = ReadConfigNode(); Section(r, "panel")["screen"] = n; WriteConfigNode(r, "panel on screen " + n);
                    if (Paused) TogglePause();
                }) { Checked = panelOn == n });
            }
            dd.Add(new ToolStripMenuItem(T["off"], null, (s, e) => { var r = ReadConfigNode(); Section(r, "panel")["screen"] = "off"; WriteConfigNode(r, "panel off"); })
                { Checked = panelOn == 0 });
            dd.Add(new ToolStripSeparator());
            // the desktop cards
            dd.Add(new ToolStripLabel(T["modeDesk"] + (deskEnabled && !DesktopShown ? "  · " + T["hidden"] : "")));
            for (int i = 0; i < all.Length; i++)
            {
                int n = i + 1;
                dd.Add(new ToolStripMenuItem(ScreenLabel(n, all[i]), null, (s, e) =>
                {
                    var r = ReadConfigNode(); var d = Section(r, "desktop"); d["enabled"] = true; d["screen"] = n;
                    try { File.Delete(desktopOff); } catch { }
                    WriteConfigNode(r, "desktop cards on screen " + n);
                    if (Paused) TogglePause();
                }) { Checked = deskOn == n, ShortcutKeyDisplayString = deskOn == n ? desktopHotkey : null });
            }
            dd.Add(new ToolStripMenuItem(T["off"], null, (s, e) => { var r = ReadConfigNode(); Section(r, "desktop")["enabled"] = false; WriteConfigNode(r, "desktop cards off"); })
                { Checked = deskOn == 0 });
            dd.Add(new ToolStripSeparator());
            // phones and tablets
            dd.Add(new ToolStripLabel(T["modePhone"]));
            dd.Add(new ToolStripMenuItem(T["phone"], null, (s, e) => OpenSettings("phone")) { Checked = phoneOn });
            Modern.Apply(modes.DropDown);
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
        // (config "wallpaper_engine"). When the renderer is stopped (pause, exit)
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

    // ---------------------------------------------------------------------- menu look
    // The tray menu drawn the way Windows 11's own menus look: rounded corners (DWM), a dark or light surface
    // following the system's app theme, roomy rows, a rounded highlight, no grey image column, dimmed shortcuts.
    static class Modern
    {
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

        internal sealed class Palette { public Color Bg, Hover, Fg, Dim, Line, Accent; }
        static readonly bool dark = IsDark();
        internal static readonly Palette P = dark
            ? new Palette { Bg = Color.FromArgb(44, 44, 44), Hover = Color.FromArgb(61, 61, 61), Fg = Color.FromArgb(255, 255, 255),
                            Dim = Color.FromArgb(157, 157, 157), Line = Color.FromArgb(64, 64, 64), Accent = Color.FromArgb(242, 169, 59) }
            : new Palette { Bg = Color.FromArgb(249, 249, 249), Hover = Color.FromArgb(234, 234, 234), Fg = Color.FromArgb(26, 26, 26),
                            Dim = Color.FromArgb(110, 110, 110), Line = Color.FromArgb(229, 229, 229), Accent = Color.FromArgb(196, 122, 16) };
        internal static readonly Font MenuFont = new Font("Segoe UI", 9.5f);
        static readonly Renderer renderer = new Renderer();
        static readonly HashSet<ToolStripDropDown> styled = new HashSet<ToolStripDropDown>();

        static bool IsDark()
        {
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
            }
            catch { return true; }
        }

        // Style a menu or submenu and everything under it; safe to call again after items change.
        internal static void Apply(ToolStripDropDown dd)
        {
            dd.Renderer = renderer;
            dd.Font = MenuFont;
            dd.Padding = new Padding(0, 4, 0, 4);
            if (dd is ToolStripDropDownMenu m) m.ShowImageMargin = true;
            if (styled.Add(dd))
                dd.Opened += (s, e) => { int round = 2; DwmSetWindowAttribute(dd.Handle, 33, ref round, 4); };   // DWMWA_WINDOW_CORNER_PREFERENCE: round
            foreach (ToolStripItem it in dd.Items)
            {
                if (it is ToolStripSeparator) continue;
                it.Padding = new Padding(2, 5, 8, 5);
                if (it is ToolStripMenuItem mi && mi.HasDropDownItems) Apply(mi.DropDown);
            }
        }

        sealed class Renderer : ToolStripProfessionalRenderer
        {
            public Renderer() : base(new Colors()) { RoundedEdges = false; }

            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
            { using var b = new SolidBrush(P.Bg); e.Graphics.FillRectangle(b, e.AffectedBounds); }
            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { }   // Windows draws the rounded border
            protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                if (!e.Item.Selected || !e.Item.Enabled) return;
                var g = e.Graphics;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                var r = new RectangleF(4.5f, 1.5f, e.Item.Width - 9, e.Item.Height - 3);
                using var path = new System.Drawing.Drawing2D.GraphicsPath();
                float d = 8;
                path.AddArc(r.X, r.Y, d, d, 180, 90); path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); path.AddArc(r.X, r.Bottom - d, d, d, 90, 90); path.CloseFigure();
                using var b = new SolidBrush(P.Hover);
                g.FillPath(b, path);
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                bool shortcut = e.Item is ToolStripMenuItem mi && mi.ShortcutKeyDisplayString != null && e.Text == mi.ShortcutKeyDisplayString;
                e.TextColor = !e.Item.Enabled || shortcut || e.Item is ToolStripLabel ? P.Dim : P.Fg;
                base.OnRenderItemText(e);
            }

            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
            {
                int y = e.Item.Height / 2;
                using var pen = new Pen(P.Line);
                e.Graphics.DrawLine(pen, 12, y, e.Item.Width - 12, y);
            }

            protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) { e.ArrowColor = P.Dim; base.OnRenderArrow(e); }

            // a plain check mark in the accent colour, no box
            protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                var r = e.ImageRectangle;
                float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f;
                using var pen = new Pen(P.Accent, 1.8f) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round };
                g.DrawLines(pen, new[] { new PointF(cx - 5, cy), new PointF(cx - 1.5f, cy + 3.5f), new PointF(cx + 5, cy - 4) });
            }
        }

        sealed class Colors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground => P.Bg;
            public override Color ImageMarginGradientBegin => P.Bg;
            public override Color ImageMarginGradientMiddle => P.Bg;
            public override Color ImageMarginGradientEnd => P.Bg;
            public override Color MenuItemSelected => P.Hover;
            public override Color MenuItemBorder => P.Hover;
            public override Color MenuBorder => P.Line;
            public override Color SeparatorDark => P.Line;
            public override Color SeparatorLight => P.Line;
        }
    }
}
