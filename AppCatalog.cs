using System.Text.Json;

namespace MacDock;

internal sealed class AppEntry
{
    public int Id { get; init; }
    public string Name { get; init; } = "";
    /// <summary>要启动的可执行文件（或文档）绝对路径。</summary>
    public string Path { get; init; } = "";
    /// <summary>来源快捷方式（.lnk）路径，可空；用于图标提取与显示。</summary>
    public string? ShortcutPath { get; init; }
    public string? Args { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? IconDataUrl { get; init; }
}

internal sealed class AppConfig
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string? Args { get; set; }
    public string? WorkingDirectory { get; set; }
    /// <summary>可选：隐去某个自动扫描/同名项（按 name 或 path 匹配）。</summary>
    public bool? Hidden { get; set; }
    /// <summary>可选：固定项排序（越小越靠前，与 pins 联合排序）。</summary>
    public int? Order { get; set; }
}

internal sealed class DockConfig
{
    public int? MaxIcons { get; set; }
    public int? IconSize { get; set; }
    public bool DebugOverlay { get; set; }
    public bool Perf { get; set; }
    public bool DryRun { get; set; }
    public bool AutoScanDesktop { get; set; } = true;
    public string Theme { get; set; } = "gemini";
    public bool Island { get; set; } = true;
    public bool AppBar { get; set; } = true;
    public bool StartButton { get; set; } = true;
    public bool FullscreenAvoid { get; set; } = true;
    public bool Music { get; set; } = true;
    public bool Notifications { get; set; } = true;
    public string PreferApp { get; set; } = "cloudmusic";
    public string? NeteasePath { get; set; }
    public List<AppConfig>? Apps { get; set; }
    /// <summary>固定顺序列表：name 或路径/快捷方式名，排在最前。</summary>
    public List<string>? Pins { get; set; }
    /// <summary>隐藏列表：name 或路径/快捷方式名。</summary>
    public List<string>? Hide { get; set; }

    public static DockConfig Load(string? path, out string? loadedFrom)
    {
        loadedFrom = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return new DockConfig();
        try
        {
            var cfg = JsonSerializer.Deserialize<DockConfig>(File.ReadAllText(path), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) ?? new DockConfig();
            loadedFrom = Path.GetFullPath(path);
            return cfg;
        }
        catch (Exception ex)
        {
            Log.Error($"config load failed path={path}: {ex.Message}");
            return new DockConfig();
        }
    }
}

internal sealed class AppSource
{
    public string Name { get; init; } = "";
    public string TargetPath { get; init; } = "";
    public string KeyPath { get; init; } = "";       // 目标 + 参数，用于去重
    public string? ShortcutPath { get; init; }
    public string? Args { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? IconSourcePath { get; init; }     // 图标从哪个文件提取（优先 lnk）
    public bool FromDesktop { get; init; }
}

internal sealed class UserDockPrefs
{
    public List<string> Pinned { get; set; } = new();
}

internal sealed class AppCatalog
{
    public DockConfig Config { get; private init; } = new();
    public string? ConfigPath { get; private init; }
    public int MaxIcons { get; private init; }
    public int IconSize { get; private init; }
    public List<AppEntry> Apps { get; private set; } = new();
    /// <summary>全部桌面快捷方式（不截断，含 .lnk 与 .url，供启动台抽屉使用）。</summary>
    public List<AppEntry> AllDesktopApps { get; private init; } = new();
    public int ScannedShortcuts { get; private init; }
    public int DedupDropped { get; private init; }
    public int HiddenCount { get; private init; }

    private static readonly string[] DefaultCuratedPins =
    {
        "Antigravity", "DeepSeek Harness", "GPT龙娘", "白龙娘",
        "Google Chrome", "Microsoft Edge", "微信", "QQ", "网易云音乐",
        "米哈游启动器", "Steam", "WPS Office", "剪映专业版",
        "SillyTavern (酒馆)", "PotPlayer 64 bit", "百度网盘", "夸克网盘"
    };

    private static string UserPrefsPath => Path.Combine(AppContext.BaseDirectory, "data", "dock-pins.json");

    public static UserDockPrefs LoadUserPrefs(List<AppEntry> allDesktop)
    {
        try
        {
            if (File.Exists(UserPrefsPath))
            {
                var p = JsonSerializer.Deserialize<UserDockPrefs>(File.ReadAllText(UserPrefsPath));
                if (p != null && p.Pinned.Count > 0) return p;
            }
        }
        catch { }

        // 首次启动自动精选高频常用软件，其余全部留在 9 宫格启动台里，支持右键随时增删
        var curated = new List<string>();
        foreach (string name in DefaultCuratedPins)
        {
            var hit = allDesktop.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (hit != null && !curated.Contains(hit.Name, StringComparer.OrdinalIgnoreCase))
                curated.Add(hit.Name);
        }
        if (curated.Count == 0)
            curated.AddRange(allDesktop.Take(16).Select(a => a.Name));
        var prefs = new UserDockPrefs { Pinned = curated };
        SaveUserPrefs(prefs);
        return prefs;
    }

    public static void SaveUserPrefs(UserDockPrefs prefs)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(UserPrefsPath)!);
            File.WriteAllText(UserPrefsPath, JsonSerializer.Serialize(prefs, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public bool PinAppByName(string name, string? fallbackPath = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var prefs = LoadUserPrefs(AllDesktopApps);
        if (prefs.Pinned.Any(p => p.Equals(name, StringComparison.OrdinalIgnoreCase))) return false;
        prefs.Pinned.Add(name);
        SaveUserPrefs(prefs);
        RebuildPinnedApps(prefs, fallbackPath);
        return true;
    }

    public bool UnpinAppByName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var prefs = LoadUserPrefs(AllDesktopApps);
        int removed = prefs.Pinned.RemoveAll(p => p.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return false;
        SaveUserPrefs(prefs);
        RebuildPinnedApps(prefs, null);
        return true;
    }

    private void RebuildPinnedApps(UserDockPrefs prefs, string? extraPath)
    {
        var next = new List<AppEntry>();
        foreach (string p in prefs.Pinned)
        {
            var hit = AllDesktopApps.FirstOrDefault(a => a.Name.Equals(p, StringComparison.OrdinalIgnoreCase));
            if (hit != null) { next.Add(hit); continue; }
            if (!string.IsNullOrEmpty(extraPath) && File.Exists(extraPath) && Path.GetFileNameWithoutExtension(extraPath).Equals(p, StringComparison.OrdinalIgnoreCase))
            {
                var entry = new AppEntry
                {
                    Id = AllDesktopApps.Count + next.Count + 100,
                    Name = p,
                    Path = extraPath,
                    IconDataUrl = IconExtractor.GetIconDataUrl(extraPath),
                };
                AllDesktopApps.Add(entry);
                next.Add(entry);
            }
        }
        if (next.Count == 0) next.AddRange(AllDesktopApps.Take(12));
        Apps = next;
    }

    public static AppCatalog Load(DockOptions options)
    {
        string? configPath = options.ConfigPath;
        if (string.IsNullOrWhiteSpace(configPath))
        {
            string candidate = Path.Combine(AppContext.BaseDirectory, "dock.json");
            if (File.Exists(candidate)) configPath = candidate;
        }
        else if (!Path.IsPathRooted(configPath))
        {
            configPath = Path.GetFullPath(configPath, Environment.CurrentDirectory);
        }

        var cfg = DockConfig.Load(configPath, out string? loadedFrom);
        string baseDir = loadedFrom != null ? (Path.GetDirectoryName(loadedFrom) ?? AppContext.BaseDirectory) : AppContext.BaseDirectory;

        int iconSize = Math.Clamp(cfg.IconSize ?? 44, 32, 96);
        int maxIcons = Math.Clamp(cfg.MaxIcons ?? 36, 1, 44);

        var specs = new List<AppSource>();
        var hide = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (cfg.Hide != null) foreach (var h in cfg.Hide) if (!string.IsNullOrWhiteSpace(h)) hide.Add(h.Trim());

        // 1) 显式 apps 配置（固定项，可用 Hidden 排除）
        if (cfg.Apps != null)
        {
            foreach (var a in cfg.Apps)
            {
                if (a.Hidden == true) continue;
                if (string.IsNullOrWhiteSpace(a.Path)) continue;
                string full = ResolvePath(a.Path, baseDir);
                if (!File.Exists(full))
                {
                    Log.Warn($"config app missing: name={a.Name} path={full}");
                    continue;
                }
                string name = string.IsNullOrWhiteSpace(a.Name) ? Path.GetFileNameWithoutExtension(full) : a.Name.Trim();
                string? wd = string.IsNullOrWhiteSpace(a.WorkingDirectory) ? null : ResolvePath(a.WorkingDirectory!, baseDir);
                if (!string.IsNullOrWhiteSpace(wd) && !Directory.Exists(wd)) wd = null;
                specs.Add(new AppSource
                {
                    Name = name,
                    TargetPath = full,
                    KeyPath = (full + "|" + (a.Args ?? "")).ToLowerInvariant(),
                    Args = a.Args,
                    WorkingDirectory = wd,
                    IconSourcePath = full,
                });
            }
        }

        // 2) 桌面 .lnk 自动扫描（用户桌面 + 公共桌面）
        int scanned = 0, dedupDropped = 0, hiddenCount = 0;
        if (cfg.AutoScanDesktop && (specs.Count == 0 || cfg.Pins != null || cfg.Hide != null || cfg.Apps == null || cfg.Apps.Count == 0))
        {
            foreach (var src in ScanDesktopShortcuts())
            {
                scanned++;
                if (IsHidden(src, hide)) { hiddenCount++; continue; }
                // 去重：目标路径（忽略大小写）+ 参数一致；或同名
                if (specs.Any(s => SameTarget(s, src) || string.Equals(s.Name, src.Name, StringComparison.OrdinalIgnoreCase))) { dedupDropped++; continue; }
                specs.Add(src);
            }
        }

        // 3) 固定顺序（Pins）：命中的项排到最前，按 Pins 顺序
        if (cfg.Pins != null && cfg.Pins.Count > 0)
        {
            var pinned = new List<AppSource>();
            foreach (var pin in cfg.Pins)
            {
                if (string.IsNullOrWhiteSpace(pin)) continue;
                var hit = specs.FirstOrDefault(s => MatchesNameOrPath(s, pin.Trim()));
                if (hit != null && !pinned.Contains(hit)) pinned.Add(hit);
            }
            specs = pinned.Concat(specs.Where(s => !pinned.Contains(s))).ToList();
        }

        // 4) 若仍无任何应用：回退内置常用应用
        if (specs.Count == 0)
        {
            foreach (var def in DefaultApps())
            {
                string? hit = def.Candidates.FirstOrDefault(File.Exists);
                if (hit == null) continue;
                if (IsHiddenName(def.Name, hide)) continue;
                specs.Add(new AppSource { Name = def.Name, TargetPath = hit, KeyPath = hit.ToLowerInvariant(), IconSourcePath = hit });
                if (specs.Count >= maxIcons) break;
            }
        }

        var allDesktopApps = new List<AppEntry>();
        int id = 1;
        foreach (var s in specs)
        {
            // 图标：优先快捷方式（.lnk/.url 自带图标），退回目标 exe
            string? icon = IconExtractor.GetIconDataUrl(s.IconSourcePath ?? s.TargetPath);
            if (icon == null && !string.Equals(s.IconSourcePath, s.TargetPath, StringComparison.OrdinalIgnoreCase))
                icon = IconExtractor.GetIconDataUrl(s.TargetPath);
            allDesktopApps.Add(new AppEntry
            {
                Id = id++,
                Name = s.Name,
                Path = s.TargetPath,
                ShortcutPath = s.ShortcutPath,
                Args = s.Args,
                WorkingDirectory = s.WorkingDirectory,
                IconDataUrl = icon,
            });
        }
        var prefs = LoadUserPrefs(allDesktopApps);
        var apps = new List<AppEntry>();
        foreach (string p in prefs.Pinned)
        {
            var hit = allDesktopApps.FirstOrDefault(a => a.Name.Equals(p, StringComparison.OrdinalIgnoreCase));
            if (hit != null) apps.Add(hit);
        }
        if (apps.Count == 0) apps = allDesktopApps.Take(maxIcons).ToList();

        return new AppCatalog
        {
            Config = cfg,
            ConfigPath = loadedFrom,
            MaxIcons = maxIcons,
            IconSize = iconSize,
            Apps = apps,
            AllDesktopApps = allDesktopApps,
            ScannedShortcuts = scanned,
            DedupDropped = dedupDropped,
            HiddenCount = hiddenCount,
        };
    }

    private static bool SameTarget(AppSource a, AppSource b)
        => string.Equals(a.KeyPath, b.KeyPath, StringComparison.OrdinalIgnoreCase)
           && string.Equals(a.Args ?? "", b.Args ?? "", StringComparison.OrdinalIgnoreCase);

    private static bool IsHidden(AppSource src, HashSet<string> hide)
    {
        if (hide.Count == 0) return false;
        return hide.Any(h => MatchesNameOrPath(src, h));
    }

    private static bool IsHiddenName(string name, HashSet<string> hide)
        => hide.Any(h => string.Equals(h, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>匹配：显示名、exe 文件名（无扩展名）、快捷方式文件名、目标路径。</summary>
    private static bool MatchesNameOrPath(AppSource s, string token)
    {
        if (string.Equals(s.Name, token, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(Path.GetFileNameWithoutExtension(s.TargetPath), token, StringComparison.OrdinalIgnoreCase)) return true;
        if (s.ShortcutPath != null && string.Equals(Path.GetFileNameWithoutExtension(s.ShortcutPath), token, StringComparison.OrdinalIgnoreCase)) return true;
        try { if (string.Equals(Path.GetFullPath(s.TargetPath), Path.GetFullPath(token), StringComparison.OrdinalIgnoreCase)) return true; } catch { }
        return false;
    }

    private static IEnumerable<AppSource> ScanDesktopShortcuts()
    {
        var dirs = new List<string>();
        string sysDir = Path.Combine(AppContext.BaseDirectory, "data", "sys");
        string user = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        foreach (var d in new[] { sysDir, user, common })
            if (!string.IsNullOrWhiteSpace(d) && Directory.Exists(d) && !dirs.Contains(d, StringComparer.OrdinalIgnoreCase)) dirs.Add(d);

        var outList = new List<AppSource>();
        var seenLnk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs)
        {
            List<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.lnk", SearchOption.TopDirectoryOnly)
                    .Concat(Directory.EnumerateFiles(dir, "*.url", SearchOption.TopDirectoryOnly))
                    .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex) { Log.Warn($"desktop scan failed dir={dir}: {ex.Message}"); continue; }
            foreach (var lnk in files)
            {
                if (!seenLnk.Add(lnk)) continue;
                try
                {
                    string name = Path.GetFileNameWithoutExtension(lnk);
                    // 跳过启动 MacDock 自身的快捷方式
                    if (name.Contains("MacDock", StringComparison.OrdinalIgnoreCase)) continue;

                    if (lnk.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
                    {
                        outList.Add(new AppSource
                        {
                            Name = name,
                            TargetPath = lnk,
                            KeyPath = lnk.ToLowerInvariant(),
                            ShortcutPath = lnk,
                            IconSourcePath = lnk,
                            FromDesktop = true,
                        });
                        continue;
                    }

                    var res = ShortcutResolver.Resolve(lnk);
                    if (res == null || string.IsNullOrWhiteSpace(res.TargetPath)) { Log.Warn($"lnk resolve failed: {Path.GetFileName(lnk)}"); continue; }
                    string target = res.TargetPath;
                    outList.Add(new AppSource
                    {
                        Name = name,
                        TargetPath = target,
                        KeyPath = (target + "|" + (res.Arguments ?? "")).ToLowerInvariant(),
                        ShortcutPath = lnk,
                        Args = res.Arguments,
                        WorkingDirectory = Directory.Exists(res.WorkingDirectory ?? "") ? res.WorkingDirectory : null,
                        IconSourcePath = lnk, // 用快捷方式自身拿图标（lnk 图标最贴近桌面显示）
                        FromDesktop = true,
                    });
                }
                catch (Exception ex) { Log.Warn($"lnk scan error {Path.GetFileName(lnk)}: {ex.Message}"); }
            }
        }
        return outList;
    }

    private static string ResolvePath(string raw, string baseDir)
    {
        string expanded = Environment.ExpandEnvironmentVariables(raw.Trim());
        try { return Path.IsPathRooted(expanded) ? Path.GetFullPath(expanded) : Path.GetFullPath(expanded, baseDir); }
        catch { return expanded; }
    }

    private static IEnumerable<(string Name, string[] Candidates)> DefaultApps()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        yield return ("文件资源管理器", new[] { Path.Combine(windows, "explorer.exe") });
        yield return ("Microsoft Edge", new[]
        {
            Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe"),
        });
        yield return ("Google Chrome", new[]
        {
            Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(pf86, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(local, "Google", "Chrome", "Application", "chrome.exe"),
        });
        yield return ("微信", new[]
        {
            Path.Combine(pf, "Tencent", "Weixin", "Weixin.exe"),
            Path.Combine(pf86, "Tencent", "Weixin", "Weixin.exe"),
            Path.Combine(pf86, "Tencent", "WeChat", "WeChat.exe"),
            Path.Combine(pf, "Tencent", "WeChat", "WeChat.exe"),
            Path.Combine(local, "Programs", "WeChat", "WeChat.exe"),
        });
        yield return ("QQ", new[]
        {
            Path.Combine(pf, "Tencent", "QQNT", "QQ.exe"),
            Path.Combine(pf86, "Tencent", "QQNT", "QQ.exe"),
            Path.Combine(local, "Programs", "QQ", "QQ.exe"),
        });
        yield return ("记事本", new[]
        {
            Path.Combine(system, "notepad.exe"),
            Path.Combine(windows, "notepad.exe"),
        });
        yield return ("计算器", new[] { Path.Combine(system, "calc.exe") });
        yield return ("画图", new[] { Path.Combine(system, "mspaint.exe") });
        yield return ("Windows PowerShell", new[] { Path.Combine(system, @"WindowsPowerShell\v1.0\powershell.exe") });
        yield return ("设置", new[] { Path.Combine(windows, "ImmersiveControlPanel", "SystemSettings.exe") });
        yield return ("任务管理器", new[] { Path.Combine(system, "Taskmgr.exe") });
    }
}
