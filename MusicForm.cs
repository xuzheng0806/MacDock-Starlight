using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MacDock;

/// <summary>
/// 独立音乐悬浮胶囊（Phase 3）。
/// - 架构与 Dock/灵动岛一致：紧凑窗口 + DwmExtendFrameIntoClientArea(-1) + WebView2 透明背景 + SetWindowRgn；
///   **绝不**启用 DWMWA_SYSTEMBACKDROP_TYPE（灰砖根因）。
/// - 共享 WebView2 用户数据目录 data\WebView2（与 Dock、灵动岛同一 CoreWebView2Environment 路径、同一 UDF）。
/// - 默认位置：屏幕顶部、灵动岛右侧，水平对齐、互不遮挡。
/// - 支持鼠标拖动（前端 pointerdown/move/up 消息 → 宿主移动窗口），坐标持久化到 data\music-pos.json；
///   双击或右键可重置为默认位置。
/// - 未开网易云 / 无会话时：显示待机（网易云音乐 / 点击打开），点击封面或播放按钮默认拉起
///   C:\Program Files\NetEase\CloudMusic\cloudmusic.exe（已运行则切到前台）。
/// </summary>
internal sealed class MusicForm : Form
{
    public const double DefaultWidthCss = 272;
    public const double DefaultHeightCss = 416;
    public const double MinWidthCss = 210;
    public const double MinHeightCss = 180;
    public const double MaxWidthCss = 520;
    public const double MaxHeightCss = 720;
    public const double CollapsedHeightCss = DefaultHeightCss;
    public const double WindowWidthCss = DefaultWidthCss;
    public const double WindowHeightCss = DefaultHeightCss + 16;
    private const double RightMarginCss = 28;
    private const double TopMarginCss = 56;
    private const double ShadowPadCss = 8;
    private const double BottomPadCss = 8;

    private double _cardWidthCss = DefaultWidthCss;
    private double _cardHeightCss = DefaultHeightCss;
    private bool _resizing;
    private string _resizeEdge = "";
    private Rectangle _resizeStartWin;
    private bool _searchMode;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWinProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    private delegate bool EnumWinProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    private const uint WM_CLOSE = 0x0010;
    private const int SW_HIDE = 0;

    private static List<IntPtr> FindNeteaseMainWindows()
    {
        var result = new List<IntPtr>();
        var pids = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName("cloudmusic"))
        {
            try { pids.Add((uint)p.Id); } catch { }
            finally { p.Dispose(); }
        }
        if (pids.Count == 0) return result;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out uint pid);
            if (!pids.Contains(pid)) return true;
            var cls = new StringBuilder(128);
            GetClassNameW(h, cls, cls.Capacity);
            // 唯一主窗口类名为 OrpheusBrowserHost（跳过同标题的 icon 托盘辅助窗）
            if (cls.ToString().Equals("OrpheusBrowserHost", StringComparison.OrdinalIgnoreCase))
                result.Add(h);
            return true;
        }, IntPtr.Zero);
        return result;
    }
    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    private const int GWL_EXSTYLE = -20;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int MA_ACTIVATE = 1;
    private const int MA_NOACTIVATE = 3;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEACTIVATE)
        {
            m.Result = (IntPtr)(_searchMode ? MA_ACTIVATE : MA_NOACTIVATE);
            return;
        }
        base.WndProc(ref m);
    }

    private void SetSearchMode(bool enabled)
    {
        _searchMode = enabled;
        try
        {
            int ex = GetWindowLong(Handle, GWL_EXSTYLE);
            if (enabled) ex &= ~Native.WS_EX_NOACTIVATE;
            else ex |= Native.WS_EX_NOACTIVATE;
            SetWindowLong(Handle, GWL_EXSTYLE, ex);
            if (enabled)
            {
                SetForegroundWindow(Handle);
                _webView.Focus();
            }
        }
        catch { }
    }

    public static readonly string DefaultNeteasePath = @"C:\Program Files\NetEase\CloudMusic\cloudmusic.exe";
    public static readonly string DefaultNeteaseLnk = @"C:\Users\Public\Desktop\网易云音乐.lnk";

    private readonly DockOptions _options;
    private readonly string _wwwRoot, _dataDir, _logDir, _posFile;
    private readonly WebView2 _webView;
    private readonly System.Windows.Forms.Timer _topMostTimer;

    private double _dpr = 1.0;
    private Rectangle _dragStartWin;
    private Point _dragStartCursor;
    private bool _dragging;
    private bool _closed;
    private bool _fullscreenHidden;
    private bool _userHidden;
    private string _theme = "gemini";
    private string? _preferApp;
    private string? _neteasePath;
    private string? _neteaseLnk;
    private int _regionUpdates, _regionErrors;

    private static readonly JsonSerializerOptions JsonOut = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public event Action<string>? MediaAction;   // playpause / next / previous
    public event Action<double>? SeekRequested; // 点击进度条/歌词行对齐本地进度
    public event Action? OpenNetease;            // 点击封面/待机按钮
    public event Action? Ready;                  // 前端 ready 后重推歌词/封面
    public event Action? ResetPosition;          // 双击/右键重置

    public MusicForm(DockOptions options)
    {
        _options = options;
        _wwwRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        _dataDir = Path.Combine(AppContext.BaseDirectory, "data");
        _logDir = Path.Combine(AppContext.BaseDirectory, "logs");
        _posFile = Path.Combine(_dataDir, "music-pos.json");
        _theme = string.IsNullOrWhiteSpace(options.Theme) ? "gemini" : options.Theme!;

        Text = "MacDockMusic";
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

    /// <summary>在启动前设定歌曲来源偏好与网易云路径（来自配置或默认）。</summary>
    public void Configure(string? preferApp, string? neteasePath, string? neteaseLnk)
    {
        _preferApp = preferApp;
        _neteasePath = string.IsNullOrWhiteSpace(neteasePath) ? DefaultNeteasePath : neteasePath;
        _neteaseLnk = neteaseLnk ?? DefaultNeteaseLnk;
    }

    public void SetTheme(string theme)
    {
        _theme = theme == "blackgold" ? "blackgold" : "gemini";
        SendJson(new { type = "theme", theme = _theme });
    }

    // ------------------------------------------------------------ geometry / position

    private void ComputeDefaultRect(double scale, out Rectangle rect)
    {
        var screen = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        var b = screen.Bounds;
        int w = (int)Math.Round((_cardWidthCss + 2 * ShadowPadCss) * scale);
        int h = (int)Math.Round((_cardHeightCss + 2 * ShadowPadCss) * scale);
        // 竖版音乐卡片默认停在屏幕右上角，避开顶部居中灵动岛与底部 Dock。
        int x = b.Right - w - (int)Math.Round(RightMarginCss * scale);
        int y = b.Top + (int)Math.Round(TopMarginCss * scale);
        rect = new Rectangle(x, y, w, h);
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
        catch (Exception ex) { Log.Warn("music-pos save failed: " + ex.Message); }
    }

    public void ResetToDefaultPosition()
    {
        _cardWidthCss = DefaultWidthCss;
        _cardHeightCss = DefaultHeightCss;
        ComputeDefaultRect(_dpr, out var r);
        r = ClampToScreen(r);
        Bounds = r;
        ApplyIdleRegion("reset");
        try { if (File.Exists(_posFile)) File.Delete(_posFile); } catch { }
        Log.Info($"MUSIC position & size reset to default {r}");
    }

    // ------------------------------------------------------------ lifecycle

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        try
        {
            double scale = Native.GetDpiForWindow(Handle) / 96.0;
            if (scale <= 0) scale = DeviceDpi / 96.0;
            _dpr = scale;
            bool hasSaved = TryLoadSavedPosition(out var saved);
            ComputeDefaultRect(scale, out var def);
            if (hasSaved)
            {
                Bounds = ClampToScreen(new Rectangle(saved.X, saved.Y, def.Width, def.Height));
                Log.Info($"MUSIC window bounds={Bounds} (restored from data\\music-pos.json) dpr={scale:0.###} w={def.Width} h={def.Height}");
            }
            else
            {
                def = ClampToScreen(def);
                Bounds = def;
                Log.Info($"MUSIC window bounds={Bounds} (default: right of island) dpr={scale:0.###} w={def.Width} h={def.Height}");
            }
        }
        catch (Exception ex) { Log.Error("music geometry: " + ex.Message); }

        EnableTransparentFrame();
        ApplyIdleRegion("boot");
    }

    private void EnableTransparentFrame()
    {
        try
        {
            var margins = new Native.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            int hr = Native.DwmExtendFrameIntoClientArea(Handle, ref margins);
            Log.Info($"MUSIC DWM extendFrame=0x{hr:X8} => transparent frame, system backdrop NOT set");
        }
        catch (Exception ex) { Log.Error("music DWM frame exception: " + ex.Message); }
        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // 留空：DWM 透明帧 + WebView2 透明背景
    }

    private bool _webViewInit;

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
            Log.Info($"MUSIC WEBVIEW2 ready browser={env.BrowserVersionString} userData={userData}");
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
            core.Navigate("https://macdock.local/music.html");
            _webViewInit = true;
        }
        catch (Exception ex) { Log.Error("Music WebView2 init failed: " + ex); }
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
                case "music-ready":
                    Log.Info($"MUSIC READY dpr={root.GetProperty("dpr")} dims={root.GetProperty("w")}x{root.GetProperty("h")} hwnd=0x{Handle.ToInt64():X} client={ClientSize.Width}x{ClientSize.Height}");
                    SendJson(new
                    {
                        type = "music-init",
                        theme = _theme,
                        width = _cardWidthCss,
                        collapsedHeight = _cardHeightCss,
                        padding = ShadowPadCss,
                        bottomPad = BottomPadCss,
                    });
                    Ready?.Invoke();
                    break;
                case "music-region":
                    if (root.TryGetProperty("parts", out var partsEl) && partsEl.ValueKind == JsonValueKind.Array)
                        ApplyRegionFromJson(partsEl);
                    break;
                case "music-drag-start":
                    BeginDrag();
                    break;
                case "music-drag-move":
                    if (root.TryGetProperty("dx", out var dxEl) && dxEl.TryGetDouble(out double dx)
                        && root.TryGetProperty("dy", out var dyEl) && dyEl.TryGetDouble(out double dy))
                        DragMove(dx, dy);
                    break;
                case "music-drag-end":
                    EndDrag();
                    break;
                case "music-resize-start":
                    BeginResize(root.TryGetProperty("edge", out var edgeEl) ? (edgeEl.GetString() ?? "") : "");
                    break;
                case "music-resize-move":
                    if (root.TryGetProperty("dx", out var rdxEl) && rdxEl.TryGetDouble(out double rdx)
                        && root.TryGetProperty("dy", out var rdyEl) && rdyEl.TryGetDouble(out double rdy))
                        ResizeMove(rdx, rdy);
                    break;
                case "music-resize-end":
                    EndResize();
                    break;
                case "music-reset":
                    ResetToDefaultPosition();
                    break;
                case "music-media":
                    if (root.TryGetProperty("action", out var act) && act.ValueKind == JsonValueKind.String)
                        MediaAction?.Invoke(act.GetString() ?? "");
                    break;
                case "music-seek":
                    if (root.TryGetProperty("positionMs", out var pEl) && pEl.TryGetDouble(out double posMs) && double.IsFinite(posMs))
                        SeekRequested?.Invoke(Math.Max(0, posMs));
                    break;
                case "music-open":
                    OpenNetease?.Invoke();
                    break;
                case "music-search-mode":
                    if (root.TryGetProperty("enabled", out var enEl))
                        SetSearchMode(enEl.ValueKind == JsonValueKind.True);
                    break;
                case "music-search":
                    if (root.TryGetProperty("query", out var qEl) && qEl.ValueKind == JsonValueKind.String)
                    {
                        string query = qEl.GetString() ?? "";
                        _ = Task.Run(async () =>
                        {
                            var items = await Media.NeteaseLyricService.SearchSongsAsync(query, 6).ConfigureAwait(false);
                            if (IsDisposed || !IsHandleCreated) return;
                            try
                            {
                                BeginInvoke(new Action(() =>
                                {
                                    SendJson(new
                                    {
                                        type = "searchResults",
                                        items = items.Select(i => new { songId = i.SongId, title = i.Title, artist = i.Artist, album = i.Album, durationMs = i.DurationMs }),
                                    });
                                }));
                            }
                            catch { }
                        });
                    }
                    break;
                case "music-play-song":
                    if (root.TryGetProperty("id", out var sidEl) && sidEl.TryGetInt64(out long sid) && sid > 0)
                    {
                        try
                        {
                            // 网易云官方桌面端直播协议：Base64({"type":"song","id":"...","cmd":"play"})
                            string payload = $"{{\"type\":\"song\",\"id\":\"{sid}\",\"cmd\":\"play\"}}";
                            string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
                            string uri = "orpheus://" + b64;
                            string exe = _neteasePath ?? DefaultNeteasePath;
                            var neHwnds = FindNeteaseMainWindows();
                            var fg = GetForegroundWindow();
                            bool wasForeground = neHwnds.Contains(fg);
                            bool shouldHideBack = neHwnds.Count > 0 && !wasForeground;

                            if (File.Exists(exe))
                            {
                                var psi = new ProcessStartInfo
                                {
                                    FileName = exe,
                                    Arguments = $"--webcmd=\"{uri}\"",
                                    UseShellExecute = false,
                                };
                                // 隔离短命转发进程的 BetterNCM 目录，避免与主进程争抢 C:\betterncm\plugins_runtime\InfLink-rs 触发弹窗
                                string cmdProfile = Path.Combine(Path.GetTempPath(), "MacDockNcmCmd");
                                try { Directory.CreateDirectory(cmdProfile); } catch { }
                                psi.Environment["BETTERNCM_PROFILE"] = cmdProfile;
                                Process.Start(psi);
                                Log.Info($"MUSIC search play id={sid} hwnds={neHwnds.Count} wasFg={wasForeground} hideBack={shouldHideBack}");
                            }
                            else
                            {
                                Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
                                Log.Info($"MUSIC search play uri id={sid} hwnds={neHwnds.Count} hideBack={shouldHideBack}");
                            }

                            if (shouldHideBack)
                            {
                                _ = Task.Run(async () =>
                                {
                                    // 持续观察 2.8s：只要 OrpheusBrowserHost 主窗口弹出就立刻藏回托盘
                                    int hiddenCount = 0;
                                    for (int i = 0; i < 18; i++)
                                    {
                                        await Task.Delay(150).ConfigureAwait(false);
                                        foreach (var h in FindNeteaseMainWindows())
                                        {
                                            try
                                            {
                                                if (IsWindowVisible(h))
                                                {
                                                    ShowWindow(h, SW_HIDE);
                                                    hiddenCount++;
                                                    if (hiddenCount >= 2 && IsWindowVisible(h))
                                                        PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                                                    Log.Info($"MUSIC silent hide hwnd=0x{h.ToInt64():X} attempt={hiddenCount}");
                                                }
                                            }
                                            catch { }
                                        }
                                    }
                                });
                            }
                        }
                        catch (Exception ex) { Log.Warn("orpheus play failed: " + ex.Message); }
                    }
                    break;
                case "music-log":
                    Log.Info("MUSIC JS " + (root.TryGetProperty("message", out var m) ? m.GetString() : ""));
                    break;
            }
        }
        catch (Exception ex) { Log.Warn($"MUSIC message failed: {ex.Message} :: {json.Substring(0, Math.Min(140, json.Length))}"); }
    }

    // ------------------------------------------------------------ dragging

    private void BeginDrag()
    {
        if (!Native.GetCursorPos(out var pt)) return;
        _dragging = true;
        _dragStartWin = Bounds;
        _dragStartCursor = new Point(pt.X, pt.Y);
    }

    private void DragMove(double dx, double dy)
    {
        if (!_dragging) return;
        var r = new Rectangle(_dragStartWin.X + (int)Math.Round(dx), _dragStartWin.Y + (int)Math.Round(dy), _dragStartWin.Width, _dragStartWin.Height);
        Bounds = ClampToScreen(r);
    }

    private void EndDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        SavePosition(Left, Top);
        Log.Info($"MUSIC dragged to {Left},{Top} (saved data\\music-pos.json)");
    }

    // ------------------------------------------------------------ resizing

    private void BeginResize(string edge)
    {
        _resizing = true;
        _resizeEdge = edge ?? "";
        _resizeStartWin = Bounds;
    }

    private void ResizeMove(double dx, double dy)
    {
        if (!_resizing || string.IsNullOrEmpty(_resizeEdge)) return;
        double s = _dpr > 0 ? _dpr : 1.0;
        int minW = (int)Math.Round((MinWidthCss + 2 * ShadowPadCss) * s);
        int maxW = (int)Math.Round((MaxWidthCss + 2 * ShadowPadCss) * s);
        int minH = (int)Math.Round((MinHeightCss + 2 * ShadowPadCss) * s);
        int maxH = (int)Math.Round((MaxHeightCss + 2 * ShadowPadCss) * s);

        int l = _resizeStartWin.Left;
        int t = _resizeStartWin.Top;
        int r = _resizeStartWin.Right;
        int b = _resizeStartWin.Bottom;

        if (_resizeEdge.Contains('e'))
            r = Math.Clamp(r + (int)Math.Round(dx), l + minW, l + maxW);
        if (_resizeEdge.Contains('w'))
            l = Math.Clamp(l + (int)Math.Round(dx), r - maxW, r - minW);
        if (_resizeEdge.Contains('s'))
            b = Math.Clamp(b + (int)Math.Round(dy), t + minH, t + maxH);
        if (_resizeEdge.Contains('n'))
            t = Math.Clamp(t + (int)Math.Round(dy), b - maxH, b - minH);

        var next = ClampToScreen(new Rectangle(l, t, r - l, b - t));
        Bounds = next;
        _cardWidthCss = Math.Clamp(next.Width / s - 2 * ShadowPadCss, MinWidthCss, MaxWidthCss);
        _cardHeightCss = Math.Clamp(next.Height / s - 2 * ShadowPadCss, MinHeightCss, MaxHeightCss);
        ApplyIdleRegion("resize");
    }

    private void EndResize()
    {
        if (!_resizing) return;
        _resizing = false;
        SavePosition(Left, Top);
        Log.Info($"MUSIC resized to {_cardWidthCss:0}x{_cardHeightCss:0} CSS at {Left},{Top} (saved)");
    }

    // ------------------------------------------------------------ region

    public void ApplyIdleRegion(string source)
    {
        double w = _cardWidthCss, h = _cardHeightCss;
        double left = ShadowPadCss, top = ShadowPadCss;
        var parts = new List<(double x, double y, double w, double h, double r)>
        {
            (left, top, w, h, 26), // 竖版卡片圆角 26
        };
        ApplyRegion(parts, source);
    }

    private void ApplyRegionFromJson(JsonElement partsEl)
    {
        var parts = new List<(double x, double y, double w, double h, double r)>();
        foreach (var el in partsEl.EnumerateArray())
        {
            if (parts.Count >= 8) break;
            if (el.ValueKind != JsonValueKind.Object) continue;
            if (!TryNum(el, "x", out double x) || !TryNum(el, "y", out double y) || !TryNum(el, "w", out double w) || !TryNum(el, "h", out double h) || !TryNum(el, "r", out double r)) continue;
            parts.Add((x, y, w, h, r));
        }
        if (parts.Count == 0) return;
        ApplyRegion(parts, "js");
    }

    private void ApplyRegion(List<(double x, double y, double w, double h, double r)> parts, string source)
    {
        double s = _dpr;
        IntPtr combined = IntPtr.Zero;
        int used = 0;
        foreach (var p in parts)
        {
            if (!(p.w > 0) || !(p.h > 0)) continue;
            if (!double.IsFinite(p.x) || !double.IsFinite(p.y) || !double.IsFinite(p.r)) continue;
            int l = (int)Math.Floor(p.x * s), t = (int)Math.Floor(p.y * s);
            int r = (int)Math.Ceiling((p.x + p.w) * s), b = (int)Math.Ceiling((p.y + p.h) * s);
            if (r <= l || b <= t) continue;
            double radCss = Math.Min(Math.Max(p.r, 0), Math.Min(p.w, p.h) / 2.0);
            int rad = (int)Math.Round(radCss * s);
            IntPtr part = Native.CreateRoundRectRgn(l, t, r + 1, b + 1, Math.Max(0, rad * 2), Math.Max(0, rad * 2));
            if (part == IntPtr.Zero) continue;
            if (combined == IntPtr.Zero) combined = part;
            else { Native.CombineRgn(combined, combined, part, Native.RGN_OR); Native.DeleteObject(part); }
            used++;
        }
        if (combined == IntPtr.Zero) return;
        if (Native.SetWindowRgn(Handle, combined, true) == 0)
        {
            _regionErrors++;
            Log.Warn($"MUSIC SetWindowRgn failed err={Marshal.GetLastWin32Error()} parts={used}");
            Native.DeleteObject(combined);
            return;
        }
        _regionUpdates++;
        if (_regionUpdates == 1 || _regionUpdates % 120 == 0)
            Log.Info($"MUSIC REGION #{_regionUpdates} src={source} parts={used} errors={_regionErrors} bounds={Native.DescribeWindowRegion(Handle)}");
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
        catch (Exception ex) { Log.Warn("MUSIC PostWebMessage: " + ex.Message); }
    }

    /// <summary>全屏避让：只隐藏不销毁，退出全屏恢复（但不覆盖用户用菜单显式隐藏）。</summary>
    public void SetVisibleForFullscreen(bool visible)
    {
        if (_closed) return;
        try
        {
            _fullscreenHidden = !visible;
            if (visible)
            {
                if (!_userHidden && !Visible) { Show(); Log.Info("MUSIC show (fullscreen exited)"); }
            }
            else
            {
                if (Visible) { Hide(); Log.Info("MUSIC hide (fullscreen app)"); }
            }
        }
        catch { }
    }

    public void SetUserVisible(bool visible)
    {
        try
        {
            _userHidden = !visible;
            if (visible) { if (!Visible) Show(); }
            else { if (Visible) Hide(); }
            Log.Info($"MUSIC user-visible={visible}");
        }
        catch { }
    }

    public bool IsUserHidden => _userHidden;

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closed)
        {
            _closed = true;
            _topMostTimer.Stop();
            try { SavePosition(Left, Top); } catch { }
            Log.Info("MUSIC closing");
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _topMostTimer.Dispose();
        base.OnFormClosed(e);
    }
}
