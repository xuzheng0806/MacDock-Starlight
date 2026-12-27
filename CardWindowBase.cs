using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MacDock;

/// <summary>三张新增卡片共享窗口协议。沿用 ClockForm 的 DWM 透明客户区、
/// 圆角裁切、拖拽与四边缩放；独立目录避免与运行中的宿主争用配置。</summary>
internal abstract class CardWindowBase : Form
{
    private static readonly JsonSerializerOptions JsonOut = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const double DefaultX = 18, ShadowPadCss = 8, RadiusCss = 26;
    private const uint SWP_NO_ACTIVATE = 0x10, SWP_NOMOVE = 0x2, SWP_NOSIZE = 1;
    protected readonly WebView2 WebView;
    protected readonly string PosFile, DataDir, PageName, LogName;
    protected string Theme = "starlight";
    private readonly double _defaultWidth, _defaultHeight, _defaultY, _minW, _minH, _maxW, _maxH;
    private readonly System.Windows.Forms.Timer _topmost = new() { Interval = 400 };
    private readonly CoreWebView2Environment? _providedEnv;
    private double _dpr = 1, _w, _h, _left = DefaultX, _top;
    private Rectangle _dragStart, _resizeStart;
    private string _edge = "", _regionSig = "";
    private bool _dragging, _resizing, _webReady, _userHidden, _suppressed;
    protected bool _closed;
    protected bool InputRequired;
    protected bool Pinned = true;
    protected bool EnabledForUser => !_closed && !IsDisposed && !_userHidden && !_suppressed && Visible;
    protected bool IsVisibleToUser => EnabledForUser;
    protected bool RequestTopMost { get => Pinned; set => Pinned = value; }
    protected bool TextInputRequired { get => InputRequired; set => InputRequired = value; }

    protected CardWindowBase(string wwwRoot, string dataDir, string page, double width, double height,
        double minW, double minH, double maxW, double maxH, double defaultY, CoreWebView2Environment? env = null)
    {
        _providedEnv = env;
        PageName = page; LogName = page.ToUpperInvariant(); DataDir = dataDir;
        PosFile = Path.Combine(dataDir, page + "-pos.json");
        _w = _defaultWidth = width; _h = _defaultHeight = height; _top = _defaultY = defaultY;
        _minW = minW; _minH = minH; _maxW = maxW; _maxH = maxH;
        AutoScaleMode = AutoScaleMode.None; BackColor = Color.FromArgb(14, 17, 28);
        AllowTransparency = false; DoubleBuffered = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual; TopMost = false; Text = "MacDock " + page;
        WebView = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Transparent, TabStop = false };
        Controls.Add(WebView);
        WebView.CoreWebView2InitializationCompleted += OnWebViewInitialized;
        _topmost.Tick += (_, _) => { if (IsHandleCreated && !IsDisposed && Visible && Pinned && !_dragging && !_resizing) KeepTopMost(); };
        Shown += async (_, _) =>
        {
            _topmost.Start();
            try
            {
                var envToUse = _providedEnv ?? await WebViewEnv.GetAsync(DataDir);
                if (!_closed && !IsDisposed && IsHandleCreated) await WebView.EnsureCoreWebView2Async(envToUse);
            }
            catch (Exception ex) { Log.Warn(LogName + " WebView2 initialization: " + ex.Message); }
        };
    }

    protected virtual void KeepTopMost() { }
    protected virtual void OnCardReady() { }
    protected virtual void OnVisibilityChanged() { }
    protected virtual void OnMessage(string type, JsonElement root) { }
    protected virtual void Cleanup() { }
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE; return cp; }
    }
    protected override void OnPaintBackground(PaintEventArgs e) { }
    public void ApplyTheme(string theme)
    {
        Theme = theme == "blackgold" ? "blackgold" : "starlight";
        Send("theme", new { type = "theme", theme = Theme });
    }
    public void SetFullscreenHidden(bool hidden) { _suppressed = hidden; SyncWindowVisibility(); }
    public void SetUserVisible(bool visible) { _userHidden = !visible; SyncWindowVisibility(); }
    private void SyncWindowVisibility()
    {
        if (_closed || IsDisposed) return;
        try
        {
            if (_userHidden || _suppressed) { if (Visible) Hide(); }
            else if (!Visible) Show();
            Send("visibility", new { type = "card-visible", visible = EnabledForUser });
            OnVisibilityChanged();
        }
        catch (Exception ex) { Log.Warn(LogName + " visibility: " + ex.Message); }
    }
    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e); if (_closed) return;
        Send("visibility", new { type = "card-visible", visible = EnabledForUser });
        OnVisibilityChanged();
    }

    private void OnWebViewInitialized(object? sender, CoreWebView2InitializationCompletedEventArgs e)
    {
        if (!e.IsSuccess || _closed || IsDisposed) return;
        try
        {
            var core = WebView.CoreWebView2;
            var s = core.Settings;
            s.AreDefaultContextMenusEnabled = false; s.AreDevToolsEnabled = false;
            s.IsStatusBarEnabled = false; s.AreBrowserAcceleratorKeysEnabled = InputRequired;
            s.IsZoomControlEnabled = false; s.IsPinchZoomEnabled = false; s.IsSwipeNavigationEnabled = false;
            core.WebMessageReceived += OnWebMessageReceived;
            core.SetVirtualHostNameToFolderMapping("macdock.local", Path.Combine(AppContext.BaseDirectory, "wwwroot"), CoreWebView2HostResourceAccessKind.Allow);
            _webReady = true;
            core.Navigate($"https://macdock.local/{PageName}.html?card={Environment.TickCount64}");
        }
        catch (Exception ex) { Log.Warn(LogName + " WebView2 event: " + ex.Message); }
    }
    protected void Send(string group, object payload, bool keepLast = false)
    {
        if (_closed || IsDisposed || !_webReady || WebView.CoreWebView2 == null) return;
        try { WebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOut)); }
        catch (Exception ex) { Log.Warn(LogName + " post " + group + ": " + ex.Message); }
    }
    protected virtual bool OnEditorFromPage(JsonElement root, string type) => false;
    protected virtual void UpdateRestoreHandles() { }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        bool loaded = false;
        try
        {
            _dpr = Native.GetDpiForWindow(Handle) / 96.0; if (_dpr <= 0) _dpr = DeviceDpi / 96.0;
            if (File.Exists(PosFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(PosFile));
                var p = doc.RootElement;
                double w = p.GetProperty("w").GetDouble(), h = p.GetProperty("h").GetDouble(), x = p.GetProperty("x").GetDouble(), y = p.GetProperty("y").GetDouble();
                if (double.IsFinite(w) && double.IsFinite(h) && double.IsFinite(x) && double.IsFinite(y))
                {
                    _w = Math.Clamp(w, _minW, _maxW); _h = Math.Clamp(h, _minH, _maxH);
                    _left = x > 1e8 ? 1e8 : x < -1e8 ? -1e8 : x; _top = y > 1e8 ? 1e8 : y < -1e8 ? -1e8 : y;
                    loaded = true;
                }
            }
        }
        catch (Exception ex) { Log.Warn(LogName + " positions: " + ex.Message); }
        if (!loaded) DefaultGeometry();
        SetBoundsFromCss(); ApplyRegion();
        var margins = new Native.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
        Native.DwmExtendFrameIntoClientArea(Handle, ref margins);
        Invalidate();
    }
    private void DefaultGeometry() { _left = DefaultX; _top = _defaultY; _w = _defaultWidth; _h = _defaultHeight; }
    private void SetBoundsFromCss()
    {
        int w = Math.Max(1, (int)Math.Round((_w + 2 * ShadowPadCss) * _dpr));
        int h = Math.Max(1, (int)Math.Round((_h + 2 * ShadowPadCss) * _dpr));
        int x = (int)Math.Round(_left * _dpr), y = (int)Math.Round(_top * _dpr);
        var area = Screen.FromPoint(new Point(x, y)).WorkingArea;
        Bounds = new Rectangle(Math.Clamp(x, area.Left - w + 64, Math.Max(area.Left - w + 64, area.Right - 64)),
            Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - 52)), w, h);
        _left = Left / _dpr; _top = Top / _dpr;
        UpdateRestoreHandles();
    }
    private void ApplyRegion()
    {
        if (!IsHandleCreated || _w <= 0 || _h <= 0) return;
        int w = ClientSize.Width, h = ClientSize.Height;
        if (w <= 2 || h <= 2) return;
        int k = (int)Math.Round(RadiusCss * Math.Max(0.1, _dpr));
        IntPtr rgn = Native.CreateRoundRectRgn(0, 0, w + 1, h + 1, k * 2, k * 2);
        if (rgn != IntPtr.Zero && Native.SetWindowRgn(Handle, rgn, true) == 0) Native.DeleteObject(rgn);
    }
    private void QueueApplyRegion()
    {
        if (_closed || IsDisposed) return;
        try { BeginInvoke(new Action(() => { if (!_closed && !IsDisposed && !_dragging && !_resizing) ApplyRegion(); })); }
        catch (InvalidOperationException) { }
    }
    private void SendInit() => Send("init", new { type = "card-init", width = _w, height = _h, padding = ShadowPadCss, radius = RadiusCss, theme = Theme, hidden = _userHidden || _suppressed });
    private void SavePosition()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(PosFile, JsonSerializer.Serialize(new { x = Math.Round(Left / _dpr, 1), y = Math.Round(Top / _dpr, 1), w = Math.Round(_w, 1), h = Math.Round(_h, 1), savedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") }, JsonOut));
        }
        catch (Exception ex) { Log.Warn(LogName + " save: " + ex.Message); }
    }
    public void ResetToDefaultPosition()
    {
        if (_closed || IsDisposed) return;
        _edge = ""; _dragging = false; _resizing = false; _regionSig = "";
        try { DefaultGeometry(); SetBoundsFromCss(); ApplyRegion(); SendInit(); SavePosition(); }
        catch (Exception ex) { Log.Warn(LogName + " reset: " + ex.Message); }
    }
    private static bool TryNumber(JsonElement obj, string name, out double number)
    {
        number = 0;
        return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out number) && double.IsFinite(number);
    }
    private void ResizeMove(double dx, double dy)
    {
        if (!_resizing || string.IsNullOrEmpty(_edge)) return;
        double pad = 2 * ShadowPadCss;
        int minW = (int)Math.Round((_minW + pad) * _dpr), maxW = (int)Math.Round((_maxW + pad) * _dpr);
        int minH = (int)Math.Round((_minH + pad) * _dpr), maxH = (int)Math.Round((_maxH + pad) * _dpr);
        var screen = Screen.FromRectangle(_resizeStart).WorkingArea;
        int l = _resizeStart.Left, t = _resizeStart.Top, r = _resizeStart.Right, b = _resizeStart.Bottom;
        if (_edge.Contains('e')) r = Math.Clamp(r + (int)Math.Round(dx), l + minW, Math.Min(l + maxW, screen.Right));
        if (_edge.Contains('w')) l = Math.Clamp(l + (int)Math.Round(dx), Math.Max(r - maxW, screen.Left), r - minW);
        if (_edge.Contains('s')) b = Math.Clamp(b + (int)Math.Round(dy), t + minH, Math.Min(t + maxH, screen.Bottom));
        if (_edge.Contains('n')) t = Math.Clamp(t + (int)Math.Round(dy), Math.Max(b - maxH, screen.Top), b - minH);
        Bounds = new Rectangle(l, t, r - l, b - t);
        _w = Math.Clamp((r - l) / _dpr - pad, _minW, _maxW); _h = Math.Clamp((b - t) / _dpr - pad, _minH, _maxH);
        _left = Left / _dpr; _top = Top / _dpr; ApplyRegion();
    }
    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_closed || IsDisposed) return;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement; if (root.ValueKind != JsonValueKind.Object) return;
            string type = root.TryGetProperty("type", out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";
            if (OnEditorFromPage(root, type)) return;
            switch (type)
            {
                case "card-region":
                    if (!_dragging && !_resizing && root.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var p in parts.EnumerateArray())
                        {
                            if (!TryNumber(p, "x", out double x) || !TryNumber(p, "y", out double y) || !TryNumber(p, "w", out double w) || !TryNumber(p, "h", out double h) || !TryNumber(p, "r", out double rad) || w <= 0 || h <= 0) continue;
                            int l = (int)Math.Floor(x * _dpr), t = (int)Math.Floor(y * _dpr);
                            int r = (int)Math.Ceiling((x + w) * _dpr), b = (int)Math.Ceiling((y + h) * _dpr);
                            if (r <= l || b <= t) continue;
                            int k = (int)Math.Round(Math.Min(rad, Math.Min(w, h) / 2) * _dpr);
                            IntPtr rgn = Native.CreateRoundRectRgn(l, t, r + 1, b + 1, k * 2, k * 2);
                            if (rgn != IntPtr.Zero && Native.SetWindowRgn(Handle, rgn, true) == 0) Native.DeleteObject(rgn);
                            break;
                        }
                        QueueApplyRegion();
                    }
                    break;
                case "card-drag-start": _dragging = true; _dragStart = Bounds; break;
                case "card-drag-move":
                    if (_dragging && TryNumber(root, "dx", out double dx) && TryNumber(root, "dy", out double dy))
                    {
                        double nx = (_dragStart.X + Math.Round(dx)) / _dpr, ny = (_dragStart.Y + Math.Round(dy)) / _dpr;
                        if (Math.Abs(nx - _left) < .01 && Math.Abs(ny - _top) < .01) break; // 不要对每次移动重设 WinForms Bounds。
                        var rect = new Rectangle((int)Math.Round(nx * _dpr), (int)Math.Round(ny * _dpr), _dragStart.Width, _dragStart.Height);
                        var screen = Screen.FromRectangle(rect).WorkingArea;
                        Rectangle clamped = new(
                            Math.Clamp(rect.Left, screen.Left - rect.Width + 64, Math.Max(screen.Left - rect.Width + 64, screen.Right - 64)),
                            Math.Clamp(rect.Top, screen.Top, Math.Max(screen.Top, screen.Bottom - 52)), rect.Width, rect.Height);
                        if (Bounds != clamped)
                        {
                            Bounds = clamped; _left = Left / _dpr; _top = Top / _dpr; UpdateRestoreHandles();
                        }
                    }
                    break;
                case "card-drag-end": if (_dragging) { _dragging = false; SavePosition(); } break;
                case "card-resize-start": _resizing = true; _resizeStart = Bounds; _edge = root.TryGetProperty("edge", out var edgeEl) && edgeEl.ValueKind == JsonValueKind.String ? edgeEl.GetString() ?? "" : ""; break;
                case "card-resize-move": if (_resizing && TryNumber(root, "dx", out double rdx) && TryNumber(root, "dy", out double rdy)) ResizeMove(rdx, rdy); break;
                case "card-resize-layout": if (!_dragging && !_resizing) ApplyRegion(); break;
                case "card-resize-end": if (_resizing) { _resizing = false; _edge = ""; SavePosition(); } break;
                case "card-reset": if (!_dragging && !_resizing) ResetToDefaultPosition(); break;
                default:
                    if (type == PageName + "-ready")
                    {
                        _webReady = true; _regionSig = ""; SendInit(); OnCardReady();
                    }
                    else if (type == PageName + "-pos")
                    {
                        if (root.TryGetProperty("reset", out var rEl) && rEl.ValueKind == JsonValueKind.True) ResetToDefaultPosition();
                        else if (TryNumber(root, "x", out double nx) && TryNumber(root, "y", out double ny) && TryNumber(root, "w", out double nw) && TryNumber(root, "h", out double nh) && nw >= _minW && nw <= _maxW && nh >= _minH && nh <= _maxH)
                        {
                            _left = nx; _top = ny; _w = nw; _h = nh; SetBoundsFromCss(); ApplyRegion(); SavePosition(); SendInit();
                        }
                    }
                    else OnMessage(type, root);
                    break;
            }
        }
        catch (Exception ex) { Log.Warn(LogName + " message: " + ex.Message); }
    }
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closed) { _closed = true; _topmost.Stop(); SavePosition(); }
        base.OnFormClosing(e);
    }
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        Cleanup(); _topmost.Dispose(); base.OnFormClosed(e);
    }
}
