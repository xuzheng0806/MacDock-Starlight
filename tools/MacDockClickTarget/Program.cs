using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;

namespace MacDockClickTarget;

/// <summary>测试底窗：位于 Dock 下方，记录每一次真实的鼠标按下（用来验证透明空隙点击穿透）。</summary>
internal static class Program
{
    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);

    [STAThread]
    private static int Main(string[] args)
    {
        string? markFile = null, logFile = null;
        int width = 2300, height = 320;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--mark":
                    if (i + 1 < args.Length) markFile = args[++i];
                    break;
                case "--log":
                    if (i + 1 < args.Length) logFile = args[++i];
                    break;
                case "--width":
                    if (i + 1 < args.Length) int.TryParse(args[++i], out width);
                    break;
                case "--height":
                    if (i + 1 < args.Length) int.TryParse(args[++i], out height);
                    break;
            }
        }

        if (!string.IsNullOrWhiteSpace(markFile))
        {
            string full = Path.GetFullPath(markFile);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.AppendAllText(full, $"launched pid={Environment.ProcessId} at={DateTime.Now:HH:mm:ss.fff}\n", new UTF8Encoding(false));
            return 0;
        }

        SetProcessDpiAwarenessContext(new IntPtr(-4));
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        logFile ??= Path.Combine(AppContext.BaseDirectory, "clicktarget.log");
        Application.Run(new ClickForm(width, height, logFile));
        return 0;
    }
}

internal sealed class ClickForm : Form
{
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private static readonly IntPtr HwndTopMost = new(-1);
    private const uint SWP_NOMOVE = 0x0002, SWP_NOSIZE = 0x0001, SWP_NOACTIVATE = 0x0010;

    private readonly int _width, _height;
    private readonly string _logFile;
    private int _clicks;
    private bool _topmostReapplied;

    public ClickForm(int width, int height, string logFile)
    {
        _width = width;
        _height = height;
        _logFile = logFile;
        Text = "MacDockClickTarget";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        KeyPreview = false;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE; // 不抢焦点、不进 Alt+Tab
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var screen = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        int x = screen.Bounds.Left + Math.Max(0, (screen.Bounds.Width - _width) / 2);
        int y = screen.Bounds.Bottom - _height;
        Location = new Point(x, y);
        Size = new Size(_width, _height);
        Log($"WINDOW pid={Environment.ProcessId} bounds={Bounds} screen={screen.Bounds}");
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Log($"READY hwnd=0x{Handle.ToInt64():X} rect={Left},{Top},{Right},{Bottom}");
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        _clicks++;
        Point sp = PointToScreen(e.Location);
        Log($"CLICK n={_clicks} x={sp.X} y={sp.Y} local={e.X},{e.Y} at={DateTime.Now:HH:mm:ss.fff}");
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        var r = ClientRectangle;

        using (var bg = new LinearGradientBrush(r, Color.FromArgb(255, 120, 60), Color.FromArgb(70, 110, 230), 35f))
            g.FillRectangle(bg, r);

        // 几个高对比大色块 / 圆 / 斜条纹，用来目视验证 Dock 背景有没有模糊
        using (var br1 = new SolidBrush(Color.FromArgb(235, 255, 220, 80)))
            g.FillEllipse(br1, r.Width * 2 / 3, 24, 220, 220);
        using (var br2 = new SolidBrush(Color.FromArgb(200, 255, 80, 170)))
            g.FillRectangle(br2, 60, 30, 260, 120);
        using (var br3 = new SolidBrush(Color.FromArgb(190, 40, 230, 170)))
            g.FillRectangle(br3, 360, 150, 300, 90);
        using (var pen = new Pen(Color.FromArgb(120, 255, 255, 255), 6))
        {
            for (int x = -r.Height; x < r.Width; x += 70)
                g.DrawLine(pen, x, r.Height, x + r.Height, 0);
        }

        using (var f = new Font("Microsoft YaHei UI", 30, FontStyle.Bold))
            g.DrawString("MacDock 点击穿透测试底窗", f, Brushes.White, 740, 40);
        using (var f2 = new Font("Segoe UI", 18, FontStyle.Regular))
            g.DrawString("click target / below the dock", f2, Brushes.White, 748, 100);
        using (var f3 = new Font("Consolas", 28, FontStyle.Bold))
            g.DrawString($"clicks: {_clicks}", f3, Brushes.White, r.Width - 300, r.Height - 70);
    }

    private void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_logFile))!);
            using var fs = new FileStream(_logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            var bytes = Encoding.UTF8.GetBytes($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}\r\n");
            fs.Write(bytes, 0, bytes.Length);
        }
        catch { }
    }
}
