using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MacDock;

internal readonly record struct RegionPart(double X, double Y, double W, double H, double R);

/// <summary>
/// MacDock 宿主窗口（Phase 2）。
///
/// 透明度/轮廓（Phase 1 P0 修复后的约束，Phase 2 继续遵守）：
///  - 窗口只包住「胶囊最大悬停态 + 余量」（紧凑窗口，不是全屏宽）；
///  - 透明用 DwmExtendFrameIntoClientArea(-1) + WebView2 透明背景，**绝不**调用 DWMWA_SYSTEMBACKDROP_TYPE
///    （Win11 上系统背景层不受 SetWindowRgn 视觉裁剪，会糊成灰砖）；
///  - 不用 TransparencyKey（会触发 WS_EX_LAYERED，整窗被 WindowFromPoint 当成透明层跳过）；
///  - SetWindowRgn 跟随前端上报的圆角矩形并集，悬停放大态必须完全落在窗口客户区内。
///
/// Phase 2 新增：
///  - 运行窗口追踪（WindowTracker：EnumWindows + WinEventHook）→ 实时点亮运行星点；点击已运行应用 → 前台/还原/最小化；
///  - 开始菜单按钮（星芒）→ WinUtil.ToggleStartMenu()；
///  - 双主题皮肤（gemini 杰米奈星光 / blackgold 黑金巡猎）；
///  - 全屏应用/游戏检测 → Dock 与灵动岛隐藏 + 暂停渲染/轮询，退出后恢复；
///  - 宿主状态聚合（时间、CPU、内存）→ 推给灵动岛；SMTC 媒体由 Media.SmtcMediaService 提供。
/// </summary>
internal sealed class DockForm : Form
{
    // 布局常量与 wwwroot/dock.js 中的 BASE 保持一致。
    private const int Gap = 8, PadX = 14, PadY = 9, BottomMargin = 10;
    private const double DockRadius = 30;

    // 以下常量必须与 dock.js 的动画参数保持一致（BASE.maxBoost / BASE.liftFactor / launchBounce 的 -11px）。
    // 注意：杰米奈已把鱼眼参数调成贴近原生 macOS 的克制设定（maxBoost 0.32 / hoverRadius 2.3 / liftFactor 0.15），
    // 窗口余量按这组值算；不要再改回 0.58/0.46。
    private const double MaxBoost = 0.32;      // 鱼眼最大放大：s_max = 1 + maxBoost
    private const double LiftFactor = 0.15;    // lift = -(s - 1) * I * liftFactor
    private const double LaunchBounceCss = 11; // dock.css @keyframes launchBounce 的 translateY(-11px)
    private const double TopExtraCss = 12;     // 阴影/圆角/波纹等视觉余量（CSS px）
    private const double SideExtraCss = 12;    // 悬停时左右阴影/外扩余量（CSS px，单侧）
    private const double StartButtonWidthCss = 286; // 开始按钮 + 启动台按钮 + 右侧系统状态区（含托盘）占的额外宽度
    private readonly Dictionary<string, string?> _dynamicIconCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly DockOptions _options;
    private readonly AppCatalog _catalog;
    private readonly WebView2 _webView;
    private readonly System.Windows.Forms.Timer _cursorTimer;
    private readonly System.Windows.Forms.Timer _topMostTimer;
    private readonly System.Windows.Forms.Timer _trackTimer;
    private readonly System.Windows.Forms.Timer _fullscreenTimer;
    private readonly System.Windows.Forms.Timer _islandPushTimer;
    private readonly string _wwwRoot, _dataDir, _logDir;
    private readonly string _notifyStateFile, _launchStateFile;
    private readonly WindowTracker _tracker = new();
    private readonly Media.SmtcMediaService? _media;

    private IslandForm? _island;
    private ClockForm? _clock;
    private MusicForm? _music;
    private AiBoardForm? _aiBoard;
    private NotesForm? _notes;
    private ShelfForm? _shelf;
    private GalleryForm? _gallery;
    private BiliForm? _bili;
    private GameForm? _game;
    private bool _gameModeActive;
    private bool _taskbarLocked;
    private LaunchpadForm? _launchpad;
    private NotifyForm? _notify;
    private NotificationWatcher? _notifyWatcher;
    private bool _notificationReady;
    private bool _notifyPersistedBaselinePending;
    private long _notifyPersistedId;
    private long _notifySampleId;
    private readonly SystemMonitor _sysMon = new();
    private PerfSnapshot? _perfSnap;
    private double _dpr = 1.0;
    private bool _cursorInDock;
    private int _regionUpdates, _regionErrors, _launches, _topMostTicks;
    private Rectangle _restWindow;
    private int _iconSizeCss;
    private int _topMostTicksLog;
    private bool _paused;            // 全屏避让：暂停渲染轮询/遥测
    private bool _fullscreenHidden;
    private int _fullscreenTicks;
    private bool _mediaAvailable;
    private DateTime _lastTelemetryPush = DateTime.MinValue;
    private DateTime _lastFullscreenCheck = DateTime.MinValue;
    private float _cpu, _mem;
    private DateTime _lastCpuSample = DateTime.MinValue;
    private TimeSpan _lastCpuTime;
    private string _theme;
    private string? _lastForegroundExe;
    private string _lastMusicSig = "";
    private string _lastLyricSongKey = "";
    private string _fallbackKey = "";
    private Media.NeteaseTrackInfo? _fallbackInfo;
    private bool _fallbackPlaying = true;
    private DateTime _fallbackSongStart = DateTime.UtcNow;
    private double _fallbackPausedMs;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    private const byte VK_MEDIA_NEXT_TRACK = 0xB0;
    private const byte VK_MEDIA_PREV_TRACK = 0xB1;
    private const byte VK_MEDIA_PLAY_PAUSE = 0xB3;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    private static void SendMediaKey(byte vk)
    {
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    private delegate bool EnumWinProc(IntPtr hWnd, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWinProc lpEnumFunc, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    private static bool TryReadNeteaseWindowTitle(out string title, out string artist)
    {
        title = "";
        artist = "";
        try
        {
            var pids = new HashSet<uint>();
            foreach (var p in Process.GetProcessesByName("cloudmusic"))
            {
                try { pids.Add((uint)p.Id); } catch { }
                finally { p.Dispose(); }
            }
            if (pids.Count == 0) return false;

            string? foundTitle = null, foundArtist = null;
            // 不检查 IsWindowVisible：网易云缩到系统托盘后窗口隐藏，但标题仍然实时更新！
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out uint pid);
                if (!pids.Contains(pid)) return true;
                var sb = new StringBuilder(512);
                int n = GetWindowTextW(h, sb, sb.Capacity);
                if (n <= 0) return true;
                string wt = sb.ToString().Trim();
                if (wt.Length == 0 || wt == "网易云音乐" || wt == "桌面歌词" || wt == "迷你播放器"
                    || wt.StartsWith("CloudMusic", StringComparison.OrdinalIgnoreCase)
                    || wt.StartsWith("GDI+", StringComparison.OrdinalIgnoreCase)
                    || wt.Equals("Default IME", StringComparison.OrdinalIgnoreCase)
                    || wt.Equals("MSCTFIME UI", StringComparison.OrdinalIgnoreCase))
                    return true;
                int idx = wt.LastIndexOf(" - ", StringComparison.Ordinal);
                if (idx > 0 && idx + 3 < wt.Length)
                {
                    foundTitle = wt.Substring(0, idx).Trim();
                    foundArtist = wt.Substring(idx + 3).Trim();
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (!string.IsNullOrEmpty(foundTitle))
            {
                title = foundTitle!;
                artist = foundArtist ?? "";
                return true;
            }
        }
        catch { }
        return false;
    }

    private static readonly JsonSerializerOptions JsonOut = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public DockForm(DockOptions options, AppCatalog catalog)
    {
        _options = options;
        _catalog = catalog;
        _wwwRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        _dataDir = Path.Combine(AppContext.BaseDirectory, "data");
        _logDir = Path.Combine(AppContext.BaseDirectory, "logs");
        _notifyStateFile = Path.Combine(_dataDir, "notifications-state.json");
        _launchStateFile = Path.Combine(_dataDir, "notification-launch.json");
        _theme = string.IsNullOrWhiteSpace(_options.Theme) ? (catalog.Config.Theme ?? "gemini") : _options.Theme!;
        if (_theme != "blackgold") _theme = "gemini";

        Text = "MacDock";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.None;
        // 注意：不能用 TransparencyKey —— WinForms 会给窗口加 WS_EX_LAYERED，窗口整窗在 WindowFromPoint/点击
        // 命中测试里被当成透明层跳过（鼠标穿透到桌面）。透明改用 DWM 的 frame 延伸（全 -1）实现，
        // 并且**不启用** DWMWA_SYSTEMBACKDROP_TYPE（它在 Win11 上不受 SetWindowRgn 视觉裁剪，会变成灰砖）。
        BackColor = Color.Black;
        DoubleBuffered = true;
        KeyPreview = false;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.Transparent,
            TabStop = false,
        };
        Controls.Add(_webView);

        _cursorTimer = new System.Windows.Forms.Timer { Interval = 120 };
        _cursorTimer.Tick += OnCursorTimerTick;

        _topMostTimer = new System.Windows.Forms.Timer { Interval = 350 };
        _topMostTimer.Tick += OnTopMostTick;

        _trackTimer = new System.Windows.Forms.Timer { Interval = 450 };
        _trackTimer.Tick += (_, _) => { if (!_paused) RefreshRunningApps(); };

        _fullscreenTimer = new System.Windows.Forms.Timer { Interval = 700 };
        // 全屏检测器必须一直跑（否则进入全屏后 _paused=true 就不会再检测退出全屏）。
        // 它自身的开销很小（EnumWindows + GetWindowRect），不算渲染/遥测。
        _fullscreenTimer.Tick += (_, _) => { if (_options.FullscreenAvoid && _catalog.Config.FullscreenAvoid) CheckFullscreen(); };

        _islandPushTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _islandPushTimer.Tick += (_, _) => { if (!_paused) PushIslandState(); };

        _tracker.Changed += () => { if (!_paused) RefreshRunningApps(); };

        // SMTC 媒体服务（Phase 3：默认优先绑定网易云音乐 preferApp=cloudmusic；失败不影响 Dock）
        if (_options.Media)
        {
            try
            {
                string prefer = _options.PreferApp ?? _catalog.Config.PreferApp ?? "cloudmusic";
                _media = new Media.SmtcMediaService(prefer);
                _mediaAvailable = _media.IsAvailable;
                _media.Changed += OnMediaChanged;
                _media.Start();
                Log.Info($"SMTC media service created available={_mediaAvailable} preferApp='{prefer}'");
            }
            catch (Exception ex)
            {
                Log.Warn("SMTC media service init failed: " + ex.Message);
                _media = null;
            }
        }
    }

    // 不出现在任务栏/Alt+Tab，也不抢当前应用焦点。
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

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Log.Info($"HWND created 0x{Handle.ToInt64():X}");
    }

    /// <summary>
    /// 按「胶囊最大悬停态」计算窗口矩形（Phase 2：鱼眼参数改为克制设定 0.32 / 0.15，并由 dock.json 同源）。
    /// </summary>
    private Rectangle ComputeWindowRect(double scale)
    {
        var screen = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        var b = screen.Bounds;
        int n = Math.Max(1, _catalog.Apps.Count);
        double I = _iconSizeCss;
        double sMax = 1 + MaxBoost;

        double capH = I + 2 * PadY;
        double topHeadroom = Math.Max(0, -(PadY + I - I * sMax - (sMax - 1) * I * LiftFactor))
                             + LaunchBounceCss + TopExtraCss;
        double totalH = capH + BottomMargin + topHeadroom;

        // 预留最多 8 个动态运行中应用槽位，确保动态上栏时绝不被窗口边界裁切
        int totalSlots = n + 8;
        double maxContentW = totalSlots * I * sMax + (totalSlots - 1) * Gap;
        double capWMax = maxContentW + 2 * PadX + StartButtonWidthCss;
        double totalW = capWMax + 2 * SideExtraCss;

        int w = Math.Min((int)Math.Ceiling(totalW * scale), b.Width);
        int h = (int)Math.Ceiling(totalH * scale);

        int x = b.Left + (b.Width - w) / 2;
        int y = b.Bottom - h;
        return new Rectangle(x, y, w, h);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        try
        {
            double scale = Native.GetDpiForWindow(Handle) / 96.0;
            if (scale <= 0) scale = DeviceDpi / 96.0;
            _dpr = scale;
            _iconSizeCss = FitIconSize(scale);
            _restWindow = ComputeWindowRect(scale);
            Bounds = _restWindow;
            Log.Info($"WINDOW bounds={Bounds} (compact) dpiScale={scale:0.###} screen={Screen.PrimaryScreen?.Bounds} taskbarWorkingArea={Screen.PrimaryScreen?.WorkingArea} iconSizeCss={_iconSizeCss} theme={_theme}");
        }
        catch (Exception ex)
        {
            Log.Error("position: " + ex.Message);
        }

        EnableTransparentFrame();
        ApplyIdleRegion("boot");
    }

    /// <summary>
    /// 让窗口客户区真正透明但不加 WS_EX_LAYERED：
    ///  - DwmExtendFrameIntoClientArea(-1) 把 DWM 玻璃/透明帧延伸整个客户区，窗口本底由 DWM 合成
    ///  - 不调用 DWMWA_SYSTEMBACKDROP_TYPE：Win11 的系统背景层不受 SetWindowRgn 视觉裁剪（P0 灰砖根因）
    ///  - 不设 TransparencyKey：会触发 WS_EX_LAYERED，整窗被 WindowFromPoint 当透明层跳过
    /// </summary>
    private void EnableTransparentFrame()
    {
        try
        {
            Native.DwmIsCompositionEnabled(out bool comp);
            var margins = new Native.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            int hr = Native.DwmExtendFrameIntoClientArea(Handle, ref margins);
            Log.Info($"DWM composition={comp} extendFrame=0x{hr:X8} => transparent frame, system backdrop NOT set");
        }
        catch (Exception ex)
        {
            Log.Error("DWM frame exception: " + ex.Message);
        }
        Invalidate();
    }

    /// <summary>
    /// 与 dock.js 的 fit 规则一致：屏幕不够宽时收缩图标（含开始按钮宽度）。窗口宽度按收缩后的图标算。
    /// </summary>
    private int FitIconSize(double scale)
    {
        int n = Math.Max(1, _catalog.Apps.Count);
        double screenCssW = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).Bounds.Width / scale;
        int fit = (int)Math.Floor((screenCssW - 36 - StartButtonWidthCss - (n - 1) * Gap) / n);
        return Math.Clamp(Math.Min(_catalog.IconSize, fit), 30, 96);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // 留空：客户区由 DWM 透明合成（DwmExtendFrameIntoClientArea 全 -1），
        // WebView2 再以透明背景（DefaultBackgroundColor=Transparent）盖在上面。
        // 若这里 Clear 任意颜色，就会在胶囊外画出一块不透明底。
    }

    private void OnTopMostTick(object? sender, EventArgs e)
    {
        if (!IsHandleCreated || !Visible || IsDisposed) return;
        try
        {
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            if (_taskbarLocked) WinUtil.SetNativeTaskbarHidden(true);
            _topMostTicks++;
            if (_topMostTicks == 1 || _topMostTicks % 100 == 0)
            {
                long ex = Native.GetWindowLongPtrSafe(Handle, -20);
                Log.Info($"TOPMOST tick #{_topMostTicks} topmost={((ex & 8) != 0)} ex=0x{ex:X}");
            }
        }
        catch (Exception ex) { Log.Warn("TOPMOST tick exception: " + ex.Message); }
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _topMostTimer.Start();
        _tracker.Start();
        _trackTimer.Start();
        _fullscreenTimer.Start();
        _islandPushTimer.Start();

        // 灵动岛顶栏（可选）
        if (_options.Island && _catalog.Config.Island)
        {
            try
            {
                var islandOptions = _options.CloneForIsland(_theme, _options.AppBar && _catalog.Config.AppBar);
                _island = new IslandForm(islandOptions);
                _island.Ready += () => PushIslandState();
                _island.Show();
                Log.Info("PERF CARD form shown");
            }
            catch (Exception ex) { Log.Error("ISLAND create failed: " + ex); }
        }

        // 独立时间卡片：与主界面共用主题/全屏避让；时间与农历由页面本地计算。
        try
        {
            _clock = new ClockForm(_options.CloneForIsland(_theme, false));
            _clock.Show();
            if (_fullscreenHidden) _clock.SetVisibleForFullscreen(false);
            Log.Info("CLOCK form shown");
        }
        catch (Exception ex) { Log.Error("CLOCK create failed: " + ex); }

        // Phase 3：独立音乐悬浮胶囊（默认显示；与灵动岛右侧对齐、可拖动）
        if (_options.Music && _catalog.Config.Music)
        {
            try
            {
                var musicOptions = _options.CloneForIsland(_theme, false);
                _music = new MusicForm(musicOptions);
                _music.Configure(_options.PreferApp ?? _catalog.Config.PreferApp,
                    _options.NeteasePath ?? _catalog.Config.NeteasePath, null);
                _music.MediaAction += OnMusicMediaAction;
                _music.SeekRequested += posMs =>
                {
                    _fallbackPausedMs = Math.Max(0, posMs);
                    _fallbackSongStart = DateTime.UtcNow;
                    PushIslandState();
                };
                _music.OpenNetease += OpenNeteaseMusic;
                _music.Ready += () =>
                {
                    _lastLyricSongKey = "";
                    PushIslandState();
                };
                _music.Show();
                Log.Info("MUSIC form shown");
            }
            catch (Exception ex) { Log.Error("MUSIC create failed: " + ex); }
        }

        try
        {
            _launchpad = new LaunchpadForm(_theme, _wwwRoot, _dataDir, _catalog.AllDesktopApps);
            _launchpad.PinRequested += name =>
            {
                if (_catalog.PinAppByName(name)) ReloadDockApps();
            };
            _launchpad.Prepare();
            Log.Info($"LAUNCHPAD prepared allApps={_catalog.AllDesktopApps.Count}");
        }
        catch (Exception ex) { Log.Error("LAUNCHPAD create failed: " + ex); }

        if (_options.Notifications && _catalog.Config.Notifications) StartNotifications();

        await InitializeWebViewAsync();
        InitExtraCards();
        if (_options.TestNotify) await Task.Delay(900);
        if (_options.TestNotify) TestNotification();
        RefreshRunningApps();
    }

    private void InitExtraCards()
    {
        var env = _webView.CoreWebView2?.Environment;
        if (env == null) return;
        string cardTheme = _theme == "blackgold" ? "blackgold" : "starlight";

        try { _aiBoard = new AiBoardForm(_wwwRoot, _dataDir, env); _aiBoard.ApplyTheme(cardTheme); _aiBoard.Show(); if (_fullscreenHidden) _aiBoard.SetFullscreenHidden(true); }
        catch (Exception ex) { Log.Error("AIBOARD create failed: " + ex); }

        try { _notes = new NotesForm(_wwwRoot, _dataDir, env); _notes.ApplyTheme(cardTheme); _notes.Show(); if (_fullscreenHidden) _notes.SetFullscreenHidden(true); }
        catch (Exception ex) { Log.Error("NOTES create failed: " + ex); }

        try { _shelf = new ShelfForm(_wwwRoot, _dataDir, env); _shelf.ApplyTheme(cardTheme); _shelf.Show(); if (_fullscreenHidden) _shelf.SetFullscreenHidden(true); }
        catch (Exception ex) { Log.Error("SHELF create failed: " + ex); }

        try { _gallery = new GalleryForm(_wwwRoot, _dataDir, env); _gallery.ApplyTheme(cardTheme); _gallery.Show(); if (_fullscreenHidden) _gallery.SetFullscreenHidden(true); }
        catch (Exception ex) { Log.Error("GALLERY create failed: " + ex); }

        try { _bili = new BiliForm(_wwwRoot, _dataDir, env); _bili.ApplyTheme(cardTheme); _bili.Show(); if (_fullscreenHidden) _bili.SetFullscreenHidden(true); }
        catch (Exception ex) { Log.Error("BILI create failed: " + ex); }

        try
        {
            _game = new GameForm(_wwwRoot, _dataDir, env);
            _game.ApplyTheme(cardTheme);
            _game.GameModeToggled += OnGameModeToggled;
            _game.Show();
            if (_fullscreenHidden) _game.SetFullscreenHidden(true);
        }
        catch (Exception ex) { Log.Error("GAME create failed: " + ex); }
    }

    private void OnGameModeToggled(bool enabled)
    {
        if (InvokeRequired) { BeginInvoke(new Action(() => OnGameModeToggled(enabled))); return; }
        _gameModeActive = enabled;
        bool showOthers = !enabled;
        _clock?.SetVisibleForFullscreen(showOthers);
        _music?.SetVisibleForFullscreen(showOthers);
        _island?.SetVisibleForFullscreen(showOthers);
        _aiBoard?.SetFullscreenHidden(enabled);
        _notes?.SetFullscreenHidden(enabled);
        _shelf?.SetFullscreenHidden(enabled);
        _gallery?.SetFullscreenHidden(enabled);
        _bili?.SetFullscreenHidden(enabled);
        Log.Info($"GAME_MODE toggled={enabled}");
    }

    // ------------------------------------------------------------ notification island

    private void StartNotifications()
    {
        try
        {
            (_notifyPersistedId, _notifyPersistedBaselinePending) = LoadNotifyState();
            _notifyWatcher = new NotificationWatcher();
            _notifyWatcher.Received += OnNotificationReceived;
            _notifyWatcher.Failed += ex => Log.Error("NOTIFY host receive: " + ex.Message);
            _notifyWatcher.ObservationChanged += () => {
                SyncNotificationWatermark();
            };
            _notifyWatcher.Start(_notifyPersistedId, _notifyPersistedBaselinePending);
            Log.Info($"NOTIFY watcher starting watermark={_notifyPersistedId} baselinePending={_notifyPersistedBaselinePending}");
        }
        catch (Exception ex) { Log.Error("NOTIFY watcher create: " + ex.Message); }
    }

    private (long LastId, bool BaselinePending) LoadNotifyState()
    {
        try
        {
            if (!File.Exists(_notifyStateFile)) return (0, true);
            using var doc = JsonDocument.Parse(File.ReadAllText(_notifyStateFile));
            var root = doc.RootElement;
            if (root.TryGetProperty("watcherBaselinePending", out var p) && p.ValueKind == JsonValueKind.True) return (0, true);
            if (root.TryGetProperty("lastId", out var id) && id.TryGetInt64(out long value) && value >= 0)
                return (value, false);
        }
        catch (Exception ex) { Log.Warn("NOTIFY state read: " + ex.Message); }
        return (0, true);
    }

    private void SyncNotificationWatermark()
    {
        if (IsDisposed || Disposing) return;
        try { BeginInvoke(new Action(SaveNotificationWatermark)); } catch { }
    }

    private void SaveNotificationWatermark()
    {
        try
        {
            if (_notifyWatcher != null)
            {
                _notifyPersistedId = Math.Max(_notifyPersistedId, _notifyWatcher.LastId);
                _notifyPersistedBaselinePending = _notifyWatcher.BaselinePending;
            }
            if (_notifyPersistedId == 0 && _notifyPersistedBaselinePending) return;
            Directory.CreateDirectory(_dataDir);
            string existing = "";
            long oldId = -1;
            if (File.Exists(_notifyStateFile))
            {
                existing = File.ReadAllText(_notifyStateFile);
                try
                {
                    using var doc = JsonDocument.Parse(existing);
                    if (doc.RootElement.TryGetProperty("lastId", out var el)
                        && el.TryGetInt64(out long old)) oldId = old;
                }
                catch { }
            }
            if (oldId == _notifyPersistedId && existing.Length > 0 && !_notifyPersistedBaselinePending) return;
            string temp = _notifyStateFile + ".new";
            File.WriteAllText(temp, JsonSerializer.Serialize(new {
                version = 1,
                lastId = _notifyPersistedId,
                watcherBaselinePending = _notifyPersistedBaselinePending,
                savedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            }, JsonOut), new UTF8Encoding(false));
            File.Move(temp, _notifyStateFile, true);
        }
        catch (Exception ex) { Log.Warn("NOTIFY state save: " + ex.Message); }
    }

    private void SaveNotificationLaunch(string launcher)
    {
        if (string.IsNullOrWhiteSpace(launcher))
        {
            try { if (File.Exists(_launchStateFile)) File.Delete(_launchStateFile); } catch { }
            return;
        }
        try
        {
            Directory.CreateDirectory(_dataDir);
            File.WriteAllText(_launchStateFile, JsonSerializer.Serialize(new {
                target = launcher,
                savedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            }, JsonOut), new UTF8Encoding(false));
        }
        catch (Exception ex) { Log.Info("NOTIFY click telemetry unavailable: " + ex.Message); }
    }

    private void OnNotificationReceived(ToastNotificationItem item)
    {
        if (IsDisposed || Disposing) return;
        try
        {
            BeginInvoke(new Action(() => {
                SaveNotificationWatermark();
                if (_notificationReady) _notify?.Receive(item);
                else Log.Warn("NOTIFY dropped: view not ready");
            }));
        }
        catch (InvalidOperationException) { /* shutdown */ }
    }

    private void EnsureNotifyView()
    {
        if (!_notificationReady)
        {
            _notificationReady = true;
            _notify ??= new NotifyForm(_theme, _wwwRoot, _dataDir);
            _notify.TargetClicked += OnNotifyTargetClicked;
            _notify.Prepare();
            if (_fullscreenHidden || _paused)
            {
                _notify.SetSuppressed(true);
                if (_notifyWatcher != null)
                {
                    _notifyWatcher.Dispose();
                    _notifyWatcher = null;
                }
            }
        }
        bool blackgold = _theme == "blackgold";
        SendJson(new { type = "notify-preview-ui", active = blackgold, dark = blackgold });
    }

    private void OnNotifyTargetClicked(string name)
    {
        SaveNotificationLaunch(name);
        Log.Info($"NOTIFY click target='{name}'");
        ActivateNotificationTarget(name);
    }

    private void TestNotification()
    {
        if (_paused || _fullscreenHidden)
        {
            Log.Info("NOTIFY test skipped: fullscreen avoid");
            return;
        }
        EnsureNotifyView();
        long id = ++_notifySampleId;
        _notify?.Receive(new ToastNotificationItem(
            9000000000000000000L + id, "MacDock", "灵动岛通知，已就绪",
            "顶部落下一条新消息，轻点就能回到对应应用。", DateTimeOffset.Now));
        Log.Info("NOTIFY test queued id=" + id);
    }

    private void ToggleNotifyVisible()
    {
        if (_paused || _fullscreenHidden) { Log.Info("NOTIFY toggle ignored: fullscreen avoid"); return; }
        _catalog.Config.Notifications = !_catalog.Config.Notifications;
        try
        {
            var state = new { notifications = _catalog.Config.Notifications };
            var cfg = string.IsNullOrWhiteSpace(_options.ConfigPath) ? Path.Combine(AppContext.BaseDirectory, "dock.json") : _options.ConfigPath!;
            if (cfg == _options.ConfigPath)
                File.WriteAllText(cfg, JsonSerializer.Serialize(state, JsonOut), new UTF8Encoding(false));
        }
        catch (Exception ex) { Log.Warn("NOTIFY toggle config save: " + ex.Message); }
        if (!_catalog.Config.Notifications)
        {
            _notifyWatcher?.Dispose();
            _notifyWatcher = null;
            _notify?.DismissNow();
        }
        else if (_notifyWatcher == null)
        {
            try {
                // 重新开启时只读现在的新通知，不将关闭期间的旧积压突然弹出。
                (_notifyPersistedId, _notifyPersistedBaselinePending) = LoadNotifyState();
                _notifyPersistedBaselinePending = true;
                _notifyWatcher = new NotificationWatcher();
                _notifyWatcher.Received += OnNotificationReceived;
                _notifyWatcher.Failed += ex => Log.Error("NOTIFY host receive: " + ex.Message);
                _notifyWatcher.ObservationChanged += () => {
                    SyncNotificationWatermark();
                };
                _notifyWatcher.Start(null, true);
            }
            catch (Exception ex) { Log.Error("NOTIFY watcher resume: " + ex.Message); }
        }
        Log.Info($"NOTIFY enabled={_catalog.Config.Notifications}");
    }

    private void ActivateNotificationTarget(string launcher)
    {
        try
        {
            string? targetExe = WindowTracker.GetProcessExeName(WinUtil.GetWindowProcessId(Native.GetForegroundWindow()));
            // 浏览器里显示网页通知时，点击优先回到浏览器；不要抢走本来就属于通知来源应用的焦点。
            string[] browserFallback = { "chrome", "msedge", "firefox" };
            string chosen = targetExe != null && browserFallback.Contains(targetExe, StringComparer.OrdinalIgnoreCase)
                && (launcher.Contains("http", StringComparison.OrdinalIgnoreCase) || launcher.Contains("。" , StringComparison.OrdinalIgnoreCase))
                ? targetExe : launcher;
            if (targetExe != null && targetExe.Equals("cloudmusic", StringComparison.OrdinalIgnoreCase)
                && !launcher.Contains("网易", StringComparison.OrdinalIgnoreCase)
                && !launcher.Equals("CloudMusic", StringComparison.OrdinalIgnoreCase)) return;
            if (string.IsNullOrWhiteSpace(chosen)) return;
            foreach (var running in Process.GetProcesses()) {
                try {
                    string exe = Path.GetFileNameWithoutExtension(running.MainModule?.FileName ?? "");
                    if (!exe.Equals(chosen, StringComparison.OrdinalIgnoreCase)) continue;
                    if (running.MainWindowHandle != IntPtr.Zero && running.MainWindowHandle != Native.GetForegroundWindow())
                    {
                        if (Native.IsIconic(running.MainWindowHandle)) Native.ShowWindow(running.MainWindowHandle, Native.SW_RESTORE);
                        Native.SetForegroundWindow(running.MainWindowHandle);
                        return;
                    }
                } finally { running.Dispose(); }
            }
            if (chosen is "chrome" or "msedge" or "firefox") return; // 没有已运行窗口，不凭空开新页面。
            if (!System.Text.RegularExpressions.Regex.IsMatch(chosen, @"^[a-zA-Z0-9._+-]+$")) return;
            var psi = new ProcessStartInfo { FileName = "explorer.exe", Arguments = "shell:AppsFolder\\" + chosen, UseShellExecute = true };
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex) { Log.Info("NOTIFY target activation skipped: " + ex.Message); }
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            string userData = Path.Combine(_dataDir, "WebView2");
            Log.Info($"WEBVIEW2 init userData={userData} wwwroot={_wwwRoot}");
            var env = await WebViewEnv.GetAsync(_dataDir);
            await _webView.EnsureCoreWebView2Async(env);
            var core = _webView.CoreWebView2;
            Log.Info($"WEBVIEW2 ready browser={env.BrowserVersionString}");

            _webView.DefaultBackgroundColor = Color.Transparent;
            _webView.AllowExternalDrop = false;

            var settings = core.Settings;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDevToolsEnabled = _options.DevTools;
            settings.IsStatusBarEnabled = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsPinchZoomEnabled = false;
            settings.IsSwipeNavigationEnabled = false;
            settings.IsBuiltInErrorPageEnabled = true;

            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationCompleted += OnNavigationCompleted;
            core.SetVirtualHostNameToFolderMapping("macdock.local", _wwwRoot, CoreWebView2HostResourceAccessKind.Allow);
            core.Navigate("https://macdock.local/index.html");
        }
        catch (Exception ex)
        {
            Log.Error("WebView2 init failed: " + ex);
            try
            {
                MessageBox.Show("MacDock 初始化 WebView2 失败：\n" + ex.Message + "\n\n日志：" + Log.FilePath,
                    "MacDock", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
        }
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        Log.Info($"NAV completed ok={e.IsSuccess} status={e.WebErrorStatus}");
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string json;
        try { json = e.WebMessageAsJson; }
        catch (Exception ex)
        {
            Log.Warn("WebMessage read: " + ex.Message);
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            string type = root.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "") : "";

            switch (type)
            {
                case "ready":
                    if (root.TryGetProperty("dpr", out var dprEl) && dprEl.ValueKind == JsonValueKind.Number)
                    {
                        double d = dprEl.GetDouble();
                        if (d > 0.25 && d < 8) _dpr = d;
                    }
                    _cursorTimer.Start();
                    EnsureNotifyView();
                    SendInit();
                    Log.Info($"READY dpr={_dpr:0.###} dims={root.GetProperty("w")}x{root.GetProperty("h")} hwnd=0x{Handle.ToInt64():X} client={ClientSize.Width}x{ClientSize.Height} dpi={DeviceDpi} iconSize={_iconSizeCss}");
                    break;

                case "resize":
                    if (root.TryGetProperty("dpr", out var dpr2) && dpr2.ValueKind == JsonValueKind.Number)
                    {
                        double d = dpr2.GetDouble();
                        if (d > 0.25 && d < 8) _dpr = d;
                    }
                    Log.Info($"RESIZE {root.GetProperty("w")}x{root.GetProperty("h")} dpr={_dpr:0.###}");
                    break;

                case "click":
                    HandleAppClick(root);
                    break;

                case "launch":
                    HandleAppClick(root);
                    break;

                case "start":
                    HandleStartButton();
                    break;

                case "launchpad":
                    Log.Info("LAUNCHPAD button clicked");
                    _launchpad?.Toggle();
                    break;

                case "dock-sys":
                    HandleSystemAction(root.TryGetProperty("action", out var sa) ? (sa.GetString() ?? "") : "");
                    break;

                case "dynamic-click":
                    if (root.TryGetProperty("exe", out var de) && de.ValueKind == JsonValueKind.String)
                        _tracker.ActivateOrMinimize(de.GetString() ?? "");
                    break;

                case "app-context":
                    ShowAppContextMenu(root);
                    break;

                case "region":
                    if (root.TryGetProperty("parts", out var partsEl) && partsEl.ValueKind == JsonValueKind.Array)
                        ApplyRegionFromJson(partsEl);
                    break;

                case "perf":
                    HandlePerf(root);
                    break;

                case "layout":
                    HandleLayout(json);
                    break;

                case "log":
                    Log.Info("JS " + (root.TryGetProperty("message", out var m) ? m.GetString() : ""));
                    break;

                case "menu":
                    ShowDockMenu();
                    break;

                case "setTheme":
                    if (root.TryGetProperty("theme", out var th) && th.ValueKind == JsonValueKind.String)
                        ApplyTheme(th.GetString() ?? "gemini");
                    break;

                case "testNotify":
                    TestNotification();
                    break;

                default:
                    Log.Warn("Unknown web message type: " + type);
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"WebMessage handling failed: {ex.Message} :: {json.Substring(0, Math.Min(160, json.Length))}");
        }
    }

    // ------------------------------------------------------------ app click / running state

    private void HandleAppClick(JsonElement root)
    {
        if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number) return;
        int id = idEl.GetInt32();
        var app = _catalog.Apps.FirstOrDefault(a => a.Id == id);
        if (app == null)
        {
            SendJson(new { type = "launchResult", id, ok = false, error = "unknown app id" });
            return;
        }

        string? exe = _tracker.GetExeNameForApp(app.Id, app.Path);
        bool dry = _options.DryRun || _catalog.Config.DryRun;

        // 系统壳层快捷方式（此电脑 / 网络 / 回收站）直接打开对应界面，不与普通文件夹窗口混淆
        bool isShellLink = !string.IsNullOrWhiteSpace(app.Args) && app.Args.StartsWith("shell:", StringComparison.OrdinalIgnoreCase);

        // 已运行：点击 → 前台 / 还原 / 最小化
        var result = isShellLink ? ClickResult.NotRunning : _tracker.ActivateOrMinimize(exe ?? "");
        if (result != ClickResult.NotRunning)
        {
            Log.Info($"CLICK id={id} name={app.Name} exe={exe} action={result}");
            SendJson(new { type = "activateResult", id, ok = true, action = result.ToString() });
            RefreshRunningApps();
            return;
        }

        // 未运行：启动
        if (dry)
        {
            _launches++;
            Log.Info($"LAUNCH dry id={id} name={app.Name} path={app.Path}");
            SendJson(new { type = "launchResult", id, ok = true, error = (string?)null, dryRun = true });
            return;
        }

        try
        {
            var psi = new ProcessStartInfo { FileName = app.Path, UseShellExecute = true };
            if (!string.IsNullOrEmpty(app.Args)) psi.Arguments = app.Args!;
            if (!string.IsNullOrWhiteSpace(app.WorkingDirectory)) psi.WorkingDirectory = app.WorkingDirectory!;
            var proc = Process.Start(psi);
            _launches++;
            Log.Info($"LAUNCH id={id} name={app.Name} path={app.Path} args={app.Args ?? ""} pid={proc?.Id}");
            SendJson(new { type = "launchResult", id, ok = true, error = (string?)null });
            // 稍后刷新运行状态（进程让窗口出现需要一点时间）
            var t = new System.Windows.Forms.Timer { Interval = 900 };
            t.Tick += (_, _) => { t.Stop(); t.Dispose(); if (!_paused) RefreshRunningApps(); };
            t.Start();
        }
        catch (Exception ex)
        {
            Log.Error($"LAUNCH failed id={id} name={app.Name}: {ex}");
            SendJson(new { type = "launchResult", id, ok = false, error = ex.Message });
        }
    }

    private void HandleStartButton()
    {
        bool ok = WinUtil.ToggleStartMenu();
        Log.Info($"START button clicked toggled={ok}");
    }

    private void RefreshRunningApps()
    {
        try
        {
            _tracker.Refresh();
            var running = new List<object>();
            var pinnedExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in _catalog.Apps)
            {
                string? exe = _tracker.GetExeNameForApp(app.Id, app.Path);
                if (!string.IsNullOrEmpty(exe)) pinnedExes.Add(exe);
                bool on = exe != null && _tracker.IsRunning(exe);
                if (on) running.Add(new { id = app.Id, count = _tracker.GetWindows(exe!).Count });
            }

            // 未固定在 Dock 里的运行中应用 → 动态出现在 Dock 右侧分隔线后
            var dynamicApps = new List<object>();
            foreach (var item in _tracker.GetRunningSummaries())
            {
                if (pinnedExes.Contains(item.Exe)) continue;
                if (dynamicApps.Count >= 8) break;
                if (!_dynamicIconCache.TryGetValue(item.Exe, out string? icon))
                {
                    icon = !string.IsNullOrEmpty(item.FullPath) ? IconExtractor.GetIconDataUrl(item.FullPath) : null;
                    _dynamicIconCache[item.Exe] = icon;
                }
                string label = Path.GetFileNameWithoutExtension(item.Exe);
                dynamicApps.Add(new { exe = item.Exe, name = label, path = item.FullPath, icon });
            }

            SendJson(new { type = "runningState", running, dynamicApps });
            // 记录前台窗口 exe，供全屏避让/调试
            var fg = Native.GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                Native.GetWindowThreadProcessId(fg, out uint pid);
                var name = WindowTracker.GetProcessExeName(pid);
                if (name != null && name != _lastForegroundExe)
                {
                    _lastForegroundExe = name;
                    Log.Info($"FOREGROUND exe={name}");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("RefreshRunningApps: " + ex.Message);
        }
    }

    // ------------------------------------------------------------ fullscreen avoidance / pause

    private void CheckFullscreen()
    {
        try
        {
            IntPtr islandHwnd = _island != null && _island.IsHandleCreated ? _island.Handle : IntPtr.Zero;
            IntPtr musicHwnd = _music != null && _music.IsHandleCreated ? _music.Handle : IntPtr.Zero;
            IntPtr notifyHwnd = _notify != null && _notify.IsHandleCreated ? _notify.Handle : IntPtr.Zero;
            IntPtr clockHwnd = _clock != null && _clock.IsHandleCreated ? _clock.Handle : IntPtr.Zero;
            var info = WinUtil.FindFullscreen(Handle, islandHwnd, musicHwnd, notifyHwnd);
            // 所有独立桌面卡片都不参与“找出全屏游戏”的判定
            if (info != null)
            {
                IntPtr fh = info.Value.Hwnd;
                if (fh == clockHwnd
                    || (_aiBoard != null && _aiBoard.IsHandleCreated && fh == _aiBoard.Handle)
                    || (_notes != null && _notes.IsHandleCreated && fh == _notes.Handle)
                    || (_shelf != null && _shelf.IsHandleCreated && fh == _shelf.Handle)
                    || (_gallery != null && _gallery.IsHandleCreated && fh == _gallery.Handle)
                    || (_bili != null && _bili.IsHandleCreated && fh == _bili.Handle)
                    || (_game != null && _game.IsHandleCreated && fh == _game.Handle))
                {
                    info = null;
                }
            }
            bool full = info != null;
            if (full && !_fullscreenHidden)
            {
                _fullscreenHidden = true;
                _paused = true;
                _trackTimer.Stop();
                _islandPushTimer.Stop();
                _cursorTimer.Stop();
                _topMostTimer.Stop();
                Hide();
                _island?.SetVisibleForFullscreen(false);
                _clock?.SetVisibleForFullscreen(false);
                _music?.SetVisibleForFullscreen(false);
                _aiBoard?.SetFullscreenHidden(true);
                _notes?.SetFullscreenHidden(true);
                _shelf?.SetFullscreenHidden(true);
                _gallery?.SetFullscreenHidden(true);
                _bili?.SetFullscreenHidden(true);
                _game?.SetFullscreenHidden(true);
                _notify?.SetSuppressed(true);
                _notifyWatcher?.Dispose();
                _notifyWatcher = null;
                Log.Info($"FULLSCREEN enter hwnd=0x{info!.Value.Hwnd.ToInt64():X} pid={info.Value.ProcessId} title='{info.Value.Title}' exe={info.Value.ClassName} => pause render+timer+poll, hide dock+cards");
            }
            else if (!full && _fullscreenHidden)
            {
                _fullscreenHidden = false;
                Show();
                if (!_gameModeActive)
                {
                    _island?.SetVisibleForFullscreen(true);
                    _clock?.SetVisibleForFullscreen(true);
                    _music?.SetVisibleForFullscreen(true);
                    _aiBoard?.SetFullscreenHidden(false);
                    _notes?.SetFullscreenHidden(false);
                    _shelf?.SetFullscreenHidden(false);
                    _gallery?.SetFullscreenHidden(false);
                    _bili?.SetFullscreenHidden(false);
                }
                _game?.SetFullscreenHidden(false);
                _paused = false;
                _trackTimer.Start();
                _islandPushTimer.Start();
                _cursorTimer.Start();
                _topMostTimer.Start();
                _notify?.SetSuppressed(false);
        if (_notifyWatcher == null && _options.Notifications && _catalog.Config.Notifications)
                {
                    _notifyWatcher = new NotificationWatcher();
                    _notifyWatcher.Received += OnNotificationReceived;
                    _notifyWatcher.Failed += ex => Log.Error("NOTIFY host receive: " + ex.Message);
                    _notifyWatcher.ObservationChanged += () => SyncNotificationWatermark();
                    _notifyWatcher.Start(_notifyPersistedId, _notifyPersistedBaselinePending);
                }
                RefreshRunningApps();
                Log.Info("FULLSCREEN exit => dock+island+music+notify resumed");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("CheckFullscreen: " + ex.Message);
        }
    }

    // ------------------------------------------------------------ theme

    private void ApplyTheme(string theme)
    {
        _theme = theme == "blackgold" ? "blackgold" : "gemini";
        string cardTheme = _theme == "blackgold" ? "blackgold" : "starlight";
        SendJson(new { type = "theme", theme = _theme });
        _island?.SendJson(new { type = "theme", theme = _theme });
        _clock?.SendJson(new { type = "theme", theme = _theme });
        _music?.SetTheme(_theme);
        _aiBoard?.ApplyTheme(cardTheme);
        _notes?.ApplyTheme(cardTheme);
        _shelf?.ApplyTheme(cardTheme);
        _gallery?.ApplyTheme(cardTheme);
        _bili?.ApplyTheme(cardTheme);
        _game?.ApplyTheme(cardTheme);
        _launchpad?.SetTheme(_theme);
        _notify?.SetTheme(_theme);
        if (_notify != null) _notify.SetPreview(_theme == "blackgold" || _notify.IsShowing);
        else SendJson(new { type = "notify-preview-ui", active = _theme == "blackgold", dark = _theme == "blackgold" });
        Log.Info($"THEME set {_theme}");
    }

    // ------------------------------------------------------------ island/music state push

    private void OnMediaChanged(Media.MediaSnapshot snap)
    {
        // 后台线程回调：通过 BeginInvoke 让下一拍在 UI 线程推给音乐胶囊（避免跨线程 PostWebMessage）
        try { BeginInvoke(new Action(PushIslandState)); } catch { }
    }

    private void OnMusicMediaAction(string action)
    {
        var svc = _media;
        Log.Info($"MEDIA action={action}");
        _ = Task.Run(async () =>
        {
            bool ok = false;
            try
            {
                if (svc != null && svc.Current.HasSession)
                {
                    Task<bool> pending = action switch
                    {
                        "playpause" => svc.PlayPauseAsync(),
                        "next" => svc.NextAsync(),
                        "previous" => svc.PreviousAsync(),
                        _ => Task.FromResult(false),
                    };
                    ok = await pending.WaitAsync(TimeSpan.FromSeconds(4));
                }
            }
            catch (TimeoutException) { Log.Warn($"MEDIA action={action} timed out"); }
            catch (Exception ex) { Log.Warn($"MEDIA action={action} failed: {ex.Message}"); }

            if (!ok)
            {
                byte vk = action switch
                {
                    "playpause" => VK_MEDIA_PLAY_PAUSE,
                    "next" => VK_MEDIA_NEXT_TRACK,
                    "previous" => VK_MEDIA_PREV_TRACK,
                    _ => 0,
                };
                if (vk != 0)
                {
                    SendMediaKey(vk);
                    ok = true;
                    if (action == "playpause")
                    {
                        if (_fallbackPlaying)
                        {
                            _fallbackPausedMs += (DateTime.UtcNow - _fallbackSongStart).TotalMilliseconds;
                            _fallbackPlaying = false;
                        }
                        else
                        {
                            _fallbackSongStart = DateTime.UtcNow;
                            _fallbackPlaying = true;
                        }
                    }
                    Log.Info($"MEDIA action={action} fallback=mediaKey vk=0x{vk:X2}");
                }
            }
            Log.Info($"MEDIA action={action} ok={ok}");
        });
    }

    /// <summary>打开网易云音乐（待机态点击）：已运行则切到前台，否则拉起 cloudmusic.exe（按配置/默认路径）。</summary>
    private void OpenNeteaseMusic()
    {
        try
        {
            string path = _options.NeteasePath ?? _catalog.Config.NeteasePath ?? MusicForm.DefaultNeteasePath;
            Log.Info($"MUSIC open netease path={path}");
            if (!File.Exists(path))
            {
                // 回退：用公共桌面的快捷方式（若存在）
                string lnk = MusicForm.DefaultNeteaseLnk;
                if (File.Exists(lnk))
                {
                    Process.Start(new ProcessStartInfo(lnk) { UseShellExecute = true });
                    return;
                }
                Log.Warn($"netease path missing: {path}");
                return;
            }
            string exeName = Path.GetFileName(path);
            // 已运行且有窗口 → 切到前台
            _tracker.Refresh();
            var wins = _tracker.GetWindows(exeName);
            if (wins.Count > 0)
            {
                var target = wins.FirstOrDefault(w => w.IsForeground) ?? wins.FirstOrDefault(w => !w.Minimized) ?? wins[0];
                if (target.IsForeground) return;
                if (target.Minimized) Native.ShowWindow(target.Hwnd, Native.SW_RESTORE);
                Native.SetForegroundWindow(target.Hwnd);
                Native.ShowWindow(target.Hwnd, Native.SW_SHOW);
                Log.Info($"MUSIC netease foreground hwnd=0x{target.Hwnd.ToInt64():X} exe={exeName}");
                return;
            }
            // 进程在但窗口尚未出现 → 也走启动（多实例会被网易云自身处理）
            var psi = new ProcessStartInfo { FileName = path, UseShellExecute = true };
            Process.Start(psi);
            Log.Info($"MUSIC netease launched {path}");
        }
        catch (Exception ex) { Log.Warn("MUSIC open netease failed: " + ex.Message); }
    }

    private void ToggleMusicVisible()
    {
        if (_music == null || _music.IsDisposed) return;
        _music.SetUserVisible(_music.IsUserHidden); // 用户隐藏中 → 显示；显示中 → 隐藏
        Log.Info($"MUSIC toggled visible -> {!_music.IsUserHidden}");
    }

    private void PushIslandState()
    {
        if ((_island == null || _island.IsDisposed) && (_music == null || _music.IsDisposed)) return;
        try
        {
            // 系统性能 1s 极轻量采样（GetSystemTimes + GlobalMemoryStatusEx + NVML + 网速 + 磁盘）
            UpdateTelemetry();
            var ps = _perfSnap;
            if (_island != null && !_island.IsDisposed)
            {
                var payload = new
                {
                    type = "state",
                    theme = _theme,
                    cpuName = ps?.CpuName ?? "",
                    cpu = _cpu,
                    cpuTemp = ps?.CpuTempC ?? 0,
                    mem = _mem,
                    memUsedGb = ps?.MemUsedGb ?? 0,
                    memTotalGb = ps?.MemTotalGb ?? 0,
                    gpuAvailable = ps?.GpuAvailable ?? false,
                    gpuName = ps?.GpuName ?? "",
                    gpu = ps?.GpuPct ?? 0,
                    gpuTemp = ps?.GpuTempC ?? 0,
                    vramUsedGb = ps?.VramUsedGb ?? 0,
                    vramTotalGb = ps?.VramTotalGb ?? 0,
                    igpuAvailable = ps?.IgpuAvailable ?? false,
                    igpu = ps?.IgpuPct ?? 0,
                    igpuTemp = ps?.IgpuTempC ?? 0,
                    igpuMemGb = ps?.IgpuMemUsedGb ?? 0,
                    netDownKbps = ps?.NetDownKbps ?? 0,
                    netUpKbps = ps?.NetUpKbps ?? 0,
                    disks = (ps?.Disks ?? Array.Empty<DiskStat>()).Select(d => new
                    {
                        name = d.Name,
                        freeGb = d.FreeGb,
                        totalGb = d.TotalGb,
                        usedPct = d.UsedPct,
                    }),
                };
                _island.SendJson(payload);
            }
            // 独立音乐胶囊：推媒体快照（待机或播放）
            if (_music != null && !_music.IsDisposed)
            {
                Media.MediaSnapshot? snap = null;
                try { snap = _media?.Current; } catch { }
                object media = new { hasSession = false };
                string? activeTitle = null, activeArtist = null;
                string activeSongKey = "";
                bool usingFallback = false;

                if (snap != null && snap.HasSession)
                {
                    activeTitle = snap.Title;
                    activeArtist = snap.Artist;
                    activeSongKey = $"{snap.Title}|{snap.Artist}";
                    media = new
                    {
                        hasSession = true,
                        title = snap.Title,
                        artist = snap.Artist,
                        album = snap.Album,
                        appId = snap.AppId,
                        isPlaying = snap.IsPlaying,
                        status = snap.Status,
                        positionMs = snap.PositionMs,
                        durationMs = snap.DurationMs,
                        artwork = snap.ArtworkDataUrl,
                    };
                }
                else if (TryReadNeteaseWindowTitle(out string wtTitle, out string wtArtist))
                {
                    usingFallback = true;
                    activeTitle = wtTitle;
                    activeArtist = wtArtist;
                    activeSongKey = $"{wtTitle}|{wtArtist}";
                    if (_fallbackKey != activeSongKey)
                    {
                        _fallbackKey = activeSongKey;
                        _fallbackInfo = null;
                        _fallbackPausedMs = 0;
                        _fallbackSongStart = DateTime.UtcNow;
                        _fallbackPlaying = true;
                        Log.Info($"MUSIC FALLBACK netease title='{wtTitle}' artist='{wtArtist}'");
                    }
                    double posMs = _fallbackPausedMs + (_fallbackPlaying ? (DateTime.UtcNow - _fallbackSongStart).TotalMilliseconds : 0);
                    double durMs = _fallbackInfo?.DurationMs ?? 0;
                    if (durMs > 0 && posMs > durMs) posMs = durMs;
                    media = new
                    {
                        hasSession = true,
                        title = _fallbackInfo?.Title ?? wtTitle,
                        artist = _fallbackInfo?.Artist ?? wtArtist,
                        album = _fallbackInfo?.Album ?? "",
                        appId = "cloudmusic",
                        isPlaying = _fallbackPlaying,
                        status = _fallbackPlaying ? "Playing" : "Paused",
                        positionMs = posMs,
                        durationMs = durMs,
                        artwork = _fallbackInfo?.CoverUrl,
                    };
                }

                _music.SendJson(new { type = "state", theme = _theme, cpu = _cpu, mem = _mem, media });
                if (!string.IsNullOrWhiteSpace(activeTitle))
                {
                    string sig = $"{activeTitle}|{activeArtist}|{(usingFallback ? "wt" : snap?.AppId)}|{(usingFallback ? _fallbackPlaying : snap?.IsPlaying)}";
                    if (sig != _lastMusicSig)
                    {
                        _lastMusicSig = sig;
                        Log.Info($"MUSIC STATE src={(usingFallback ? "windowTitle" : "smtc")} title='{activeTitle}' artist='{activeArtist}'");
                    }
                    if (activeSongKey != _lastLyricSongKey)
                    {
                        _lastLyricSongKey = activeSongKey;
                        string t = activeTitle!, a = activeArtist ?? "", keyCopy = activeSongKey;
                        _ = Task.Run(async () =>
                        {
                            var info = await Media.NeteaseLyricService.GetTrackInfoAsync(t, a).ConfigureAwait(false);
                            if (IsDisposed || !IsHandleCreated || _music == null || _music.IsDisposed) return;
                            try
                            {
                                BeginInvoke(new Action(() =>
                                {
                                    if (_music == null || _music.IsDisposed || _lastLyricSongKey != keyCopy) return;
                                    if (info != null && _fallbackKey == keyCopy) _fallbackInfo = info;
                                    var lines = info?.Lyrics ?? Array.Empty<Media.LyricLine>();
                                    string altKey = info != null ? $"{info.Title}|{info.Artist}" : keyCopy;
                                    _music.SendJson(new
                                    {
                                        type = "lyrics",
                                        songKey = keyCopy,
                                        altKey,
                                        lines = lines.Select(l => new { timeMs = l.TimeMs, text = l.Text }),
                                    });
                                    Log.Info($"LYRIC/META pushed song='{t}' lines={lines.Length} cover={(info?.CoverUrl != null ? "yes" : "no")}");
                                }));
                            }
                            catch { }
                        });
                    }
                }
                else if (_lastMusicSig != "")
                {
                    _lastMusicSig = "";
                    _lastLyricSongKey = "";
                    _fallbackKey = "";
                    _fallbackInfo = null;
                    Log.Info("MUSIC STATE standby (no netease session)");
                }
            }
            _lastTelemetryPush = DateTime.Now;
        }
        catch (Exception ex)
        {
            Log.Warn("PushIslandState: " + ex.Message);
        }
    }

    private void UpdateTelemetry()
    {
        try
        {
            var s = _sysMon.Sample();
            _perfSnap = s;
            _cpu = s.CpuPct;
            _mem = s.MemPct;
        }
        catch { }
    }

    // ------------------------------------------------------------ misc handlers

    private void SendInit()
    {
        bool perf = _options.Perf || _catalog.Config.Perf;
        bool debug = _options.DebugOverlay || _catalog.Config.DebugOverlay;
        bool dry = _options.DryRun || _catalog.Config.DryRun;
        var payload = new
        {
            type = "init",
            apps = _catalog.Apps.Select(a => new { id = a.Id, name = a.Name, icon = a.IconDataUrl }),
            iconSize = _iconSizeCss,
            theme = _theme,
            startButton = _options.StartButton && _catalog.Config.StartButton,
            debug,
            perf,
            dryRun = dry,
        };
        SendJson(payload);
        Log.Info($"INIT sent apps={_catalog.Apps.Count} iconSize={_iconSizeCss} theme={_theme} startButton={_options.StartButton && _catalog.Config.StartButton} perf={perf} debug={debug} dryRun={dry}");
    }

    private void SendJson(object payload)
    {
        var core = _webView.CoreWebView2;
        if (core == null) return;
        try
        {
            core.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOut));
        }
        catch (Exception ex)
        {
            Log.Warn("PostWebMessage failed: " + ex.Message);
        }
    }

    // 宿主自己的初始胶囊区域：页面 ready 之前先给窗口一个安全的可点击范围。
    private void ApplyIdleRegion(string source)
    {
        int n = _catalog.Apps.Count;
        if (n == 0) return;
        double I = _iconSizeCss;
        double w = n * I + (n - 1) * Gap + 2 * PadX + StartButtonWidthCss;
        double h = I + 2 * PadY;
        double cssW = ClientSize.Width / _dpr;
        double cssH = ClientSize.Height / _dpr;
        double left = (cssW - w) / 2;
        double top = cssH - BottomMargin - h;
        var parts = new List<RegionPart>
        {
            new(left - 1.25, top - 1.25, w + 2.5, h + 2.5, DockRadius + 1.25),
        };
        ApplyRegion(parts, source);
    }

    private void ApplyRegionFromJson(JsonElement partsEl)
    {
        var parts = new List<RegionPart>();
        foreach (var el in partsEl.EnumerateArray())
        {
            if (parts.Count >= 28) break;
            if (el.ValueKind != JsonValueKind.Object) continue;
            if (!TryNum(el, "x", out double x) || !TryNum(el, "y", out double y)
                || !TryNum(el, "w", out double w) || !TryNum(el, "h", out double h)
                || !TryNum(el, "r", out double r)) continue;
            parts.Add(new RegionPart(x, y, w, h, r));
        }
        if (parts.Count == 0) return;
        ApplyRegion(parts, "js");
    }

    private static bool TryNum(JsonElement el, string name, out double value)
    {
        value = 0;
        return el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number
               && p.TryGetDouble(out value) && double.IsFinite(value);
    }

    private void ApplyRegion(IReadOnlyList<RegionPart> parts, string source)
    {
        if (!IsHandleCreated) return;
        double s = _dpr;
        IntPtr combined = IntPtr.Zero;
        int used = 0;

        foreach (var p in parts)
        {
            if (!(p.W > 0) || !(p.H > 0)) continue;
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.R)) continue;

            int l = (int)Math.Floor(p.X * s);
            int t = (int)Math.Floor(p.Y * s);
            int r = (int)Math.Ceiling((p.X + p.W) * s);
            int b = (int)Math.Ceiling((p.Y + p.H) * s);
            if (r <= l || b <= t) continue;
            if (r - l > 20000 || b - t > 20000) continue;

            double radCss = Math.Min(Math.Max(p.R, 0), Math.Min(p.W, p.H) / 2.0);
            int rad = (int)Math.Round(radCss * s);
            IntPtr part = Native.CreateRoundRectRgn(l, t, r + 1, b + 1, Math.Max(0, rad * 2), Math.Max(0, rad * 2));
            if (part == IntPtr.Zero) continue;

            if (combined == IntPtr.Zero) combined = part;
            else
            {
                Native.CombineRgn(combined, combined, part, Native.RGN_OR);
                Native.DeleteObject(part);
            }
            used++;
        }

        if (combined == IntPtr.Zero)
        {
            Log.Warn($"region: no valid parts ({parts.Count}) src={source}");
            return;
        }

        int ok = Native.SetWindowRgn(Handle, combined, true);
        if (ok == 0)
        {
            int err = Marshal.GetLastWin32Error();
            _regionErrors++;
            Native.DeleteObject(combined);
            Log.Warn($"ERROR SetWindowRgn failed err={err} parts={used}");
            return;
        }

        _regionUpdates++;
        if (_regionUpdates == 1 || _regionUpdates % 120 == 0 || (_regionErrors > 0 && _regionUpdates % 20 == 0))
        {
            Log.Info($"REGION #{_regionUpdates} src={source} parts={used} errors={_regionErrors} bounds={Native.DescribeWindowRegion(Handle)}");
        }
    }

    private void OnCursorTimerTick(object? sender, EventArgs e)
    {
        if (!IsHandleCreated || _webView.CoreWebView2 == null) return;
        try
        {
            if (!Native.GetCursorPos(out Native.POINT pt)) return;
            var client = PointToClient(new Point(pt.X, pt.Y));
            bool inside = client.X >= 0 && client.Y >= 0 && client.X < ClientSize.Width && client.Y < ClientSize.Height;
            bool inDock = inside && Native.IsPointInWindowRegion(Handle, client.X, client.Y);
            if (_cursorInDock && !inDock) SendJson(new { type = "pointerOutside" });
            _cursorInDock = inDock;
        }
        catch { }
    }

    private void HandlePerf(JsonElement root)
    {
        Log.Info($"PERF {root.GetRawText()} regionUpdates={_regionUpdates} regionErrors={_regionErrors} launches={_launches}");
        try
        {
            var node = JsonNode.Parse(root.GetRawText()) as JsonObject ?? new JsonObject();
            node["regionUpdates"] = _regionUpdates;
            node["regionErrors"] = _regionErrors;
            node["launches"] = _launches;
            File.WriteAllText(Path.Combine(_logDir, "perf.json"), node.ToJsonString(JsonOut), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Log.Warn("perf.json write failed: " + ex.Message);
        }
    }

    private void HandleLayout(string json)
    {
        try
        {
            File.WriteAllText(Path.Combine(_logDir, "layout.json"), json, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Log.Warn("layout.json write failed: " + ex.Message);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var dock = root.GetProperty("dock");
            int slots = root.GetProperty("slots").GetArrayLength();
            Log.Info($"LAYOUT dock=({dock.GetProperty("x").GetDouble():0.##},{dock.GetProperty("y").GetDouble():0.##},{dock.GetProperty("w").GetDouble():0.##},{dock.GetProperty("h").GetDouble():0.##}) slots={slots} iconSize={root.GetProperty("iconSize").GetDouble():0.##} dpr={root.GetProperty("dpr").GetDouble():0.###} win={Bounds.X},{Bounds.Y},{Bounds.Width}x{Bounds.Height}");
        }
        catch { }
    }

    private void HandleSystemAction(string action)
    {
        switch (action)
        {
            case "tray": WinUtil.OpenSystemTrayOverflow(); break; // 展开隐藏系统托盘图标
            case "quick": WinUtil.SendWinChord(0x41); break;      // Win + A：音量 / Wi-Fi / 蓝牙快捷设置
            case "desktop": WinUtil.SendWinChord(0x4D); break;    // Win + M：最小化全部窗口看壁纸（不把 Dock 压到桌面后）
            case "notify": WinUtil.SendWinChord(0x4E); break;     // Win + N：通知中心与日历
            case "taskbar-lock": ToggleTaskbarLock(); break;      // 锁定隐藏 / 解锁恢复 Windows 原生任务栏
        }
    }

    private void ToggleTaskbarLock()
    {
        _taskbarLocked = !_taskbarLocked;
        WinUtil.SetNativeTaskbarHidden(_taskbarLocked);
        SendJson(new { type = "taskbar-lock-state", locked = _taskbarLocked });
        Log.Info($"TASKBAR lock={_taskbarLocked}");
    }

    private void ReloadDockApps()
    {
        try
        {
            double scale = Math.Max(1.0, DeviceDpi / 96.0);
            _iconSizeCss = FitIconSize(scale);
            _restWindow = ComputeWindowRect(scale);
            if (Bounds != _restWindow) Bounds = _restWindow;
            SendInit();
            RefreshRunningApps();
            Log.Info($"DOCK reloaded apps={_catalog.Apps.Count}");
        }
        catch (Exception ex) { Log.Warn("ReloadDockApps: " + ex.Message); }
    }

    private void ShowAppContextMenu(JsonElement root)
    {
        try
        {
            int id = root.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int v) ? v : 0;
            string name = root.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
            string exe = root.TryGetProperty("exe", out var eEl) ? (eEl.GetString() ?? "") : "";
            string path = root.TryGetProperty("path", out var pEl) ? (pEl.GetString() ?? "") : "";
            bool isDynamic = root.TryGetProperty("isDynamic", out var dEl) && dEl.ValueKind == JsonValueKind.True;

            var app = !isDynamic ? _catalog.Apps.FirstOrDefault(a => a.Id == id) : null;
            if (app != null)
            {
                name = app.Name;
                path = app.Path;
                exe = _tracker.GetExeNameForApp(app.Id, app.Path) ?? "";
            }

            bool isRunning = !string.IsNullOrEmpty(exe) && _tracker.IsRunning(exe);
            var menu = GlassMenu.Create(_theme);

            if (isRunning)
            {
                menu.Items.Add($"切换到「{name}」", null, (_, _) => _tracker.ActivateOrMinimize(exe));
                menu.Items.Add($"关闭「{name}」窗口", null, (_, _) => _tracker.CloseAllWindows(exe));
                menu.Items.Add(new ToolStripSeparator());
            }

            if (!string.IsNullOrEmpty(path))
            {
                menu.Items.Add("新开一个实例", null, (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo(app?.ShortcutPath ?? path) { UseShellExecute = true }); } catch { }
                });
                menu.Items.Add("以管理员身份运行", null, (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "runas" }); } catch { }
                });
                menu.Items.Add(new ToolStripSeparator());
            }

            if (isDynamic)
            {
                menu.Items.Add($"固定「{name}」到 Dock", null, (_, _) =>
                {
                    if (_catalog.PinAppByName(name, path)) ReloadDockApps();
                });
            }
            else if (app != null)
            {
                menu.Items.Add($"从 Dock 移除「{name}」", null, (_, _) =>
                {
                    if (_catalog.UnpinAppByName(app.Name)) ReloadDockApps();
                });
            }

            menu.Closed += (_, _) => BeginInvoke(new Action(() => { try { menu.Dispose(); } catch { } }));
            Native.SetForegroundWindow(Handle);
            menu.Show(Cursor.Position);
            Native.SetForegroundWindow(menu.Handle);
        }
        catch (Exception ex) { Log.Warn("ShowAppContextMenu: " + ex.Message); }
    }

    private void ShowDockMenu()
    {
        try
        {
            var menu = GlassMenu.Create(_theme);
            menu.Items.Add("切换主题：杰米奈星光", null, (_, _) => ApplyTheme("gemini"));
            menu.Items.Add("切换主题：黑金巡猎", null, (_, _) => ApplyTheme("blackgold"));
            menu.Items.Add("显示/隐藏时间卡片", null, (_, _) => _clock?.ToggleVisible());
            menu.Items.Add("显示/隐藏音乐胶囊", null, (_, _) => ToggleMusicVisible());
            var cardsMenu = new ToolStripMenuItem("桌面新卡片开关");
            cardsMenu.DropDownItems.Add("四 AI 协作状态卡", null, (_, _) => { if (_aiBoard != null) _aiBoard.SetUserVisible(!_aiBoard.Visible); });
            cardsMenu.DropDownItems.Add("极简便签 & 倒计时卡", null, (_, _) => { if (_notes != null) _notes.SetUserVisible(!_notes.Visible); });
            cardsMenu.DropDownItems.Add("文件暂存架 & 剪切板", null, (_, _) => { if (_shelf != null) _shelf.SetUserVisible(!_shelf.Visible); });
            cardsMenu.DropDownItems.Add("桌面玻璃画廊相框", null, (_, _) => { if (_gallery != null) _gallery.SetUserVisible(!_gallery.Visible); });
            cardsMenu.DropDownItems.Add("B站创作数据 & 热搜", null, (_, _) => { if (_bili != null) _bili.SetUserVisible(!_bili.Visible); });
            cardsMenu.DropDownItems.Add("二游日常 & 游戏模式", null, (_, _) => { if (_game != null) _game.SetUserVisible(!_game.Visible); });
            cardsMenu.DropDownItems.Add(new ToolStripSeparator());
            cardsMenu.DropDownItems.Add("重置全部新卡片位置", null, (_, _) =>
            {
                _aiBoard?.ResetToDefaultPosition();
                _notes?.ResetToDefaultPosition();
                _shelf?.ResetToDefaultPosition();
                _gallery?.ResetToDefaultPosition();
                _bili?.ResetToDefaultPosition();
                _game?.ResetToDefaultPosition();
            });
            menu.Items.Add(cardsMenu);
            menu.Items.Add("测试灵动岛通知", null, (_, _) => TestNotification());
            menu.Items.Add("隐藏/显示灵动岛通知", null, (_, _) => ToggleNotifyVisible());
            menu.Items.Add(new ToolStripSeparator());
            var autoItem = new ToolStripMenuItem("开机自动启动 MacDock") { Checked = WinUtil.IsAutoStartEnabled(), CheckOnClick = true };
            autoItem.Click += (_, _) => WinUtil.SetAutoStart(autoItem.Checked);
            menu.Items.Add(autoItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("打开日志文件夹", null, (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", _logDir) { UseShellExecute = true }); } catch { }
            });
            menu.Items.Add("重新载入界面", null, (_, _) =>
            {
                try { _webView.Reload(); } catch { }
                _clock?.Reload();
            });
            menu.Items.Add("退出 MacDock", null, (_, _) => Close());
            menu.Closed += (_, _) => BeginInvoke(new Action(() =>
            {
                try { menu.Dispose(); } catch { }
            }));
            Native.SetForegroundWindow(Handle);
            menu.Show(Cursor.Position);
            Native.SetForegroundWindow(menu.Handle);
        }
        catch (Exception ex)
        {
            Log.Warn("menu: " + ex.Message);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        Log.Info($"CLOSING reason={e.CloseReason}");
        if (_taskbarLocked) { try { WinUtil.SetNativeTaskbarHidden(false); } catch { } }
        _cursorTimer.Stop();
        _topMostTimer.Stop();
        _trackTimer.Stop();
        _fullscreenTimer.Stop();
        _islandPushTimer.Stop();
        _notifyWatcher?.Dispose();
        _notifyWatcher = null;
        if (_notify != null && !_notify.IsDisposed)
        {
            try { _notify.Close(); } catch { }
        }
        try { _media?.Stop(); _media?.Dispose(); } catch { }
        try { _sysMon.Dispose(); } catch { }
        try { _tracker.Dispose(); } catch { }
        if (_island != null && !_island.IsDisposed)
        {
            try { _island.UnregisterAppBar(); } catch { }
            try { _island.Close(); } catch { }
        }
        if (_clock != null && !_clock.IsDisposed)
        {
            try { _clock.Close(); } catch { }
        }
        if (_music != null && !_music.IsDisposed)
        {
            try { _music.Close(); } catch { }
        }
        foreach (Form? f in new Form?[] { _aiBoard, _notes, _shelf, _gallery, _bili, _game })
        {
            if (f != null && !f.IsDisposed) { try { f.Close(); } catch { } }
        }
        if (_launchpad != null && !_launchpad.IsDisposed)
        {
            try { _launchpad.Close(); } catch { }
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _cursorTimer.Dispose();
        _topMostTimer.Dispose();
        _trackTimer.Dispose();
        _fullscreenTimer.Dispose();
        _islandPushTimer.Dispose();
        base.OnFormClosed(e);
    }

}
