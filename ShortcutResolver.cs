using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.Json;

namespace MacDock;

/// <summary>快捷方式内的原始文本；Arguments 不拆分、不执行，TargetExists 只检查磁盘。</summary>
internal sealed record ResolvedShortcut(
    string TargetPath,
    string Arguments,
    string WorkingDirectory,
    string Description,
    string IconLocation,
    bool TargetExists);

/// <summary>
/// 读取 .lnk，不启动目标或访问 Shell UI。lnkcheck 在本进程读取；
/// 宿主改为独立 worker，COM 故障只影响本次解析，不终止 WinForms 宿主。
/// </summary>
internal static class ShortcutResolver
{
    private const string WorkerMarker = "MACDOCK_LNK_HEADLESS";
    private const string WorkerNonce = "MacDock.ShortcutResolver.NativeWorker.Companion";
    private const string WorkerEntry = "MacDock.ShortcutResolver.ReadShellLinkHeadless";
    private const int SLGP_RAWPATH = 4;
    private const int BufferChars = 32768;

    /// <summary>返回 null 表示无法解析或没有可用的磁盘目标。宿主调用捕获全部托管错误。</summary>
    public static ResolvedShortcut? Resolve(string lnkPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(lnkPath))
            {
                Log.Warn("Shortcut resolve skipped: path is empty.");
                return null;
            }
            string fullPath = Path.GetFullPath(lnkPath);
            if (!string.Equals(Path.GetExtension(fullPath), ".lnk", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(fullPath))
            {
                Log.Warn($"Shortcut resolve skipped: not an existing .lnk: '{lnkPath}'.");
                return null;
            }

            if (IsWorker(File.ReadAllBytes(Assembly.GetExecutingAssembly().Location)))
                return ResolveHeadless(fullPath);
            return ReadShellLink(fullPath, fullPath);
        }
        catch (Exception ex)
        {
            Log.Warn($"Shortcut {lnkPath} resolve failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>独立进程入口；只有带随机标记的环境变量和磁盘映像才进入，不影响宿主 Program.Main。</summary>
    internal static int WorkerMain(string[] args)
    {
        try
        {
            bool isWorker = Environment.GetEnvironmentVariable(WorkerMarker) == WorkerNonce &&
                IsWorker(File.ReadAllBytes(Assembly.GetExecutingAssembly().Location));
            if (args.Length <= 1 && (args.Length == 0 || args[0] == "--self-test") && isWorker)
            {
            Console.Error.WriteLine("Worker entry verified.");
                return 0;
            }
            if (!isWorker || args.Length != 1 ||
                !string.Equals(Path.GetExtension(args[0]), ".lnk", StringComparison.OrdinalIgnoreCase) ||
                new FileInfo(args[0]).Length > 8 * 1024 * 1024) return 2;
            string fullPath = Path.GetFullPath(args[0]);
            ResolvedShortcut? result = ReadShellLink(fullPath, fullPath);
            if (result is null) return 1;
            Console.Out.Write(JsonSerializer.Serialize(result));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
            return 1;
        }
    }

    private static bool IsWorker(byte[] bytes)
    {
        return ContainsText(bytes, WorkerNonce) && ContainsText(bytes, WorkerEntry) && ContainsText(bytes, WorkerMarker);
    }

    private static bool ContainsText(byte[] bytes, string value)
    {
        // Roslyn 将长字面量直接存为 UTF-16；短值的元数据可以压缩为 UTF-8。
        return bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(value)) >= 0 ||
               bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(value)) >= 0;
    }

    private static ResolvedShortcut? ResolveHeadless(string fullPath)
    {
        Assembly assembly = typeof(ShortcutResolver).Assembly;
        string? runtime = Path.GetDirectoryName(Environment.ProcessPath);
        string? dll = runtime is null ? null : Path.Combine(runtime, assembly.GetName().Name + ".dll");
        if (dll is null || !File.Exists(dll) || !IsWorker(File.ReadAllBytes(dll)))
        {
            Log.Warn("Shortcut resolution unavailable: the app's worker assembly could not be located.");
            return null;
        }
        ProcessStartInfo start = new(DotNetHost(), $"exec {QuoteArgument(dll)} {QuoteArgument(fullPath)}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment[WorkerMarker] = WorkerNonce;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using Process? worker = Process.Start(start);
        if (worker is null) return null;
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        try
        {
            try
            {
                worker.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                Log.Warn($"Shortcut {fullPath}: headless worker timed out.");
                try { worker.Kill(); } catch { }
                return null;
            }
            if (worker.ExitCode != 0)
            {
                Log.Warn($"Shortcut {fullPath}: headless worker exited with code {worker.ExitCode}: {worker.StandardError.ReadToEnd()}");
                return null;
            }
            string response = worker.StandardOutput.ReadToEnd();
            if (response.Length is > 0 and <= 4 * 1024 * 1024 &&
                JsonSerializer.Deserialize<ResolvedShortcut>(response) is { } result &&
                !string.IsNullOrWhiteSpace(result.TargetPath)) return result;
        }
        catch (Exception ex)
        {
            Log.Warn($"Shortcut {fullPath}: invalid headless worker response: {ex.Message}");
            return null;
        }
        return null;
    }

    private static string QuoteArgument(string argument)
        => "\"" + argument.Replace("\"", "\\\"") + "\"";

    private static string DotNetHost()
    {
        string? current = Environment.ProcessPath;
        if (current is not null && Path.GetFileName(current).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return current;
        string? env = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        string candidate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "dotnet.exe");
        return File.Exists(candidate) ? candidate : "dotnet.exe";
    }

    private static ResolvedShortcut? ReadShellLink(string fullPath, string sourcePath)
    {
        object? shellObject = null;
        try
        {
            shellObject = new ShellLink();
            IShellLinkW link = (IShellLinkW)shellObject;
            ((IPersistFile)shellObject).Load(fullPath, 0 /* STGM_READ */);
            string rawPath = ReadText(link, Call.GetPath);
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                Log.Warn($"Shortcut {sourcePath}: empty target path (possibly an advertised link).");
                return null;
            }
            string target = Environment.ExpandEnvironmentVariables(rawPath);
            (string iconPath, int iconIndex) = ReadIconLocation(link);
            string iconLocation = string.IsNullOrWhiteSpace(iconPath) ? "" : $"{iconPath},{iconIndex}";
            return new ResolvedShortcut(target, ReadText(link, Call.GetArguments),
                ReadText(link, Call.GetWorkingDirectory), ReadText(link, Call.GetDescription),
                iconLocation, File.Exists(target) || Directory.Exists(target));
        }
        finally
        {
            if (shellObject is not null && Marshal.IsComObject(shellObject))
                Marshal.FinalReleaseComObject(shellObject);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static string ReadShellLinkHeadless(string path)
    {
        if (ReadShellLink(path, path) is not { } value) return "";
        return JsonSerializer.Serialize(value);
    }

    private enum Call { GetPath, GetDescription, GetWorkingDirectory, GetArguments }

    private static string ReadText(IShellLinkW link, Call call)
    {
        var buffer = new StringBuilder(BufferChars);
        _ = call switch
        {
            Call.GetPath => link.GetPath(buffer, buffer.Capacity, IntPtr.Zero, SLGP_RAWPATH),
            Call.GetDescription => link.GetDescription(buffer, buffer.Capacity),
            Call.GetWorkingDirectory => link.GetWorkingDirectory(buffer, buffer.Capacity),
            Call.GetArguments => link.GetArguments(buffer, buffer.Capacity),
            _ => throw new ArgumentOutOfRangeException(nameof(call)),
        };
        return buffer.ToString();
    }

    private static (string Path, int Resource) ReadIconLocation(IShellLinkW link)
    {
        var text = new StringBuilder(BufferChars);
        _ = link.GetIconLocation(text, text.Capacity, out int _);
        return (text.ToString(), 0 /* Win32 仅取图标路径，资源索引为可选；不直接读取快捷方式私有数据。 */);
    }

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        // 保留 ShObjIdl_core.h 的全部槽位，IUnknown 三项由 RCW 处理。
        // 保留 ABI 的全部占位槽位；不使用重载来猜测索引（实机 COM 调用未验证）。
        [PreserveSig] int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint flags);
        [PreserveSig] int GetIDList(out IntPtr ppidl);
        [PreserveSig] int SetIDList(IntPtr pidl);
        [PreserveSig] int GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        [PreserveSig] int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        [PreserveSig] int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        [PreserveSig] int GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        [PreserveSig] int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        [PreserveSig] int GetHotkey(out ushort pwHotkey);
        [PreserveSig] int SetHotkey(ushort wHotkey);
        [PreserveSig] int GetShowCmd(out int piShowCmd);
        [PreserveSig] int SetShowCmd(int iShowCmd);
        [PreserveSig] int GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        [PreserveSig] int SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        [PreserveSig] int SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        [PreserveSig] int Resolve(IntPtr hwnd, uint fFlags);
        [PreserveSig] int SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }
}
