using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace MacDock;

/// <summary>某个应用当前可见的顶层窗口。</summary>
internal sealed class AppWindow
{
    public IntPtr Hwnd { get; init; }
    public string Title { get; init; } = "";
    public bool Minimized { get; init; }
    public bool Visible { get; init; }
    public bool IsForeground { get; init; }
}

/// <summary>
/// 运行窗口追踪：按可执行文件名把桌面应用映射到它们的顶层窗口。
/// 数据来源：EnumWindows 快照 + SetWinEventHook（前台/最小化/显示/销毁变化时立即刷新）+ 轻量定时轮询兜底。
/// 所有回调都在调用方 UI 线程触发（由宿主决定轮询/派发），本类只负责「查」与「操作」。
/// </summary>
internal sealed class WindowTracker : IDisposable
{
    private readonly Dictionary<uint, string> _exeByPid = new();
    private readonly Dictionary<IntPtr, string> _exeByHwnd = new();
    private Dictionary<string, List<AppWindow>> _windowsByExe = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _fullPathByExe = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string> _appExeCache = new();
    private readonly Native.WinEventDelegate _hookProc;
    private IntPtr _hook;
    private uint _hookThread;
    private uint _hookPid;
    private long _lastRefreshTick;
    private bool _disposed;
    private IntPtr _lastNonSelfForeground = IntPtr.Zero;

    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    private const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    private const uint EVENT_OBJECT_DESTROY = 0x8001;
    private const uint EVENT_OBJECT_SHOW = 0x8002;
    private const uint EVENT_OBJECT_HIDE = 0x8003;

    public event Action? Changed;

    public WindowTracker()
    {
        _hookProc = OnWinEvent;
    }

    public void Start()
    {
        if (_hook != IntPtr.Zero) return;
        try
        {
            _hookPid = (uint)Environment.ProcessId;
            // WinEvent 钩子：EVENT_SYSTEM_FOREGROUND + 最小化/恢复 + 对象显示/隐藏/销毁；
            // 全范围（idProcess=0, idThread=0）在 WINEVENT_OUTOFCONTEXT 下投递到安装线程的消息循环。
            _hook = Native.SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_OBJECT_HIDE, IntPtr.Zero, _hookProc,
                0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            if (_hook == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                Log.Warn($"WinEventHook create failed err={err}; fallback polling");
            }
            else
            {
                Log.Info($"WinEventHook installed 0x{_hook.ToInt64():X} pid={_hookPid}");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("WinEventHook exception: " + ex.Message);
        }
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        // 顶层窗口对象变化才值得刷新（idObject==0 是窗口对象）。事件可能高频，节流 80ms。
        if (idObject != 0) return;
        try
        {
            long now = Environment.TickCount64;
            if (now - _lastRefreshTick < 80) return;
            _lastRefreshTick = now;
            Changed?.Invoke();
        }
        catch { }
    }

    /// <summary>按「应用」找它对应的可执行文件名（用于匹配窗口）。</summary>
    public string? GetExeNameForApp(int appId, string targetPath)
    {
        if (_appExeCache.TryGetValue(appId, out string? cached)) return cached;
        if (string.IsNullOrWhiteSpace(targetPath)) { _appExeCache[appId] = ""; return null; }
        string fileName = Path.GetFileName(targetPath);
        _appExeCache[appId] = fileName;
        return fileName;
    }

    /// <summary>
    /// 全量刷新：枚举顶层可见/最小化窗口，按进程 exe 名分组。
    /// 轻量定时调用（每 400ms）或响应 WinEvent。
    /// </summary>
    public Dictionary<string, List<AppWindow>> Refresh()
    {
        var byExe = new Dictionary<string, List<AppWindow>>(StringComparer.OrdinalIgnoreCase);
        var newPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var newExeByPid = new Dictionary<uint, string>();
        var newExeByHwnd = new Dictionary<IntPtr, string>();
        IntPtr fg = Native.GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            Native.GetWindowThreadProcessId(fg, out uint fgPid);
            if (fgPid != (uint)Environment.ProcessId)
                _lastNonSelfForeground = fg;
        }

        Native.EnumWindows((hwnd, lParam) =>
        {
            try
            {
                if (!Native.IsWindowVisible(hwnd)) return true;
                if (hwnd == Native.GetDesktopWindow()) return true;
                bool minimized = Native.IsIconic(hwnd);
                var cls = Native.GetClassName(hwnd);
                if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
                {
                    // 桌面与任务栏不参与匹配
                }
                uint pid;
                Native.GetWindowThreadProcessId(hwnd, out pid);
                if (pid == 0) return true;

                // 跳过工具窗口/无标题/系统边框窗口
                long exStyle = Native.GetWindowLongPtrSafe(hwnd, -20);
                if ((exStyle & 0x00000080) != 0) return true; // WS_EX_TOOLWINDOW
                if ((exStyle & 0x00000008) != 0) return true; // WS_EX_TOPMOST（Dock/桌宠等挂件）
                int style = Native.GetWindowLongSafe(hwnd, -16);
                if ((style & 0x00C00000) != 0x00C00000) return true; // 需要 CAPTION|SYSMENU 的普通窗口

                string title = Native.GetWindowText(hwnd);
                if (string.IsNullOrWhiteSpace(title)) return true;

                // 跳过非最小化的极小隐形/辅助窗（如 Electron/CEF 隐藏帮助窗）
                if (!minimized && Native.GetWindowRect(hwnd, out var rc))
                {
                    if ((rc.Right - rc.Left) < 120 || (rc.Bottom - rc.Top) < 60) return true;
                }

                if (!newExeByPid.TryGetValue(pid, out string? exe))
                {
                    string? full = GetProcessFullPath(pid);
                    exe = !string.IsNullOrEmpty(full) ? Path.GetFileName(full) : (GetProcessExeName(pid) ?? "");
                    if (!string.IsNullOrEmpty(exe) && !string.IsNullOrEmpty(full))
                        newPaths[exe] = full;
                    newExeByPid[pid] = exe;
                }
                if (string.IsNullOrEmpty(exe)) return true;
                newExeByHwnd[hwnd] = exe;

                if (!byExe.TryGetValue(exe, out var list)) { list = new List<AppWindow>(); byExe[exe] = list; }
                list.Add(new AppWindow
                {
                    Hwnd = hwnd,
                    Title = title,
                    Minimized = minimized,
                    Visible = true,
                    IsForeground = hwnd == fg,
                });
            }
            catch { }
            return true;
        }, IntPtr.Zero);

        _exeByPid.Clear(); foreach (var kv in newExeByPid) _exeByPid[kv.Key] = kv.Value;
        _exeByHwnd.Clear(); foreach (var kv in newExeByHwnd) _exeByHwnd[kv.Key] = kv.Value;
        _windowsByExe = byExe;
        _fullPathByExe = newPaths;
        return byExe;
    }

    /// <summary>返回所有当前有可见顶层窗口的运行中程序（exe 名、完整路径、首个窗口标题）。</summary>
    public List<(string Exe, string FullPath, string Title)> GetRunningSummaries()
    {
        var list = new List<(string, string, string)>();
        foreach (var kv in _windowsByExe)
        {
            if (kv.Value.Count == 0) continue;
            if (kv.Key.Equals("MacDock.exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (kv.Key.Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (kv.Key.Equals("TextInputHost.exe", StringComparison.OrdinalIgnoreCase)) continue;
            _fullPathByExe.TryGetValue(kv.Key, out string? full);
            list.Add((kv.Key, full ?? "", kv.Value[0].Title));
        }
        return list;
    }

    public int CloseAllWindows(string exeName)
    {
        if (!_windowsByExe.TryGetValue(exeName, out var windows) || windows.Count == 0) return 0;
        foreach (var w in windows) WinUtil.CloseWindow(w.Hwnd);
        Log.Info($"WINDOW close exe={exeName} count={windows.Count}");
        return windows.Count;
    }

    public static string? GetProcessFullPath(uint pid)
    {
        try
        {
            IntPtr h = Native.OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (Native.QueryFullProcessImageNameW(h, 0, sb, ref size))
                    return sb.ToString();
            }
            finally { Native.CloseHandle(h); }
        }
        catch { }
        return null;
    }

    public List<AppWindow> GetWindows(string exeName)
        => _windowsByExe.TryGetValue(exeName, out var list) ? list : new List<AppWindow>();

    public bool IsRunning(string exeName) => _windowsByExe.TryGetValue(exeName, out var list) && list.Count > 0;

    /// <summary>
    /// 点击 Dock 图标后的行为：
    ///  - 无窗口：返回 false（调用方去 ShellExecute 启动）
    ///  - 有前台/可见窗口：若前台则最小化，否则切到前台（最小化的先还原）
    ///  - 多窗口：优先前台窗口；否则第一个非最小化窗口；全部最小化则还原最近的
    /// </summary>
    public ClickResult ActivateOrMinimize(string exeName)
    {
        // 点击前先保留最后一个非 MacDock 自身的前台窗口句柄，防止点击 WebView2 瞬间抢走焦点导致误判
        IntPtr prevExternalFg = _lastNonSelfForeground;
        Refresh();
        if (!_windowsByExe.TryGetValue(exeName, out var windows) || windows.Count == 0)
            return ClickResult.NotRunning;

        IntPtr currentFg = Native.GetForegroundWindow();
        Native.GetWindowThreadProcessId(currentFg, out uint curFgPid);
        IntPtr effectiveFg = curFgPid == (uint)Environment.ProcessId ? prevExternalFg : currentFg;

        var fg = windows.FirstOrDefault(w => !w.Minimized && (w.Hwnd == effectiveFg || w.Hwnd == currentFg));
        if (fg != null)
        {
            Native.ShowWindow(fg.Hwnd, Native.SW_MINIMIZE);
            _lastNonSelfForeground = IntPtr.Zero;
            Log.Info($"WINDOW minimize hwnd=0x{fg.Hwnd.ToInt64():X} exe={exeName}");
            return ClickResult.Minimized;
        }

        var target = windows.FirstOrDefault(w => !w.Minimized) ?? windows[0];
        bool wasMin = target.Minimized;
        ForceForeground(target.Hwnd, wasMin);
        _lastNonSelfForeground = target.Hwnd;
        Log.Info($"WINDOW {(wasMin ? "restore+fg" : "foreground")} hwnd=0x{target.Hwnd.ToInt64():X} exe={exeName}");
        return wasMin ? ClickResult.Restored : ClickResult.Activated;
    }

    /// <summary>使用 AttachThreadInput 突破 Win11 非激活 Dock 的前台锁定限制，确保 100% 拉回最前台。</summary>
    private static void ForceForeground(IntPtr hwnd, bool restoreIfMinimized)
    {
        IntPtr fg = Native.GetForegroundWindow();
        uint curThread = Native.GetCurrentThreadId();
        uint fgThread = fg != IntPtr.Zero ? Native.GetWindowThreadProcessId(fg, out _) : 0;
        uint tgtThread = Native.GetWindowThreadProcessId(hwnd, out _);
        bool attachedFg = false, attachedTgt = false;
        try
        {
            if (fgThread != 0 && fgThread != curThread)
                attachedFg = Native.AttachThreadInput(curThread, fgThread, true);
            if (tgtThread != 0 && tgtThread != curThread && tgtThread != fgThread)
                attachedTgt = Native.AttachThreadInput(curThread, tgtThread, true);

            if (restoreIfMinimized || Native.IsIconic(hwnd))
                Native.ShowWindow(hwnd, Native.SW_RESTORE);
            else
                Native.ShowWindow(hwnd, Native.SW_SHOW);

            Native.BringWindowToTop(hwnd);
            Native.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attachedTgt) Native.AttachThreadInput(curThread, tgtThread, false);
            if (attachedFg) Native.AttachThreadInput(curThread, fgThread, false);
        }
    }

    public static string? GetProcessExeName(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return Path.GetFileName(p.MainModule?.FileName ?? "") ?? "";
        }
        catch
        {
            // 对高权限进程 MainModule 会失败：用 QueryFullProcessImageName
            try
            {
                IntPtr h = Native.OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
                if (h == IntPtr.Zero) return null;
                try
                {
                    var sb = new StringBuilder(1024);
                    int size = sb.Capacity;
                    if (Native.QueryFullProcessImageNameW(h, 0, sb, ref size))
                        return Path.GetFileName(sb.ToString());
                }
                finally { Native.CloseHandle(h); }
            }
            catch { }
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hook != IntPtr.Zero)
        {
            try { Native.UnhookWinEvent(_hook); } catch { }
            _hook = IntPtr.Zero;
        }
    }
}

internal enum ClickResult
{
    NotRunning,
    Activated,
    Restored,
    Minimized,
}
