using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace MacDock;

/// <summary>从 exe / .lnk 提取系统图标，优先 256px 的 jumbo 图标，失败退回 32px 大图标。</summary>
internal static class IconExtractor
{
    private static readonly Guid IidImageList = new("46EB5926-582E-4017-9FDF-E8998DAA0950");

    public static string? GetIconDataUrl(string path)
    {
        try
        {
            byte[]? png = GetPngBytes(path);
            return png == null ? null : "data:image/png;base64," + Convert.ToBase64String(png);
        }
        catch (Exception ex)
        {
            Log.Warn($"icon extract failed path={path}: {ex.Message}");
            return null;
        }
    }

    private static byte[]? GetPngBytes(string path)
    {
        var shfi = new Native.SHFILEINFO();
        IntPtr res = Native.SHGetFileInfo(path, 0, ref shfi, (uint)Marshal.SizeOf<Native.SHFILEINFO>(), Native.SHGFI_SYSICONINDEX);

        if (res != IntPtr.Zero)
        {
            foreach (int shil in new[] { Native.SHIL_JUMBO, Native.SHIL_EXTRALARGE, Native.SHIL_LARGE })
            {
                Guid iid = IidImageList;
                if (Native.SHGetImageList(shil, ref iid, out IImageList? list) != 0 || list == null) continue;
                try
                {
                    if (list.GetIcon(shfi.iIcon, Native.ILD_TRANSPARENT, out IntPtr hicon) == 0 && hicon != IntPtr.Zero)
                    {
                        try
                        {
                            // SHIL_JUMBO(256px) 对无高清资源的旧程序常把 32/48px 图标塞在左上角、其余全透明。
                            // 遇到这种“小角标图”跳过 jumbo，继续取 EXTRALARGE/LARGE 的满幅图标。
                            bool rejectTinyCorner = shil == Native.SHIL_JUMBO;
                            var bytes = HIconToPng(hicon, rejectTinyCorner);
                            if (bytes != null)
                            {
                                Log.Info($"icon path={Path.GetFileName(path)} source=imagelist:{shil} bytes={bytes.Length}");
                                return bytes;
                            }
                        }
                        finally
                        {
                            Native.DestroyIcon(hicon);
                        }
                    }
                }
                finally
                {
                    try { Marshal.ReleaseComObject(list); } catch { }
                }
            }
        }

        // 备用：32px 大图标
        var shfi2 = new Native.SHFILEINFO();
        IntPtr res2 = Native.SHGetFileInfo(path, 0, ref shfi2, (uint)Marshal.SizeOf<Native.SHFILEINFO>(), Native.SHGFI_ICON | Native.SHGFI_LARGEICON);
        if (res2 != IntPtr.Zero && shfi2.hIcon != IntPtr.Zero)
        {
            try
            {
                var bytes = HIconToPng(shfi2.hIcon);
                if (bytes != null) Log.Info($"icon path={Path.GetFileName(path)} source=shgetfileinfo32 bytes={bytes.Length}");
                return bytes;
            }
            finally
            {
                Native.DestroyIcon(shfi2.hIcon);
            }
        }

        Log.Warn($"icon extract: no icon for {path}");
        return null;
    }

    private static byte[]? HIconToPng(IntPtr hicon, bool rejectTinyCorner = false)
    {
        using var icon = Icon.FromHandle(hicon);
        int w = icon.Width, h = icon.Height;
        if (w <= 0 || h <= 0) return null;

        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.DrawIcon(icon, new Rectangle(0, 0, w, h));
        }

        if (rejectTinyCorner && IsTinyCornerIcon(bmp)) return null;

        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    /// <summary>检测 SHIL_JUMBO 是否只把小图标画在左上角（其余大面积全透明）。</summary>
    private static bool IsTinyCornerIcon(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        if (w < 96 || h < 96) return false;
        int minX = w, minY = h, maxX = -1, maxY = -1;
        // 步长 2 足够精准且极快（256x256 仅采样 16k 像素）
        for (int y = 0; y < h; y += 2)
        {
            for (int x = 0; x < w; x += 2)
            {
                if (bmp.GetPixel(x, y).A > 16)
                {
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }
            }
        }
        if (maxX < minX || maxY < minY) return true; // 全透明
        int bw = maxX - minX + 1;
        int bh = maxY - minY + 1;
        return bw < w * 0.55 && bh < h * 0.55;
    }
}
