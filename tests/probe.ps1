# 只读探针：读取 MacDock 窗口区域包围盒，验证 SetWindowRgn 跟随轮廓。
# 用法：powershell -NoProfile -ExecutionPolicy Bypass -File tests\probe.ps1 [-Hwnd 0x...] [-HoverX 1920 -HoverY 2050]
param(
    [string]$Hwnd = '',
    [int]$HoverX = 1920,
    [int]$HoverY = 2056,
    [int]$LeaveX = 60,
    [int]$LeaveY = 60
)
$ErrorActionPreference = 'Stop'
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class MacDockProbe {
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern int GetWindowRgn(IntPtr h, IntPtr rgn);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
    [DllImport("gdi32.dll")] public static extern int GetRgnBox(IntPtr rgn, out RECT r);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr h);
    public struct POINT { public int X, Y; }
    public struct RECT { public int Left, Top, Right, Bottom; }
    public static string Rgn(IntPtr h) {
        IntPtr r = CreateRectRgn(0, 0, 0, 0);
        try {
            int t = GetWindowRgn(h, r);
            if (t == 0) return "none";
            RECT b; GetRgnBox(r, out b);
            return string.Format("type={0} box=({1},{2})-({3},{4}) w={5} h={6}", t, b.Left, b.Top, b.Right, b.Bottom, b.Right - b.Left, b.Bottom - b.Top);
        } finally { DeleteObject(r); }
    }
}
"@
[void][MacDockProbe]::SetThreadDpiAwarenessContext([IntPtr](-4))

function Resolve-Hwnd([string]$arg) {
    if ($arg) { return [IntPtr]([Convert]::ToInt64($arg.Replace('0x',''), 16)) }
    $h = (Get-Process MacDock -ErrorAction SilentlyContinue | Select-Object -First 1).MainWindowHandle
    if (-not $h -or $h -eq 0) {
        # MainWindowHandle 可能为 0（ToolWindow），遍历顶层窗口按标题找
        $found = @()
        Add-Type @"
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class MacDockEnum {
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder sb, int c);
    public static IntPtr Find(uint pid) {
        IntPtr hit = IntPtr.Zero;
        EnumWindows((h, l) => {
            uint p; GetWindowThreadProcessId(h, out p);
            if (p == pid) {
                var sb = new StringBuilder(64); GetWindowTextW(h, sb, 64);
                if (sb.ToString() == "MacDock") { hit = h; return false; }
            }
            return true;
        }, IntPtr.Zero);
        return hit;
    }
}
"@
        $proc = Get-Process MacDock -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($proc) { $h = [MacDockEnum]::Find([uint32]$proc.Id).ToInt64() }
    }
    return [IntPtr]$h
}

$handle = Resolve-Hwnd $Hwnd
if ($handle -eq [IntPtr]::Zero) { Write-Output 'MacDock window not found'; exit 2 }
Write-Output ("HWND 0x{0:X}" -f $handle.ToInt64())

$p = [MacDockProbe+POINT]::new()
[void][MacDockProbe]::GetCursorPos([ref]$p)
Write-Output "cursor before: $($p.X),$($p.Y)"
Write-Output ("rest:  " + [MacDockProbe]::Rgn($handle))
[void][MacDockProbe]::SetCursorPos($HoverX, $HoverY)
Start-Sleep -Milliseconds 900
Write-Output ("hover: " + [MacDockProbe]::Rgn($handle))
[void][MacDockProbe]::SetCursorPos($LeaveX, $LeaveY)
Start-Sleep -Milliseconds 1400
Write-Output ("left:  " + [MacDockProbe]::Rgn($handle))
