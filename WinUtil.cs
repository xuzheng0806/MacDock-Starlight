using System.Runtime.InteropServices;
using System.Text;

namespace MacDock;

/// <summary>只读窗口探测和 Win 键模拟；不修改系统策略，也不向其他进程注入代码。</summary>
internal static class WinUtil
{
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const byte VK_LWIN = 0x5B;
    private const uint WM_SYSCOMMAND = 0x0112;
    private const int SC_TASKLIST = 0xF130;
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const nint WS_CAPTION = 0x00C00000;
    private const nint WS_EX_TOOLWINDOW = 0x00000080;
    private const nint WS_EX_NOACTIVATE = 0x08000000;
    private const int Tolerance = 2;

    // Shell 类窗口和 Windows.UI.Core.CoreWindow 的系统窗口不属于普通应用。
    // 不依赖进程名：应用自己的输入焦点窗口、应用更新器或宿主进程名不决定其是否全屏。
    private static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "MultitaskingViewFrame", "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland", "ForegroundStaging", "SearchHost",
        "XamlExplorerHostIslandWindow", "TaskListThumbnailWnd", "Windows.UI.Input.InputSite.WindowClass",
    };

    private static readonly HashSet<string> IgnoredFullscreenProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "QQ", "WeChat", "Weixin", "SnippingTool", "ScreenClippingHost", "ScreenCapture",
        "PixPin", "Snipaste", "MacDock",
        "explorer", "ShellExperienceHost", "StartMenuExperienceHost", "ShellHost", "SearchHost",
    };

    private static bool IsIgnoredFullscreenProcess(uint pid)
    {
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById((int)pid);
            return IgnoredFullscreenProcesses.Contains(proc.ProcessName);
        }
        catch { return false; }
    }

    private static bool IsIgnoredFullscreenWindow(string className, string title)
    {
        if (ShellClasses.Contains(className)) return true;
        if (!string.IsNullOrEmpty(title) && title.Contains("Gemini 娘桌宠", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, [Out] StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, [Out] StringBuilder name, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out WindowRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);

    [StructLayout(LayoutKind.Sequential)]
    public struct WindowRect
    {
        public int Left, Top, Right, Bottom;
    }

    /// <summary>物理屏幕坐标、Win32 屏幕像素。不是 WinForms 的逻辑控制坐标。</summary>
    public readonly record struct FullscreenInfo(
        IntPtr Hwnd, uint ProcessId, string Title, string ClassName, WindowRect Monitor, WindowRect Window)
    {
        public int Width => Window.Right - Window.Left;
        public int Height => Window.Bottom - Window.Top;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public WindowRect Monitor;
        public WindowRect Work;
        public uint Flags;
    }

    /// <summary>
    /// 模拟 Win 键按下/释放，切换原生开始菜单。不修改系统设置、不写入目标进程。
    /// Win 键需使用扩展键标志；无返回值的 Win32 调用之后返回 true，成功不代表菜单已打开。
    /// </summary>
    public static bool ToggleStartMenu()
    {
        try
        {
            // 优先走 Shell_TrayWnd + WM_SYSCOMMAND / SC_TASKLIST：不受 Win 键锁定或游戏模式拦截
            IntPtr tray = FindWindowW("Shell_TrayWnd", null);
            if (tray != IntPtr.Zero && PostMessageW(tray, WM_SYSCOMMAND, (IntPtr)SC_TASKLIST, IntPtr.Zero))
            {
                Log.Info("START menu toggled via Shell_TrayWnd SC_TASKLIST");
                return true;
            }
            keybd_event(VK_LWIN, 0, KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
            keybd_event(VK_LWIN, 0, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, UIntPtr.Zero);
            Log.Info("START menu toggled via Win key fallback");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"START menu toggle failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>发送 Win + 指定虚拟键组合（如 'A' 快捷设置、'N' 通知中心与日历、'M' 最小化全部、'B' 托盘区）。</summary>
    public static void SendWinChord(byte vk)
    {
        try
        {
            keybd_event(VK_LWIN, 0, KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
            keybd_event(vk, 0, 0, UIntPtr.Zero);
            keybd_event(vk, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            keybd_event(VK_LWIN, 0, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, UIntPtr.Zero);
            Log.Info($"SYS chord Win+0x{vk:X2}");
        }
        catch (Exception ex) { Log.Warn($"SendWinChord failed: {ex.Message}"); }
    }

    /// <summary>唤出/收起 Windows 11 右下角隐藏系统托盘图标浮窗（通过官方 UIAutomationClient 直接 Invoke 任务栏「显示隐藏的图标」按钮）。</summary>
    public static void OpenSystemTrayOverflow()
    {
        var t = new Thread(() =>
        {
            try
            {
                if (TryInvokeTaskbarTrayButton("隐藏的图标", "Hidden icons"))
                {
                    Log.Info("SYS tray overflow toggled via UIAutomationClient");
                    return;
                }
                SendWinChord(0x42);
                Thread.Sleep(200);
                keybd_event(0x0D, 0, 0, UIntPtr.Zero);
                keybd_event(0x0D, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
                Log.Info("SYS tray overflow fallback Win+B");
            }
            catch (Exception ex) { Log.Warn("OpenSystemTrayOverflow: " + ex.Message); }
        });
        t.SetApartmentState(ApartmentState.MTA);
        t.IsBackground = true;
        t.Start();
    }

    private static bool TryInvokeTaskbarTrayButton(params string[] keywords)
    {
        IntPtr tray = FindWindowW("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero) return false;

        IntPtr bridge = IntPtr.Zero;
        EnumChildWindows(tray, (h, _) =>
        {
            if (GetClassNameText(h) == "Windows.UI.Composition.DesktopWindowContentBridge")
            {
                bridge = h;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        if (bridge == IntPtr.Zero) bridge = tray;

        var root = System.Windows.Automation.AutomationElement.FromHandle(bridge);
        if (root == null) return false;

        var cond = new System.Windows.Automation.PropertyCondition(
            System.Windows.Automation.AutomationElement.AutomationIdProperty, "SystemTrayIcon");
        var btns = root.FindAll(System.Windows.Automation.TreeScope.Descendants, cond);
        foreach (System.Windows.Automation.AutomationElement b in btns)
        {
            string name = b.Current.Name ?? "";
            if (keywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                if (b.TryGetCurrentPattern(System.Windows.Automation.InvokePattern.Pattern, out object? pat)
                    && pat is System.Windows.Automation.InvokePattern inv)
                {
                    inv.Invoke();
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>向目标窗口发送 WM_CLOSE 优雅关闭。</summary>
    public static void CloseWindow(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero) PostMessageW(hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
    }

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "MacDock";

    public static bool IsAutoStartEnabled()
    {
        try
        {
            var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = "/Query /TN \"MacDock\"",
                CreateNoWindow = true,
                UseShellExecute = false,
            });
            p?.WaitForExit(1500);
            if (p != null && p.ExitCode == 0) return true;
        }
        catch { }
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            var val = key?.GetValue(RunValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch { return false; }
    }

    public static bool SetAutoStart(bool enable)
    {
        try
        {
            string exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "MacDock.exe");
            // 优先使用登录触发的最高权限计划任务：开机免 UAC 静默启动且可控制管理员窗口（如反重力/游戏启动器）
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = enable
                    ? $"/Create /TN \"MacDock\" /TR \"\\\"{exe}\\\"\" /SC ONLOGON /RL HIGHEST /F"
                    : "/Delete /TN \"MacDock\" /F",
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            p?.WaitForExit(2500);
            if (p != null && p.ExitCode == 0)
            {
                using var cleanKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
                cleanKey?.DeleteValue(RunValueName, false);
                Log.Info($"AUTOSTART schtasks(HIGHEST) set={enable}");
                return true;
            }
        }
        catch { }
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            if (key == null) return false;
            if (enable)
            {
                string exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "MacDock.exe");
                key.SetValue(RunValueName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(RunValueName, false);
            }
            Log.Info($"AUTOSTART registry set={enable}");
            return true;
        }
        catch (Exception ex) { Log.Warn($"SetAutoStart failed: {ex.Message}"); return false; }
    }

    /// <summary>返回面积最大的匹配窗口；两者都可为 IntPtr.Zero。</summary>
    public static FullscreenInfo? FindFullscreen(IntPtr dockHwnd, IntPtr islandHwnd)
        => DetectFullscreen(dockHwnd, islandHwnd);

    public static FullscreenInfo? FindFullscreen(IntPtr dockHwnd, IntPtr islandHwnd, IntPtr musicHwnd, IntPtr notifyHwnd)
        => DetectFullscreen(dockHwnd, islandHwnd, musicHwnd, notifyHwnd);

    /// <summary>全屏检测的明确命名版本；在枚举期间只读取窗口状态，不调用 GUI 或发送输入。</summary>
    public static FullscreenInfo? DetectFullscreen(IntPtr ignoreHwnd1, IntPtr ignoreHwnd2)
        => DetectFullscreen(ignoreHwnd1, ignoreHwnd2, IntPtr.Zero, IntPtr.Zero);

    public static FullscreenInfo? DetectFullscreen(IntPtr ignoreHwnd1, IntPtr ignoreHwnd2, IntPtr ignoreHwnd3, IntPtr ignoreHwnd4)
    {
        // 1) 优先检查前台窗口：只要前台窗口铺满整个物理屏幕（F11 浏览器全屏 / B站视频全屏 / 各类全屏游戏），立即判定为全屏
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg != IntPtr.Zero && fg != ignoreHwnd1 && fg != ignoreHwnd2 && fg != ignoreHwnd3 && fg != ignoreHwnd4
                && IsWindowVisible(fg) && !IsIconic(fg))
            {
                string fgClass = GetClassNameText(fg);
                string fgTitle = GetWindowTextValue(fg);
                if (!IsIgnoredFullscreenWindow(fgClass, fgTitle))
                {
                    uint fgPid = 0;
                    GetWindowThreadProcessId(fg, out fgPid);
                    bool isScreenshot = IsIgnoredFullscreenProcess(fgPid);

                    if (!isScreenshot && GetWindowRect(fg, out WindowRect fgRect)
                        && fgRect.Right > fgRect.Left && fgRect.Bottom > fgRect.Top)
                    {
                        IntPtr mon = MonitorFromWindow(fg, 2);
                        MonitorInfo mi = new() { Size = Marshal.SizeOf<MonitorInfo>() };
                        if (mon != IntPtr.Zero && GetMonitorInfo(mon, ref mi) && CoversMonitor(fgRect, mi.Monitor))
                        {
                            // 系统官方全屏状态 (QUNS_BUSY=2, QUNS_RUNNING_D3D_FULL_SCREEN=3, QUNS_PRESENTATION_MODE=4)
                            // 或前台窗口本身无标题栏（F11 / 视频全屏 / 无边框全屏游戏，不再错误排除 IsZoomed）
                            bool qunsFull = SHQueryUserNotificationState(out int quns) == 0 && (quns == 2 || quns == 3 || quns == 4);
                            if (qunsFull || IsBorderless(fg))
                            {
                                return new FullscreenInfo(fg, fgPid, fgTitle, fgClass, mi.Monitor, fgRect);
                            }
                        }
                    }
                }
            }
        }
        catch { }

        FullscreenInfo? best = null;
        long bestArea = -1;
        try
        {
            bool Callback(IntPtr hwnd, IntPtr _)
            {
                if (hwnd == IntPtr.Zero || hwnd == ignoreHwnd1 || hwnd == ignoreHwnd2 || hwnd == ignoreHwnd3 || hwnd == ignoreHwnd4) return true;

                try
                {
                    if (!IsWindowVisible(hwnd)) return true;
                    // 先用样式过滤，减少对 Shell 或工具窗口查询文本的需要。
                    if (((long)GetWindowLongPtr(hwnd, GWL_EXSTYLE) & (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) != 0)
                        return true;
                    if (IsIconic(hwnd)) return true;
                    // 非前台窗口回退扫描：要求无边框且铺满整屏（普通带标题栏的最大化窗口不触发）
                    if (!IsBorderless(hwnd)) return true;

                    string className = GetClassNameText(hwnd);
                    if (ShellClasses.Contains(className)) return true;
                    string title = GetWindowTextValue(hwnd);
                    if (string.IsNullOrWhiteSpace(title) || IsIgnoredFullscreenWindow(className, title)) return true;

                    if (!GetWindowRect(hwnd, out WindowRect window)) return true;
                    if (window.Right <= window.Left || window.Bottom <= window.Top) return true;

                    IntPtr monitor = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
                    if (monitor == IntPtr.Zero) return true;
                    MonitorInfo info = new() { Size = Marshal.SizeOf<MonitorInfo>() };
                    if (!GetMonitorInfo(monitor, ref info)) return true;
                    if (!CoversMonitor(window, info.Monitor) &&
                        !(IsBorderless(hwnd) && CoversWorkArea(window, info.Work))) return true;

                    uint processId = 0;
                    GetWindowThreadProcessId(hwnd, out processId); // returns a thread ID, not success.
                    if (IsIgnoredFullscreenProcess(processId)) return true;
                    long area = (long)(window.Right - window.Left) * (window.Bottom - window.Top);
                    if (best is null || area > bestArea)
                    {
                        best = new(hwnd, processId, title, className, info.Monitor, window);
                        bestArea = area;
                    }
                }
                catch (Exception ex)
                {
                    // 枚举中的窗口可以在回调间销毁或改变状态；单个无效窗口不能挡住其他候选。
                    Log.Warn($"Fullscreen scan skipped window 0x{hwnd.ToInt64():X}: {ex.Message}");
                }
                return true;
            }

            if (!EnumWindows(Callback, IntPtr.Zero))
                Log.Warn($"Fullscreen window enumeration stopped early (Win32 {Marshal.GetLastWin32Error()}).");
        }
        catch (Exception ex)
        {
            Log.Warn($"Fullscreen window scan failed: {ex.Message}");
        }
        return best;
    }

    /// <summary>前台窗口所属进程名；没有权限或没有前台窗口时返回空字符串。</summary>
    public static string GetForegroundProcessName()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            return hwnd == IntPtr.Zero ? "" : GetProcessName(GetWindowProcessId(hwnd));
        }
        catch (Exception ex)
        {
            Log.Warn($"Foreground process query failed: {ex.Message}");
            return "";
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>窗口所属进程 ID；句柄失效或查询失败返回零。</summary>
    public static uint GetWindowProcessId(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return 0;
            GetWindowThreadProcessId(hwnd, out uint processId);
            return processId;
        }
        catch (Exception ex)
        {
            Log.Warn($"Window process query failed: {ex.Message}");
            return 0;
        }
    }

    /// <summary>按 PID 查询进程名；查不到时返回空字符串。</summary>
    public static string GetProcessName(uint processId)
    {
        if (processId == 0) return "";
        try
        {
            using System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById(checked((int)processId));
            return process.ProcessName;
        }
        catch (Exception ex)
        {
            Log.Warn($"Process name query failed for PID {processId}: {ex.Message}");
            return "";
        }
    }

    // Win32 在容差内四边都到达或越过边界。不要用交集占监视器百分比：小窗口放在屏幕外也能有 100%。
    private static bool CoversMonitor(WindowRect window, WindowRect monitor)
        => window.Left > monitor.Left + Tolerance &&
           window.Top > monitor.Top + Tolerance &&
           window.Right < monitor.Right - Tolerance &&
           window.Bottom < monitor.Bottom - Tolerance ? false
              : true;

    // 至少 99% 的工作区宽高：只在没有标题栏/边框的非工具窗口上视为全屏。
    private static bool CoversWorkArea(WindowRect window, WindowRect work)
    {
        double width = (double)work.Right - work.Left;
        double height = (double)work.Bottom - work.Top;
        if (width <= 0 || height <= 0) return false;
        return window.Left <= work.Left + Tolerance &&
               window.Top <= work.Top + Tolerance &&
               window.Right >= work.Right - Tolerance &&
               window.Bottom >= work.Bottom - Tolerance &&
               window.Right - window.Left >= width * 0.99 &&
               window.Bottom - window.Top >= height * 0.99;
    }

    private static bool IsBorderless(IntPtr hwnd)
        => ((long)GetWindowLongPtr(hwnd, GWL_STYLE) & WS_CAPTION) == 0;

    private static string GetWindowTextValue(IntPtr hwnd)
    {
        StringBuilder text = new(512);
        int length = GetWindowText(hwnd, text, text.Capacity);
        return length > 0 ? text.ToString(0, length) : "";
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    /// <summary>彻底隐藏或恢复 Windows 原生任务栏（Shell_TrayWnd + 副屏 Shell_SecondaryTrayWnd），隐藏后鼠标移到底部不会弹出。</summary>
    public static void SetNativeTaskbarHidden(bool hidden)
    {
        int cmd = hidden ? 0 /* SW_HIDE */ : 5 /* SW_SHOW */;
        try
        {
            IntPtr mainTray = FindWindowW("Shell_TrayWnd", null);
            if (mainTray != IntPtr.Zero) ShowWindow(mainTray, cmd);
            IntPtr sec = IntPtr.Zero;
            while ((sec = FindWindowExW(IntPtr.Zero, sec, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
            {
                ShowWindow(sec, cmd);
            }
        }
        catch { }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);

    private static string GetClassNameText(IntPtr hwnd)
    {
        StringBuilder name = new(256);
        int length = GetClassName(hwnd, name, name.Capacity);
        return length > 0 ? name.ToString(0, length) : "";
    }
}
