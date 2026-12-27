using System.Drawing;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MacDock;

internal sealed class GameAccountItem
{
    public string Id { get; set; } = "";
    public string Platform { get; set; } = "";      // miyoushe | kuro | skland | custom
    public string PlatformName { get; set; } = "";
    public string AccountName { get; set; } = "";
    public string Cookie { get; set; } = "";
    public string LoginUrl { get; set; } = "";
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed class DiscoveredGameEntry
{
    public string Id { get; set; } = "";
    public string AccountId { get; set; } = "";
    public string Platform { get; set; } = "";      // miyoushe | kuro | skland | custom
    public string GameBiz { get; set; } = "";       // hk4e_cn, hkrpg_cn, nap_cn, bh3_cn, custom...
    public string Name { get; set; } = "";
    public string Nickname { get; set; } = "";
    public string Uid { get; set; } = "";
    public string Region { get; set; } = "";
    public string Mark { get; set; } = "✦";
    public string Accent { get; set; } = "#8dd7ff";
    public int Current { get; set; }
    public int Max { get; set; } = 200;
    public int RecoverySec { get; set; } = 480;     // 秒/点体力
    public int RemainSec { get; set; }              // 距回满剩余秒数
    public string Extra { get; set; } = "";         // 每日委托/实训/后备体力等摘要
    public string? OpenUrl { get; set; }
    public bool AutoSynced { get; set; }
    public DateTimeOffset SyncedUtc { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed class GameAccountsStore
{
    public List<GameAccountItem> Accounts { get; set; } = new();
    public List<DiscoveredGameEntry> Games { get; set; } = new();
}

internal sealed class GameAccountService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly HttpClient Http = CreateClient();
    private const string MysSaltX4 = "xV8v4Qu54lUKrEYFZkJhB8cuOh9Asafs";
    private const string MysAppVersion = "2.71.1";

    private readonly string _storePath;
    public GameAccountsStore Store { get; private set; } = new();

    public GameAccountService(string dataDir)
    {
        _storePath = Path.Combine(dataDir, "game-accounts.json");
        Load();
    }

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler { UseCookies = false };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Linux; Android 13) AppleWebKit/537.36 (KHTML, like Gecko) miHoYoBBS/2.71.1");
        return c;
    }

    public void Load()
    {
        try
        {
            if (!File.Exists(_storePath)) return;
            var loaded = JsonSerializer.Deserialize<GameAccountsStore>(File.ReadAllText(_storePath, Encoding.UTF8), JsonOpts);
            if (loaded != null) Store = loaded;
        }
        catch (Exception ex) { Log.Warn("GAME accounts load: " + ex.Message); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
            File.WriteAllText(_storePath, JsonSerializer.Serialize(Store, JsonOpts), new UTF8Encoding(false));
        }
        catch (Exception ex) { Log.Warn("GAME accounts save: " + ex.Message); }
    }

    public void UpsertAccount(GameAccountItem acc)
    {
        Store.Accounts.RemoveAll(a => a.Id == acc.Id);
        Store.Accounts.Add(acc);
        Save();
    }

    public void RemoveAccount(string accountId)
    {
        Store.Accounts.RemoveAll(a => a.Id == accountId);
        Store.Games.RemoveAll(g => g.AccountId == accountId);
        Save();
    }

    public void AddOrUpdateCustomGame(string name, int current, int max, int recoveryMin, string? openUrl)
    {
        max = Math.Clamp(max, 1, 9999);
        current = Math.Clamp(current, 0, max);
        recoveryMin = Math.Clamp(recoveryMin, 1, 1440);
        int recSec = recoveryMin * 60;
        var entry = new DiscoveredGameEntry
        {
            Id = "custom_" + Guid.NewGuid().ToString("N")[..8],
            AccountId = "custom",
            Platform = "custom",
            GameBiz = "custom",
            Name = name.Trim(),
            Mark = "★",
            Accent = "#a6c8ff",
            Current = current,
            Max = max,
            RecoverySec = recSec,
            RemainSec = Math.Max(0, (max - current) * recSec),
            Extra = $"每 {recoveryMin}m +1",
            OpenUrl = string.IsNullOrWhiteSpace(openUrl) ? null : openUrl.Trim(),
            AutoSynced = false,
            SyncedUtc = DateTimeOffset.UtcNow
        };
        Store.Games.Add(entry);
        Save();
    }

    public void CalibrateGame(string gameId, int current)
    {
        var g = Store.Games.FirstOrDefault(x => x.Id == gameId);
        if (g == null) return;
        g.Current = Math.Clamp(current, 0, g.Max);
        g.RemainSec = Math.Max(0, (g.Max - g.Current) * Math.Max(60, g.RecoverySec));
        g.SyncedUtc = DateTimeOffset.UtcNow;
        Save();
    }

    public void RemoveGame(string gameId)
    {
        Store.Games.RemoveAll(x => x.Id == gameId);
        Save();
    }

    /// <summary>同步所有已登录账号下的游戏数据（米游社自动扫描绑定游戏并拉取实时便笺）。</summary>
    public async Task<string> SyncAllAsync(CancellationToken ct = default)
    {
        if (Store.Accounts.Count == 0)
            return Store.Games.Count > 0 ? "本地计时中 · 点右上角可登录账号" : "未登录账号 · 点击「登录」自动扫描游戏";

        int syncedGames = 0;
        int riskCount = 0;
        string? lastMsg = null;

        foreach (var acc in Store.Accounts.ToList())
        {
            if (ct.IsCancellationRequested) break;
            if (acc.Platform == "miyoushe")
            {
                var (count, risk, msg) = await SyncMiyousheAccountAsync(acc, ct);
                syncedGames += count;
                if (risk) riskCount++;
                if (!string.IsNullOrEmpty(msg)) lastMsg = msg;
            }
            else
            {
                // 库街区 / 森空岛 / 自定义网页账号：确保至少有一张快捷入口卡，用户可校准或一键打开社区查看
                if (!Store.Games.Any(g => g.AccountId == acc.Id))
                {
                    Store.Games.Add(new DiscoveredGameEntry
                    {
                        Id = acc.Id + "_main",
                        AccountId = acc.Id,
                        Platform = acc.Platform,
                        GameBiz = acc.Platform,
                        Name = acc.PlatformName,
                        Nickname = acc.AccountName,
                        Mark = acc.Platform == "kuro" ? "◈" : (acc.Platform == "skland" ? "◇" : "★"),
                        Accent = acc.Platform == "kuro" ? "#7be3ff" : "#b8a6ff",
                        Current = 0,
                        Max = acc.Platform == "kuro" ? 240 : 135,
                        RecoverySec = 360,
                        Extra = "已保存登录 · 点名称打开社区",
                        OpenUrl = acc.LoginUrl,
                        AutoSynced = false,
                        SyncedUtc = DateTimeOffset.UtcNow
                    });
                }
            }
        }

        Save();
        if (riskCount > 0) return "米游社触发安全校验(1034) · 打开手机米游社便笺后点刷新";
        if (syncedGames > 0) return $"已自动同步 {syncedGames} 款游戏 · {DateTime.Now:HH:mm}";
        return lastMsg ?? $"账号已连接 · {DateTime.Now:HH:mm}";
    }

    private async Task<(int Synced, bool Risk, string? Msg)> SyncMiyousheAccountAsync(GameAccountItem acc, CancellationToken ct)
    {
        try
        {
            using var rolesReq = new HttpRequestMessage(HttpMethod.Get, "https://api-takumi.mihoyo.com/binding/api/getUserGameRolesByCookie");
            rolesReq.Headers.TryAddWithoutValidation("Cookie", acc.Cookie);
            rolesReq.Headers.TryAddWithoutValidation("Referer", "https://webstatic.mihoyo.com/");
            using var rolesResp = await Http.SendAsync(rolesReq, ct);
            string rolesJson = await rolesResp.Content.ReadAsStringAsync(ct);
            using var rolesDoc = JsonDocument.Parse(rolesJson);
            var root = rolesDoc.RootElement;
            int retcode = root.TryGetProperty("retcode", out var rc) ? rc.GetInt32() : -1;
            if (retcode != 0)
            {
                string msg = root.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
                return (0, retcode == 1034, $"米游社登录态失效({retcode})，请重新登录");
            }

            var listEl = root.GetProperty("data").GetProperty("list");
            var foundIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int synced = 0;
            bool risk = false;

            foreach (var role in listEl.EnumerateArray())
            {
                string biz = role.TryGetProperty("game_biz", out var b) ? b.GetString() ?? "" : "";
                string uid = role.TryGetProperty("game_uid", out var u) ? u.GetString() ?? "" : "";
                string region = role.TryGetProperty("region", out var r) ? r.GetString() ?? "" : "";
                string nick = role.TryGetProperty("nickname", out var n) ? n.GetString() ?? "" : "";
                if (string.IsNullOrEmpty(biz) || string.IsNullOrEmpty(uid)) continue;

                var meta = MapMiyousheBiz(biz);
                string entryId = $"mys_{biz}_{uid}";
                foundIds.Add(entryId);

                var entry = Store.Games.FirstOrDefault(g => g.Id == entryId);
                if (entry == null)
                {
                    entry = new DiscoveredGameEntry
                    {
                        Id = entryId,
                        AccountId = acc.Id,
                        Platform = "miyoushe",
                        GameBiz = biz,
                        Name = meta.Name,
                        Nickname = nick,
                        Uid = uid,
                        Region = region,
                        Mark = meta.Mark,
                        Accent = meta.Accent,
                        Max = meta.DefaultMax,
                        RecoverySec = meta.RecoverySec,
                        OpenUrl = "https://www.miyoushe.com/"
                    };
                    Store.Games.Add(entry);
                }
                else
                {
                    entry.Nickname = nick;
                    entry.Region = region;
                }

                // 自动拉取该游戏的实时便笺
                var noteRes = await FetchMiyousheDailyNoteAsync(acc.Cookie, biz, uid, region, entry, ct);
                if (noteRes == NoteFetchResult.Ok) synced++;
                else if (noteRes == NoteFetchResult.Risk1034) risk = true;
            }

            if (foundIds.Count > 0)
            {
                Store.Games.RemoveAll(g => g.AccountId == acc.Id && !foundIds.Contains(g.Id));
            }
            return (synced, risk, foundIds.Count == 0 ? "该米游社账号下未发现绑定角色" : null);
        }
        catch (Exception ex)
        {
            Log.Warn("MYS sync: " + ex.Message);
            return (0, false, "米游社同步网络异常");
        }
    }

    private enum NoteFetchResult { Ok, Risk1034, Unsupported, Failed }

    private static async Task<NoteFetchResult> FetchMiyousheDailyNoteAsync(string cookie, string biz, string uid, string region, DiscoveredGameEntry entry, CancellationToken ct)
    {
        string? endpoint = biz switch
        {
            "hk4e_cn" => "https://api-takumi-record.mihoyo.com/game_record/app/genshin/api/dailyNote",
            "hkrpg_cn" => "https://api-takumi-record.mihoyo.com/game_record/app/hkrpg/api/note",
            "nap_cn" => "https://api-takumi-record.mihoyo.com/event/game_record_zzz/api/zzz/note",
            _ => null
        };
        if (endpoint == null)
        {
            entry.Extra = $"{entry.Nickname} · 已绑定";
            entry.SyncedUtc = DateTimeOffset.UtcNow;
            return NoteFetchResult.Unsupported;
        }

        string query = $"role_id={Uri.EscapeDataString(uid)}&server={Uri.EscapeDataString(region)}";
        string url = $"{endpoint}?{query}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Cookie", cookie);
        req.Headers.TryAddWithoutValidation("DS", BuildMiyousheDs(query));
        req.Headers.TryAddWithoutValidation("x-rpc-app_version", MysAppVersion);
        req.Headers.TryAddWithoutValidation("x-rpc-client_type", "5");
        req.Headers.TryAddWithoutValidation("Referer", "https://webstatic.mihoyo.com/");

        using var resp = await Http.SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        int rc = root.TryGetProperty("retcode", out var rce) ? rce.GetInt32() : -1;
        if (rc == 1034 || rc == 5003 || rc == 10035)
        {
            entry.Extra = $"{entry.Nickname} · 米游社安全校验({rc})，点右侧数字可手动校准";
            return NoteFetchResult.Risk1034;
        }
        if (rc != 0 || !root.TryGetProperty("data", out var data))
        {
            entry.Extra = $"{entry.Nickname} · 便笺未返回({rc})，点名称打开米游社";
            return NoteFetchResult.Failed;
        }

        if (biz == "hk4e_cn")
        {
            entry.Current = ReadInt(data, "current_resin", entry.Current);
            entry.Max = ReadInt(data, "max_resin", 200);
            entry.RemainSec = ReadInt(data, "resin_recovery_time", 0);
            entry.RecoverySec = 480;
            int doneTask = ReadInt(data, "finished_task_num", 0);
            int totalTask = ReadInt(data, "total_task_num", 4);
            int homeCoin = ReadInt(data, "current_home_coin", 0);
            entry.Extra = $"委托 {doneTask}/{totalTask} · 宝钱 {homeCoin}";
        }
        else if (biz == "hkrpg_cn")
        {
            entry.Current = ReadInt(data, "current_stamina", entry.Current);
            entry.Max = ReadInt(data, "max_stamina", 240);
            entry.RemainSec = ReadInt(data, "stamina_recover_time", 0);
            entry.RecoverySec = 360;
            int reserve = ReadInt(data, "current_reserve_stamina", 0);
            int train = ReadInt(data, "current_train_score", 0);
            int maxTrain = ReadInt(data, "max_train_score", 500);
            entry.Extra = reserve > 0 ? $"后备 {reserve} · 实训 {train}/{maxTrain}" : $"实训 {train}/{maxTrain}";
        }
        else if (biz == "nap_cn")
        {
            if (data.TryGetProperty("energy", out var en) && en.TryGetProperty("progress", out var prog))
            {
                entry.Current = ReadInt(prog, "current", entry.Current);
                entry.Max = ReadInt(prog, "max", 240);
                entry.RemainSec = ReadInt(en, "restore", 0);
            }
            entry.RecoverySec = 360;
            entry.Extra = $"{entry.Nickname} · 实时电量";
        }

        entry.AutoSynced = true;
        entry.SyncedUtc = DateTimeOffset.UtcNow;
        return NoteFetchResult.Ok;
    }

    private static int ReadInt(JsonElement el, string key, int fallback)
    {
        if (!el.TryGetProperty(key, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int s)) return s;
        return fallback;
    }

    private static string BuildMiyousheDs(string query)
    {
        long t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int r = Random.Shared.Next(100001, 200000);
        // Query parameters must be sorted alphabetically for DS2
        string sortedQ = string.Join("&", query.Split('&', StringSplitOptions.RemoveEmptyEntries).OrderBy(x => x, StringComparer.Ordinal));
        string raw = $"salt={MysSaltX4}&t={t}&r={r}&b=&q={sortedQ}";
        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes(raw));
        return $"{t},{r},{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private static (string Name, string Mark, string Accent, int DefaultMax, int RecoverySec) MapMiyousheBiz(string biz) => biz switch
    {
        "hk4e_cn" or "hk4e_global" => ("原神", "✦", "#78d5ff", 200, 480),
        "hkrpg_cn" or "hkrpg_global" => ("崩坏：星穹铁道", "✧", "#c8a3ff", 240, 360),
        "nap_cn" or "nap_global" => ("绝区零", "⚡", "#ffcf70", 240, 360),
        "bh3_cn" or "bh3_global" => ("崩坏3", "❖", "#ff9ac6", 160, 360),
        "nxx_cn" => ("未定事件簿", "❀", "#ffb4d6", 160, 360),
        _ => (biz, "★", "#9ac8ff", 200, 480)
    };
}

/// <summary>内置安全登录弹窗：支持米游社 / 库街区 / 森空岛 / 任意二游网页，自动捕获登录态并回传。</summary>
internal sealed class GameLoginDialog : Form
{
    private readonly WebView2 _wv;
    private readonly System.Windows.Forms.Timer _cookieCheck = new() { Interval = 1200 };
    private readonly string _platform;
    private readonly string _url;
    private readonly Label _hint;
    public string? CapturedCookie { get; private set; }
    public string? CapturedAccountName { get; private set; }

    public GameLoginDialog(string platform, string title, string url, CoreWebView2Environment env)
    {
        _platform = platform;
        _url = url;
        Text = $"登录 {title}（凭证仅存本机）";
        Width = 540;
        Height = 680;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        BackColor = Color.FromArgb(18, 22, 34);
        ForeColor = Color.White;

        var topBar = new Panel { Dock = DockStyle.Top, Height = 44, BackColor = Color.FromArgb(24, 29, 46), Padding = new Padding(10, 6, 10, 6) };
        _hint = new Label
        {
            Text = platform == "miyoushe" ? "请扫码或短信登录米游社，登录成功后自动保存并扫描全部游戏" : $"请完成 {title} 登录后点击右侧「完成登录」",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(215, 228, 255),
            Font = new Font("Microsoft YaHei UI", 9f)
        };
        var doneBtn = new Button
        {
            Text = "完成登录",
            Dock = DockStyle.Right,
            Width = 92,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(66, 118, 214),
            ForeColor = Color.White
        };
        doneBtn.FlatAppearance.BorderSize = 0;
        doneBtn.Click += async (_, _) => await CaptureAndCloseAsync(manual: true);
        topBar.Controls.Add(_hint);
        topBar.Controls.Add(doneBtn);

        _wv = new WebView2 { Dock = DockStyle.Fill };
        Controls.Add(_wv);
        Controls.Add(topBar);

        _cookieCheck.Tick += async (_, _) => await CaptureAndCloseAsync(manual: false);
        Shown += async (_, _) =>
        {
            try
            {
                await _wv.EnsureCoreWebView2Async(env);
                _wv.CoreWebView2.Navigate(_url);
                _cookieCheck.Start();
            }
            catch (Exception ex) { Log.Warn("GAMELOGIN init: " + ex.Message); }
        };
        FormClosed += (_, _) => { _cookieCheck.Stop(); _cookieCheck.Dispose(); };
    }

    private async Task CaptureAndCloseAsync(bool manual)
    {
        if (IsDisposed || _wv.CoreWebView2 == null) return;
        try
        {
            string hostUri = _platform switch
            {
                "miyoushe" => "https://www.miyoushe.com/",
                "kuro" => "https://www.kurobbs.com/",
                "skland" => "https://www.skland.com/",
                _ => _url
            };
            var list = await _wv.CoreWebView2.CookieManager.GetCookiesAsync(hostUri);
            if (_platform == "miyoushe")
            {
                var extra = await _wv.CoreWebView2.CookieManager.GetCookiesAsync("https://user.mihoyo.com/");
                var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var c in list) merged[c.Name] = c.Value;
                foreach (var c in extra) merged[c.Name] = c.Value;

                bool hasToken = merged.ContainsKey("ltoken_v2") || merged.ContainsKey("cookie_token_v2") || merged.ContainsKey("ltoken");
                bool hasUid = merged.ContainsKey("ltuid_v2") || merged.ContainsKey("account_id_v2") || merged.ContainsKey("ltuid");
                if (hasToken && hasUid)
                {
                    CapturedCookie = string.Join("; ", merged.Select(kv => $"{kv.Key}={kv.Value}"));
                    CapturedAccountName = merged.TryGetValue("ltuid_v2", out var uid) ? $"米游社 {uid}"
                        : (merged.TryGetValue("account_id_v2", out var aid) ? $"米游社 {aid}" : "米游社账号");
                    DialogResult = DialogResult.OK;
                    Close();
                    return;
                }
                if (manual) _hint.Text = "还没检测到登录凭证，请先在下方完成扫码或登录~";
            }
            else if (manual)
            {
                CapturedCookie = string.Join("; ", list.Select(c => $"{c.Name}={c.Value}"));
                CapturedAccountName = _platform == "kuro" ? "库街区账号" : (_platform == "skland" ? "森空岛账号" : "自定义二游账号");
                DialogResult = DialogResult.OK;
                Close();
            }
        }
        catch { }
    }
}
