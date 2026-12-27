using System.Drawing;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MacDock;

/// <summary>
/// 独立的左上角桌面时间卡片。复刻 IslandForm 的透明窗口、共享 WebView2、拖动和四边四角缩放协议。
/// 不设系统背景类型，不使用 TransparencyKey；时间与农历完全在页面本地计算。
/// </summary>
internal sealed class ClockForm : Form
{
    public const double DefaultWidthCss = 286;
    public const double DefaultHeightCss = 178;
    public const double MinWidthCss = 180;
    public const double MinHeightCss = 110;
    public const double MaxWidthCss = 1200;
    public const double MaxHeightCss = 800;
    private const double LeftMarginCss = 28, TopMarginCss = 56;
    private const double ShadowPadCss = 8, RadiusCss = 26;

    private static readonly HttpClient WeatherHttp = CreateWeatherClient();
    private readonly DockOptions _options;
    private readonly string _wwwRoot, _dataDir, _posFile;
    private readonly WebView2 _webView;
    private readonly System.Windows.Forms.Timer _topMostTimer;
    private readonly System.Windows.Forms.Timer _weatherTimer;
    private object? _lastWeather;
    private object? _lastExitTz;
    private bool _fetchingExitTz;
    private bool _fetchingWeather;

    private static HttpClient CreateWeatherClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        return c;
    }
    private double _dpr = 1.0;
    private double _cardWidthCss = DefaultWidthCss, _cardHeightCss = DefaultHeightCss;
    private bool _dragging, _resizing, _closed, _userHidden, _suppressed;
    private bool _refittingRegion;
    private string _resizeEdge = "";
    private Rectangle _dragStartWin, _resizeStartWin;
    private static readonly JsonSerializerOptions JsonOut = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public ClockForm(DockOptions options)
    {
        _options = options;
        _wwwRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        _dataDir = Path.Combine(AppContext.BaseDirectory, "data");
        _posFile = Path.Combine(_dataDir, "clock-pos.json");
        Text = "MacDockClockCard";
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
        _weatherTimer = new System.Windows.Forms.Timer { Interval = 20 * 60 * 1000 };
        _weatherTimer.Tick += (_, _) => _ = RefreshWeatherAsync();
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
        int x = b.Left + (int)Math.Round(LeftMarginCss * scale);
        int y = Math.Min(b.Bottom - h - 14, b.Top + (int)Math.Round(TopMarginCss * scale));
        rect = new Rectangle(x, Math.Max(b.Top + 12, y), w, h);
    }

    private Rectangle ClampToScreen(Rectangle r)
    {
        var b = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).Bounds;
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
        catch (Exception ex) { Log.Warn("CLOCK pos save failed: " + ex.Message); }
    }

    public void ResetToDefaultPosition()
    {
        if (_closed || IsDisposed) return;
        _dragging = _resizing = false;
        _resizeEdge = "";
        _cardWidthCss = DefaultWidthCss;
        _cardHeightCss = DefaultHeightCss;
        ComputeDefaultRect(_dpr, out var r);
        Bounds = ClampToScreen(r);
        ApplyIdleRegion();
        SendInit();
        SavePosition(Left, Top);
        Log.Info($"CLOCK reset to default {Bounds}");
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
            Log.Info($"CLOCK window bounds={Bounds} dpr={scale:0.###} loaded={loaded}");
        }
        catch (Exception ex) { Log.Error("CLOCK geometry: " + ex.Message); }

        EnableTransparentFrame();
        ApplyIdleRegion();
    }

    private void EnableTransparentFrame()
    {
        try
        {
            var margins = new Native.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            int hr = Native.DwmExtendFrameIntoClientArea(Handle, ref margins);
            Log.Info($"CLOCK DWM extendFrame=0x{hr:X8} => transparent frame");
        }
        catch (Exception ex) { Log.Error("CLOCK DWM frame exception: " + ex.Message); }
        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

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
            if (_closed || IsDisposed) return;
            await _webView.EnsureCoreWebView2Async(env);
            if (_closed || IsDisposed) return;
            var core = _webView.CoreWebView2;
            Log.Info($"CLOCK WEBVIEW2 ready browser={env.BrowserVersionString}");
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
            s.IsBuiltInErrorPageEnabled = true;
            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationCompleted += (_, ev) =>
            {
                if (ev.IsSuccess) Log.Info("CLOCK READY");
                else Log.Warn($"CLOCK navigation failed status={ev.WebErrorStatus}");
            };
            core.SetVirtualHostNameToFolderMapping("macdock.local", _wwwRoot, CoreWebView2HostResourceAccessKind.Allow);
            core.Navigate("https://macdock.local/clock.html");
        }
        catch (Exception ex) { Log.Error("CLOCK WebView2 init failed: " + ex); }
    }

    private void SendInit()
    {
        if (_closed || IsDisposed || _webView.CoreWebView2 == null) return;
        SendJson(new
        {
            type = "clock-init",
            width = _cardWidthCss,
            height = _cardHeightCss,
            padding = ShadowPadCss,
            radius = RadiusCss,
            theme = _options.Theme ?? "gemini",
        });
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_closed || IsDisposed) return;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            string type = root.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "") : "";
            switch (type)
            {
                case "clock-ready":
                    SendInit();
                    if (_lastWeather != null) SendJson(_lastWeather);
                    if (_lastExitTz != null) SendJson(_lastExitTz);
                    _weatherTimer.Start();
                    _ = RefreshWeatherAsync();
                    _ = RefreshExitTzAsync();
                    Log.Info($"CLOCK PAGE READY dpr={root.GetProperty("dpr")} dims={root.GetProperty("w")}x{root.GetProperty("h")} client={ClientSize.Width}x{ClientSize.Height}");
                    break;
                case "clock-refresh-weather":
                    _ = RefreshWeatherAsync(force: true);
                    _ = RefreshExitTzAsync();
                    break;
                case "clock-refresh-exit":
                    _ = RefreshExitTzAsync();
                    break;
                case "clock-region":
                    if (!_dragging && !_resizing && root.TryGetProperty("parts", out var partsEl) && partsEl.ValueKind == JsonValueKind.Array)
                        ApplyRegionFromJson(partsEl);
                    break;
                case "clock-drag-start":
                    _dragging = true;
                    _dragStartWin = Bounds;
                    break;
                case "clock-drag-move":
                    if (_dragging && TryNum(root, "dx", out double dx) && TryNum(root, "dy", out double dy))
                        Bounds = ClampToScreen(new Rectangle(_dragStartWin.X + (int)Math.Round(dx), _dragStartWin.Y + (int)Math.Round(dy), _dragStartWin.Width, _dragStartWin.Height));
                    break;
                case "clock-drag-end":
                    if (_dragging)
                    {
                        _dragging = false;
                        SavePosition(Left, Top);
                    }
                    break;
                case "clock-resize-start":
                    _resizing = true;
                    _resizeEdge = root.TryGetProperty("edge", out var edgeEl) ? (edgeEl.GetString() ?? "") : "";
                    _resizeStartWin = Bounds;
                    break;
                case "clock-resize-move":
                    if (_resizing && TryNum(root, "dx", out double rdx) && TryNum(root, "dy", out double rdy))
                        ResizeMove(rdx, rdy);
                    break;
                case "clock-resize-layout":
                    if (!_dragging && !_resizing) ApplyIdleRegion();
                    break;
                case "clock-resize-end":
                    if (_resizing)
                    {
                        _resizing = false;
                        _resizeEdge = "";
                        SavePosition(Left, Top);
                    }
                    break;
                case "clock-reset":
                    if (!_dragging && !_resizing) ResetToDefaultPosition();
                    break;
                case "clock-log":
                    Log.Warn("CLOCK JS " + (root.TryGetProperty("message", out var m) ? m.GetString() : ""));
                    break;
            }
        }
        catch (Exception ex) { Log.Warn($"CLOCK message failed: {ex.Message}"); }
    }

    private async Task RefreshExitTzAsync()
    {
        if (_fetchingExitTz || _closed || IsDisposed) return;
        _fetchingExitTz = true;
        try
        {
            string city = "", country = "", tz = "";
            int offsetSec = int.MinValue;
            try
            {
                string json = await WeatherHttp.GetStringAsync("http://ip-api.com/json/?fields=status,countryCode,city,timezone,offset").ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var r = doc.RootElement;
                if (r.TryGetProperty("status", out var st) && st.GetString() == "success")
                {
                    city = r.TryGetProperty("city", out var c) ? c.GetString() ?? "" : "";
                    country = r.TryGetProperty("countryCode", out var cc) ? cc.GetString() ?? "" : "";
                    tz = r.TryGetProperty("timezone", out var t) ? t.GetString() ?? "" : "";
                    if (r.TryGetProperty("offset", out var off) && off.TryGetInt32(out int ov)) offsetSec = ov;
                }
            }
            catch { }

            if (offsetSec == int.MinValue)
            {
                try
                {
                    string json = await WeatherHttp.GetStringAsync("https://ipwho.is/").ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    var r = doc.RootElement;
                    if (r.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True)
                    {
                        city = r.TryGetProperty("city", out var c) ? c.GetString() ?? "" : "";
                        country = r.TryGetProperty("country_code", out var cc) ? cc.GetString() ?? "" : "";
                        if (r.TryGetProperty("timezone", out var tzEl) && tzEl.ValueKind == JsonValueKind.Object)
                        {
                            tz = tzEl.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "";
                            if (tzEl.TryGetProperty("offset", out var off) && off.TryGetInt32(out int ov)) offsetSec = ov;
                        }
                    }
                }
                catch { }
            }

            if (offsetSec != int.MinValue && !_closed && !IsDisposed)
            {
                string label = string.IsNullOrWhiteSpace(city) ? (string.IsNullOrWhiteSpace(country) ? tz : country)
                    : (string.IsNullOrWhiteSpace(country) ? city : $"{city}({country})");
                _lastExitTz = new { type = "clock-exit-tz", city = label, timezone = tz, offsetSec };
                Log.Info($"CLOCK EXIT_TZ {label} tz={tz} offset={offsetSec}s");
                if (IsHandleCreated) BeginInvoke(new Action(() => SendJson(_lastExitTz)));
            }
        }
        catch (Exception ex) { Log.Warn("CLOCK exit tz failed: " + ex.Message); }
        finally { _fetchingExitTz = false; }
    }

    private async Task RefreshWeatherAsync(bool force = false)
    {
        if (_fetchingWeather || _closed || IsDisposed) return;
        _fetchingWeather = true;
        try
        {
            string city = "";
            double lat = 0, lon = 0;

            // 1) 国内直连定位（绕过海外代理拿真实所在城市）
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                byte[] bytes = await WeatherHttp.GetByteArrayAsync("https://whois.pconline.com.cn/ipJson.jsp?json=true").ConfigureAwait(false);
                string raw = Encoding.GetEncoding("GBK").GetString(bytes).Trim();
                using var ipDoc = JsonDocument.Parse(raw);
                if (ipDoc.RootElement.TryGetProperty("city", out var cEl))
                    city = (cEl.GetString() ?? "").Trim();
            }
            catch { }

            if (!string.IsNullOrEmpty(city))
            {
                string shortCity = city.TrimEnd('市', '区', '县');
                string geoUrl = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(shortCity)}&count=1&language=zh&format=json";
                string geoJson = await WeatherHttp.GetStringAsync(geoUrl).ConfigureAwait(false);
                using var geoDoc = JsonDocument.Parse(geoJson);
                if (geoDoc.RootElement.TryGetProperty("results", out var res) && res.ValueKind == JsonValueKind.Array && res.GetArrayLength() > 0)
                {
                    var first = res[0];
                    lat = first.GetProperty("latitude").GetDouble();
                    lon = first.GetProperty("longitude").GetDouble();
                    if (first.TryGetProperty("name", out var nEl) && !string.IsNullOrWhiteSpace(nEl.GetString()))
                        city = nEl.GetString()!;
                }
            }

            // 兜底：若国内定位失败则走 ip-api
            if (lat == 0 && lon == 0)
            {
                string ipJson = await WeatherHttp.GetStringAsync("http://ip-api.com/json/?lang=zh-CN").ConfigureAwait(false);
                using var doc = JsonDocument.Parse(ipJson);
                city = doc.RootElement.TryGetProperty("city", out var cEl) ? (cEl.GetString() ?? "本地") : "本地";
                lat = doc.RootElement.GetProperty("lat").GetDouble();
                lon = doc.RootElement.GetProperty("lon").GetDouble();
            }

            string weatherUrl = $"https://api.open-meteo.com/v1/forecast?latitude={lat:0.####}&longitude={lon:0.####}&current=temperature_2m,weather_code&daily=temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=1";
            string wJson = await WeatherHttp.GetStringAsync(weatherUrl).ConfigureAwait(false);
            using var wDoc = JsonDocument.Parse(wJson);
            var cur = wDoc.RootElement.GetProperty("current");
            double temp = cur.GetProperty("temperature_2m").GetDouble();
            int code = cur.GetProperty("weather_code").GetInt32();
            double hi = temp, lo = temp;
            if (wDoc.RootElement.TryGetProperty("daily", out var daily))
            {
                if (daily.TryGetProperty("temperature_2m_max", out var mx) && mx.GetArrayLength() > 0) hi = mx[0].GetDouble();
                if (daily.TryGetProperty("temperature_2m_min", out var mn) && mn.GetArrayLength() > 0) lo = mn[0].GetDouble();
            }

            var (icon, desc) = DescribeWmoCode(code);
            string cleanCity = city.TrimEnd('市');
            var payload = new
            {
                type = "clock-weather",
                city = cleanCity,
                temp = (int)Math.Round(temp),
                hi = (int)Math.Round(hi),
                lo = (int)Math.Round(lo),
                icon,
                desc,
            };
            _lastWeather = payload;
            if (!_closed && !IsDisposed && IsHandleCreated)
            {
                BeginInvoke(new Action(() => SendJson(payload)));
                Log.Info($"CLOCK WEATHER {cleanCity} {payload.temp}C {desc} ({payload.lo}~{payload.hi}C)");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("CLOCK weather fetch failed: " + ex.Message);
        }
        finally
        {
            _fetchingWeather = false;
        }
    }

    private static (string Icon, string Desc) DescribeWmoCode(int code) => code switch
    {
        0 => ("☀️", "晴"),
        1 => ("🌤️", "大部晴"),
        2 => ("⛅", "多云"),
        3 => ("☁️", "阴"),
        45 or 48 => ("🌫️", "雾"),
        51 or 53 or 55 => ("🌦️", "毛毛雨"),
        61 => ("🌧️", "小雨"),
        63 => ("🌧️", "中雨"),
        65 => ("🌧️", "大雨"),
        66 or 67 => ("🌨️", "冻雨"),
        71 => ("❄️", "小雪"),
        73 => ("❄️", "中雪"),
        75 or 77 => ("❄️", "大雪"),
        80 or 81 or 82 => ("🌦️", "阵雨"),
        85 or 86 => ("🌨️", "阵雪"),
        95 or 96 or 99 => ("⛈️", "雷阵雨"),
        _ => ("⛅", "多云"),
    };

    private void ResizeMove(double dx, double dy)
    {
        if (!_resizing || string.IsNullOrEmpty(_resizeEdge)) return;
        double s = _dpr > 0 ? _dpr : 1.0;
        int minW = (int)Math.Round((MinWidthCss + 2 * ShadowPadCss) * s);
        int maxW = (int)Math.Round((MaxWidthCss + 2 * ShadowPadCss) * s);
        int minH = (int)Math.Round((MinHeightCss + 2 * ShadowPadCss) * s);
        int maxH = (int)Math.Round((MaxHeightCss + 2 * ShadowPadCss) * s);
        var screen = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).Bounds;
        int l = _resizeStartWin.Left, t = _resizeStartWin.Top, r = _resizeStartWin.Right, b = _resizeStartWin.Bottom;
        if (_resizeEdge.Contains('e')) r = Math.Clamp(r + (int)Math.Round(dx), l + minW, Math.Min(l + maxW, screen.Right));
        if (_resizeEdge.Contains('w')) l = Math.Clamp(l + (int)Math.Round(dx), Math.Max(r - maxW, screen.Left), r - minW);
        if (_resizeEdge.Contains('s')) b = Math.Clamp(b + (int)Math.Round(dy), t + minH, Math.Min(t + maxH, screen.Bottom));
        if (_resizeEdge.Contains('n')) t = Math.Clamp(t + (int)Math.Round(dy), Math.Max(b - maxH, screen.Top), b - minH);
        var next = new Rectangle(l, t, r - l, b - t);
        Bounds = next;
        _cardWidthCss = Math.Clamp(next.Width / s - 2 * ShadowPadCss, MinWidthCss, MaxWidthCss);
        _cardHeightCss = Math.Clamp(next.Height / s - 2 * ShadowPadCss, MinHeightCss, MaxHeightCss);
        ApplyIdleRegion();
    }

    private void ApplyIdleRegion()
    {
        int w = ClientSize.Width, h = ClientSize.Height;
        if (w <= 2 || h <= 2) return;
        double s = _dpr > 0 ? _dpr : 1.0;
        int rad = (int)Math.Round(RadiusCss * s);
        IntPtr rgn = Native.CreateRoundRectRgn(0, 0, w + 1, h + 1, rad * 2, rad * 2);
        if (rgn != IntPtr.Zero && Native.SetWindowRgn(Handle, rgn, true) == 0)
            Native.DeleteObject(rgn);
    }

    private void ApplyRegionFromJson(JsonElement partsEl)
    {
        ApplyIdleRegion();
    }

    private static bool TryNum(JsonElement el, string name, out double value)
    {
        value = 0;
        return el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out value) && double.IsFinite(value);
    }

    public void SendJson(object payload)
    {
        try { _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOut)); }
        catch { }
    }

    private void ApplyVisibility()
    {
        if (_closed || IsDisposed) return;
        if (_userHidden || _suppressed)
        {
            if (Visible) Hide();
        }
        else if (!Visible) Show();
    }

    public void SetVisibleForFullscreen(bool visible)
    {
        _suppressed = !visible;
        ApplyVisibility();
    }

    public void ToggleVisible()
    {
        _userHidden = !_userHidden;
        ApplyVisibility();
        Log.Info($"CLOCK user hidden={_userHidden} fullscreenSuppressed={_suppressed}");
    }

    public void Reload()
    {
        if (_closed || IsDisposed || _webView.CoreWebView2 == null) return;
        _dragging = _resizing = false;
        _resizeEdge = "";
        try { _webView.CoreWebView2.Navigate("https://macdock.local/clock.html"); } catch { }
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
