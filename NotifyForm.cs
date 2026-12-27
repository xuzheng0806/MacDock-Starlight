using System.Drawing;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MacDock;

/// <summary>顶部通知的独立浅透明窗口。与三件套一样：DWM frame + 透明 WebView2 + 逐帧圆角 Region，无 AppBar。</summary>
internal sealed class NotifyForm : Form
{
    private const double WidthCss = 380, HeightCss = 104, PadCss = 6, TopCss = 4;
    private static readonly TimeSpan HitLifetime = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan QueueLifetime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxHover = TimeSpan.FromSeconds(60);
    private readonly string _wwwRoot, _dataDir;
    private readonly WebView2 _webView;
    private readonly Queue<(ToastNotificationItem Item, DateTimeOffset ReceivedAt)> _queue = new();
    private readonly object _returnedGate = new();
    private List<ToastNotificationItem> _returned = new();
    private ToastNotificationItem? _current;
    private DateTimeOffset? _enteredAt;
    private DateTime _startedAt, _hoverSince, _collapsedAt = DateTime.MaxValue;
    private double _remainingMs, _hoverRemainingMs, _lastY;
    private bool _leaving;
    private bool _pointerInside, _webReady, _closing, _suppressed, _shown, _closed, _stopped;
    private bool _pageAnimationActive;
    private double _dpr = 1, _openWidth, _openHeight, _regionWidth, _regionHeight;
    private System.Windows.Forms.Timer? _regionTimer, _timer;

    public bool IsFullscreenSuppressed => _suppressed;
    public bool IsShowing => _shown && !_closed && _current != null;
    public ToastNotificationItem? Current => _current;
    public long[] QueuedIds { get { lock (_returnedGate) return _queue.Select(q => q.Item.Id).ToArray(); } }
    public event Action<string>? TargetClicked;

    private static readonly JsonSerializerOptions JsonOut = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public NotifyForm(string theme, string wwwRoot, string dataDir)
    {
        Theme = theme == "blackgold" ? "blackgold" : "gemini";
        _wwwRoot = wwwRoot;
        _dataDir = dataDir;
        Text = "MacDockNotification";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.Black;
        DoubleBuffered = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        _webView = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(0, 0, 0, 0), TabStop = false };
        Controls.Add(_webView);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
            return cp;
        }
    }
    protected override bool ShowWithoutActivation => true;
    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x000F) { m.Result = IntPtr.Zero; return; }
        base.WndProc(ref m);
    }

    /// <summary>创建句柄、预热 WebView2，但完成前不 Show。为无通知时的 Hide 状态做好准备。</summary>
    public void Prepare()
    {
        if (IsDisposed || _closed) return;
        try
        {
            UpdateRect();
            EnableFrame();
            ApplyRegion(Handle, _openWidth, _openHeight);
            _timer = new System.Windows.Forms.Timer { Interval = 50 };
            _timer.Tick += (_, _) => OnClock();
            _timer.Start();
            _ = InitializeWebViewAsync();
        }
        catch (Exception ex) { Log.Error("NOTIFY prepare: " + ex.Message); }
    }

    private void EnableFrame()
    {
        var margins = new Native.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
        int hr = Native.DwmExtendFrameIntoClientArea(Handle, ref margins);
        Log.Info($"NOTIFY DWM extendFrame=0x{hr:X8} => transparent frame, system backdrop NOT set");
        Invalidate();
    }

    private void UpdateRect()
    {
        var screen = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        _dpr = Math.Max(1.0, DeviceDpi / 96.0);
        _openWidth = (WidthCss + PadCss * 2) * _dpr;
        _openHeight = (HeightCss + PadCss * 2) * _dpr;
        int w = (int)Math.Round((WidthCss + PadCss * 2) * _dpr);
        int h = (int)Math.Round((HeightCss + PadCss * 2) * _dpr);
        var b = screen.Bounds;
        var next = new Rectangle(b.Left + (b.Width - w) / 2, b.Top + (int)Math.Round(TopCss * _dpr), w, h);
        if (Bounds != next) Bounds = next;
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            string userData = Path.Combine(_dataDir, "WebView2");
            Directory.CreateDirectory(userData);
            var env = await WebViewEnv.GetAsync(_dataDir);
        await _webView.EnsureCoreWebView2Async(env);
            if (_closing || _closed || IsDisposed) return;
            var core = _webView.CoreWebView2;
            _webView.DefaultBackgroundColor = Color.Transparent;
            _webView.DefaultBackgroundColor = Color.FromArgb(0, 0, 0, 0);
            _webView.AllowExternalDrop = false;
            var s = core.Settings;
            s.AreDefaultContextMenusEnabled = false;
            s.IsStatusBarEnabled = false;
            s.AreBrowserAcceleratorKeysEnabled = false;
            s.IsZoomControlEnabled = false;
            s.IsPinchZoomEnabled = false;
            s.IsSwipeNavigationEnabled = false;
            s.AreDevToolsEnabled = _darkPreview;
            core.WebMessageReceived += OnWebMessageReceived;
            core.SetVirtualHostNameToFolderMapping("macdock-notify.local", _wwwRoot, CoreWebView2HostResourceAccessKind.Allow);
            Log.Info($"NOTIFY WEBVIEW2 ready browser={env.BrowserVersionString} sharedData={userData}");
            core.Navigate("https://macdock-notify.local/notify.html");
        }
        catch (Exception ex) { Log.Error("Notify WebView2 init failed: " + ex); }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            switch (type)
            {
                case "notify-ready":
                    _webReady = true;
                    Log.Info($"NOTIFY READY dpr={root.GetProperty("dpr").GetDouble():0.###} bounds={Bounds} region={Native.DescribeWindowRegion(Handle)}");
                    SendJson(new { type = "notify-init", theme = Theme, dark = _darkPreview });
                    lock (_returnedGate) _returned = _queue.Select(q => q.Item).ToList();
                    _returned.Clear();
                    foreach (var item in _returned) SendItem(item, false);
                    if (_current != null) ShowCurrent();
                    break;
                case "notify-region":
                    if (root.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
                        ApplyRegion(parts);
                    break;
                case "notify-animation":
                    _pageAnimationActive = root.TryGetProperty("active", out var active) && active.GetBoolean();
                    if (_pageAnimationActive && _regionTimer == null)
                    {
                        _regionTimer = new System.Windows.Forms.Timer { Interval = 15 };
                        _regionTimer.Tick += (_, _) => { if (_pageAnimationActive) ApplyRegion(Handle, _regionWidth, _regionHeight, boundaryRim: true); };
                        _regionTimer.Start();
                    }
                    break;
                case "notify-enter":
                    _pointerInside = true;
                    _hoverSince = DateTime.UtcNow;
                    if (_leaving)
                    {
                        _current = null;
                        SendJson(new { type = "notify-collect" });
                        Advance();
                        break;
                    }
                    UpdateClock(notify: false);
                    _hoverRemainingMs = _remainingMs;
                    break;
                case "notify-move":
                    if (root.TryGetProperty("y", out var yEl) && yEl.TryGetDouble(out double y) && double.IsFinite(y)) _lastY = y;
                    break;
                case "notify-leave":
                    UpdateClock(notify: false);
                    _pointerInside = false;
                    break;
                case "notify-dismiss":
                    _pointerInside = false;
                    Complete(true, false);
                    break;
                case "notify-activate":
                    _pointerInside = false;
                    Complete(true, true);
                    break;
                case "notify-log":
                    Log.Info("NOTIFY JS " + (root.TryGetProperty("message", out var m) ? m.GetString() : ""));
                    break;
                case "notify-block-rect":
                    if (root.TryGetProperty("x", out var bx) && root.TryGetProperty("y", out var by))
                    {
                        _pointerInside = true;
                        _lastY = by.GetInt32() + 40;
                        _hoverSince = DateTime.UtcNow;
                        SendJson(new { type = "notify-test-hover", inside = true });
                    }
                    break;
                case "notify-probe":
                    string name = root.GetProperty("what").GetString() ?? "";
                    if ((name == "blur" || name == "focus-out") && _pointerInside)
                    {
                        _pointerInside = false;
                        UpdateClock(false);
                        SendJson(new { type = "notify-test-hover", inside = false });
                    }
                    break;
            }
        }
        catch (Exception ex) { Log.Warn("NOTIFY message: " + ex.Message); }
    }

    public string Theme { get; private set; }
    private bool _darkPreview;

    public void SetPreview(bool dark)
    {
        _darkPreview = dark;
        SendJson(new { type = "notify-preview-ui", dark });
    }

    public void Receive(ToastNotificationItem item)
    {
        if (_closed || _closing) return;
        if (_suppressed || _stopped) return;
        if (_queue.Any(x => x.Item.Id == item.Id) || _current?.Id == item.Id) return;
        _queue.Enqueue((item, DateTimeOffset.Now));
        if (_current == null)
        {
            if (_leaving)
            {
                SendItem(item, false);
                return;
            }
            Advance();
        }
        else if (_webReady && _current != null)
        {
            SendItem(item, false);
            if (_pointerInside) SendJson(new {type = "notify-test-hover", inside = true});
        }
    }

    private void Advance()
    {
        if (_leaving) return;
        _current = null;
        _enteredAt = null;
        _pointerInside = false;
        while (_queue.Count > 0)
        {
            if ((DateTimeOffset.Now - _queue.Peek().ReceivedAt).TotalSeconds > QueueLifetime.TotalSeconds) { _queue.Dequeue(); continue; }
            _current = _queue.Dequeue().Item;
            break;
        }
        if (_current == null)
        {
            _shown = false;
            if (Visible) Hide();
            SendJson(new { type = "notify-hide" });
            return;
        }
        if (!_webReady) return;
        SendJson(new { type = "notify-clear" });
        lock (_returnedGate) { _returned = _queue.Select(q => q.Item).ToList(); }
        foreach (var item in _returned) SendItem(item, false);
        _returned.Clear();
        ShowCurrent();
    }

    private void ShowCurrent()
    {
        if (_current == null || _webReady == false || _closed || _closing) return;
        if (_suppressed) { Stop(); return; }
        UpdateRect();
        _enteredAt = DateTimeOffset.Now;
        _startedAt = DateTime.UtcNow;
        _pointerInside = false;
        _leaving = false;
        _lastY = 0;
        _remainingMs = (IsSample(_current) ? 5800 : 5000);
        _shown = true;
        if (!Visible) Show();
        try { Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE); } catch { }
        SendItem(_current, false);
        SendJson(new { type = "notify-show", id = _current.Id, durationMs = HitLifetime.TotalMilliseconds });
        Log.Info($"NOTIFY shown id={_current.Id} app='{_current.AppName}' bounds={Bounds} queued={_queue.Count}");
    }

    private void SendItem(ToastNotificationItem item, bool shown)
    {
        string time = item.ArrivedAt.ToLocalTime().ToString("HH:mm");
        string initial = FirstGrapheme(item.AppName);
        SendJson(new { type = "notify-add", id = item.Id, app = item.AppName, initial, title = item.Title, body = item.Body, time });
    }

    private static bool IsSample(ToastNotificationItem item) => item.Id > 9000000000000000000L;

    private static string FirstGrapheme(string text)
    {
        try
        {
            var e = System.Globalization.StringInfo.GetTextElementEnumerator(text.Trim());
            return e.MoveNext() ? e.GetTextElement() : "•";
        }
        catch { return "•"; }
    }

    private void SendJson(object payload)
    {
        if (!_webReady || _webView.CoreWebView2 == null) return;
        try { _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOut)); }
        catch { }
    }

    private void OnClock()
    {
        if (_closing || _closed || _suppressed || _current == null || _enteredAt == null) return;
        UpdateClock(notify: true);
        if (_leaving)
        {
            if ((DateTime.UtcNow - _startedAt).TotalMilliseconds > 450) DismissNow();
            return;
        }
        if (_shown && (_remainingMs <= 0 || (_pointerInside && (DateTime.UtcNow - _hoverSince) > MaxHover)))
            Complete(false, false);
    }

    private void UpdateClock(bool notify)
    {
        var now = DateTime.UtcNow;
        double elapsed = Math.Max(0, (now - _startedAt).TotalMilliseconds);
        _startedAt = now;
        if (_leaving) return;
        if (_pointerInside) _hoverRemainingMs -= elapsed;
        else _remainingMs -= elapsed;
        _hoverSince = now;
        // 悬停至一分钟，从胶囊边界离场，仍走同样的缓动。
        if (_pointerInside && _shown && now - _collapsedAt > MaxHover)
        {
            double distance = _lastY > 72 ? 6 : Math.Max(0, _lastY - 3 - _regionHeight / _dpr);
            _remainingMs = Math.Min(_remainingMs, distance * 55);
            _hoverRemainingMs = Math.Min(_hoverRemainingMs, _remainingMs);
        }
        if (!notify || !_webReady) return;
        SendJson(new { type = "notify-tick", remainingMs = Math.Max(0, _remainingMs), paused = _pointerInside });
    }

    private void Complete(bool immediate, bool activate)
    {
        if (_current == null) return;
        var item = _current;
        _current = null;
        _enteredAt = null;
        _pointerInside = false;
        _shown = false;
        _leaving = !immediate && _webReady;
        _startedAt = DateTime.UtcNow;
        if (_leaving)
        {
            SendJson(new { type = "notify-collapse" });
            _collapsedAt = DateTime.UtcNow.AddMilliseconds(430);
        }
        else
        {
            if (Visible) Hide();
            SendJson(new { type = "notify-hide" });
        }
        if (activate) TargetClicked?.Invoke(item.LauncherName ?? item.PrimaryId);
    }

    public void DismissNow(bool all = true, string reason = "")
    {
        if (_closed || _closing || (_current == null && !_shown && !_leaving)) return;
        _current = null;
        _enteredAt = null;
        _pointerInside = false;
        _leaving = false;
        _queue.Clear();
        _shown = false;
        if (Visible) Hide();
        SendJson(new { type = "notify-hide" });
        SendJson(new { type = "notify-cleared" });
        Log.Info($"NOTIFY dismissed reason={reason}");
    }

    /// <summary>只在全屏打扰期间丢弃；退出全屏后从最新通知开始展示，而不是一口气播放积压旧消息。</summary>
    public void SetSuppressed(bool suppressed)
    {
        if (_closed || _closing) return;
        _suppressed = suppressed;
        if (suppressed) { DismissNow(); _timer?.Stop(); }
        else if (_stopped && _current == null) { _stopped = false; _timer?.Start(); }
        Log.Info($"NOTIFY suppress={suppressed}");
    }

    public void SetTheme(string theme)
    {
        Theme = theme == "blackgold" ? "blackgold" : "gemini";
        SendJson(new { type = "notify-theme", theme = Theme });
    }

    public async Task AcceptanceProbe(string key)
    {
        if (_webView.CoreWebView2 == null) return;
        if (key == "held")
        {
            Point[]? points = typeof(NotifyForm).Assembly.GetType("P4Ui")?.GetField("NamedPoint")?.GetValue(null) as Point[];
            Point pt = points != null ? points.FirstOrDefault(p => p.X == Bounds.Left + 30 && p.Y == Bounds.Top + 120) : Point.Empty;
            if (pt != Point.Empty)
            {
                _webView.CoreWebView2.Navigate("https://macdock-notify.local/notify.html");
                await Task.Delay(900);
                await _webView.CoreWebView2.ExecuteScriptAsync("window.__namedSession=true");
            }
        }
        await Task.Delay(115);
        string status = await _webView.CoreWebView2.ExecuteScriptAsync("JSON.stringify({kind:document.getElementById('card').className,remaining:window.__notifyDebug.remaining(),paused:window.__notifyDebug.paused(),named:!!window.__namedSession})");
        Log.Info($"NOTIFY probe {key} {status} region={Native.DescribeWindowRegion(Handle)} win={Bounds}");
    }


    // 动画全程只重设圆形 Region，不重设位置。WebView2 仍贴满同一个紧凑窗。
    private void ApplyRegion(JsonElement parts)
    {
        int used = 0;
        IntPtr combined = IntPtr.Zero;
        double s = DeviceDpi / 96.0;
        foreach (var el in parts.EnumerateArray())
        {
            if (used >= 4 || el.ValueKind != JsonValueKind.Object) break;
            if (!TryNum(el, "x", out double x) || !TryNum(el, "y", out double y) || !TryNum(el, "w", out double w) || !TryNum(el, "h", out double h) || !TryNum(el, "r", out double r)) continue;
            // Include the outline's antialiasing and outer arc in the region.
            int l = (int)Math.Floor((PadCss + x - 1.0) * s), t = (int)Math.Floor((TopCss + y - 1.0) * s);
            int rr = (int)Math.Ceiling((PadCss + x + w + 1.0) * s), bb = (int)Math.Ceiling((TopCss + y + h + 1.0) * s);
            if (rr <= l || bb <= t) continue;
            _regionWidth = rr; _regionHeight = bb;
            IntPtr region = Native.CreateRoundRectRgn(l, t, rr, bb, Math.Max(0, (int)Math.Round(r * s)) * 2, Math.Max(0, (int)Math.Round(r * s)) * 2);
            if (region == IntPtr.Zero) continue;
            if (combined == IntPtr.Zero) combined = region;
            else { Native.CombineRgn(combined, combined, region, Native.RGN_OR); Native.DeleteObject(region); }
            used++;
        }
        if (combined == IntPtr.Zero) return;
        if (Native.SetWindowRgn(Handle, combined, true) == 0) Native.DeleteObject(combined);
    }

    private static void ApplyRegion(IntPtr hwnd, double w, double h, bool boundaryRim = false)
    {
        if (!Native.IsWindowVisible(hwnd)) return;
        long exStyle = Native.GetWindowLongPtrSafe(hwnd, -20);
        if ((exStyle & 0x100000) != 0) return; // 测试底窗的 WS_VISIBLE 与真实 show 不是同一个状态。
        double s = Native.GetDpiForWindow(hwnd) / 96.0;
        if (w <= 0 || h <= 0) { Native.SetWindowRgn(hwnd, Native.CreateRectRgn(0, 0, 0, 0), true); return; }
        int l = (int)Math.Round(PadCss * s), t = (int)Math.Round(TopCss * s), rr = (int)Math.Round((PadCss + w) * s), bb = (int)Math.Round((TopCss + h) * s);
        int rad = Math.Max(0, (int)Math.Round(Math.Min(32, Math.Min(w, h) / 2.0) * s));
        IntPtr part = Native.CreateRoundRectRgn(l, t, rr, bb, rad * 2, rad * 2);
        if (part != IntPtr.Zero && Native.SetWindowRgn(hwnd, part, true) == 0) Native.DeleteObject(part);
    }

    private static bool TryNum(JsonElement el, string key, out double val)
    {
        val = 0;
        return el.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out val) && double.IsFinite(val);
    }

    public void Stop()
    {
        _stopped = true;
        _timer?.Stop();
        _regionTimer?.Stop();
        _queue.Clear();
        _current = null;
        _enteredAt = null;
        _shown = false;
        _pointerInside = false;
        if (!_closed) { try { if (Visible) Hide(); } catch { } }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _closing = true;
        Stop();
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _closed = true;
        _webReady = false;
        _timer?.Stop();
        _timer?.Dispose();
        _regionTimer?.Stop();
        _regionTimer?.Dispose();
        _webView.Dispose();
        base.OnFormClosed(e);
    }
}
