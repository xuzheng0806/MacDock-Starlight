param(
    [string]$Intent = 'status',
    [long]$AfterId = 0
)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class P4Ui {
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder b, int n);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder b, int n);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll", EntryPoint="GetWindowLongPtrW")] public static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int n);
    [DllImport("user32.dll")] public static extern void keybd_event(byte k, byte s, uint f, UIntPtr e);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, UIntPtr e);
    [DllImport("user32.dll")] public static extern int GetWindowRgn(IntPtr h, IntPtr rgn);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
    [DllImport("gdi32.dll")] public static extern int GetRgnBox(IntPtr rgn, out RECT r);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr h);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint p);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X,Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L,T,R,B; }
    public static IntPtr Find(uint pid, string title) {
        IntPtr found=IntPtr.Zero;
        EnumWindows((h,l) => { uint p; GetWindowThreadProcessId(h, out p); if(p==pid) { var b=new StringBuilder(128); GetWindowText(h,b,128); if(b.ToString()==title) found=h; } return true; },IntPtr.Zero);
        return found;
    }
    public static string Describe(IntPtr h) {
        if(h==IntPtr.Zero) return "not found";
        RECT r, c; GetWindowRect(h, out r); GetClientRect(h, out c);
        var b=new StringBuilder(128); GetWindowText(h,b,128); var k=new StringBuilder(128); GetClassName(h,k,128);
        return String.Format("{0} 0x{1:X} {2},{3},{4},{5} client={6}x{7} visible={8} minimized={9} ex=0x{10:X} class={11} title={12}", h.ToInt64(),r.L,r.T,r.R,r.B,c.R,c.B,IsWindowVisible(h),IsIconic(h),GetWindowLongPtr(h,-20).ToInt64(),k,b);
    }
    public static string Rgn(IntPtr h) {
        IntPtr r=CreateRectRgn(0,0,0,0);
        try { int t=GetWindowRgn(h,r); RECT b; GetRgnBox(r,out b); return t+" "+b.L+","+b.T+","+b.R+","+b.B+" "+Math.Max(0,b.R-b.L)+"x"+Math.Max(0,b.B-b.T); } finally { DeleteObject(r); }
    }
    public static string Hit(int x,int y) {
        IntPtr h=WindowFromPoint(new POINT{X=x,Y=y}); uint p; GetWindowThreadProcessId(h,out p); string n=""; try{n=System.Diagnostics.Process.GetProcessById((int)p).ProcessName;}catch{} return n+" "+Describe(h);
    }
    public static void Bring(IntPtr h) {
        if(IsIconic(h)) ShowWindow(h,9);
        keybd_event(0x12,0,0,UIntPtr.Zero); keybd_event(0x12,0,2,UIntPtr.Zero);
        SetForegroundWindow(h);
    }
    public static void Move(int x,int y) { SetCursorPos(x,y); mouse_event(1,1,0,0,UIntPtr.Zero); mouse_event(1,unchecked((uint)-1),unchecked((uint)-1),0,UIntPtr.Zero); }
    public static void Click() { mouse_event(2,0,0,0,UIntPtr.Zero); System.Threading.Thread.Sleep(60); mouse_event(4,0,0,0,UIntPtr.Zero); }
}
'@
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$dock = Get-Process -Name MacDock | Select-Object -First 1
$dh = if($dock) { [P4Ui]::Find([uint32]$dock.Id,'MacDock') } else { [IntPtr]::Zero }
$nh = if($dock) { [P4Ui]::Find([uint32]$dock.Id,'MacDockNotification') } else { [IntPtr]::Zero }
$path = Join-Path $PSScriptRoot 'results\p4-island.only.png'
function Rect {
    if($nh -eq [IntPtr]::Zero) { return 'not found' }
    $r = New-Object 'P4Ui+RECT'; [void][P4Ui]::GetWindowRect($nh,[ref]$r)
    return "$($r.L),$($r.T),$($r.R),$($r.B)"
}
function Capture {
    if($nh -eq [IntPtr]::Zero) { return }
    # Just the owned window, never a desktop screenshot.
    $r = New-Object 'P4Ui+RECT'; [void][P4Ui]::GetWindowRect($nh,[ref]$r)
    $bmp = [System.Drawing.Bitmap]::new($r.R-$r.L,$r.B-$r.T)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try { $g.CopyFromScreen($r.L,$r.T,0,0,$bmp.Size) } finally { $g.Dispose() }
    $bmp.Save($path,[System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
}
if ($Intent -eq 'status') { Write-Output "dock=$([P4Ui]::Describe($dh))"; Write-Output "notify=$([P4Ui]::Describe($nh))"; if($nh -ne [IntPtr]::Zero){Write-Output "region=$([P4Ui]::Rgn($nh))"}; return }
if ($Intent -eq 'menu') { [P4Ui]::Bring($dh); Start-Sleep -Milliseconds 170; [void][P4Ui]::Move(1300,2032); [P4Ui]::mouse_event(8,0,0,0,[UIntPtr]::Zero); [P4Ui]::mouse_event(16,0,0,0,[UIntPtr]::Zero); return }
if ($Intent -eq 'test-click') { [P4Ui]::Bring($dh); Start-Sleep -Milliseconds 170; [void][P4Ui]::Move(1300,2032); [P4Ui]::mouse_event(8,0,0,0,[UIntPtr]::Zero); [P4Ui]::mouse_event(16,0,0,0,[UIntPtr]::Zero); Start-Sleep -Milliseconds 400; [P4Ui]::Move(1540,910); Start-Sleep -Milliseconds 80; [P4Ui]::Click(); Start-Sleep -Milliseconds 100; [P4Ui]::Move(16,900); return }
if ($Intent -eq 'photo') { $r=New-Object 'P4Ui+RECT'; [void][P4Ui]::GetWindowRect($nh,[ref]$r); Write-Output "rect=$(Rect) region=$([P4Ui]::Rgn($nh))"; $bmp=[Drawing.Bitmap]::new(924,340); $g=[Drawing.Graphics]::FromImage($bmp); try{$g.CopyFromScreen(($r.L+$r.R-924)/2,0,0,0,$bmp.Size)} finally{$g.Dispose()}; $bmp.Save($path,[Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose(); Write-Output "photo=$path"; return }
if ($Intent -eq 'move' -or $Intent -eq 'hover' -or $Intent -eq 'click' -or $Intent -eq 'close') {
 $r=New-Object 'P4Ui+RECT'; [void][P4Ui]::GetWindowRect($nh,[ref]$r)
 $x=($r.L+$r.R)/2; $y=$r.T+125
 if($Intent -eq 'move') { $x=[int]$AfterId; $y=500 }
 if($Intent -eq 'close') { $x=$r.R-44; $y=$r.T+56 } elseif($Intent -eq 'click') { $x=$r.L+180; $y=$r.T+125 }
 [void][P4Ui]::Move($x,$y); Start-Sleep -Milliseconds 60
 if($Intent -eq 'click' -or $Intent -eq 'close') { [P4Ui]::Click() }
 Start-Sleep -Milliseconds 110
 return
}
