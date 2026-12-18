// Agent Panel settings window: the settings page the data service serves (/settings), in a window of its own
// drawn by WebView2 (the Edge engine Windows 11 ships). Run by agentpanel_display.ps1 -Settings, which the tray
// menu's "Open settings" starts as a separate process: closing the window gives its memory back.
//
// One window at a time: a second start brings the open one to the front and exits. The window has a dark title
// bar to match the page, the tray's icon, and comes back at the size and place it was closed at
// (settings_window.json in the log folder). WebView2 keeps its profile in <log folder>\webview2. While the data
// service does not answer, a short notice is shown and the page is tried again every 3 s.
using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AgentPanelSettings
{
    public static class Window
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SetCurrentProcessExplicitAppUserModelID(string id);

        static string logPath;
        internal static void Log(string m)
        {
            try { File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  settings: " + m + Environment.NewLine); }
            catch { }
        }

        [StructLayout(LayoutKind.Sequential)] struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, ref COPYDATASTRUCT l);
        internal const int WM_COPYDATA = 0x004A;

        // section: a tab of the page to open at ("phone", "desktop"), or "".
        public static int Run(string url, string webview2Dir, string dataDir, string logDir, string language, string section)
        {
            logPath = Path.Combine(logDir, "display.log");
            // "zh-CN", "en", or "auto" / none: Chinese when Windows' display language is Chinese
            bool zh = string.IsNullOrEmpty(language) || language.Equals("auto", StringComparison.OrdinalIgnoreCase)
                ? System.Globalization.CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                : language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            const string TitleZh = "Agent Panel 设置", TitleEn = "Agent Panel Settings";
            string title = zh ? TitleZh : TitleEn;
            using var mutex = new Mutex(false, @"Local\AgentPanelSettings", out _);
            if (!mutex.WaitOne(0))
            {
                // the open window may still carry the other language's title, from before a language change
                var h = FindWindow(null, title);
                if (h == IntPtr.Zero) h = FindWindow(null, zh ? TitleEn : TitleZh);
                Log("already open (window " + h + "), section '" + section + "'");
                if (h != IntPtr.Zero)
                {
                    if (IsIconic(h)) ShowWindow(h, 9);   // SW_RESTORE
                    SetForegroundWindow(h);
                    if (!string.IsNullOrEmpty(section))
                    {
                        // tell the open window which tab to show
                        var text = Marshal.StringToHGlobalUni(section);
                        var cds = new COPYDATASTRUCT { dwData = new IntPtr(1), cbData = (section.Length + 1) * 2, lpData = text };
                        SendMessage(h, WM_COPYDATA, IntPtr.Zero, ref cds);
                        Marshal.FreeHGlobal(text);
                    }
                }
                return 0;
            }
            if (!string.IsNullOrEmpty(section)) url += "#" + section;
            // an identity of its own, so the taskbar shows this window under its own icon, not PowerShell's
            SetCurrentProcessExplicitAppUserModelID("AgentPanel.Settings");
            int code = 0;
            var t = new Thread(() =>
            {
                try
                {
                    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                    Application.EnableVisualStyles();
                    Application.Run(new SettingsForm(url, webview2Dir, dataDir, Path.Combine(logDir, "settings_window.json"), title, zh));
                }
                catch (Exception ex) { Log("fatal: " + ex); code = 1; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start(); t.Join();
            return code;
        }
    }

    sealed class SettingsForm : Form
    {
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        static readonly Color Bg = Color.FromArgb(17, 18, 20);   // the page's --bg
        readonly string url, webview2Dir, dataDir, stateFile;
        readonly bool zh;
        WebView2 web;
        bool showingNotice;
        readonly System.Windows.Forms.Timer retry = new System.Windows.Forms.Timer { Interval = 3000 };

        public SettingsForm(string url, string webview2Dir, string dataDir, string stateFile, string title, bool zh)
        {
            this.url = url; this.webview2Dir = webview2Dir; this.dataDir = dataDir; this.stateFile = stateFile; this.zh = zh;
            Text = title;
            BackColor = Bg;
            MinimumSize = new Size(980, 640);
            StartPosition = FormStartPosition.Manual;
            Icon = MakeIcon();
            RestorePlacement();
            retry.Tick += (s, e) => { retry.Stop(); web?.CoreWebView2?.Navigate(this.url); };
        }

        // The tray's icon: a dark rounded tile with a green dot.
        static Icon MakeIcon()
        {
            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var body = new SolidBrush(Color.FromArgb(255, 30, 26, 46));
                using var path = new System.Drawing.Drawing2D.GraphicsPath();
                path.AddArc(1, 6, 8, 8, 180, 90); path.AddArc(23, 6, 8, 8, 270, 90);
                path.AddArc(23, 18, 8, 8, 0, 90); path.AddArc(1, 18, 8, 8, 90, 90); path.CloseFigure();
                g.FillPath(body, path);
                using var edge = new Pen(Color.FromArgb(255, 111, 168, 255), 2);
                g.DrawPath(edge, path);
                using var dot = new SolidBrush(Color.FromArgb(74, 222, 128));
                g.FillEllipse(dot, 11, 11, 10, 10);
            }
            var h = bmp.GetHicon();
            var icon = (Icon)Icon.FromHandle(h).Clone();
            DestroyIcon(h);
            return icon;
        }

        // ------------------------------------------------------------------ size and place, kept between runs
        void RestorePlacement()
        {
            var area = Screen.PrimaryScreen.WorkingArea;
            var r = new Rectangle(0, 0, Math.Min(1400, area.Width - 80), Math.Min(920, area.Height - 80));
            r.X = area.X + (area.Width - r.Width) / 2; r.Y = area.Y + (area.Height - r.Height) / 2;
            bool max = false;
            try
            {
                if (File.Exists(stateFile))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(stateFile));
                    var e = doc.RootElement;
                    var saved = new Rectangle(e.GetProperty("x").GetInt32(), e.GetProperty("y").GetInt32(), e.GetProperty("w").GetInt32(), e.GetProperty("h").GetInt32());
                    // only where it is still on a screen (a screen may have gone since)
                    foreach (var s in Screen.AllScreens) if (s.WorkingArea.IntersectsWith(saved) && saved.Width >= 600 && saved.Height >= 400) { r = saved; break; }
                    max = e.TryGetProperty("max", out var m) && m.ValueKind == JsonValueKind.True;
                }
            }
            catch { }
            Bounds = r;
            if (max) WindowState = FormWindowState.Maximized;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            try
            {
                var r = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                File.WriteAllText(stateFile, JsonSerializer.Serialize(new { x = r.X, y = r.Y, w = r.Width, h = r.Height, max = WindowState == FormWindowState.Maximized }));
            }
            catch { }
            base.OnFormClosing(e);
        }

        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);

        // Started from the tray in a hidden process: Windows applies the start-up "hidden" to the process's first
        // ShowWindow, so the window is shown once more here. It may not be given the foreground either, so it is
        // put on top once and let go again: it always comes up in front.
        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            ShowWindow(Handle, WindowState == FormWindowState.Maximized ? 3 : 1);   // SW_SHOWMAXIMIZED / SW_SHOWNORMAL
            TopMost = true; Activate(); TopMost = false;
        }

        // Another start asked for a tab ("phone", "desktop"): switch the page to it.
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Window.WM_COPYDATA && web?.CoreWebView2 != null)
            {
                try
                {
                    var cds = Marshal.PtrToStructure<CopyData>(m.LParam);
                    var section = Marshal.PtrToStringUni(cds.lpData) ?? "";
                    Window.Log("asked for tab '" + section + "'");
                    if (System.Text.RegularExpressions.Regex.IsMatch(section, "^[a-z]+$"))
                        _ = web.CoreWebView2.ExecuteScriptAsync("location.hash = '" + section + "'");
                }
                catch { }
                m.Result = new IntPtr(1);
                return;
            }
            base.WndProc(ref m);
        }
        [StructLayout(LayoutKind.Sequential)] struct CopyData { public IntPtr dwData; public int cbData; public IntPtr lpData; }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int on = 1;
            DwmSetWindowAttribute(Handle, 20, ref on, 4);   // DWMWA_USE_IMMERSIVE_DARK_MODE: a dark title bar
        }

        // ------------------------------------------------------------------ the page
        protected override async void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            try
            {
                CoreWebView2Environment.SetLoaderDllFolderPath(webview2Dir);
                Directory.CreateDirectory(dataDir);
                var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
                web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Bg };
                Controls.Add(web);
                await web.EnsureCoreWebView2Async(env);
                var s = web.CoreWebView2.Settings;
                s.AreDevToolsEnabled = false;
                s.IsStatusBarEnabled = false;
                s.IsZoomControlEnabled = true;
                // a link that would open a new window opens in the default browser instead
                web.CoreWebView2.NewWindowRequested += (o, a) =>
                {
                    a.Handled = true;
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(a.Uri) { UseShellExecute = true }); } catch { }
                };
                web.CoreWebView2.NavigationCompleted += (o, a) =>
                {
                    if (a.IsSuccess || showingNotice) { showingNotice = false; return; }
                    showingNotice = true;
                    web.CoreWebView2.NavigateToString(Notice());
                    retry.Start();
                };
                web.CoreWebView2.Navigate(url);
                Window.Log("opened " + url);
            }
            catch (Exception ex)
            {
                Window.Log("WebView2 failed: " + ex.Message);
                MessageBox.Show(this, (zh ? "设置窗口无法启动 WebView2：" : "The settings window could not start WebView2: ") + ex.Message,
                                Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
                Close();
            }
        }

        string Notice()
        {
            string head = zh ? "数据服务没有响应" : "The data service does not answer";
            string body = zh ? "设置页面由 Agent Panel 的数据服务提供。服务启动后，这里会自动打开。若一直如此，请在托盘菜单里选“故障排除 → 重新启动数据服务”。"
                             : "The settings page is served by Agent Panel's data service. It opens here by itself once the service is up. If it stays like this, choose Troubleshoot → Restart the data service in the tray menu.";
            return "<!DOCTYPE html><html><body style=\"margin:0;height:100vh;display:grid;place-items:center;background:#111214;color:#EDEDEF;"
                 + "font:14px 'Segoe UI','Microsoft YaHei UI',sans-serif\"><div style=\"max-width:460px;text-align:center\">"
                 + "<div style=\"font-size:18px;font-weight:600;margin-bottom:10px\">" + head + "</div><div style=\"color:#A1A3AA;line-height:1.6\">"
                 + body + "</div></div></body></html>";
        }
    }
}
