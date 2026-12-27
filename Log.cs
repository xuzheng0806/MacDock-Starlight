using System.Text;

namespace MacDock;

internal static class Log
{
    private static readonly object Gate = new();
    public static string Dir { get; private set; } = "";
    public static string FilePath => Path.Combine(Dir, "host.log");

    public static void Init(string dir)
    {
        Dir = dir;
        try { Directory.CreateDirectory(dir); } catch { }
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);

    private static void Write(string level, string message)
    {
        if (string.IsNullOrEmpty(Dir)) return;
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 4_000_000)
                {
                    try { File.Move(FilePath, Path.Combine(Dir, "host.old.log"), true); } catch { }
                }
                using var fs = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                var bytes = new UTF8Encoding(false).GetBytes(line + Environment.NewLine);
                fs.Write(bytes, 0, bytes.Length);
            }
            catch
            {
                // 日志失败不能影响 Dock 本身。
            }
        }
    }
}
