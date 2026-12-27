using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MacDock;

/// <summary>
/// macOS 风格启动台 / 全部桌面应用抽屉。
/// - 紧凑居中玻璃大圆角窗口 + DwmExtendFrameIntoClientArea(-1) + WebView2 透明背景 + SetWindowRgn；
/// - 共享 data\WebView2；支持实时搜索过滤、点击直接启动 .lnk / .url / .exe、按 Esc 或点击外部自动收起。
/// </summary>
internal sealed class LaunchpadForm : Form
{
    private const double WidthCss = 800;
    private const double HeightCss = 540;
    private const double PadCss = 10;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private readonly string _wwwRoot, _dataDir;
    private readonly WebView2 _webView;
    private List<AppEntry> _apps;
    private string _theme;
    private double _dpr = 1.0;
    private bool _webReady;
    private bool _closed;
    private DateTime _shownAt = DateTime.MinValue;
    public event Action<string>? PinRequested;

    private static readonly JsonSerializerOptions JsonOut = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public LaunchpadForm(string theme, string wwwRoot, string dataDir, List<AppEntry> allApps)
    {
        _theme = theme == "blackgold" ? "blackgold" : "gemini";
        _wwwRoot = wwwRoot;
        _dataDir = dataDir;
        _apps = allApps;

        Text = "MacDockLaunchpad";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.Black;
        DoubleBuffered = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.Transparent,
            TabStop = false,
        };
        Controls.Add(_webView);

        Deactivate += (_, _) =>
        {
            if (Visible && !_closed && (DateTime.UtcNow - _shownAt).TotalMilliseconds > 400)
                HideDrawer();
        };
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST;
            return cp;
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    public void Prepare()
    {
        if (IsDisposed || _closed) return;
        try
        {
            UpdateRect();
            var margins = new Native.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            Native.DwmExtendFrameIntoClientArea(Handle, ref margins);
            ApplyRoundedRegion();
            _ = InitializeWebViewAsync();
        }
        catch (Exception ex) { Log.Error("LAUNCHPAD prepare: " + ex.Message); }
    }

    private void UpdateRect()
    {
        var screen = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        var b = screen.Bounds;
        _dpr = Math.Max(1.0, DeviceDpi / 96.0);
        int w = Math.Min((int)Math.Round((WidthCss + PadCss * 2) * _dpr), b.Width - 40);
        int h = Math.Min((int)Math.Round((HeightCss + PadCss * 2) * _dpr), b.Height - 160);
        int x = b.Left + (b.Width - w) / 2;
        int y = b.Bottom - h - (int)Math.Round(82 * _dpr);
        Bounds = new Rectangle(x, Math.Max(b.Top + 20, y), w, h);
    }

    private void ApplyRoundedRegion()
    {
        try
        {
            int pad = (int)Math.Round(PadCss * _dpr);
            int r = (int)Math.Round(28 * _dpr);
            IntPtr rgn = Native.CreateRoundRectRgn(pad, pad, Math.Max(pad + 10, ClientSize.Width - pad + 1), Math.Max(pad + 10, ClientSize.Height - pad + 1), r * 2, r * 2);
            if (rgn != IntPtr.Zero && Native.SetWindowRgn(Handle, rgn, true) == 0)
                Native.DeleteObject(rgn);
        }
        catch { }
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            string userData = Path.Combine(_dataDir, "WebView2");
            Directory.CreateDirectory(userData);
            var env = await WebViewEnv.GetAsync(_dataDir);
            await _webView.EnsureCoreWebView2Async(env);
            if (_closed || IsDisposed) return;

            var core = _webView.CoreWebView2;
            _webView.DefaultBackgroundColor = Color.Transparent;
            _webView.AllowExternalDrop = false;
            var s = core.Settings;
            s.AreDefaultContextMenusEnabled = false;
            s.IsStatusBarEnabled = false;
            s.AreBrowserAcceleratorKeysEnabled = false;
            s.IsZoomControlEnabled = false;
            s.IsPinchZoomEnabled = false;
            s.IsSwipeNavigationEnabled = false;

            core.WebMessageReceived += OnWebMessageReceived;
            core.SetVirtualHostNameToFolderMapping("macdock-launchpad.local", _wwwRoot, CoreWebView2HostResourceAccessKind.Allow);
            core.Navigate("https://macdock-launchpad.local/launchpad.html");
            Log.Info($"LAUNCHPAD WEBVIEW2 ready apps={_apps.Count}");
        }
        catch (Exception ex) { Log.Error("LAUNCHPAD WebView2 init failed: " + ex.Message); }
    }

    public void Toggle()
    {
        if (IsDisposed || _closed) return;
        if (Visible) HideDrawer();
        else ShowDrawer();
    }

    public void ShowDrawer()
    {
        if (IsDisposed || _closed) return;
        _shownAt = DateTime.UtcNow;
        UpdateRect();
        ApplyRoundedRegion();
        if (!Visible) Show();
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE);
        Activate();
        SetForegroundWindow(Handle);
        _webView.Focus();
        if (_webReady) SendJson(new { type = "open" });
        Log.Info($"LAUNCHPAD shown bounds={Bounds} visible={Visible}");
    }

    public void HideDrawer()
    {
        if (IsDisposed || _closed) return;
        if (Visible) Hide();
    }

    public void SetTheme(string theme)
    {
        _theme = theme == "blackgold" ? "blackgold" : "gemini";
        if (_webReady) SendJson(new { type = "theme", theme = _theme });
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var t) ? (t.GetString() ?? "") : "";
            switch (type)
            {
                case "lp-ready":
                    _webReady = true;
                    PushInit();
                    break;
                case "lp-close":
                    HideDrawer();
                    break;
                case "lp-launch":
                    if (root.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int id))
                        LaunchById(id);
                    break;
                case "lp-pin":
                    if (root.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                        PinRequested?.Invoke(nEl.GetString() ?? "");
                    break;
            }
        }
        catch (Exception ex) { Log.Warn("LAUNCHPAD msg: " + ex.Message); }
    }

    private void PushInit()
    {
        SendJson(new
        {
            type = "init",
            theme = _theme,
            apps = _apps.Select(a => new { id = a.Id, name = a.Name, icon = a.IconDataUrl }).ToArray(),
        });
    }

    private void LaunchById(int id)
    {
        var app = _apps.FirstOrDefault(a => a.Id == id);
        if (app == null) return;
        HideDrawer();
        try
        {
            string launchTarget = !string.IsNullOrWhiteSpace(app.ShortcutPath) && File.Exists(app.ShortcutPath)
                ? app.ShortcutPath!
                : app.Path;

            var psi = new ProcessStartInfo
            {
                FileName = launchTarget,
                UseShellExecute = true,
            };
            if (string.Equals(launchTarget, app.Path, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(app.Args)) psi.Arguments = app.Args;
                if (!string.IsNullOrWhiteSpace(app.WorkingDirectory) && Directory.Exists(app.WorkingDirectory))
                    psi.WorkingDirectory = app.WorkingDirectory;
            }
            Process.Start(psi);
            Log.Info($"LAUNCHPAD launch id={app.Id} name='{app.Name}' target='{launchTarget}'");
        }
        catch (Exception ex)
        {
            Log.Warn($"LAUNCHPAD launch failed '{app.Name}': {ex.Message}");
        }
    }

    private void SendJson(object payload)
    {
        var core = _webView.CoreWebView2;
        if (core == null) return;
        try { core.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOut)); } catch { }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _closed = true;
        base.OnFormClosed(e);
    }
}
