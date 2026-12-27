namespace MacDock;

internal sealed class DockOptions
{
    public string? ConfigPath { get; private set; }
    public bool DebugOverlay { get; private set; }
    public bool Perf { get; private set; }
    public bool DryRun { get; private set; }
    public bool NoAcrylic { get; private set; }
    public bool DevTools { get; private set; }
    /// <summary>Phase 2：主题覆盖（gemini / blackgold）</summary>
    public string? Theme { get; private set; }
    /// <summary>Phase 2：是否显示灵动岛顶栏（默认 true）</summary>
    public bool Island { get; private set; } = true;
    /// <summary>Phase 2：是否注册 AppBar（默认 true）</summary>
    public bool AppBar { get; private set; } = true;
    /// <summary>Phase 2：是否显示 Dock 左侧开始按钮（默认 true）</summary>
    public bool StartButton { get; private set; } = true;
    /// <summary>Phase 2：是否启用全屏避让（默认 true）</summary>
    public bool FullscreenAvoid { get; private set; } = true;
    /// <summary>Phase 2：是否启用 SMTC 媒体接入（默认 true）</summary>
    public bool Media { get; private set; } = true;
    /// <summary>Phase 3：是否显示独立音乐悬浮胶囊（默认 true）</summary>
    public bool Music { get; private set; } = true;
    /// <summary>Phase 4：顶部胶囊通知；默认开启，可单独 --no-notifications 禁用 WPN 读取。</summary>
    public bool Notifications { get; private set; } = true;
    public bool TestNotify { get; private set; }
    public string? TestNotifyLabel { get; private set; }
    /// <summary>Phase 3：SMTC 优先绑定的媒体来源关键词（默认 cloudmusic = 网易云音乐；空串=跟随系统当前会话）</summary>
    public string? PreferApp { get; private set; } = "cloudmusic";
    /// <summary>Phase 3：网易云音乐可执行文件（用于待机态点击打开）</summary>
    public string? NeteasePath { get; private set; }

    public static DockOptions Parse(string[] args)
    {
        var o = new DockOptions();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--config":
                    if (i + 1 < args.Length) o.ConfigPath = args[++i];
                    break;
                case "--debug-overlay":
                    o.DebugOverlay = true;
                    break;
                case "--perf":
                    o.Perf = true;
                    break;
                case "--dry-run":
                    o.DryRun = true;
                    break;
                case "--no-acrylic":
                    o.NoAcrylic = true;
                    break;
                case "--devtools":
                    o.DevTools = true;
                    break;
                case "--theme":
                    if (i + 1 < args.Length) o.Theme = args[++i];
                    break;
                case "--no-island":
                    o.Island = false;
                    break;
                case "--no-appbar":
                    o.AppBar = false;
                    break;
                case "--no-start":
                    o.StartButton = false;
                    break;
                case "--no-media":
                    o.Media = false;
                    break;
                case "--no-fullscreen-avoid":
                    o.FullscreenAvoid = false;
                    break;
                case "--no-music":
                    o.Music = false;
                    break;
                case "--no-notifications":
                    o.Notifications = false;
                    break;
                case "--test-notify":
                    o.TestNotify = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) o.TestNotifyLabel = args[++i];
                    break;
                case "--prefer-app":
                    if (i + 1 < args.Length) o.PreferApp = args[++i];
                    break;
                case "--netease-path":
                    if (i + 1 < args.Length) o.NeteasePath = args[++i];
                    break;
            }
        }
        return o;
    }

    /// <summary>给灵动岛复制的轻量选项（主题/调试/AppBar/媒体）。</summary>
    public DockOptions CloneForIsland(string theme, bool appBar)
    {
        var o = new DockOptions
        {
            ConfigPath = ConfigPath,
            DevTools = DevTools,
            Theme = theme,
            Island = true,
            AppBar = appBar,
            StartButton = StartButton,
            Media = Media,
            FullscreenAvoid = FullscreenAvoid,
            DebugOverlay = DebugOverlay,
            Perf = Perf,
            DryRun = DryRun,
            Music = Music,
            Notifications = Notifications,
            PreferApp = PreferApp,
            NeteasePath = NeteasePath,
        };
        return o;
    }
}
