using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MacDock;

/// <summary>
/// 竖版液态冰晶性能监控卡片（替代原顶部横条灵动岛，不再占用顶部 AppBar 工作区）。
/// - 架构一致：紧凑窗口 + DwmExtendFrameIntoClientArea(-1) + WebView2 透明背景 + SetWindowRgn（零灰砖）。
/// - 支持鼠标自由拖动 + 四边四角拖边缩放，自动持久化到 data\perf-pos.json；双击重置默认位置（默认位于右上角音乐卡片正下方）。
/// </summary>
internal sealed class IslandForm : Form
{
    public const double DefaultWidthCss = 272;
    public const double DefaultHeightCss = 392;
    public const double MinWidthCss = 210;
    public const double MinHeightCss = 180;
    public const double MaxWidthCss = 520;
    public const double MaxHeightCss = 720;
    public const double CollapsedHeightCss = DefaultHeightCss;
    public const double ExpandedHeightCss = DefaultHeightCss;
    public const double WindowWidthCss = DefaultWidthCss;
    private const double RightMarginCss = 28;
    private const double TopMarginCss = 492; // 音乐卡片默认 y=56, h=416 => 底 472，留 20px 间距
    private const double ShadowPadCss = 8;

    private readonly DockOptions _options;
    private readonly string _wwwRoot, _dataDir, _posFile;
    private readonly WebView2 _webView;
    private readonly System.Windows.Forms.Timer _topMostTimer;

    private double _dpr = 1.0;
    private double _cardWidthCss = DefaultWidthCss;
    private double _cardHeightCss = DefaultHeightCss;
    private bool _dragging, _resizing, _closed;
    private string _resizeEdge = "";
    private Rectangle _dragStartWin, _resizeStartWin;

    private static readonly JsonSerializerOptions JsonOut = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public event Action<string>? MediaAction;
    public event Action? Ready;

    public IslandForm(DockOptions options)
    {
        _options = options;
        _wwwRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        _dataDir = Path.Combine(AppContext.BaseDirectory, "data");
        _posFile = Path.Combine(_dataDir, "perf-pos.json");

        Text = "MacDockPerfCard";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = false;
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

        _topMostTimer = new System.Windows.Forms.Timer { Interval = 400 };
        _topMostTimer.Tick += (_, _) => { };
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    private void ComputeDefaultRect(double scale, out Rectangle rect)
    {
        var screen = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        var b = screen.Bounds;
        int w = (int)Math.Round((_cardWidthCss + 2 * ShadowPadCss) * scale);
        int h = (int)Math.Round((_cardHeightCss + 2 * ShadowPadCss) * scale);
        int x = b.Right - w - (int)Math.Round(RightMarginCss * scale);
        int y = Math.Min(b.Bottom - h - 20, b.Top + (int)Math.Round(TopMarginCss * scale));
        rect = new Rectangle(x, Math.Max(b.Top + 12, y), w, h);
    }

    private Rectangle ClampToScreen(Rectangle r)
    {
        var screen = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        var b = screen.Bounds;
        int x = Math.Max(b.Left, Math.Min(b.Right - r.Width, r.X));
        int y = Math.Max(b.Top, Math.Min(b.Bottom - r.Height, r.Y));
        return new Rectangle(x, y, r.Width, r.Height);
    }

    private bool TryLoadSavedPosition(out Point p)
    {
        p = Point.Empty;
        try
        {
            if (!File.Exists(_posFile)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(_posFile));
            var root = doc.RootElement;
            if (root.TryGetProperty("w", out var wEl) && wEl.TryGetDouble(out double wCss) && double.IsFinite(wCss))
                _cardWidthCss = Math.Clamp(wCss, MinWidthCss, MaxWidthCss);
            if (root.TryGetProperty("h", out var hEl) && hEl.TryGetDouble(out double hCss) && double.IsFinite(hCss))
                _cardHeightCss = Math.Clamp(hCss, MinHeightCss, MaxHeightCss);
            double x = root.GetProperty("x").GetDouble();
            double y = root.GetProperty("y").GetDouble();
            if (!double.IsFinite(x) || !double.IsFinite(y)) return false;
            p = new Point((int)Math.Round(x), (int)Math.Round(y));
            return true;
        }
        catch { return false; }
    }

    private void SavePosition(int x, int y)
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            File.WriteAllText(_posFile, JsonSerializer.Serialize(new
            {
                x,
                y,
                w = Math.Round(_cardWidthCss, 1),
                h = Math.Round(_cardHeightCss, 1),
                savedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            }, JsonOut), new UTF8Encoding(false));
        }
        catch (Exception ex) { Log.Warn("perf-pos save failed: " + ex.Message); }
    }

    public void ResetToDefaultPosition()
    {
        _cardWidthCss = DefaultWidthCss;
        _cardHeightCss = DefaultHeightCss;
        ComputeDefaultRect(_dpr, out var r);
        Bounds = ClampToScreen(r);
        ApplyIdleRegion();
        try { if (File.Exists(_posFile)) File.Delete(_posFile); } catch { }
        Log.Info($"PERF CARD reset to default {Bounds}");
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        try
        {
            double scale = Native.GetDpiForWindow(Handle) / 96.0;
            if (scale <= 0) scale = DeviceDpi / 96.0;
            _dpr = scale;
            bool loaded = TryLoadSavedPosition(out var savedPt);
            ComputeDefaultRect(scale, out var defRect);
            if (loaded)
                defRect = new Rectangle(savedPt.X, savedPt.Y, defRect.Width, defRect.Height);
            Bounds = ClampToScreen(defRect);
            Log.Info($"PERF CARD window bounds={Bounds} dpr={scale:0.###} loaded={loaded}");
        }
        catch (Exception ex)
        {
            Log.Error("perf card geometry: " + ex.Message);
        }

        EnableTransparentFrame();
        ApplyIdleRegion();
    }

    private void EnableTransparentFrame()
    {
        try
        {
            var margins = new Native.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            int hr = Native.DwmExtendFrameIntoClientArea(Handle, ref margins);
            Log.Info($"PERF CARD DWM extendFrame=0x{hr:X8} => transparent frame");
        }
        catch (Exception ex)
        {
            Log.Error("perf card DWM frame exception: " + ex.Message);
        }
        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    public void UnregisterAppBar()
    {
        // 已改为自由悬浮卡片，不再注册顶部 AppBar，保留空方法兼容宿主调用。
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _topMostTimer.Start();
        await InitializeWebViewAsync();
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            string userData = Path.Combine(_dataDir, "WebView2");
            var env = await WebViewEnv.GetAsync(_dataDir);
            await _webView.EnsureCoreWebView2Async(env);
            var core = _webView.CoreWebView2;
            Log.Info($"PERF CARD WEBVIEW2 ready browser={env.BrowserVersionString}");

            _webView.DefaultBackgroundColor = Color.Transparent;
            _webView.AllowExternalDrop = false;
            var s = core.Settings;
            s.AreDefaultContextMenusEnabled = false;
            s.AreDevToolsEnabled = _options.DevTools;
            s.IsStatusBarEnabled = false;
            s.AreBrowserAcceleratorKeysEnabled = false;
            s.IsZoomControlEnabled = false;
            s.IsPinchZoomEnabled = false;
            s.IsSwipeNavigationEnabled = false;

            core.WebMessageReceived += OnWebMessageReceived;
            core.SetVirtualHostNameToFolderMapping("macdock.local", _wwwRoot, CoreWebView2HostResourceAccessKind.Allow);
            core.Navigate("https://macdock.local/island.html");
        }
        catch (Exception ex)
        {
            Log.Error("PerfCard WebView2 init failed: " + ex);
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string json;
        try { json = e.WebMessageAsJson; }
        catch { return; }
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            string type = root.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "") : "";
            switch (type)
            {
                case "island-ready":
                    Log.Info($"PERF CARD READY dpr={root.GetProperty("dpr")} dims={root.GetProperty("w")}x{root.GetProperty("h")} client={ClientSize.Width}x{ClientSize.Height}");
                    SendJson(new
                    {
                        type = "island-init",
                        width = _cardWidthCss,
                        height = _cardHeightCss,
                        padding = ShadowPadCss,
                        theme = _options.Theme ?? "gemini",
                    });
                    Ready?.Invoke();
                    break;
                case "island-region":
                    if (root.TryGetProperty("parts", out var partsEl) && partsEl.ValueKind == JsonValueKind.Array)
                        ApplyRegionFromJson(partsEl);
                    break;
                case "island-drag-start":
                    _dragging = true;
                    _dragStartWin = Bounds;
                    break;
                case "island-drag-move":
                    if (_dragging && root.TryGetProperty("dx", out var dxEl) && dxEl.TryGetDouble(out double dx)
                        && root.TryGetProperty("dy", out var dyEl) && dyEl.TryGetDouble(out double dy))
                    {
                        Bounds = ClampToScreen(new Rectangle(_dragStartWin.X + (int)Math.Round(dx), _dragStartWin.Y + (int)Math.Round(dy), _dragStartWin.Width, _dragStartWin.Height));
                    }
                    break;
                case "island-drag-end":
                    if (_dragging)
                    {
                        _dragging = false;
                        SavePosition(Left, Top);
                    }
                    break;
                case "island-resize-start":
                    _resizing = true;
                    _resizeEdge = root.TryGetProperty("edge", out var edgeEl) ? (edgeEl.GetString() ?? "") : "";
                    _resizeStartWin = Bounds;
                    break;
                case "island-resize-move":
                    if (_resizing && root.TryGetProperty("dx", out var rdxEl) && rdxEl.TryGetDouble(out double rdx)
                        && root.TryGetProperty("dy", out var rdyEl) && rdyEl.TryGetDouble(out double rdy))
                    {
                        ResizeMove(rdx, rdy);
                    }
                    break;
                case "island-resize-end":
                    if (_resizing)
                    {
                        _resizing = false;
                        SavePosition(Left, Top);
                    }
                    break;
                case "island-reset":
                    ResetToDefaultPosition();
                    break;
                case "island-clean":
                    _ = Task.Run(async () =>
                    {
                        var (freedMb, comfyVram) = await SystemMonitor.CleanMemoryAndVramAsync();
                        if (!_closed && !IsDisposed)
                        {
                            try { BeginInvoke(() => SendJson(new { type = "island-clean-done", freedMb, comfyVram })); } catch { }
                        }
                    });
                    break;
                case "island-media":
                    if (root.TryGetProperty("action", out var act2) && act2.ValueKind == JsonValueKind.String)
                        MediaAction?.Invoke(act2.GetString() ?? "");
                    break;
                case "island-log":
                    Log.Info("PERF JS " + (root.TryGetProperty("message", out var m) ? m.GetString() : ""));
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"PERF CARD message failed: {ex.Message}");
        }
    }

    private void ResizeMove(double dx, double dy)
    {
        if (!_resizing || string.IsNullOrEmpty(_resizeEdge)) return;
        double s = _dpr > 0 ? _dpr : 1.0;
        int minW = (int)Math.Round((MinWidthCss + 2 * ShadowPadCss) * s);
        int maxW = (int)Math.Round((MaxWidthCss + 2 * ShadowPadCss) * s);
        int minH = (int)Math.Round((MinHeightCss + 2 * ShadowPadCss) * s);
        int maxH = (int)Math.Round((MaxHeightCss + 2 * ShadowPadCss) * s);

        int l = _resizeStartWin.Left, t = _resizeStartWin.Top, r = _resizeStartWin.Right, b = _resizeStartWin.Bottom;
        if (_resizeEdge.Contains('e')) r = Math.Clamp(r + (int)Math.Round(dx), l + minW, l + maxW);
        if (_resizeEdge.Contains('w')) l = Math.Clamp(l + (int)Math.Round(dx), r - maxW, r - minW);
        if (_resizeEdge.Contains('s')) b = Math.Clamp(b + (int)Math.Round(dy), t + minH, t + maxH);
        if (_resizeEdge.Contains('n')) t = Math.Clamp(t + (int)Math.Round(dy), b - maxH, b - minH);

        var next = ClampToScreen(new Rectangle(l, t, r - l, b - t));
        Bounds = next;
        _cardWidthCss = Math.Clamp(next.Width / s - 2 * ShadowPadCss, MinWidthCss, MaxWidthCss);
        _cardHeightCss = Math.Clamp(next.Height / s - 2 * ShadowPadCss, MinHeightCss, MaxHeightCss);
        ApplyIdleRegion();
    }

    private void ApplyIdleRegion()
    {
        double s = _dpr > 0 ? _dpr : 1.0;
        int l = (int)Math.Floor(ShadowPadCss * s);
        int t = (int)Math.Floor(ShadowPadCss * s);
        int r = (int)Math.Ceiling((ShadowPadCss + _cardWidthCss) * s);
        int b = (int)Math.Ceiling((ShadowPadCss + _cardHeightCss) * s);
        int rad = (int)Math.Round(26 * s);
        IntPtr rgn = Native.CreateRoundRectRgn(l, t, r + 1, b + 1, rad * 2, rad * 2);
        if (rgn != IntPtr.Zero && Native.SetWindowRgn(Handle, rgn, true) == 0)
            Native.DeleteObject(rgn);
    }

    private void ApplyRegionFromJson(JsonElement partsEl)
    {
        IntPtr combined = IntPtr.Zero;
        int used = 0;
        double s = _dpr;
        foreach (var el in partsEl.EnumerateArray())
        {
            if (used >= 14) break;
            if (el.ValueKind != JsonValueKind.Object) continue;
            if (!TryNum(el, "x", out double x) || !TryNum(el, "y", out double y) || !TryNum(el, "w", out double w) || !TryNum(el, "h", out double h) || !TryNum(el, "r", out double r)) continue;
            int l = (int)Math.Floor(x * s), t = (int)Math.Floor(y * s);
            int rr = (int)Math.Ceiling((x + w) * s), b = (int)Math.Ceiling((y + h) * s);
            if (rr <= l || b <= t) continue;
            int rad = (int)Math.Round(Math.Min(r, Math.Min(w, h) / 2.0) * s);
            IntPtr part = Native.CreateRoundRectRgn(l, t, rr + 1, b + 1, Math.Max(0, rad * 2), Math.Max(0, rad * 2));
            if (part == IntPtr.Zero) continue;
            if (combined == IntPtr.Zero) combined = part;
            else { Native.CombineRgn(combined, combined, part, Native.RGN_OR); Native.DeleteObject(part); }
            used++;
        }
        if (combined == IntPtr.Zero) return;
        if (Native.SetWindowRgn(Handle, combined, true) == 0)
            Native.DeleteObject(combined);
    }

    private static bool TryNum(JsonElement el, string name, out double value)
    {
        value = 0;
        return el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out value) && double.IsFinite(value);
    }

    public void SendJson(object payload)
    {
        var core = _webView.CoreWebView2;
        if (core == null) return;
        try { core.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOut)); }
        catch { }
    }

    public void SetVisibleForFullscreen(bool visible)
    {
        if (_closed) return;
        try
        {
            if (visible) { if (!Visible) Show(); }
            else { if (Visible) Hide(); }
        }
        catch { }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closed)
        {
            _closed = true;
            _topMostTimer.Stop();
            try { SavePosition(Left, Top); } catch { }
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _topMostTimer.Dispose();
        base.OnFormClosed(e);
    }
}
