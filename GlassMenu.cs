using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace MacDock;

/// <summary>
/// 与「杰米奈星光 / 黑金巡猎」双皮肤浑然一体的透明玻璃右键菜单：
/// - Win11 原生圆角 + 半透明星光玻璃质感 + 柔光悬停胶囊 + 双皮肤自适应；
/// - 保留原生 ContextMenuStrip 的键盘导航、屏幕边缘自动防遮挡和点击外部秒关体验。
/// </summary>
internal static class GlassMenu
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    public static ContextMenuStrip Create(string theme)
    {
        bool darkGold = string.Equals(theme, "blackgold", StringComparison.OrdinalIgnoreCase);
        var menu = new ContextMenuStrip
        {
            ShowImageMargin = false,
            ShowCheckMargin = true,
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular),
            Padding = new Padding(6, 6, 6, 6),
            BackColor = darkGold ? Color.FromArgb(20, 15, 9) : Color.FromArgb(14, 20, 44),
            ForeColor = darkGold ? Color.FromArgb(255, 236, 198) : Color.FromArgb(236, 247, 255),
            Renderer = new GlassMenuRenderer(darkGold),
            Opacity = 0.90,
        };

        menu.HandleCreated += (_, _) =>
        {
            try
            {
                int dark = 1;
                DwmSetWindowAttribute(menu.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
                int corner = DWMWCP_ROUND;
                DwmSetWindowAttribute(menu.Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            }
            catch { }
        };

        return menu;
    }

    private sealed class GlassMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly bool _gold;

        public GlassMenuRenderer(bool gold) : base(new GlassColorTable(gold))
        {
            _gold = gold;
            RoundedEdges = true;
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(0, 0, e.ToolStrip.Width, e.ToolStrip.Height);
            using var bg = new LinearGradientBrush(
                rect,
                _gold ? Color.FromArgb(245, 36, 26, 14) : Color.FromArgb(245, 22, 34, 72),
                _gold ? Color.FromArgb(248, 14, 11, 7) : Color.FromArgb(248, 10, 15, 34),
                135f);
            g.FillRectangle(bg, rect);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            using var pen = new Pen(_gold ? Color.FromArgb(160, 255, 210, 122) : Color.FromArgb(150, 155, 234, 255), 1.2f);
            g.DrawRectangle(pen, rect);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(3, 1, e.Item.Width - 6, e.Item.Height - 2);
            using var path = RoundedRect(rect, 7);
            using var fill = new LinearGradientBrush(
                rect,
                _gold ? Color.FromArgb(95, 255, 206, 110) : Color.FromArgb(88, 130, 224, 255),
                _gold ? Color.FromArgb(65, 240, 155, 50) : Color.FromArgb(72, 182, 145, 255),
                0f);
            g.FillPath(fill, path);
            using var border = new Pen(_gold ? Color.FromArgb(140, 255, 224, 150) : Color.FromArgb(135, 180, 240, 255), 1f);
            g.DrawPath(border, path);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = !e.Item.Enabled
                ? Color.FromArgb(120, 200, 215, 230)
                : (_gold ? Color.FromArgb(255, 240, 208) : Color.FromArgb(240, 249, 255));
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new Pen(_gold ? Color.FromArgb(55, 255, 214, 130) : Color.FromArgb(55, 165, 225, 255), 1f);
            e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = e.ImageRectangle;
            using var pen = new Pen(_gold ? Color.FromArgb(255, 216, 128) : Color.FromArgb(155, 234, 255), 2f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round,
            };
            g.DrawLines(pen, new[]
            {
                new Point(r.Left + 3, r.Top + r.Height / 2),
                new Point(r.Left + r.Width / 2 - 1, r.Bottom - 4),
                new Point(r.Right - 2, r.Top + 4),
            });
        }

        private static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            int d = radius * 2;
            var p = new GraphicsPath();
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    private sealed class GlassColorTable : ProfessionalColorTable
    {
        private readonly Color _bg;
        public GlassColorTable(bool gold) => _bg = gold ? Color.FromArgb(20, 15, 9) : Color.FromArgb(14, 20, 44);
        public override Color ToolStripDropDownBackground => _bg;
        public override Color ImageMarginGradientBegin => _bg;
        public override Color ImageMarginGradientMiddle => _bg;
        public override Color ImageMarginGradientEnd => _bg;
        public override Color MenuBorder => Color.Transparent;
        public override Color MenuItemBorder => Color.Transparent;
    }
}
