namespace P2_WinUtil_Check;

internal static class Program
{
    // 对照：没有 worker 分支，且故意与宿主 WinExe 一样没有原工程 Program.cs 的 worker 注入。
    // 宿主应通过 tool 中的 lnkcheck --worker 读取；这里验证找不到 worker 时返回 null，不落入宿主进程。
    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine("WinUtil + ShortcutResolver compile check only; no input simulation.");
            return 0;
        }
        if (args[0] != "--check-lnk" || args.Length < 2)
        {
            Console.Error.WriteLine("Usage: dotnet p2-winutil-check.dll --check-lnk <shortcut.lnk> [...]");
            return 2;
        }

        object? result = typeof(Program).Assembly.GetType("MacDock.ShortcutResolver", true)!
            .GetMethod("Resolve")!.Invoke(null, new object[] { args[1] });

        // 源码已在独立测试项目及原工程静态编译两个模块；本程序只探隔离失败路径。
        Console.WriteLine(result is null ? "PASS: no worker; returned null." : "Unexpected resolved target.");
        return result is null ? 0 : 1;
    }
}
