using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace MacDock;

internal sealed record ToastNotificationItem(
    long Id, string AppName, string Title, string Body, DateTimeOffset ArrivedAt,
    string? LauncherName = null, string PrimaryId = "");

/// <summary>
/// 只读 WPN 通知索引；不订阅 Windows 通知中心，不改它的数据库，也不需要 MSIX。
/// sqlite 永远只打开 %TEMP%\\MacDockWpn 里的独立副本；水印由宿主持久化。
/// </summary>
internal sealed class NotificationWatcher : IDisposable
{
    private const int SqlReadOnly = 1;
    private const int MaxNotificationsPerBatch = 128;
    private const int MaxCopyAttempts = 4;
    private readonly string _logicalDir, _dir, _dbPath;
    private readonly object _gate = new();
    private FileSystemWatcher? _watcher;
    private System.Threading.Timer? _debounce;
    private long _lastId;
    private bool _baselinePending, _neverPolled = true, _disposed;
    private int _working;

    public event Action<ToastNotificationItem>? Received;
    public event Action<Exception>? Failed;
    public Action? ObservationChanged { get; set; }
    public long LastId { get { lock (_gate) return _lastId; } }
    public bool BaselinePending { get { lock (_gate) return _baselinePending; } }

    public NotificationWatcher(string? dataRoot = null)
    {
        _logicalDir = dataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "Windows", "Notifications");
        _dir = Path.Combine(Path.GetTempPath(), "MacDockWpn");
        _dbPath = Path.Combine(_dir, "wpndatabase.db");
    }

    /// <summary>启动时只记下当前最大 Id。尚无 Id 时，首份可读快照成为基线，不能把当时已有的通知补播出来。</summary>
    public void Start(long? persistedId = null, bool baselinePending = false)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_watcher != null || _debounce != null) return;
            _lastId = Math.Max(0, persistedId ?? 0);
            _baselinePending = baselinePending || persistedId == null;
            if (!_baselinePending)
            {
                // 退出全屏重新启动监控时，先补读被暂停期间到达的消息；不会倒放启动前的旧通知。
                _neverPolled = false;
                _debounce = new System.Threading.Timer(_ => Schedule(), null, Timeout.Infinite, Timeout.Infinite);
                ThreadPool.QueueUserWorkItem(_ => RunScheduled());
                return;
            }
            Directory.CreateDirectory(_dir);
            _debounce = new System.Threading.Timer(_ => Schedule(), null, Timeout.Infinite, Timeout.Infinite);
            try
            {
                _watcher = new FileSystemWatcher(_logicalDir, "wpndatabase.db-wal")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
                };
                _watcher.Changed += (_, _) => Schedule();
                _watcher.Created += (_, _) => Schedule();
                _watcher.Renamed += (_, _) => Schedule();
                _watcher.Error += (_, _) => Schedule(0);
                _watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex)
            {
                Log.Warn("WPN file watch unavailable; fallback polling: " + ex.Message);
                _watcher?.Dispose();
                _watcher = null;
            }
            // 1.5 s 仅查一个 MAX(Id)，不解析 Payload；先建立水印再通知 UI 可以接收。
            _debounce.Change(0, 1500);
        }
    }

    private void Schedule(long delay = 150)
    {
        lock (_gate)
        {
            if (_disposed || _debounce == null) return;
            _debounce.Change(Math.Max(0, delay), 1500);
        }
    }

    private void Schedule()
    {
        lock (_gate)
        {
            if (_disposed || _debounce == null) return;
            if (Interlocked.CompareExchange(ref _working, 1, 0) == 0)
            {
                // 同步标出工作忙，防止 FSW 在调度期间越过正在读取的批次。
                Interlocked.Exchange(ref _working, 0);
                _debounce.Change(150, 1500);
            }
            else _debounce.Change(75, 1500);
        }
    }

    private void RunScheduled()
    {
        if (Interlocked.Exchange(ref _working, 1) != 0) return;
        bool busy = true;
        try
        {
            PollCore();
            busy = false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warn("WPN observation: " + ex.Message);
            if (_debounce != null && !_disposed) _debounce.Change(220, 1500);
        }
        finally { Interlocked.Exchange(ref _working, 0); }
        if (!busy && !_disposed) ObservationChanged?.Invoke();
    }

    private void PollCore()
    {
        bool baselineSnapshot;
        long lastId;
        lock (_gate) { baselineSnapshot = _baselinePending; lastId = _lastId; }
        using var db = OpenSnapshot(_dir);
            if (baselineSnapshot || _neverPolled)
            {
                long max = ReadMax(db);
                lock (_gate)
                {
                    _neverPolled = false;
                if (baselineSnapshot)
                {
                    _lastId = max;
                    _baselinePending = false;
                    Log.Info($"WPN baseline maxId={_lastId}");
                }
                else _lastId = Math.Max(_lastId, max); // 持久化水印只向前；应用重装后也不回放旧 Id。
            }
            return;
        }
        var batch = new List<ToastNotificationItem>();
        long lastAccepted = lastId;
        using (db)
        {
            foreach (var row in ReadSince(db, lastId))
            {
                lastAccepted = row.Id;
                var parsed = ParsePayload(row.Id, row.PrimaryId, row.ArrivalTime, row.Payload);
                if (parsed != null) batch.Add(parsed);
                if (batch.Count >= MaxNotificationsPerBatch) break;
            }
        }
        lock (_gate)
        {
            if (_disposed) return;
            _lastId = Math.Max(_lastId, lastAccepted);
        }
        foreach (var item in batch)
        {
            try { Received?.Invoke(item); } catch (Exception ex) { Failed?.Invoke(ex); }
        }
        if (batch.Count == MaxNotificationsPerBatch) Schedule(15);
    }

    private static SqliteSnapshot OpenSnapshot(string logicalDir)
    {
        // 最多试四次；每次都是新副本。只读 + immutable 避免 SQLite 恢复 wal 时写副本。
        // 系统 db/wal/shm 是只读共享流（wx = 读写 + 允许别的进程并发读写），不改原数据。
        string tempDir = Path.Combine(Path.GetTempPath(), "MacDockWpn");
        Directory.CreateDirectory(tempDir);
        Exception? failure = null;
        for (int attempt = 0; attempt < MaxCopyAttempts; attempt++)
        {
            try
            {
                using var dbSource = TryOpenShared(Path.Combine(logicalDir, "wpndatabase.db"));
                if (dbSource == null) throw new FileNotFoundException("WPN database unavailable");
                using var walSource = TryOpenShared(Path.Combine(logicalDir, "wpndatabase.db-wal"));
                using var shmSource = TryOpenShared(Path.Combine(logicalDir, "wpndatabase.db-shm"));
                using (var dbOut = new FileStream(Path.Combine(tempDir, "wpndatabase.db"), FileMode.Create, FileAccess.Write, FileShare.None, 131072))
                    dbSource.CopyTo(dbOut);
                if (walSource != null)
                    using (var walOut = new FileStream(Path.Combine(tempDir, "wpndatabase.db-wal"), FileMode.Create, FileAccess.Write, FileShare.None, 131072))
                        walSource.CopyTo(walOut);
                else
                    File.Delete(Path.Combine(tempDir, "wpndatabase.db-wal"));
                if (shmSource != null)
                    using (var shmOut = new FileStream(Path.Combine(tempDir, "wpndatabase.db-shm"), FileMode.Create, FileAccess.Write, FileShare.None))
                        shmSource.CopyTo(shmOut);
                else
                    File.Delete(Path.Combine(tempDir, "wpndatabase.db-shm"));
                string copiedPath = Path.Combine(tempDir, "wpndatabase.db");
                var db = new SqliteSnapshot(copiedPath);
                try { _ = ReadSchema(db); return db; }
                catch { db.Dispose(); throw; }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                failure = ex;
                if (attempt + 1 < MaxCopyAttempts) Thread.Sleep(32);
            }
        }
        throw new IOException("WPN snapshot unavailable: " + failure?.Message, failure);
    }

    private static FileStream? TryOpenShared(string path)
    {
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 131072); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static long ReadMax(SqliteSnapshot db)
    {
        using var query = db.Prepare("SELECT COALESCE(MAX(Id), 0) FROM Notification");
        return query.Next() ? query.Int(0) : 0;
    }

    private readonly record struct Row(long Id, string PrimaryId, long ArrivalTime, string Payload);

    private static IEnumerable<Row> ReadSince(SqliteSnapshot db, long lastId)
    {
        using var query = db.Prepare(
            "SELECT n.Id, h.PrimaryId, n.ArrivalTime, CAST(n.Payload AS TEXT) " +
            "FROM Notification n LEFT JOIN NotificationHandler h ON n.HandlerId = h.RecordId " +
            "WHERE n.Id > ? ORDER BY n.Id ASC LIMIT 128");
        query.Bind(lastId, 1);
        while (query.Next())
        {
            var id = query.Int(0);
            if (id <= lastId) continue;
            yield return new Row(id, query.Text(1) ?? "", query.Int(2, 0), System.Text.Encoding.UTF8.GetString(query.Bytes(3)));
        }
    }

    private static string? ReadSchema(SqliteSnapshot db)
    {
        using var query = db.Prepare("SELECT sql FROM sqlite_master WHERE type='table' AND name='Notification'");
        return query.Next() ? query.Text(0) : null;
    }

    public static ToastNotificationItem? ParsePayload(long id, string? primaryId, long arrivalTime, string payload)
    {
        string? text = payload.TrimStart('\uFEFF', '\0', ' ', '\t', '\r', '\n');
        if (!text.StartsWith('<')) return null;
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true,
                IgnoreProcessingInstructions = true, MaxCharactersFromEntities = 0,
            });
            var doc = XDocument.Load(reader);
            var visual = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "visual");
            if (visual == null) return null;
            var binding = visual.Elements().FirstOrDefault(e => e.Name.LocalName == "binding" && e.Attribute("template")?.Value.Equals("ToastGeneric", StringComparison.OrdinalIgnoreCase) == true)
                ?? visual.Elements().FirstOrDefault(e => e.Name.LocalName == "binding");
            if (binding == null) return null;
            var texts = binding.Elements().Where(e => e.Name.LocalName == "text")
                .Select(NormalizeText).Where(v => v.Length > 0).ToList();
            if (texts.Count == 0) return null;
            var map = ResolveApp(primaryId);
            string title = texts[0];
            // 很多桌面应用的 toast 首条 text 就是应用名，不再把它重复显示成标题。
            string body = string.Join("  ·  ", texts.Skip(1));
            if (body.Length > 0 && string.Equals(RemoveLoose(title, " "), RemoveLoose(map.Name, " "), StringComparison.OrdinalIgnoreCase))
            {
                title = body;
                body = "";
            }
            return new ToastNotificationItem(id, map.Name, title, body, ToArrival(arrivalTime), map.Launcher);
        }
        catch (XmlException) { return null; }
    }

    private static string NormalizeText(XElement el)
    {
        string s = string.Join(" ", el.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return s.Length > 1400 ? s[..1400] + "…" : s;
    }

    private static string RemoveLoose(string text, string remove) => text.Replace(remove, "", StringComparison.Ordinal);

    private static DateTimeOffset ToArrival(long fileTime)
    {
        // WPN 通常保存 FILETIME（100ns，UTC）。兼容个别版本的秒/毫秒 Unix 时间。
        try
        {
            if (fileTime >= 116444736000000000L && fileTime <= DateTime.MaxValue.ToFileTimeUtc()) return DateTimeOffset.FromFileTime(fileTime).ToLocalTime();
            if (fileTime > 1000000000L && fileTime < 10000000000L) return DateTimeOffset.FromUnixTimeSeconds(fileTime).ToLocalTime();
            if (fileTime > 1000000000000L && fileTime < 10000000000000L) return DateTimeOffset.FromUnixTimeMilliseconds(fileTime).ToLocalTime();
        }
        catch (ArgumentOutOfRangeException) { }
        return DateTimeOffset.Now;
    }

    internal static readonly (string Match, string Name, string? Launcher)[] AppMap = {
        ("electron.app.antigravity", "Antigravity", "Antigravity"),
        ("com.bilibili.bilibilipc", "哔哩哔哩", "bilibili"), ("bilibili", "哔哩哔哩", "bilibili"),
        ("weixin", "微信", "WeChat"), ("wechat", "微信", "WeChat"), ("wecom", "企业微信", "WXWork"),
        ("qq", "QQ", "QQ"), ("tim", "TIM", "TIM"),
        ("msedge", "Microsoft Edge", "msedge"), ("microsoftedge", "Microsoft Edge", "msedge"),
        ("chrome", "Google Chrome", "chrome"), ("firefox", "Firefox", "firefox"),
        ("openai.codex", "Codex", null), ("netease", "网易云音乐", "cloudmusic"), ("cloudmusic", "网易云音乐", "cloudmusic"),
        ("com.google.gemini", "Gemini", "Gemini"), ("gemini.google", "Gemini", "Gemini"),
        ("com.nvidia", "NVIDIA", "NVIDIA App"), ("amdinstall", "AMD Software", null),
        ("jianying", "剪映", "JianyingPro"), ("workbuddy", "WorkBuddy", null),
        ("baidu", "百度网盘", "BaiduNetdisk"), ("livingroom", "星海客厅", null),
        ("proton", "Proton VPN", "Proton VPN"), ("translucenttb", "TranslucentTB", "TranslucentTB"),
        ("windows.calculator", "计算器", "calc"), ("windows.alarms", "时钟", "clock"),
        ("windows.stores", "Microsoft Store", "WinStore.App"), ("windowsstore", "Microsoft Store", "WinStore.App"),
        ("windowsnotepad", "记事本", "notepad"), ("windows.terminal", "Windows Terminal", "wt"),
        ("screenclipping", "截图工具", "SnippingTool"), ("screensketch", "截图工具", "SnippingTool"),
        ("microsoft.todos", "Microsoft To Do", "ToDoLauncher"), ("outlookforwindows", "Outlook", "olk"),
        ("windows.explorer", "文件资源管理器", "explorer"), ("explorer", "文件资源管理器", "explorer"),
        ("defender", "Windows 安全中心", null), ("systemtoast", "Windows 系统", null),
        ("app:system", "Windows 系统", null), ("app:immersive", "Windows 应用", null),
    };

    private static (string Name, string? Launcher) ResolveApp(string? primaryId)
    {
        var raw = (primaryId ?? "").Trim();
        if (raw.Length == 0) return ("通知", null);
        // 先匹配完整包/应用名，再匹配资源名后缀；例如 QQExtension 不是 QQ。
        foreach (var m in AppMap)
        {
            string token = m.Match.Split(':')[0];
            if (raw.Equals(m.Match, StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith(m.Match + ".", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith(m.Match + "_", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith(m.Match + "!", StringComparison.OrdinalIgnoreCase)) return (m.Name, m.Launcher);
        }
        string app = raw;
        int bang = app.IndexOf('!');
        if (bang >= 0) app = app[..bang];
        app = Regex.Replace(app, @"_[0-9a-z]{13}$", "", RegexOptions.IgnoreCase);
        if (app.StartsWith("electron.app.", StringComparison.OrdinalIgnoreCase)) app = app["electron.app.".Length..];
        if (app.StartsWith("com.", StringComparison.OrdinalIgnoreCase)) app = app[4..];
        int lastDot = app.LastIndexOf('.');
        if (lastDot >= 0 && lastDot < app.Length - 1) app = app[(lastDot + 1)..];
        if (app.StartsWith("{") || app.StartsWith("NotifyIconGeneratedAumid_", StringComparison.OrdinalIgnoreCase) || app.StartsWith("app:", StringComparison.OrdinalIgnoreCase))
            return ("Windows 应用", null);
        app = Regex.Replace(app, "(?<=[a-z])(?=[A-Z])", " ").Trim();
        return (app.Length > 36 ? app[..36] : app, null);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _watcher?.Dispose();
            _watcher = null;
            _debounce?.Dispose();
            _debounce = null;
        }
    }

    private static class Sqlite
    {
        public const string Library = "winsqlite3.dll";
        public const int Ok = 0, Row = 100;
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int n, out IntPtr query, IntPtr tail);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_step(IntPtr query);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_bind_int64(IntPtr query, int index, long value);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern long sqlite3_column_int64(IntPtr query, int column);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_column_type(IntPtr query, int column);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr sqlite3_column_text(IntPtr query, int column);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr sqlite3_column_blob(IntPtr query, int column);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_column_bytes(IntPtr query, int column);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_finalize(IntPtr query);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_close(IntPtr db);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    }

    private sealed class SqliteSnapshot : IDisposable
    {
        private IntPtr _db;
        private readonly string _uri;

        public SqliteSnapshot(string path)
        {
            string normalized = path.Replace('\\', '/');
            if (!normalized.StartsWith('/')) normalized = "/" + normalized;
            _uri = "file://" + normalized.Replace("%", "%25").Replace(" ", "%20").Replace("#", "%23").Replace("?", "%3F") + "?immutable=1";
            byte[] uri = System.Text.Encoding.UTF8.GetBytes(_uri + "\0");
            int rc = Sqlite.sqlite3_open_v2(uri, out _db, SqlReadOnly, IntPtr.Zero);
            if (rc != Sqlite.Ok)
            {
                if (_db != IntPtr.Zero) Sqlite.sqlite3_close(_db);
                _db = IntPtr.Zero;
                throw new InvalidOperationException($"Unable to open copied WPN database (sqlite code {rc})");
            }
            Sqlite.sqlite3_busy_timeout(_db, 160);
        }

        public SqliteQuery Prepare(string sql)
        {
            int rc = Sqlite.sqlite3_prepare_v2(_db, System.Text.Encoding.UTF8.GetBytes(sql + "\0"), -1, out IntPtr query, IntPtr.Zero);
            if (rc != Sqlite.Ok || query == IntPtr.Zero) throw new InvalidOperationException($"Unable to prepare WPN read query (sqlite code {rc})");
            return new SqliteQuery(query);
        }

        public void Dispose()
        {
            if (_db != IntPtr.Zero) { Sqlite.sqlite3_close(_db); _db = IntPtr.Zero; }
        }
    }

    private sealed class SqliteQuery : IDisposable
    {
        private IntPtr _query;
        public SqliteQuery(IntPtr query) => _query = query;
        public void Bind(long value, int index) => Check(Sqlite.sqlite3_bind_int64(_query, index, value));
        public bool Next()
        {
            int rc = Sqlite.sqlite3_step(_query);
            if (rc == Sqlite.Row) return true;
            if (rc == 101) return false; // SQLITE_DONE
            throw new InvalidOperationException($"Unable to read WPN snapshot (sqlite code {rc})");
        }
        public long Int(int column, long fallback = 0) => Sqlite.sqlite3_column_type(_query, column) == 5 ? fallback : Sqlite.sqlite3_column_int64(_query, column);
        public string? Text(int column)
        {
            IntPtr ptr = Sqlite.sqlite3_column_text(_query, column);
            return ptr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(ptr, Sqlite.sqlite3_column_bytes(_query, column));
        }
        public byte[] Bytes(int column)
        {
            int n = Sqlite.sqlite3_column_bytes(_query, column);
            IntPtr ptr = Sqlite.sqlite3_column_blob(_query, column);
            if (ptr == IntPtr.Zero || n <= 0) return [];
            byte[] data = new byte[n];
            Marshal.Copy(ptr, data, 0, n);
            return data;
        }
        private static void Check(int rc) { if (rc != Sqlite.Ok) throw new InvalidOperationException($"Unable to bind WPN read query (sqlite code {rc})"); }
        public void Dispose()
        {
            if (_query != IntPtr.Zero) { Sqlite.sqlite3_finalize(_query); _query = IntPtr.Zero; }
        }
    }
}
