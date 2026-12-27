using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MacDock;

/// <summary>B站热搜与创作看板。Hotword 请求与 CLI 解析均在宿主进行，页面只负责渲染。</summary>
internal sealed class BiliForm : Form
{
    private const double DefaultWidthCss = 275, DefaultHeightCss = 340;
    private const double MinWidthCss = 200, MinHeightCss = 180, MaxWidthCss = 1200, MaxHeightCss = 1800;
    private const double ShadowPadCss = 8, RadiusCss = 26;
    public const int HotRefreshIntervalMs = 10 * 60 * 1000;
    private const string HotUrl = "https://api.bilibili.com/x/web-interface/wbi/search/square?limit=10";
    private const string HotFallbackUrl = "https://s.search.bilibili.com/main/hotword";
    private static readonly string[] EntryUrls =
    [
        "https://member.bilibili.com/platform/home", "https://t.bilibili.com", "https://message.bilibili.com",
    ];
    private static readonly string[] CliNames = ["bili.cmd", "bili.exe", "bili.bat", "bili.ps1", "bili"];
    private static readonly JsonSerializerOptions JsonOut = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly HttpClient Web = CreateHttpClient();
    private static HttpClient CreateHttpClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        return c;
    }
    private readonly string _wwwRoot, _dataDir, _posFile;
    private readonly WebView2 _webView;
    private readonly System.Windows.Forms.Timer _topMostTimer, _hotTimer;
    private readonly CancellationTokenSource _lifetime = new();
    private string _theme = "starlight", _resizeEdge = "", _tab = "hot", _boardStatus = "创作快捷入口 · 本地 CLI 按需加载";
    private Rectangle _dragStartWin, _resizeStartWin;
    private double _dpr = 1, _cardWidthCss = DefaultWidthCss, _cardHeightCss = DefaultHeightCss;
    private bool _dragging, _resizing, _closed, _userHidden, _suppressed, _coreReady, _pageReady, _refittingRegion;
    private bool _fetchingHot, _fetchingBoard;
    private (object Body, string Tag)? _hotState;
    private (object Body, string Tag)? _boardState;

    public BiliForm(string wwwRoot, string dataDir, CoreWebView2Environment env)
    {
        _wwwRoot = wwwRoot; _dataDir = dataDir; _posFile = Path.Combine(dataDir, "bili-pos.json");
        Text = "MacDockBiliCard";
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
        TopMost = false; AutoScaleMode = AutoScaleMode.None; BackColor = Color.Black; DoubleBuffered = true;
        _webView = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Transparent, TabStop = false };
        Controls.Add(_webView);
        _topMostTimer = new System.Windows.Forms.Timer { Interval = 400 };
        _topMostTimer.Tick += (_, _) => { };
        _hotTimer = new System.Windows.Forms.Timer { Interval = HotRefreshIntervalMs };
        _hotTimer.Tick += (_, _) => { if (!_fetchingHot) _ = RefreshHotAsync(); };
        Shown += async (_, _) =>
        {
            try { await InitializeWebViewAsync(env, _lifetime.Token); }
            catch (Exception ex) { Log.Warn("BILI init failed: " + ex.Message); }
        };
        FormClosed += (_, _) => { _lifetime.Cancel(); _lifetime.Dispose(); _topMostTimer.Dispose(); _hotTimer.Dispose(); };
    }

    private static HttpClient CreateWebClient()
    {
        var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(7) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        // 直接指定 Accept，不尝试注入 Referer；部分 bili CLI 也会在关闭前读取 HttpClient 请求头。
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json,text/plain,*/*");
        return client;
    }

    public void ApplyTheme(string theme)
    {
        _theme = string.Equals(theme, "blackgold", StringComparison.OrdinalIgnoreCase) ? "blackgold" : "starlight";
        SendJson(new { type = "theme", theme = _theme });
    }

    public void SetFullscreenHidden(bool hidden) { _suppressed = hidden; ApplyVisibility(); }
    public void SetUserVisible(bool visible) { _userHidden = !visible; ApplyVisibility(); }

    public void ResetToDefaultPosition()
    {
        if (_closed || IsDisposed || !IsHandleCreated) return;
        _dragging = _resizing = false; _resizeEdge = "";
        _cardWidthCss = DefaultWidthCss; _cardHeightCss = DefaultHeightCss;
        _dpr = Native.GetDpiForWindow(Handle) / 96.0;
        if (_dpr <= 0) _dpr = DeviceDpi / 96.0;
        Bounds = ClampToScreen(DefaultRect(2805, 655));
        FitShadowRegion(); SendInit(); SavePosition(); Log.Info($"BILI reset to default {Bounds}");
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closed)
        {
            _closed = true; _lifetime.Cancel(); _topMostTimer.Stop(); _hotTimer.Stop(); _dragging = _resizing = false;
            try { SavePosition(); } catch (Exception ex) { Log.Warn("BILI pos save failed: " + ex.Message); }
        }
        base.OnFormClosing(e);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        try
        {
            _dpr = Native.GetDpiForWindow(Handle) / 96.0;
            if (_dpr <= 0) _dpr = DeviceDpi / 96.0;
            TryLoadSavedPosition(out var p);
            Bounds = ClampToScreen(DefaultRect(p.X, p.Y));
            Log.Info($"BILI window bounds={Bounds} dpr={_dpr:0.###}");
        }
        catch (Exception ex) { Log.Warn("BILI geometry: " + ex.Message); }
        try
        {
            var margins = new Native.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            Native.DwmExtendFrameIntoClientArea(Handle, ref margins);
        }
        catch (Exception ex) { Log.Warn("BILI DwmExtendFrame failed: " + ex.Message); }
        FitShadowRegion();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW: 从 Alt+Tab 隐藏
            return cp;
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    private async Task InitializeWebViewAsync(CoreWebView2Environment env, CancellationToken token)
    {
        await _webView.EnsureCoreWebView2Async(env);
        if (_closed || IsDisposed || token.IsCancellationRequested) return;
        var core = _webView.CoreWebView2;
        _coreReady = true;
        _webView.DefaultBackgroundColor = Color.Transparent; _webView.AllowExternalDrop = false;
        var settings = core.Settings;
        settings.AreDefaultContextMenusEnabled = false; settings.AreDevToolsEnabled = false;
        settings.IsStatusBarEnabled = false; settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsZoomControlEnabled = false; settings.IsPinchZoomEnabled = false;
        settings.IsSwipeNavigationEnabled = false; settings.IsBuiltInErrorPageEnabled = true;
        settings.IsWebMessageEnabled = true;
        core.WebMessageReceived += OnWebMessageReceived;
        core.NewWindowRequested += OnNewWindowRequested;
        core.NavigationStarting += OnNavigationStarting;
        core.NavigationCompleted += (_, ev) =>
        {
            if (ev.IsSuccess) Log.Info("BILI READY");
            else Log.Warn($"BILI navigation failed status={ev.WebErrorStatus}");
        };
        core.SetVirtualHostNameToFolderMapping("macdock.local", _wwwRoot, CoreWebView2HostResourceAccessKind.Allow);
        core.Navigate("https://macdock.local/bili.html");
    }

    private Rectangle DefaultRect(int x, int y)
    {
        double dpiScale = Math.Max(_dpr, DeviceDpi / 96.0);
        int w = (int)Math.Round((_cardWidthCss + 2 * ShadowPadCss) * dpiScale);
        int h = (int)Math.Round((_cardHeightCss + 2 * ShadowPadCss) * dpiScale);
        return new Rectangle(x, y, w, h);
    }

    private static Rectangle ClampToScreen(Rectangle r)
    {
        var screen = Screen.FromRectangle(r).WorkingArea;
        if (r.Width > screen.Width || r.Height > screen.Height) return r;
        return new Rectangle(Math.Max(screen.Left, Math.Min(screen.Right - r.Width, r.X)),
            Math.Max(screen.Top, Math.Min(screen.Bottom - r.Height, r.Y)), r.Width, r.Height);
    }

    private bool TryLoadSavedPosition(out Point p)
    {
        p = new Point(2830, 635);
        try
        {
            if (!File.Exists(_posFile)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(_posFile));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("w", out var wEl) && wEl.TryGetDouble(out double wCss) && double.IsFinite(wCss))
                _cardWidthCss = Math.Clamp(wCss, MinWidthCss, MaxWidthCss);
            if (root.TryGetProperty("h", out var hEl) && hEl.TryGetDouble(out double hCss) && double.IsFinite(hCss))
                _cardHeightCss = Math.Clamp(hCss, MinHeightCss, MaxHeightCss);
            if (!TryNum(root, "x", out double x) || !TryNum(root, "y", out double y)) return false;
            p = new Point((int)Math.Round(x), (int)Math.Round(y));
            return true;
        }
        catch { return false; }
    }

    private void SavePosition()
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            string tmp = _posFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(new
                {
                    x = Left, y = Top, w = Math.Round(_cardWidthCss, 1), h = Math.Round(_cardHeightCss, 1),
                    savedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                }, JsonOut), new UTF8Encoding(false));
                File.Move(tmp, _posFile, true);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
        catch (Exception ex) { Log.Warn("BILI pos save failed: " + ex.Message); }
    }

    private void SendInit()
    {
        SendJson(new { type = "bili-init", width = _cardWidthCss, height = _cardHeightCss, padding = ShadowPadCss, radius = RadiusCss, theme = _theme, tab = _tab, hot = _hotState?.Body, board = _boardState?.Body, busy = _tab == "hot" ? _fetchingHot : _fetchingBoard });
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_closed || IsDisposed) return;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            string type = root.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "";
            switch (type)
            {
                case "bili-ready":
                    _pageReady = true; SendInit(); _hotTimer.Start(); _ = RefreshHotAsync();
                    break;
                case "bili-tab":
                    _tab = root.TryGetProperty("tab", out var tabEl) && tabEl.GetString() == "board" ? "board" : "hot";
                    SendJson(new { type = "bili-tab", tab = _tab });
                    SendJson(new { type = "bili-busy", busy = _tab == "hot" ? _fetchingHot : _fetchingBoard });
                    if (_tab == "board") _ = RefreshBoardAsync(); else if (_hotState == null) _ = RefreshHotAsync();
                    break;
                case "bili-refresh":
                    _tab = root.TryGetProperty("tab", out var askTab) && askTab.GetString() == "board" ? "board" : "hot";
                    if (_tab == "board") _ = RefreshBoardAsync(force: true); else _ = RefreshHotAsync(force: true);
                    break;
                case "bili-open":
                    if (root.TryGetProperty("url", out var urlEl) && urlEl.GetString() is string url) OpenInBrowser(url);
                    break;
                case "bili-drag-start": _dragging = true; _dragStartWin = Bounds; break;
                case "bili-drag-move":
                    if (_dragging && TryNum(root, "dx", out double dx) && TryNum(root, "dy", out double dy) && !_refittingRegion)
                        Bounds = ClampToScreen(new Rectangle(_dragStartWin.X + (int)Math.Round(dx), _dragStartWin.Y + (int)Math.Round(dy), _dragStartWin.Width, _dragStartWin.Height));
                    break;
                case "bili-drag-end": if (_dragging) { _dragging = false; SavePosition(); } break;
                case "bili-resize-start":
                    _resizeEdge = root.TryGetProperty("edge", out var edgeEl) ? edgeEl.GetString() ?? "" : "";
                    if (IsValidResizeEdge(_resizeEdge)) { _resizing = true; _resizeStartWin = Bounds; FitShadowRegion(); }
                    break;
                case "bili-resize-move":
                    if (_resizing && TryNum(root, "dx", out double rdx) && TryNum(root, "dy", out double rdy)) ResizeMove(rdx, rdy);
                    break;
                case "bili-resize-layout": if (!_dragging && !_resizing) FitShadowRegion(); break;
                case "bili-resize-end":
                    if (_resizing) { _resizing = false; _resizeEdge = ""; SavePosition(); FitShadowRegion(); }
                    break;
                case "bili-reset": if (!_dragging && !_resizing) ResetToDefaultPosition(); break;
                case "bili-log": Log.Warn("BILI JS " + (root.TryGetProperty("message", out var m) ? m.GetString() : "")); break;
            }
        }
        catch (Exception ex) { Log.Warn("BILI message failed: " + ex.Message); }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (!_closed && !_dragging && !_resizing) FitShadowRegion();
    }

    private void FitShadowRegion()
    {
        if (_closed || IsDisposed || !IsHandleCreated) return;
        int w = ClientSize.Width, h = ClientSize.Height;
        if (w <= 2 || h <= 2) return;
        int k = (int)Math.Round(RadiusCss * Math.Max(0.1, _dpr));
        IntPtr rgn = Native.CreateRoundRectRgn(0, 0, w + 1, h + 1, k * 2, k * 2);
        if (rgn != IntPtr.Zero && Native.SetWindowRgn(Handle, rgn, true) == 0) Native.DeleteObject(rgn);
    }

    private void ResizeMove(double dx, double dy)
    {
        if (!_resizing || !IsValidResizeEdge(_resizeEdge) || _dpr <= 0) return;
        double s = _dpr;
        int minW = (int)Math.Round((MinWidthCss + 2 * ShadowPadCss) * s), maxW = (int)Math.Round((MaxWidthCss + 2 * ShadowPadCss) * s);
        int minH = (int)Math.Round((MinHeightCss + 2 * ShadowPadCss) * s), maxH = (int)Math.Round((MaxHeightCss + 2 * ShadowPadCss) * s);
        var screen = Screen.FromRectangle(_resizeStartWin).WorkingArea;
        int l = _resizeStartWin.Left, t = _resizeStartWin.Top, r = _resizeStartWin.Right, b = _resizeStartWin.Bottom;
        if (_resizeEdge.Contains('e')) r = Math.Clamp(r + (int)Math.Round(dx), l + minW, Math.Min(l + maxW, Math.Max(r, screen.Right)));
        if (_resizeEdge.Contains('w')) l = Math.Clamp(l + (int)Math.Round(dx), Math.Max(r - maxW, Math.Min(l, screen.Left)), r - minW);
        if (_resizeEdge.Contains('s')) b = Math.Clamp(b + (int)Math.Round(dy), t + minH, Math.Min(t + maxH, Math.Max(b, screen.Bottom)));
        if (_resizeEdge.Contains('n')) t = Math.Clamp(t + (int)Math.Round(dy), Math.Max(b - maxH, Math.Min(t, screen.Top)), b - minH);
        var next = new Rectangle(l, t, r - l, b - t); Bounds = next;
        _cardWidthCss = Math.Clamp(next.Width / s - 2 * ShadowPadCss, MinWidthCss, MaxWidthCss);
        _cardHeightCss = Math.Clamp(next.Height / s - 2 * ShadowPadCss, MinHeightCss, MaxHeightCss);
        FitShadowRegion(); SendInit();
    }

    private static bool IsValidResizeEdge(string edge) => edge is "n" or "s" or "e" or "w" or "ne" or "nw" or "se" or "sw";

    private void SendBusy()
    {
        SendJson(new { type = "bili-busy", busy = _tab == "hot" ? _fetchingHot : _fetchingBoard });
    }

    private async Task RefreshHotAsync(bool force = false)
    {
        if (_fetchingHot || _closed || IsDisposed) return;
        if (!force && _hotState.HasValue) { SendHot(); return; }
        _fetchingHot = true; _hotTimer.Stop(); SendBusy();
        try
        {
            object body = await LoadHotAsync(_lifetime.Token);
            string source = "B站 · 实时热搜";
            foreach (var url in new[] { HotUrl, HotFallbackUrl })
            {
                try
                {
                    using var response = await Web.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, _lifetime.Token);
                    response.EnsureSuccessStatusCode();
                    using var stream = await response.Content.ReadAsStreamAsync(_lifetime.Token);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: _lifetime.Token);
                    var list = ParseHotWords(doc.RootElement, out string? endpointSource);
                    if (list == null) continue;
                    body = new { type = "bili-hot", source = endpointSource ?? source, items = list };
                    break;
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { throw; }
                catch (Exception ex) { Log.Warn("BILI hot endpoint: " + ex.Message); }
            }
            _hotState = (body, source);
            if (!_closed && !IsDisposed) SendHot();
        }
        catch (OperationCanceledException) { }
        finally
        {
            _fetchingHot = false;
            if (!_closed && !IsDisposed) { SendBusy(); _hotTimer.Start(); }
        }
    }

    private async Task<object> LoadHotAsync(CancellationToken token)
    {
        foreach (var url in new[] { HotUrl, HotFallbackUrl })
        {
            try
            {
                using var response = await Web.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                using var stream = await response.Content.ReadAsStreamAsync(token);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: token);
                var list = ParseHotWords(doc.RootElement, out string? source);
                if (list != null) return new { type = "bili-hot", source = source!, items = list };
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { Log.Warn("BILI hot endpoint: " + ex.Message); }
        }
        return new { type = "bili-hot", source = "暂时打探不到热搜 · 稍后点刷新", items = Array.Empty<BiliTrend>() };
    }

    private void SendHot()
    {
        if (_hotState?.Body is { } body) SendJson(body);
    }

    private sealed record BiliTrend(string Keyword, string SearchKeyword, string Tag);

    private static List<BiliTrend>? ParseHotWords(JsonElement root, out string? source)
    {
        source = null;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data)) return null;
        JsonElement[] list = [];
        if (data.ValueKind == JsonValueKind.Array) list = data.EnumerateArray().ToArray();
        else if (data.ValueKind == JsonValueKind.Object)
        {
            if (data.TryGetProperty("trending", out var trending) && trending.ValueKind == JsonValueKind.Object && trending.TryGetProperty("list", out var trendingList) && trendingList.ValueKind == JsonValueKind.Array)
            {
                list = trendingList.EnumerateArray().ToArray(); source = "B站 · 实时热搜";
            }
            else if (data.TryGetProperty("trending_list", out var fallback) && fallback.ValueKind == JsonValueKind.Array)
            {
                list = fallback.EnumerateArray().ToArray(); source = "B站 · 备用热搜榜";
            }
            else if (data.TryGetProperty("list", out var dataList) && dataList.ValueKind == JsonValueKind.Array)
            {
                list = dataList.EnumerateArray().ToArray();
            }
        }
        var result = new List<BiliTrend>(10);
        foreach (var item in list.Take(100))
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string word = JsonText(item, "show_name"), search = JsonText(item, "keyword");
            if (word.Length == 0) word = search;
            if (search.Length == 0) search = word;
            if (word.Length == 0 || result.Any(x => x.Keyword == word)) continue;
            int icon = JsonInt(item, "icon_type");
            string tag = icon == 1 ? "热" : icon == 3 ? "新" : icon == 7 ? "梗" : "";
            result.Add(new BiliTrend(word, search, tag));
            if (result.Count == 10) break;
        }
        return result.Count > 0 ? result : null;
    }

    private static string JsonText(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()?.Trim() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            _ => "",
        };
    }

    private static int JsonInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
        return v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out n) ? n : 0;
    }

    private async Task RefreshBoardAsync(bool force = false)
    {
        if (_fetchingBoard || _closed || IsDisposed) return;
        if (!force && _boardState.HasValue) { SendBoard(); return; }
        _fetchingBoard = true; SendBusy();
        try
        {
            var entry = FindCli();
            if (entry != null)
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                    cts.CancelAfter(TimeSpan.FromSeconds(18));
                    using var report = await ReadCliAsync(entry, cts.Token);
                    if (report?.RootElement.ValueKind == JsonValueKind.Object && report.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True && report.RootElement.TryGetProperty("data", out var data))
                    {
                        var metrics = ReadMetrics(data, out string summaryStatus);
                        if (metrics != null)
                        {
                            _boardState = (new { type = "bili-board", status = summaryStatus, metrics }, "CLI");
                            _boardStatus = summaryStatus;
                        }
                    }
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { throw; }
                catch (Exception ex) { Log.Warn("BILI CLI read: " + ex.Message); }
            }
            _boardState ??= (new { type = "bili-board", status = _boardStatus }, "入口");
            if (!_closed && !IsDisposed) SendBoard();
        }
        catch (OperationCanceledException) { }
        finally
        {
            _fetchingBoard = false;
            if (!_closed && !IsDisposed) SendBusy();
        }
    }

    private void SendBoard()
    {
        if (_boardState?.Body is { } body) SendJson(body);
    }

    // 精确优先：常见安装路径与当前 PATH，再尝试命令行发现；不递归用户目录，也不执行 profile/alias。
    private static string? FindCli()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var candidates = new List<string>();
        void AddDir(string dir)
        {
            foreach (var name in CliNames) candidates.Add(Path.Combine(dir, name));
        }
        AddDir(Path.Combine(appData, "Python", "Scripts"));
        try
        {
            string pyRoot = Path.Combine(appData, "Python");
            if (Directory.Exists(pyRoot))
                foreach (var pyVer in Directory.EnumerateDirectories(pyRoot, "Python*"))
                    AddDir(Path.Combine(pyVer, "Scripts"));
        }
        catch { }
        AddDir(Path.Combine(appData, "npm"));
        AddDir(Path.Combine(home, ".local", "bin"));
        AddDir(Path.Combine(home, ".cargo", "bin"));
        AddDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "bili-cli"));
        string? existing = candidates.Where(File.Exists).FirstOrDefault();
        if (existing != null) return existing;
        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in CliNames)
            {
                try
                {
                    if (Path.IsPathFullyQualified(dir) && File.Exists(Path.Combine(dir, name))) return Path.Combine(dir, name);
                }
                catch (ArgumentException) { }
            }
        }
        return null;
    }

    private static async Task<JsonDocument?> ReadCliAsync(string exe, CancellationToken token)
    {
        ProcessStartInfo info;
        const string venvPy = @"D:\bili-cli-venv\Scripts\python.exe";
        const string venvMain = @"D:\bili-cli-venv\bili_main.py";
        if (File.Exists(venvPy) && File.Exists(venvMain))
        {
            info = new ProcessStartInfo { FileName = venvPy };
            info.ArgumentList.Add(venvMain);
            info.ArgumentList.Add("data");
            info.ArgumentList.Add("overview");
        }
        else if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            info = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", "/d /s /c \"\"" + exe + "\" data overview\"");
        }
        else if (exe.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            info = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + exe + "\" data overview");
        }
        else
        {
            info = new ProcessStartInfo { FileName = exe };
            info.ArgumentList.Add("data"); info.ArgumentList.Add("overview");
        }
        info.UseShellExecute = false; info.CreateNoWindow = true;
        info.RedirectStandardOutput = true; info.RedirectStandardError = true;
        info.StandardOutputEncoding = Encoding.UTF8;
        info.StandardErrorEncoding = Encoding.UTF8;
        info.Environment["PYTHONUTF8"] = "1";
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        info.WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        using var process = new Process { StartInfo = info };
        if (!process.Start()) return null;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(token);
        Task<string> stderr = process.StandardError.ReadToEndAsync(token);
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) { try { process.Kill(entireProcessTree: true); } catch { } }
            throw;
        }
        string output = (await stdout).Trim();
        _ = await stderr;
        if (output.Length is <= 0 or > 1024 * 1024) return null;
        int jsonStart = output.IndexOf('{');
        if (jsonStart > 0) output = output[jsonStart..];
        return JsonDocument.Parse(output);
    }

    private static object? ReadMetrics(JsonElement data, out string statusText)
    {
        statusText = "CLI · 创作数据快照";
        long? play = null, fans = null, reach = null;
        if (data.ValueKind == JsonValueKind.Object)
        {
            if (data.TryGetProperty("totals", out var totals) && totals.ValueKind == JsonValueKind.Object)
            {
                if (totals.TryGetProperty("plays", out var p) && p.TryGetInt64(out long pv)) play = pv;
                long likes = totals.TryGetProperty("likes", out var l) && l.TryGetInt64(out long lv) ? lv : 0;
                long coins = totals.TryGetProperty("coins", out var c) && c.TryGetInt64(out long cv) ? cv : 0;
                long favs = totals.TryGetProperty("favorites", out var f) && f.TryGetInt64(out long fv) ? fv : 0;
                long cmts = totals.TryGetProperty("comments", out var cm) && cm.TryGetInt64(out long cmv) ? cmv : 0;
                if (likes + coins + favs + cmts > 0) reach = likes + coins + favs + cmts;
            }
            if (data.TryGetProperty("fans", out var fansObj) && fansObj.ValueKind == JsonValueKind.Object
                && fansObj.TryGetProperty("total", out var ft) && ft.TryGetInt64(out long fv2))
                fans = fv2;
            if (data.TryGetProperty("yesterday", out var yest) && yest.ValueKind == JsonValueKind.Object)
            {
                long yp = yest.TryGetProperty("plays", out var ype) && ype.TryGetInt64(out long ypv) ? ypv : 0;
                long yf = yest.TryGetProperty("fans_net", out var yfe) && yfe.TryGetInt64(out long yfv) ? yfv : 0;
                long yl = yest.TryGetProperty("likes", out var yle) && yle.TryGetInt64(out long ylv) ? ylv : 0;
                string dt = JsonText(data, "data_date");
                string signF = yf >= 0 ? "+" : "";
                statusText = $"昨日 +{yp} 播放 · {signF}{yf} 粉 · +{yl} 赞" + (dt.Length > 0 ? $" ({dt})" : "");
            }
        }
        if (!play.HasValue && !fans.HasValue && !reach.HasValue) return null;
        return new { play = FormatCount(play), fans = FormatCount(fans), reach = FormatCount(reach) };
    }

    private static string FormatCount(long? number)
    {
        if (!number.HasValue) return "—";
        long value = number.Value;
        double n = value;
        if (Math.Abs(value) >= 100_000_000) return (value / 100_000_000d).ToString("0.##") + "亿";
        if (Math.Abs(value) >= 10_000) return (value / 10_000d).ToString("0.#") + "万";
        return value.ToString("N0");
    }

    private static bool IsAllowedUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        return uri.Host.Equals("bilibili.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase);
    }

    private void OpenInBrowser(string url)
    {
        if (_closed || IsDisposed || !IsAllowedUrl(url)) return;
        try
        {
            string[] chromes =
            [
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe"),
            ];
            string? chrome = chromes.FirstOrDefault(File.Exists);
            if (chrome != null)
                Process.Start(new ProcessStartInfo(chrome, $"\"{url}\"") { UseShellExecute = false });
            else
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) { Log.Warn("BILI browser open failed: " + ex.Message); }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        OpenInBrowser(e.Uri);
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && uri.Host.Equals("macdock.local", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath == "/bili.html") return;
        e.Cancel = true;
        OpenInBrowser(e.Uri);
    }

    private void ApplyVisibility()
    {
        if (_closed || IsDisposed) return;
        if (_userHidden || _suppressed) { if (Visible) Hide(); }
        else if (!Visible) Show();
    }

    private void SendJson(object payload)
    {
        if (!_coreReady || _closed || IsDisposed) return;
        try { _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOut)); } catch { }
    }

    private static bool TryNum(JsonElement el, string name, out double value)
    {
        value = 0;
        return el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out value) && double.IsFinite(value);
    }
}
