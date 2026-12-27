using System.Threading;

namespace MacDock;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // .lnk 解析伴随进程入口（由 ShortcutResolver 以 `dotnet exec MacDock.dll <lnk>` + 环境变量拉起）。
        // 必须在单实例互斥之前判断，否则 worker 会被互斥挡住而解析失败 / 或无限回滚。
        if (Environment.GetEnvironmentVariable("MACDOCK_LNK_HEADLESS") == "MacDock.ShortcutResolver.NativeWorker.Companion" && args.Length <= 1)
        {
            return MacDock.ShortcutResolver.WorkerMain(args);
        }

        Log.Init(Path.Combine(AppContext.BaseDirectory, "logs"));

        // 单实例：Dock 只应有一份，避免多个页面/窗口互相叠在一起。
        using var mutex = new Mutex(true, @"Local\MacDock.SingleInstance.v1", out bool createdNew);
        if (!createdNew)
        {
            Log.Info("Another MacDock instance is already running; exiting.");
            return 0;
        }

        var options = DockOptions.Parse(args);

        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            Log.Info($"START pid={Environment.ProcessId} exeDir={AppContext.BaseDirectory} args={string.Join(' ', args)}");
            var catalog = AppCatalog.Load(options);
            Log.Info($"CATALOG apps={catalog.Apps.Count} iconSize={catalog.IconSize} maxIcons={catalog.MaxIcons} config={catalog.ConfigPath ?? "(defaults)"} scanned={catalog.ScannedShortcuts} dedup={catalog.DedupDropped} hidden={catalog.HiddenCount}");
            foreach (var app in catalog.Apps)
            {
                Log.Info($"  APP id={app.Id} name={app.Name} path={app.Path} shortcut={app.ShortcutPath ?? ""} args={app.Args ?? ""} icon={(app.IconDataUrl != null ? app.IconDataUrl.Length + " chars" : "fallback")}");
            }

            Application.Run(new DockForm(options, catalog));
            Log.Info("EXIT normal");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error("FATAL " + ex);
            try
            {
                MessageBox.Show("MacDock 启动失败：\n" + ex.Message + "\n\n日志：" + Log.FilePath,
                    "MacDock", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
            return 1;
        }
    }
}
