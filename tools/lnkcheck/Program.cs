using System.Text;
using MacDock;

namespace LnkCheck;

internal static class Program
{
    // 只读取快捷方式内容，不运行目标，不访问 Shell UI。显式指定 UTF-8，方便重定向中文到文件。
    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); }
        catch (IOException) { /* 无控制台的管道中不必强制设置编码。 */ }

        // 与宿主 Program.Main 的集成一样：环境变量/入口参数拦截必须在读取 args 前进行。
        if (Environment.GetEnvironmentVariable("MACDOCK_LNK_HEADLESS") == "MacDock.ShortcutResolver.NativeWorker.Companion" &&
            (args.Length == 0 || args[0] == "--worker")) return ShortcutResolver.WorkerMain(args.Length == 0 ? args : args.Skip(1).ToArray());

        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: lnkcheck.exe <shortcut.lnk> [more.lnk ...]");
            Console.Error.WriteLine("       lnkcheck.exe --worker <shortcut.lnk>   (one JSON result on stdout)");
            return 2;
        }

        if (args[0] == "--worker") return ShortcutResolver.WorkerMain(args.Skip(1).ToArray());
        int failures = 0;
        foreach (string path in args)
        {
            ResolvedShortcut? result = ShortcutResolver.Resolve(path);
            if (result is null)
            {
                ++failures;
                Console.WriteLine($"FAIL {path}");
                continue;
            }
            Console.WriteLine($"OK   {path}");
            Console.WriteLine($"TargetPath:       {result.TargetPath}");
            Console.WriteLine($"Arguments:        {result.Arguments}");
            Console.WriteLine($"WorkingDirectory: {result.WorkingDirectory}");
            Console.WriteLine($"Description:      {result.Description}");
            Console.WriteLine($"IconLocation:     {result.IconLocation}");
            Console.WriteLine($"TargetExists:     {result.TargetExists}");
        }
        return failures == 0 ? 0 : 1;
    }
}
