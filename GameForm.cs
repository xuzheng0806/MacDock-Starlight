using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MacDock;

/// <summary>二游日常：校准值仅由页面按墙钟递增，宿主只记录锚点和 UTC；切换游戏模式只触发事件，不操作其他窗体。</summary>
internal sealed class GameForm : Form
{
    private const double DefaultWidthCss = 273, DefaultHeightCss = 250;
    private const double MinWidthCss = 230, MinHeightCss = 210, MaxWidthCss = 1200, MaxHeightCss = 1800;
    private const double ShadowPadCss = 8, RadiusCss = 26;
    private const int GenshinMax = 200, StarRailMax = 240;
    private static readonly string[] BoostHints = ["leigod", "雷神"];
    private static readonly string[] Executables = ["LeigodAccelerator.exe", "Leigod.exe", "雷神加速器.exe"];
    private static readonly JsonSerializerOptions JsonOut = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly System.Net.Http.HttpClient AnnHttp = new() { Timeout = TimeSpan.FromSeconds(10) };
    private const string GenshinAnnUrl = "https://hk4e-api.mihoyo.com/common/hk4e_cn/announcement/api/getAnnList?game=hk4e&game_biz=hk4e_cn&lang=zh-cn&bundle_id=hk4e_cn&platform=pc&region=cn_gf01&level=60&uid=100000000";
    private sealed record GenshinEventItem(string Title, string FullTitle, string EndTime, long EndMs, bool IsWish);
    private List<GenshinEventItem> _events = [];
    private const string Ky3DbPath = @"F:\杂项\D\Data\Userdata.db";
    private const string Ky3WalPath = @"F:\杂项\D\Data\Userdata.db-wal";
    private DateTime _lastKy3WriteUtc = DateTime.MinValue;
    private DateTimeOffset _lastKy3RefreshUtc = DateTimeOffset.MinValue;
    public event Action<bool>? GameModeToggled;
    private readonly string _wwwRoot, _dataDir, _posFile, _gameFile;
    private readonly CoreWebView2Environment _env;
    private readonly GameAccountService _accounts;
    private readonly WebView2 _webView;
    private readonly System.Windows.Forms.Timer _topMostTimer;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _fileGate = new(1, 1);
    private readonly System.Windows.Forms.Timer _clockTimer;
    private readonly System.Windows.Forms.Timer _syncTimer;
    private bool _syncing;
    private string _theme = "starlight", _resizeEdge = "", _mode = "off";
    private Rectangle _dragStartWin, _resizeStartWin;
    private double _dpr = 1, _cardWidthCss = DefaultWidthCss, _cardHeightCss = DefaultHeightCss, _offsetMs, _rttMs;
    private long _lastSent, _modeId, _modeAck;
    private bool _dragging, _resizing, _closed, _userHidden, _suppressed, _coreReady, _pageReady, _launchingBoost, _windowHidden;
    private TankData? _genshin, _starrail;
    private bool? _requestedByUi;

    private sealed record TankData(int Value, DateTimeOffset SavedUtc);
    private sealed record GameData(TankData? Genshin, TankData? Starrail, string Mode);

    public GameForm(string wwwRoot, string dataDir, CoreWebView2Environment env)
    {
        _wwwRoot = wwwRoot; _dataDir = dataDir; _env = env;
        _posFile = Path.Combine(dataDir, "game-pos.json"); _gameFile = Path.Combine(dataDir, "game-data.json");
        _accounts = new GameAccountService(dataDir);
        Text = "MacDockGameCard";
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
        TopMost = false; AutoScaleMode = AutoScaleMode.None; BackColor = Color.Black; DoubleBuffered = true;
        var saved = LoadGameState();
        _genshin = saved.Genshin; _starrail = saved.Starrail; _mode = saved.Mode == "on" ? "on" : "off";
        _webView = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Transparent, TabStop = false };
        Controls.Add(_webView);
        _topMostTimer = new System.Windows.Forms.Timer { Interval = 400 };
        _topMostTimer.Tick += (_, _) => { };
        _clockTimer = new System.Windows.Forms.Timer { Interval = 30000 };
        _clockTimer.Tick += (_, _) => { SendClock(DateTimeOffset.UtcNow); _ = SyncFromKy3Async(force: false); };
        _syncTimer = new System.Windows.Forms.Timer { Interval = 15 * 60 * 1000 };
        _syncTimer.Tick += (_, _) => { _ = RefreshGenshinEventsAsync(); _ = SyncFromKy3Async(force: true); };
        Shown += async (_, _) =>
        {
            try
            {
                await InitializeWebViewAsync(env, _lifetime.Token);
                _clockTimer.Start();
                _syncTimer.Start();
                _ = RefreshGenshinEventsAsync();
                _ = SyncFromKy3Async(force: true);
            }
            catch (Exception ex) { Log.Warn("GAME init failed: " + ex.Message); }
        };
        FormClosed += (_, _) =>
        {
            _lifetime.Cancel(); _lifetime.Dispose(); _topMostTimer.Dispose(); _clockTimer.Dispose(); _syncTimer.Dispose(); _fileGate.Dispose();
            if (_requestedByUi == true)
            {
                _requestedByUi = false;
                try { GameModeToggled?.Invoke(false); } catch (Exception ex) { Log.Warn("GAME restore: " + ex.Message); }
            }
        };
    }

    public void ApplyTheme(string theme)
    {
        _theme = string.Equals(theme, "blackgold", StringComparison.OrdinalIgnoreCase) ? "blackgold" : "starlight";
        SendJson(new { type = "theme", theme = _theme });
    }

    public void SetFullscreenHidden(bool hidden) { _suppressed = hidden; ApplyVisibility(); }

    public void SetUserVisible(bool visible)
    {
        bool changed = _userHidden != !visible;
        _userHidden = !visible; ApplyVisibility();
        if (changed && !_suppressed) SetStatus(_userHidden ? "计时暂停 · 回来后会校准" : "计时已开启 · 每分钟同步");
    }

    public void ResetToDefaultPosition()
    {
        if (_closed || IsDisposed || !IsHandleCreated) return;
        _dragging = _resizing = false; _resizeEdge = "";
        _cardWidthCss = DefaultWidthCss; _cardHeightCss = DefaultHeightCss;
        _dpr = Native.GetDpiForWindow(Handle) / 96.0;
        if (_dpr <= 0) _dpr = DeviceDpi / 96.0;
        Bounds = ClampToScreen(DefaultRect(3334, 1480));
        FitShadowRegion(); SendInit(); SavePosition(); Log.Info($"GAME reset to default {Bounds}");
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closed)
        {
            _closed = true; _lifetime.Cancel(); _topMostTimer.Stop(); _dragging = _resizing = false;
            try { SavePosition(); } catch (Exception ex) { Log.Warn("GAME pos save failed: " + ex.Message); }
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
            Log.Info($"GAME window bounds={Bounds} dpr={_dpr:0.###}");
        }
        catch (Exception ex) { Log.Warn("GAME geometry: " + ex.Message); }
        try
        {
            var margins = new Native.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            Native.DwmExtendFrameIntoClientArea(Handle, ref margins);
        }
        catch (Exception ex) { Log.Warn("GAME DwmExtendFrame failed: " + ex.Message); }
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
        core.NavigationCompleted += (_, ev) =>
        {
            if (ev.IsSuccess) Log.Info("GAME READY");
            else Log.Warn($"GAME navigation failed status={ev.WebErrorStatus}");
        };
        core.SetVirtualHostNameToFolderMapping("macdock.local", _wwwRoot, CoreWebView2HostResourceAccessKind.Allow);
        core.Navigate("https://macdock.local/game.html");
        _coreReady = true;
    }

    private Rectangle DefaultRect(int x, int y)
    {
        double dpiScale = Math.Max(_dpr, DeviceDpi / 96.0);
        int w = (int)Math.Round((_cardWidthCss + 2 * ShadowPadCss) * dpiScale), h = (int)Math.Round((_cardHeightCss + 2 * ShadowPadCss) * dpiScale);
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
        p = new Point(3334, 1456);
        try
        {
            if (!File.Exists(_posFile)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(_posFile));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("w", out var wEl) && wEl.TryGetDouble(out double wCss) && double.IsFinite(wCss)) _cardWidthCss = Math.Clamp(wCss, MinWidthCss, MaxWidthCss);
            if (root.TryGetProperty("h", out var hEl) && hEl.TryGetDouble(out double hCss) && double.IsFinite(hCss)) _cardHeightCss = Math.Clamp(hCss, MinHeightCss, MaxHeightCss);
            if (!TryNum(root, "x", out double x) || !TryNum(root, "y", out double y)) return false;
            p = new Point((int)Math.Round(x), (int)Math.Round(y)); return true;
        }
        catch { return false; }
    }

    private static void WriteJsonAtomic(string file, string json)
    {
        string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(tmp, json, new UTF8Encoding(false)); File.Move(tmp, file, true); }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
    }

    private void SavePosition()
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            WriteJsonAtomic(_posFile, JsonSerializer.Serialize(new
            {
                x = Left, y = Top, w = Math.Round(_cardWidthCss, 1), h = Math.Round(_cardHeightCss, 1), savedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            }, JsonOut));
        }
        catch (Exception ex) { Log.Warn("GAME pos save failed: " + ex.Message); }
    }

    private GameData LoadGameState()
    {
        if (!File.Exists(_gameFile)) return new GameData(null, null, "off");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_gameFile));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new GameData(null, null, "off");
            TankData? gen = root.TryGetProperty("genshin", out var g) ? ParseTank(g, GenshinMax) : null;
            TankData? rail = root.TryGetProperty("starrail", out var s) ? ParseTank(s, StarRailMax) : null;
            string mode = root.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String && m.GetString() == "on" ? "on" : "off";
            return new GameData(gen, rail, mode);
        }
        catch (Exception ex) { Log.Warn("GAME data load failed: " + ex.Message); return new GameData(null, null, "off"); }
    }

    private static TankData? ParseTank(JsonElement node, int max)
    {
        if (node.ValueKind != JsonValueKind.Object) return null;
        if (!node.TryGetProperty("value", out var valueEl) || valueEl.ValueKind != JsonValueKind.Number || !valueEl.TryGetInt32(out int value) || value < 0 || value > max) return null;
        if (!node.TryGetProperty("savedUtc", out var savedEl) || savedEl.ValueKind != JsonValueKind.String || !DateTimeOffset.TryParse(savedEl.GetString(), out var saved)) return null;
        return new TankData(value, saved.UtcDateTime);
    }

    private void SendInit()
    {
        SendJson(new { type = "game-init", width = _cardWidthCss, height = _cardHeightCss, padding = ShadowPadCss, radius = RadiusCss, theme = _theme, saved = Payload() });
    }

    private object Payload()
    {
        var accounts = _accounts.Store.Accounts.Select(a => new
        {
            id = a.Id,
            platform = a.Platform,
            platformName = a.PlatformName,
            accountName = a.AccountName
        }).ToArray();
        var games = _accounts.Store.Games
            .Where(g => string.Equals(g.GameBiz, "hk4e_cn", StringComparison.OrdinalIgnoreCase)
                || g.Name.Contains("原神", StringComparison.OrdinalIgnoreCase))
            .Select(g => new
        {
            id = g.Id,
            accountId = g.AccountId,
            platform = g.Platform,
            biz = g.GameBiz,
            name = g.Name,
            nickname = g.Nickname,
            mark = g.Mark,
            accent = g.Accent,
            current = g.Current,
            max = g.Max,
            recoverySec = g.RecoverySec,
            remainSec = g.RemainSec,
            extra = g.Extra,
            openUrl = g.OpenUrl,
            autoSynced = g.AutoSynced,
            syncedUtc = g.SyncedUtc
        }).ToArray();
        var events = _events.Select(ev => new
        {
            title = ev.Title,
            fullTitle = ev.FullTitle,
            endTime = ev.EndTime,
            endMs = ev.EndMs,
            isWish = ev.IsWish
        }).ToArray();
        return new { savedUtc = DateTimeOffset.UtcNow, mode = _mode, accounts, games, events };
    }

    private async Task RefreshGenshinEventsAsync()
    {
        try
        {
            using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, GenshinAnnUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            using var resp = await AnnHttp.SendAsync(req, _lifetime.Token);
            if (!resp.IsSuccessStatusCode) return;
            using var stream = await resp.Content.ReadAsStreamAsync(_lifetime.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: _lifetime.Token);
            if (!doc.RootElement.TryGetProperty("data", out var data) || !data.TryGetProperty("list", out var groups)) return;

            var now = DateTimeOffset.Now;
            var list = new List<GenshinEventItem>();
            foreach (var grp in groups.EnumerateArray())
            {
                int typeId = grp.TryGetProperty("type_id", out var tid) && tid.TryGetInt32(out int t) ? t : 0;
                if (typeId != 1) continue; // 1 = 活动公告
                if (!grp.TryGetProperty("list", out var items)) continue;
                foreach (var item in items.EnumerateArray())
                {
                    string rawTitle = item.TryGetProperty("title", out var tt) ? (tt.GetString() ?? "").Trim() : "";
                    string endStr = item.TryGetProperty("end_time", out var et) ? (et.GetString() ?? "").Trim() : "";
                    if (rawTitle.Length == 0 || endStr.Length == 0) continue;
                    if (rawTitle.Contains("礼包") || rawTitle.Contains("上架") || rawTitle.Contains("服装") || rawTitle.Contains("纪行说明")) continue;
                    if (!DateTime.TryParse(endStr, out var endLocal)) continue;
                    var endDto = new DateTimeOffset(endLocal, TimeSpan.FromHours(8));
                    var remain = endDto - now;
                    if (remain.TotalMinutes <= 0 || remain.TotalDays > 65) continue;

                    bool isWish = rawTitle.Contains("祈愿") || rawTitle.Contains("神铸赋形");
                    string shortTitle = CleanEventTitle(rawTitle);
                    list.Add(new GenshinEventItem(shortTitle, rawTitle, endLocal.ToString("MM/dd HH:mm"), endDto.ToUnixTimeMilliseconds(), isWish));
                }
            }
            _events = list.OrderBy(x => x.EndMs).Take(12).ToList();
            if (!_closed && !IsDisposed && _pageReady) SendInit();
        }
        catch (Exception ex) { Log.Warn("GENSHIN events fetch: " + ex.Message); }
    }

    private static string CleanEventTitle(string raw)
    {
        string s = raw.Replace("「", "").Replace("」", "").Replace("概率UP！", "").Replace("概率UP!", "").Trim();
        int idx = s.IndexOf("，可额外获得", StringComparison.Ordinal);
        if (idx > 0) s = s[..idx];
        idx = s.IndexOf("世界任务说明", StringComparison.Ordinal);
        if (idx > 0) s = s[..idx] + "任务";
        if (s.Length > 24) s = s[..23] + "…";
        return s.Trim();
    }

    private async Task SyncFromKy3Async(bool force)
    {
        if (_closed || IsDisposed || !File.Exists(Ky3DbPath)) return;
        try
        {
            var wt = File.GetLastWriteTimeUtc(Ky3DbPath);
            if (File.Exists(Ky3WalPath))
            {
                var walWt = File.GetLastWriteTimeUtc(Ky3WalPath);
                if (walWt > wt) wt = walWt;
            }
            if (!force && wt <= _lastKy3WriteUtc) return;
            _lastKy3WriteUtc = wt;

            const string pyExe = @"D:\bili-cli-venv\Scripts\python.exe";
            if (!File.Exists(pyExe)) return;

            var psi = new ProcessStartInfo(pyExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.Environment["PYTHONUTF8"] = "1";
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(
                "import sqlite3,json;c=sqlite3.connect(r'file:F:/杂项/D/Data/Userdata.db?mode=ro',uri=True);" +
                "r=c.execute('SELECT Uid,RefreshTime,DailyNote FROM daily_notes ORDER BY RefreshTime DESC LIMIT 1').fetchone();" +
                "c.close();print(json.dumps({'uid':r[0],'refresh':r[1],'note':json.loads(r[2])},ensure_ascii=False) if r and r[2] else '{}')");

            using var proc = Process.Start(psi);
            if (proc == null) return;
            string stdout = await proc.StandardOutput.ReadToEndAsync(_lifetime.Token);
            await proc.WaitForExitAsync(_lifetime.Token);
            stdout = stdout.Trim();
            if (string.IsNullOrEmpty(stdout) || stdout == "{}") return;

            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            if (!root.TryGetProperty("note", out var note) || note.ValueKind != JsonValueKind.Object) return;
            string uid = root.TryGetProperty("uid", out var uEl) ? (uEl.GetString() ?? "") : "";
            string refreshStr = root.TryGetProperty("refresh", out var rEl) ? (rEl.GetString() ?? "") : "";
            var refreshUtc = DateTimeOffset.TryParse(refreshStr, out var parsed) ? parsed.ToUniversalTime() : DateTimeOffset.UtcNow;

            int curResin = note.TryGetProperty("current_resin", out var cr) && cr.TryGetInt32(out int crv) ? crv : 0;
            int maxResin = note.TryGetProperty("max_resin", out var mr) && mr.TryGetInt32(out int mrv) ? mrv : 200;
            int recSec = 0;
            if (note.TryGetProperty("resin_recovery_time", out var rrt))
            {
                if (rrt.ValueKind == JsonValueKind.Number) rrt.TryGetInt32(out recSec);
                else if (rrt.ValueKind == JsonValueKind.String) int.TryParse(rrt.GetString(), out recSec);
            }
            int taskDone = note.TryGetProperty("finished_task_num", out var td) && td.TryGetInt32(out int tdv) ? tdv : 0;
            int taskMax = note.TryGetProperty("total_task_num", out var tm) && tm.TryGetInt32(out int tmv) ? tmv : 4;
            int coin = note.TryGetProperty("current_home_coin", out var hc) && hc.TryGetInt32(out int hcv) ? hcv : 0;
            int coinMax = note.TryGetProperty("max_home_coin", out var hcm) && hcm.TryGetInt32(out int hcmv) ? hcmv : 2400;
            int exp = note.TryGetProperty("current_expedition_num", out var ex) && ex.TryGetInt32(out int exv) ? exv : 0;
            int expMax = note.TryGetProperty("max_expedition_num", out var exm) && exm.TryGetInt32(out int exmv) ? exmv : 5;

            var genshin = _accounts.Store.Games.FirstOrDefault(g =>
                string.Equals(g.GameBiz, "hk4e_cn", StringComparison.OrdinalIgnoreCase)
                || g.Name.Contains("原神", StringComparison.OrdinalIgnoreCase));
            if (genshin == null) return;

            // 如果用户刚刚手动校准过（比 K3 刷新时间更新），就不覆盖手动值，除非点强制同步
            if (!force && genshin.SyncedUtc > refreshUtc && _lastKy3RefreshUtc == refreshUtc) return;
            _lastKy3RefreshUtc = refreshUtc;

            genshin.Current = Math.Clamp(curResin, 0, Math.Max(1, maxResin));
            genshin.Max = Math.Max(1, maxResin);
            genshin.RemainSec = Math.Max(0, recSec);
            genshin.AutoSynced = true;
            genshin.SyncedUtc = refreshUtc;
            string nick = string.IsNullOrWhiteSpace(genshin.Nickname) ? $"UID {uid}" : genshin.Nickname;
            genshin.Extra = $"{nick} · 委托 {taskDone}/{taskMax} · 宝钱 {coin}/{coinMax} · 派遣 {exp}/{expMax}";
            _accounts.Save();

            if (!_closed && !IsDisposed && _pageReady)
            {
                SendInit();
                SetStatus($"已从 K3 同步实时便笺 ({refreshUtc.ToLocalTime():HH:mm})");
            }
        }
        catch (Exception ex) { Log.Warn("GAME ky3 sync: " + ex.Message); }
    }

    private async Task SyncAccountsAsync()
    {
        if (_syncing || _closed || IsDisposed) return;
        _syncing = true;
        SetStatus("正在同步 K3 便笺与原神活动…");
        try
        {
            await RefreshGenshinEventsAsync();
            await SyncFromKy3Async(force: true);
        }
        catch (Exception ex)
        {
            Log.Warn("GAME sync: " + ex.Message);
            SetStatus("同步失败，请稍后重试");
        }
        finally { _syncing = false; }
    }

    private static void OpenInChrome(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url;
        string[] chromePaths =
        [
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe")
        ];
        string? chrome = chromePaths.FirstOrDefault(File.Exists);
        try
        {
            if (chrome != null)
                Process.Start(new ProcessStartInfo(chrome, $"\"{url}\"") { UseShellExecute = false });
            else
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) { Log.Warn("GAME open chrome: " + ex.Message); }
    }

    private void OpenPlatformLogin(string platform, string? customName, string? customUrl, bool useEmbedded = false)
    {
        try
        {
            string title, url;
            switch (platform)
            {
                case "miyoushe":
                    title = "米游社";
                    url = "https://www.miyoushe.com/";
                    break;
                case "kuro":
                    title = "库街区";
                    url = "https://www.kurobbs.com/";
                    break;
                case "skland":
                    title = "森空岛";
                    url = "https://www.skland.com/";
                    break;
                default:
                    title = string.IsNullOrWhiteSpace(customName) ? "二游账号" : customName.Trim();
                    url = string.IsNullOrWhiteSpace(customUrl) ? "https://www.miyoushe.com/" : customUrl.Trim();
                    if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        url = "https://" + url;
                    break;
            }

            if (!useEmbedded)
            {
                OpenInChrome(url);
                SetStatus($"已在谷歌浏览器打开 {title} 登录页");
                return;
            }

            using var dlg = new GameLoginDialog(platform, title, url, _env);
            if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.CapturedCookie))
            {
                SaveAccountCookie(platform, title, dlg.CapturedAccountName ?? title, dlg.CapturedCookie!, url);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("GAME login dialog: " + ex.Message);
            SetStatus("打开登录失败");
        }
    }

    private void SaveAccountCookie(string platform, string title, string accountName, string cookie, string url)
    {
        var acc = new GameAccountItem
        {
            Id = $"{platform}_{Guid.NewGuid():N}"[..16],
            Platform = platform,
            PlatformName = title,
            AccountName = accountName,
            Cookie = cookie.Trim(),
            LoginUrl = url,
            UpdatedUtc = DateTimeOffset.UtcNow
        };
        _accounts.UpsertAccount(acc);
        SendInit();
        _ = SyncAccountsAsync();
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
                case "game-ready":
                    _pageReady = true; SendInit();
                    break;
                case "game-clock":
                    long askedAt = TryNum(root, "sentUtc", out double sMs) ? (long)sMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    SyncClock(askedAt);
                    if (root.TryGetProperty("action", out var actionEl) && actionEl.GetString() == "paused")
                    {
                        SendJson(new { type = "game-paused", paused = _windowHidden, request = askedAt });
                        if (_windowHidden) { _changedWhileHidden = true; SetStatus("计时暂停 · 回来后会校准"); }
                        else if (_changedWhileHidden) { _changedWhileHidden = false; SendInit(); }
                    }
                    else if (root.TryGetProperty("action", out var resync) && resync.GetString() == "query" && _pageReady) SendInit();
                    break;
                case "game-calibrate": _ = CalibrateAsync(root); break;
                case "game-calibrate-id":
                    if (root.TryGetProperty("id", out var gidEl) && gidEl.ValueKind == JsonValueKind.String
                        && root.TryGetProperty("value", out var gvEl) && gvEl.TryGetInt32(out int gVal))
                    {
                        _accounts.CalibrateGame(gidEl.GetString() ?? "", gVal);
                        SendInit();
                        SetStatus("已校准当前体力");
                    }
                    break;
                case "game-login":
                    {
                        string plat = root.TryGetProperty("platform", out var pEl) ? pEl.GetString() ?? "miyoushe" : "miyoushe";
                        string? cname = root.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                        string? curl = root.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                        bool embedded = root.TryGetProperty("embedded", out var eEl) && eEl.ValueKind == JsonValueKind.True;
                        BeginInvoke(new Action(() => OpenPlatformLogin(plat, cname, curl, embedded)));
                    }
                    break;
                case "game-bind-cookie":
                    {
                        string plat = root.TryGetProperty("platform", out var pEl) ? pEl.GetString() ?? "miyoushe" : "miyoushe";
                        string cookie = root.TryGetProperty("cookie", out var cEl) ? cEl.GetString() ?? "" : "";
                        if (!string.IsNullOrWhiteSpace(cookie))
                        {
                            string title = plat == "miyoushe" ? "米游社" : (plat == "kuro" ? "库街区" : (plat == "skland" ? "森空岛" : "二游账号"));
                            string url = plat == "miyoushe" ? "https://www.miyoushe.com/" : (plat == "kuro" ? "https://www.kurobbs.com/" : "https://www.skland.com/");
                            SaveAccountCookie(plat, title, title + "账号", cookie, url);
                        }
                    }
                    break;
                case "game-sync":
                    _ = SyncAccountsAsync();
                    break;
                case "game-add-custom":
                    {
                        string name = root.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                        int cur = root.TryGetProperty("current", out var cEl) && cEl.TryGetInt32(out int cv) ? cv : 0;
                        int max = root.TryGetProperty("max", out var mEl) && mEl.TryGetInt32(out int mv) ? mv : 200;
                        int rec = root.TryGetProperty("recoveryMin", out var rEl) && rEl.TryGetInt32(out int rv) ? rv : 6;
                        string? url = root.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            _accounts.AddOrUpdateCustomGame(name, cur, max, rec, url);
                            SendInit();
                            SetStatus($"已添加「{name.Trim()}」");
                        }
                    }
                    break;
                case "game-remove":
                    if (root.TryGetProperty("id", out var rmid) && rmid.ValueKind == JsonValueKind.String)
                    {
                        _accounts.RemoveGame(rmid.GetString() ?? "");
                        SendInit();
                    }
                    break;
                case "game-logout":
                    if (root.TryGetProperty("id", out var loid) && loid.ValueKind == JsonValueKind.String)
                    {
                        _accounts.RemoveAccount(loid.GetString() ?? "");
                        SendInit();
                        SetStatus("已退出该账号");
                    }
                    break;
                case "game-open-url":
                    if (root.TryGetProperty("url", out var openEl) && openEl.ValueKind == JsonValueKind.String)
                    {
                        OpenInChrome(openEl.GetString() ?? "");
                    }
                    break;
                case "game-mode": if (root.TryGetProperty("enabled", out var enabledEl) && enabledEl.ValueKind is JsonValueKind.True or JsonValueKind.False) SetMode(enabledEl.GetBoolean(), true); break;
                case "game-mode-sync":
                    if (TryNum(root, "id", out double syncId) && (long)syncId > _modeAck) { _modeAck = (long)syncId; if (root.TryGetProperty("enabled", out var syncEl) && syncEl.ValueKind is JsonValueKind.True or JsonValueKind.False) SetMode(syncEl.GetBoolean(), true); }
                    break;
                case "game-boost": if (!_launchingBoost) _ = LaunchBoostAsync(); break;
                case "game-drag-start": _dragging = true; _dragStartWin = Bounds; break;
                case "game-drag-move":
                    if (_dragging && TryNum(root, "dx", out double dx) && TryNum(root, "dy", out double dy))
                        Bounds = ClampToScreen(new Rectangle(_dragStartWin.X + (int)Math.Round(dx), _dragStartWin.Y + (int)Math.Round(dy), _dragStartWin.Width, _dragStartWin.Height));
                    break;
                case "game-drag-end": if (_dragging) { _dragging = false; SavePosition(); } break;
                case "game-resize-start":
                    _resizeEdge = root.TryGetProperty("edge", out var edgeEl) ? edgeEl.GetString() ?? "" : "";
                    if (IsValidResizeEdge(_resizeEdge)) { _resizing = true; _resizeStartWin = Bounds; FitShadowRegion(); }
                    break;
                case "game-resize-move": if (_resizing && TryNum(root, "dx", out double rdx) && TryNum(root, "dy", out double rdy)) ResizeMove(rdx, rdy); break;
                case "game-resize-layout": if (!_dragging && !_resizing) FitShadowRegion(); break;
                case "game-resize-end": if (_resizing) { _resizing = false; _resizeEdge = ""; SavePosition(); FitShadowRegion(); } break;
                case "game-reset": if (!_dragging && !_resizing) ResetToDefaultPosition(); break;
                case "game-log": Log.Warn("GAME JS " + (root.TryGetProperty("message", out var m) ? m.GetString() : "")); break;
            }
        }
        catch (Exception ex) { Log.Warn("GAME message failed: " + ex.Message); }
    }

    private bool _changedWhileHidden, _clockReady;
    private void SyncClock(long sentMs)
    {
        var receipt = DateTimeOffset.UtcNow;
        var sentAt = DateTimeOffset.FromUnixTimeMilliseconds(sentMs);
        long rtt = Math.Max(0, (long)(receipt - sentAt).TotalMilliseconds);
        if (_lastSent > 0 && rtt < 10_000) { _rttMs = rtt * 0.2 + _rttMs * 0.8; _offsetMs += ((sentAt + TimeSpan.FromMilliseconds(rtt / 2.0) - receipt).TotalMilliseconds - _offsetMs) * 0.2; }
        _clockReady = true;
        _lastSent = receipt.ToUnixTimeMilliseconds();
        SendClock(receipt);
    }

    private void SendClock(DateTimeOffset now)
    {
        if (!_clockReady || !_coreReady || _closed || IsDisposed) return;
        SendJson(new { type = "game-clock", action = "sync", offset = _offsetMs, latency = _rttMs, serverUtc = now.ToUnixTimeMilliseconds(), sentUtc = _lastSent });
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
        FitShadowRegion();
    }

    private static bool IsValidResizeEdge(string edge) => edge is "n" or "s" or "e" or "w" or "ne" or "nw" or "se" or "sw";

    private void SetMode(bool on, bool fromControls)
    {
        string prior = _mode;
        _mode = on ? "on" : "off";
        if (fromControls) _modeId++;
        SendJson(new { type = "game-mode", enabled = on, id = _modeId });
        if (prior != _mode)
        {
            _requestedByUi = on && fromControls;
            try { GameModeToggled?.Invoke(on); }
            catch (Exception ex) { Log.Warn("GAME mode: " + ex.Message); }
            if (!fromControls) _requestedByUi = on;
        }
        SetStatus(on ? "游戏模式已开启 · 其他卡片已收起" : "游戏模式已关闭 · 其他卡片已恢复");
    }

    private async Task CalibrateAsync(JsonElement root)
    {
        string? key = root.TryGetProperty("game", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        int max = key switch { "genshin" => GenshinMax, "starrail" => StarRailMax, _ => -1 };
        if (max < 0 || !root.TryGetProperty("value", out var vEl) || !vEl.TryGetInt32(out int value) || value < 0 || value > max) return;
        try
        {
            await _fileGate.WaitAsync(_lifetime.Token);
            TankData sample;
            try
            {
                var now = DateTimeOffset.UtcNow;
                sample = new TankData(value, now);
                var next = new GameData(key == "genshin" ? sample : _genshin, key == "starrail" ? sample : _starrail, _mode);
                Directory.CreateDirectory(_dataDir);
                WriteJsonAtomic(_gameFile, JsonSerializer.Serialize(next, JsonOut));
                _genshin = next.Genshin; _starrail = next.Starrail;
            }
            finally { _fileGate.Release(); }
            SendJson(new { type = "game-data", game = key, value, savedUtc = sample.SavedUtc });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Warn("GAME calibration save failed: " + ex.Message);
            SendJson(new { type = "game-calibrate-error", message = "保存失败 · 请稍后重试" });
        }
    }

    private Task LaunchBoostAsync()
    {
        _launchingBoost = true;
        try
        {
            List<string> roots = [
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            ];
            var stack = new Stack<string>(roots.Where(dir => !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir)));
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int checkedCount = 0;
            while (stack.Count > 0 && checkedCount++ < 600)
            {
                string directory = stack.Pop();
                if (!visited.Add(directory)) continue;
                if (_closed) return Task.CompletedTask;
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    string name = Path.GetFileName(file);
                    if (!BoostHints.Any(hint => name.Contains(hint, StringComparison.OrdinalIgnoreCase))) continue;
                    string ext = Path.GetExtension(file);
                    if (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) && ShortcutResolver.Resolve(file) is { TargetExists: true } link
                        && File.Exists(link.TargetPath) && (link.TargetPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || link.TargetPath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) || link.TargetPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (Launch(link.TargetPath, link.Arguments, link.WorkingDirectory)) return Task.CompletedTask;
                    }
                    else if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) && Launch(file, "", Path.GetDirectoryName(file)!)) return Task.CompletedTask;
                }
                foreach (var sub in Directory.EnumerateDirectories(directory)) stack.Push(sub);
            }
            foreach (var file in EnumerateBoostExecutables())
                if (File.Exists(file) && Launch(file, "", Path.GetDirectoryName(file)!)) return Task.CompletedTask;
            SetStatus("未找到雷神加速器 · 可将它的快捷方式放到桌面");
        }
        catch (Exception ex) { Log.Warn("GAME boost: " + ex.Message); SetStatus("未能拉起雷神加速器 · 请检查快捷方式"); }
        finally { _launchingBoost = false; }
        return Task.CompletedTask;
    }

    private static IEnumerable<string> EnumerateBoostExecutables()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string program = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (string name in Executables)
        {
            string d = Path.Combine(local, "Programs");
            foreach (string vendor in new[] { "Leigod", "雷神加速器", "雷神加速" })
            {
                yield return Path.Combine(d, vendor, name);
                yield return Path.Combine(local, vendor, name);
                yield return Path.Combine(program, vendor, name);
                yield return Path.Combine(program, vendor, "LeigodAccelerator", name);
            }
        }
        const string appPathKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";
        foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
        {
            using var appPaths = hive.OpenSubKey(appPathKey);
            if (appPaths == null) continue;
            foreach (string name in Executables)
            {
                using var item = appPaths.OpenSubKey(name);
                if (item == null) continue;
                if (item.GetValue("") is string origin) yield return origin;
                if (item.GetValue("Path") is string path) yield return Path.Combine(path, name);
            }
        }
    }

    private bool Launch(string path, string args, string folder)
    {
        var info = new ProcessStartInfo(path) { UseShellExecute = true };
        if (!string.IsNullOrWhiteSpace(args)) info.Arguments = args;
        if (Directory.Exists(folder)) info.WorkingDirectory = folder;
        try
        {
            if (Process.Start(info) is null) return false;
            SetStatus("雷神加速器已拉起 · 祝流畅上机");
            return true;
        }
        catch { return false; }
    }

    private void SetStatus(string text)
    {
        SendJson(new { type = "game-status", text });
    }

    private void SendJson(object payload)
    {
        if (!_coreReady || _closed || IsDisposed) return;
        try { _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOut)); } catch { }
    }

    private void ApplyVisibility()
    {
        if (_closed || IsDisposed) return;
        bool hidden = _userHidden || _suppressed;
        if (hidden) { if (Visible) { _windowHidden = true; Hide(); } }
        else if (!Visible) { Show(); _windowHidden = false; if (_coreReady) SendJson(new { type = "game-clock", action = "paused", paused = false }); }
    }

    private static bool TryNum(JsonElement el, string name, out double value)
    {
        value = 0;
        return el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out value) && double.IsFinite(value);
    }
}
