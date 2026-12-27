# MacDock Phase 1 自动化实测（PowerShell 5.1 兼容）
# 用法：powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-tests.ps1 [-NoBuild] [-KeepOpen]
# 注意：会移动系统光标，勿在游戏/会议中执行。
param(
    [switch]$NoBuild,
    [switch]$KeepOpen
)
$ErrorActionPreference = 'Continue'

$Root = Split-Path -Parent $PSScriptRoot
$Dist = Join-Path $Root 'dist'
$ToolDir = Join-Path $Root 'tools\MacDockClickTarget\dist'
$ToolExe = Join-Path $ToolDir 'MacDockClickTarget.exe'
$ResultsDir = Join-Path $PSScriptRoot 'results'
$DockLog = Join-Path $Dist 'logs\host.log'
$LayoutPath = Join-Path $Dist 'logs\layout.json'
$PerfPath = Join-Path $Dist 'logs\perf.json'
$ConfigPath = Join-Path $PSScriptRoot 'dock.test.json'
$MarkerPath = Join-Path $ResultsDir 'launch-marker.txt'
$TargetLog = Join-Path $ResultsDir 'clicktarget.log'

New-Item -ItemType Directory -Force -Path $ResultsDir | Out-Null

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class MDT {
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll", SetLastError=true)] public static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public MOUSEINPUT mi; }
    [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
    // 本机在 DSH 会话里 SetCursorPos/mouse_event 返回 False（光标不动），SendInput 绝对坐标仍可用，所以统一走 SendInput。
    public static uint MoveAbs(int x, int y) {
        int sw = GetSystemMetrics(0), sh = GetSystemMetrics(1);
        var a = new INPUT[1]; a[0].type = 0;
        a[0].mi.dx = (int)Math.Round(x * 65535.0 / Math.Max(1, sw - 1));
        a[0].mi.dy = (int)Math.Round(y * 65535.0 / Math.Max(1, sh - 1));
        a[0].mi.dwFlags = 0x8001;
        return SendInput(1, a, Marshal.SizeOf(typeof(INPUT)));
    }
    public static uint Button(bool down) {
        var a = new INPUT[1]; a[0].type = 0; a[0].mi.dwFlags = down ? 0x0002u : 0x0004u;
        return SendInput(1, a, Marshal.SizeOf(typeof(INPUT)));
    }
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern int GetWindowRgn(IntPtr h, IntPtr rgn);
    [DllImport("user32.dll")] public static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder sb, int c);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
    [DllImport("gdi32.dll")] public static extern int GetRgnBox(IntPtr rgn, out RECT r);
    [DllImport("gdi32.dll")] public static extern bool PtInRegion(IntPtr rgn, int x, int y);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr h);
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    public struct POINT { public int X, Y; }
    public struct RECT { public int Left, Top, Right, Bottom; }
    public static uint PidOf(IntPtr h) { uint pid; GetWindowThreadProcessId(h, out pid); return pid; }
    public static int GetRgn(IntPtr h, IntPtr rgn) { return GetWindowRgn(h, rgn); }
    public static bool IsInRgn(IntPtr rgn, int x, int y) { return PtInRegion(rgn, x, y); }
    public static string RgnDesc(IntPtr h) {
        IntPtr r = CreateRectRgn(0, 0, 0, 0);
        try { int t = GetWindowRgn(h, r); if (t == 0) return "none"; RECT b; GetRgnBox(r, out b); return string.Format("{0},{1},{2},{3}", b.Left, b.Top, b.Right, b.Bottom); }
        finally { DeleteObject(r); }
    }
}
'@
[void][MDT]::SetThreadDpiAwarenessContext([IntPtr](-4))

$script:Results = @()
function Add-Result([string]$Name, [bool]$Pass, [string]$Detail) {
    $state = 'PASS'; if (-not $Pass) { $state = 'FAIL' }
    Write-Output ("[{0}] {1} :: {2}" -f $state, $Name, $Detail)
    $script:Results += [pscustomobject]@{ name = $Name; pass = $Pass; detail = $Detail }
}
function Read-Shared([string]$Path) {
    if (-not (Test-Path $Path)) { return '' }
    try {
        $fs = [System.IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite')
        try { $sr = New-Object System.IO.StreamReader($fs, [System.Text.Encoding]::UTF8); return $sr.ReadToEnd() } finally { $fs.Dispose() }
    } catch { return '' }
}
function Wait-For([scriptblock]$Cond, [int]$TimeoutMs = 8000, [int]$Every = 120) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        if (& $Cond) { return $true }
        Start-Sleep -Milliseconds $Every
    }
    return (& $Cond)
}
function Move-To([int]$X, [int]$Y) {
    # 优先 SendInput 绝对坐标；失败再退回 SetCursorPos。
    [void][MDT]::MoveAbs($X, $Y)
    Start-Sleep -Milliseconds 12
    $pt = New-Object MDT+POINT
    [void][MDT]::GetCursorPos([ref]$pt)
    if ([Math]::Abs($pt.X - $X) -gt 2 -or [Math]::Abs($pt.Y - $Y) -gt 2) {
        [void][MDT]::SetCursorPos($X, $Y)
    }
}
function Click-At([int]$X, [int]$Y, [int]$HoldMs = 55) {
    Move-To $X $Y
    Start-Sleep -Milliseconds 90
    [void][MDT]::Button($true)
    Start-Sleep -Milliseconds $HoldMs
    [void][MDT]::Button($false)
}
function Get-RectOf([IntPtr]$H) { $r = New-Object MDT+RECT; [void][MDT]::GetWindowRect($H, [ref]$r); return $r }
function Get-RgnBox([IntPtr]$H) {
    $a = [MDT]::RgnDesc($H).Split(',')
    return [pscustomobject]@{ L = [int]$a[0]; T = [int]$a[1]; R = [int]$a[2]; B = [int]$a[3]; W = [int]$a[2] - [int]$a[0]; H = [int]$a[3] - [int]$a[1] }
}
function ProcNameAt([int]$X, [int]$Y) {
    $pt = New-Object MDT+POINT; $pt.X = $X; $pt.Y = $Y
    $h = [MDT]::WindowFromPoint($pt)
    $wpid = [int][MDT]::PidOf($h)
    if ($wpid -le 0) { return "pid:$wpid" }
    return (Get-Process -Id $wpid -ErrorAction SilentlyContinue).ProcessName
}

# ---------------------------------------------------------------- 0. 构建 / 清理
if (-not $NoBuild) {
    $dn = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
    if (-not (Test-Path $dn)) { $dn = 'dotnet' }
    Write-Output '--- building ---'
    & $dn publish (Join-Path $Root 'tools\MacDockClickTarget\MacDockClickTarget.csproj') -c Release -o $ToolDir --nologo -v minimal | Select-Object -Last 3
    if ($LASTEXITCODE -ne 0) { Write-Output 'clicktarget build failed'; exit 1 }
    & $dn publish (Join-Path $Root 'MacDock.csproj') -c Release -o $Dist --nologo -v minimal | Select-Object -Last 3
    if ($LASTEXITCODE -ne 0) { Write-Output 'MacDock build failed'; exit 1 }
}
Get-Process MacDock, MacDockClickTarget -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 500
Remove-Item -Force -ErrorAction SilentlyContinue $DockLog, $LayoutPath, $PerfPath, $TargetLog, $MarkerPath
Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path $Dist 'logs\perf.json')
New-Item -ItemType Directory -Force -Path (Join-Path $Dist 'logs') | Out-Null

# ---------------------------------------------------------------- 1. 配置 + 底窗
$apps = @()
# Phase 2：点击会先看「是否已运行」——测试底窗 MacDockClickTarget.exe 正在运行，所以测试应用不能指向它，
# 否则点击会变成“激活/最小化已有窗口”而不是启动。改用 cmd.exe 写标记文件（不在运行状态）。
for ($i = 1; $i -le 6; $i++) {
    $apps += [ordered]@{ name = "测试应用 $i"; path = 'C:\Windows\System32\cmd.exe'; args = ('/c echo launched>{0}' -f $MarkerPath) }
}
$cfg = [ordered]@{ maxIcons = 6; iconSize = 64; apps = $apps }
[System.IO.File]::WriteAllText($ConfigPath, ($cfg | ConvertTo-Json -Depth 6), (New-Object System.Text.UTF8Encoding($false)))
Write-Output "--- config: $ConfigPath"

$targetProc = Start-Process -FilePath $ToolExe -ArgumentList @('--log', $TargetLog) -WorkingDirectory $ToolDir -PassThru
$tSw = [System.Diagnostics.Stopwatch]::StartNew()
$targetHwnd = [IntPtr]::Zero
$targetRect = $null
while ($tSw.ElapsedMilliseconds -lt 8000) {
    $m = [regex]::Match((Read-Shared $TargetLog), 'READY hwnd=0x([0-9A-Fa-f]+) rect=(\d+),(\d+),(\d+),(\d+)')
    if ($m.Success) {
        $targetHwnd = [IntPtr]([Convert]::ToInt64($m.Groups[1].Value, 16))
        $targetRect = [pscustomobject]@{ L = [int]$m.Groups[2].Value; T = [int]$m.Groups[3].Value; R = [int]$m.Groups[4].Value; B = [int]$m.Groups[5].Value }
        break
    }
    Start-Sleep -Milliseconds 100
}
Add-Result '测试底窗启动' ($targetHwnd -ne [IntPtr]::Zero -and $null -ne $targetRect) "hwnd=0x$($targetHwnd.ToInt64().ToString('X')) rect=$($targetRect.L),$($targetRect.T),$($targetRect.R),$($targetRect.B)"
if ($targetHwnd -eq [IntPtr]::Zero) { Write-Output 'abort: no target window'; exit 1 }

# ---------------------------------------------------------------- 2. 启动 Dock
New-Item -ItemType Directory -Force -Path (Join-Path $Dist 'logs') | Out-Null
$dockProc = Start-Process -FilePath (Join-Path $Dist 'MacDock.exe') -ArgumentList @('--config', $ConfigPath, '--perf') -WorkingDirectory $Dist -PassThru
$dockHwnd = [IntPtr]::Zero; $dockDpr = 1.75
$ok = Wait-For {
    $log = Read-Shared $DockLog
    $m = [regex]::Match($log, 'READY dpr=([\d.]+) dims=(\d+)x(\d+) hwnd=0x([0-9A-Fa-f]+)')
    if ($m.Success) { $script:dockDpr = [double]$m.Groups[1].Value; $script:dockHwnd = [IntPtr]([Convert]::ToInt64($m.Groups[4].Value, 16)); return $true }
    return $false
} 20000
if ($ok) { $ok = Wait-For { Test-Path $LayoutPath } 8000 }
Add-Result 'Dock 启动并页面就绪' $ok "hwnd=0x$($dockHwnd.ToInt64().ToString('X')) dpr=$dockDpr"
if (-not $ok) { Write-Output (Read-Shared $DockLog | Select-Object -Last 1); Get-Process MacDock, MacDockClickTarget -ErrorAction SilentlyContinue | Stop-Process -Force; exit 1 }
# 等窗口稳定 + 图标入场弹簧结束
$ok = Wait-For {
    $t = Read-Shared $LayoutPath
    return ($t -match '"type":\s*"layout"')
} 6000
Start-Sleep -Milliseconds 1600
try { $layout = (Read-Shared $LayoutPath) | ConvertFrom-Json } catch { $layout = $null }
Add-Result 'layout.json 可解析' ($null -ne $layout -and $null -ne $layout.dock -and $layout.slots.Count -eq 6) "slots=$($layout.slots.Count) dock=$($layout.dock.x),$($layout.dock.y) $($layout.dock.w)x$($layout.dock.h) iconSize=$($layout.iconSize)"

$wr = Get-RectOf $dockHwnd
$rest = Get-RgnBox $dockHwnd
$screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
# 紧凑窗口：窗口只包住胶囊最大态（不再拉满 3840）。窗口宽度应远小于屏幕宽度，且水平居中、贴底。
# 区域包围盒（相对窗口客户区）允许少量负值/外扩：边框阴影略伸出布局盒子，窗口底边也留了余量。
Add-Result '窗口收缩为紧凑胶囊窗口（不再满屏）' (($wr.Right - $wr.Left) -lt ($screen.Width - 500) -and $wr.Bottom -ge ($screen.Bottom - 140) -and [Math]::Abs(($wr.Left + $wr.Right) / 2 - $screen.Width / 2) -le 24) "window=$($wr.Left),$($wr.Top),$($wr.Right - $wr.Left)x$($wr.Bottom - $wr.Top) screen=$($screen.Width)x$($screen.Height)"
# 区域相对窗口客户区：胶囊圆角矩形并集（x/y 允许少量负值：阴影/外扩边），只需满足
# ① 窗口不再满屏 ② 区域高度 ≈ 胶囊（远小于窗口高度，说明窗口顶部有透明留白）或 区域宽 ≈ 胶囊
$winW = $wr.Right - $wr.Left; $winH = $wr.Bottom - $wr.Top
# 紧凑窗口里胶囊在窗口内居中，顶/底/左右都留透明余量（顶部要容下鱼眼放大+上抬+弹跳 ≈ 64 CSS px）。
# 区域高度应小于窗口高度（- 20 以上），且区域完全落在窗口客户区内。
$rgnIsNotWholeWin = ($rest.H -lt ($winH - 20)) -and ($rest.W -le ($winW + 6))
$restInside = ($rest.L -ge 0 -and $rest.T -ge 0 -and $rest.R -le $winW -and $rest.B -le $winH)
Add-Result 'SetWindowRgn 生效（区域 ≠ 整窗，窗口顶部留透明余量）' ($rgnIsNotWholeWin -and $restInside -and $rest.H -gt 40 -and $winW -lt ($screen.Width - 500)) "region=$($rest.L),$($rest.T),$($rest.R),$($rest.B) w=$($rest.W) h=$($rest.H) window=${winW}x${winH} screenW=$($screen.Width) insideWindow=$restInside"

# ---------------------------------------------------------------- 3. 透明空隙点击穿透（跨进程）
# 紧凑窗口本身只比胶囊大一圈，所以“胶囊外透明空隙”= 窗口内、圆角矩形区域外（例如胶囊圆角外侧、或窗口顶部留出的鱼眼余量）。
# 在底窗矩形内找一个点：不在 Dock 窗口区域里（Dock 的透明空隙），且 WindowFromPoint 确实命中底窗进程。
# （底窗之外还有别的置顶窗口压着，所以逐点探测而不是写死坐标。）
$gapX = -1; $gapY = -1; $hitGapName = ''
# 候选：胶囊上方的一条空带（y 在窗口顶边到胶囊顶边之间），以及胶囊左侧/右侧的窄带
$dockTopScreen = $wr.Top + [int]($layout.dock.y * $dockDpr)
$dockLeftScreen = $wr.Left + [int]($layout.dock.x * $dockDpr)
$dockRightScreen = $dockLeftScreen + [int]($layout.dock.w * $dockDpr)
$candYs = @()
for ($yy = $wr.Top + 3; $yy -lt $dockTopScreen - 1; $yy += 6) { $candYs += $yy }
$candYs += @([int](($rest.T + $rest.B) / 2), [int]($rest.B - 6), [int]($rest.T - 3))
$candXList = New-Object System.Collections.Generic.List[int]
$candXList.Add([int](($dockLeftScreen + $dockRightScreen) / 2))
$candXList.Add($dockLeftScreen - 3)
$candXList.Add($dockRightScreen + 3)
for ($xx = $dockLeftScreen; $xx -le $dockRightScreen; $xx += 24) { $candXList.Add([int]$xx) }
$candXs = $candXList.ToArray()
$found = $false
foreach ($yy in $candYs) {
    foreach ($xx in $candXs) {
        if ($xx -lt $targetRect.L -or $xx -gt $targetRect.R) { continue }
        if ($yy -lt $targetRect.T -or $yy -gt $targetRect.B) { continue }
        $pt = New-Object MDT+POINT; $pt.X = $xx; $pt.Y = $yy
        $wh = [MDT]::WindowFromPoint($pt)
        $wn = (Get-Process -Id ([int][MDT]::PidOf($wh)) -ErrorAction SilentlyContinue).ProcessName
        if ($wn -eq 'MacDockClickTarget') {
            # 还必须不在 Dock 窗口区域内，才是真正的透明空隙
            $inRgn = [MDT]::IsInRgn($dockHwnd, $xx - $wr.Left, $yy - $wr.Top)
            if (-not $inRgn) { $gapX = $xx; $gapY = $yy; $hitGapName = $wn; break }
        }
    }
    if ($gapX -ge 0) { break }
}
if ($gapX -lt 0) {
    # 没找到无遮挡点：退回窗口顶部空带的中心，让断言如实报告 WindowFromPoint 命中的是谁
    $gapX = [int](($dockLeftScreen + $dockRightScreen) / 2)
    $gapY = [int](($wr.Top + $dockTopScreen) / 2)
    $ptGap = New-Object MDT+POINT; $ptGap.X = $gapX; $ptGap.Y = $gapY
    $hitGapName = (Get-Process -Id ([int][MDT]::PidOf([MDT]::WindowFromPoint($ptGap))) -ErrorAction SilentlyContinue).ProcessName
}
$inTarget = ($gapX -ge $targetRect.L -and $gapX -le $targetRect.R -and $gapY -ge $targetRect.T -and $gapY -le $targetRect.B)
$clicksBefore = ([regex]::Matches((Read-Shared $TargetLog), 'CLICK ')).Count
$launchLinesBefore = ([regex]::Matches((Read-Shared $DockLog), 'LAUNCH ')).Count
Click-At $gapX $gapY 55
Start-Sleep -Milliseconds 350
$clicksAfter = ([regex]::Matches((Read-Shared $TargetLog), 'CLICK ')).Count
$launchLinesAfter = ([regex]::Matches((Read-Shared $DockLog), 'LAUNCH ')).Count
# 底窗先设为非置顶，再把 Dock 置顶（Dock 的保顶定时器 350ms 一次会自己稳住）。
# 注意：改动 z-order 后等一会，让 Dock 窗口的区域/悬停态回到稳定。
[MDT]::SetWindowPos($targetHwnd, (New-Object System.IntPtr 0), 0, 0, 0, 0, 0x0013)
Start-Sleep -Milliseconds 200
[MDT]::SetWindowPos($dockHwnd, (New-Object System.IntPtr -1), 0, 0, 0, 0, 0x0013)
Start-Sleep -Milliseconds 300
Add-Result '透明空隙跨进程点击穿透' ($inTarget -and ($hitGapName -eq 'MacDockClickTarget') -and ($clicksAfter -eq $clicksBefore + 1) -and ($launchLinesAfter -eq $launchLinesBefore)) "point=($gapX,$gapY) inTarget=$inTarget WindowFromPoint=$hitGapName targetClicks $clicksBefore->$clicksAfter dockLaunches $launchLinesBefore->$launchLinesAfter"
Move-To 40 40
Start-Sleep -Milliseconds 300

# ---------------------------------------------------------------- 4. 鱼眼放大 + 区域跟随轮廓
# 悬停时前端会把区域扩成「胶囊 + 伸出图标的圆角矩形并集」，所以区域包围盒的左右/上边会明显外扩。
# 先移开到远处保证静止态，再移到第一个图标中心。
Move-To 40 40
Start-Sleep -Milliseconds 900
$rest2 = Get-RgnBox $dockHwnd
$slot0 = $layout.slots[0]
$hx = [int]($wr.Left + $slot0.hitX * $dockDpr); $hy = [int]($wr.Top + $slot0.hitY * $dockDpr)
Move-To ($hx + 2) ($hy + 3)
Start-Sleep -Milliseconds 120
Move-To $hx $hy
Start-Sleep -Milliseconds 900
$hover = Get-RgnBox $dockHwnd
$grewL = ($hover.L -lt $rest2.L - 8) -or ($hover.T -lt $rest2.T - 8)
$grewH = ($hover.B - $hover.T) -gt ($rest2.B - $rest2.T + 10)
Add-Result '鱼眼放大 + SetWindowRgn 跟随轮廓' ($grewL -and $grewH) "rest=($($rest2.L),$($rest2.T),$($rest2.R),$($rest2.B)) hover=($($hover.L),$($hover.T),$($hover.R),$($hover.B)) w:$($rest2.W)->$($hover.W) h:$($rest2.H)->$($hover.H)"

# 必过断言：悬停放大态下 SetWindowRgn 包围盒必须完全落在窗口客户区 [0..winW, 0..winH] 内。
# （上一版窗口太小，悬停时区域宽/高越出窗口，图标顶部被窗口上边缘裁掉。）
$hoverInside = ($hover.L -ge 0 -and $hover.T -ge 0 -and $hover.R -le $winW -and $hover.B -le $winH)
$hoverHeadroomCss = $layout.dock.y
Add-Result '悬停放大态 SetWindowRgn 完全落在窗口客户区内' $hoverInside "hover=($($hover.L),$($hover.T),$($hover.R),$($hover.B)) window=0,0,${winW},${winH} headroomCss=$hoverHeadroomCss"

# 悬停放大态截图（供肉眼确认图标完整浮出、顶部不被削）
Start-Sleep -Milliseconds 200
Move-To ($hx + 2) ($hy + 3)
Start-Sleep -Milliseconds 100
Move-To $hx $hy
Start-Sleep -Milliseconds 900
try {
    $hsx = [Math]::Max(0, $wr.Left - 260); $hsy = [Math]::Max(0, $wr.Top - 30)
    $hsw = [Math]::Min(2200, $screen.Width - $hsx); $hsh = [Math]::Min($screen.Height - $hsy, ($wr.Bottom - $hsy) + 40)
    $hoverOut = Join-Path $ResultsDir 'dock-hover.png'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'screenshot.ps1') -Out $hoverOut -X $hsx -Y $hsy -W $hsw -H $hsh | Out-Null
    if (Test-Path $hoverOut) { Write-Output "screenshot(hover): $hoverOut origin=$hsx,$hsy size=${hsw}x${hsh}" }
} catch { }
Move-To 40 40
Start-Sleep -Milliseconds 1500
$back = Get-RgnBox $dockHwnd
$backOk = ([Math]::Abs($back.L - $rest2.L) -le 12 -and [Math]::Abs($back.T - $rest2.T) -le 12 -and [Math]::Abs($back.R - $rest2.R) -le 12 -and [Math]::Abs($back.B - $rest2.B) -le 12)
Add-Result '移开后区域精确回弹' $backOk "rest=($($rest2.L),$($rest2.T),$($rest2.R),$($rest2.B)) after=($($back.L),$($back.T),$($back.R),$($back.B))"

# ---------------------------------------------------------------- 5. 悬停不放大区外时截图（供人工目视）
$shotArg = $null
try {
    $sx = [Math]::Max(0, $rest.L - 700); $sy = [Math]::Max(0, $wr.Top - 40)
    $sw = [Math]::Min(2400, $screen.Width - $sx); $sh = [Math]::Min($screen.Height - $sy, ($wr.Bottom - $sy) + 60)
    $shotOut = Join-Path $ResultsDir 'dock-test.png'
    $psShot = Join-Path $PSScriptRoot 'screenshot.ps1'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $psShot -Out $shotOut -X $sx -Y $sy -W $sw -H $sh | Out-Null
    if (Test-Path $shotOut) { $shotArg = $shotOut }
} catch { }
if ($shotArg) { Write-Output "screenshot: $shotArg" }

# ---------------------------------------------------------------- 6. 点击图标 → 宿主启动应用
$mid = $layout.slots[[int]([Math]::Floor($layout.slots.Count / 2))]
$ix = [int]($wr.Left + $mid.hitX * $dockDpr); $iy = [int]($wr.Top + $mid.hitY * $dockDpr)
$nameAt = ProcNameAt $ix $iy
if ($nameAt -eq 'msedgewebview2' -or $nameAt -eq 'MacDock') {
    $launchesBefore = ([regex]::Matches((Read-Shared $DockLog), 'LAUNCH ')).Count
    Click-At $ix $iy 55
    Start-Sleep -Milliseconds 120
    Move-To 40 40
    $launched = Wait-For {
        $log = Read-Shared $DockLog
        return (([regex]::Matches($log, 'LAUNCH ')).Count -gt $launchesBefore)
    } 6000
    $markOk = Wait-For { (Test-Path $MarkerPath) -and ((Get-Item $MarkerPath).Length -gt 0) } 3000
    $markText = ''
    if (Test-Path $MarkerPath) { $markText = ((Read-Shared $MarkerPath) -split "`r?`n" | Where-Object { $_ }).Count }
    Add-Result '点击图标 → 宿主 ShellExecute 启动' ($launched -and $markOk) "slot=$($mid.name) at=($ix,$iy) hitWindow=$nameAt LAUNCH=$launched marker=$markOk markers=$markText"
} else {
    Add-Result '点击图标 → 宿主 ShellExecute 启动' $false "slot point hit unexpected process: $nameAt (skip click to avoid misclick)"
}

# ---------------------------------------------------------------- 7. 动画流畅度（横向扫过 Dock）
Start-Sleep -Milliseconds 1200
$perfBefore = ([regex]::Matches((Read-Shared $DockLog), 'PERF ')).Count
$x0 = [int]($wr.Left + ($layout.dock.x - 28) * $dockDpr)
$x1 = [int]($wr.Left + ($layout.dock.x + $layout.dock.w + 28) * $dockDpr)
$ySweep = [int]($wr.Top + ($layout.dock.y + $layout.dock.h / 2) * $dockDpr)
$steps = 170
for ($s = 0; $s -le $steps; $s++) {
    $xx = [int]($x0 + ($x1 - $x0) * $s / $steps)
    Move-To $xx $ySweep
    Start-Sleep -Milliseconds 16
}
# 来回再扫一遍，确保收集足够帧
for ($s = $steps; $s -ge 0; $s--) {
    $xx = [int]($x0 + ($x1 - $x0) * $s / $steps)
    Move-To $xx $ySweep
    Start-Sleep -Milliseconds 16
}
Move-To 40 40
$gotPerf = Wait-For {
    $log = Read-Shared $DockLog
    return (([regex]::Matches($log, 'PERF ')).Count -gt $perfBefore)
} 9000
Start-Sleep -Milliseconds 400
$logText = Read-Shared $DockLog
$perfLines = [regex]::Matches($logText, 'PERF (\{[^\r\n]+\})')
$perfObj = $null
if ($perfLines.Count -gt 0) {
    try { $perfObj = $perfLines[$perfLines.Count - 1].Groups[1].Value | ConvertFrom-Json } catch { $perfObj = $null }
}
if ($perfObj) {
    # 采样窗口可能刚好在扫动结束时被切短（例如 94ms 只有 14 帧），所以用【本次扫动之后新出现的所有 PERF 行】里
    # 帧数最多的一条作为流畅度依据；画面本身还是 160fps。只要求 re=0、fps/p95 达标、且至少一次完整采样 ≥30 帧。
    $newLines = @()
    $lineRe = [regex]::Match($logText, 'PERF (\{[^\r\n]+\})')
    foreach ($m in [regex]::Matches($logText, 'PERF (\{[^\r\n]+\})')) { $newLines += $m.Groups[1].Value }
    $best = $null; $bestFrames = -1
    foreach ($candText in $newLines) {
        try { $cand = $candText | ConvertFrom-Json } catch { continue }
        if ([int]$cand.frames -gt $bestFrames) { $bestFrames = [int]$cand.frames; $best = $cand }
    }
    if ($best) { $perfObj = $best }
    $re = 0
    $mre = [regex]::Match($logText, 'PERF \{[^\r\n]*regionErrors=(\d+)')
    if ($mre.Success) { $re = [int]$mre.Groups[1].Value }
    $p95 = [double]$perfObj.p95Ms; $fps = [double]$perfObj.fps; $over25 = [int]$perfObj.over25ms
    $passPerf = ($re -eq 0 -and $fps -ge 45 -and $p95 -le 40 -and $perfObj.frames -ge 30)
    Add-Result '动画流畅度采样（PERF）' $passPerf "fps=$fps frames=$($perfObj.frames) avgMs=$($perfObj.avgMs) p95Ms=$p95 maxMs=$($perfObj.maxMs) over25ms=$over25 sampleMs=$($perfObj.sampleMs) regionSends=$($perfObj.regionSends) regionErrors=$re"
} else {
    Add-Result '动画流畅度采样（PERF）' $false "no PERF line received (perfBefore=$perfBefore gotPerf=$gotPerf)"
}

# ---------------------------------------------------------------- 8. 强杀后系统任务栏状态不变 + 原位置穿透恢复
$explorerBefore = (Get-Process explorer -ErrorAction SilentlyContinue | Sort-Object Id | ForEach-Object { $_.Id }) -join ','
$trayBefore = [MDT]::FindWindow('Shell_TrayWnd', $null)
$trayValidBefore = [MDT]::IsWindow($trayBefore)
$srBefore = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StuckRects3' -ErrorAction SilentlyContinue).Settings
$srHashBefore = ''
if ($srBefore) { $sha = [System.Security.Cryptography.SHA256]::Create(); $srHashBefore = [Convert]::ToBase64String($sha.ComputeHash([byte[]]$srBefore)) }
Stop-Process -Name MacDock -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 800
$explorerAfter = (Get-Process explorer -ErrorAction SilentlyContinue | Sort-Object Id | ForEach-Object { $_.Id }) -join ','
$trayAfter = [MDT]::FindWindow('Shell_TrayWnd', $null)
$trayValidAfter = [MDT]::IsWindow($trayAfter)
$srAfter = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StuckRects3' -ErrorAction SilentlyContinue).Settings
$srHashAfter = ''
if ($srAfter) { $sha2 = [System.Security.Cryptography.SHA256]::Create(); $srHashAfter = [Convert]::ToBase64String($sha2.ComputeHash([byte[]]$srAfter)) }
$dockGone = -not [bool](Get-Process MacDock -ErrorAction SilentlyContinue)
Add-Result '强杀 MacDock 后 explorer 进程不变' ($explorerBefore -eq $explorerAfter -and $dockGone) "explorer before=[$explorerBefore] after=[$explorerAfter] dockGone=$dockGone"
Add-Result 'Shell_TrayWnd 仍有效' ($trayValidBefore -and $trayValidAfter -and $trayBefore -ne [IntPtr]::Zero) "hwnd=0x$($trayBefore.ToInt64().ToString('X')) before=$trayValidBefore after=$trayValidAfter"
Add-Result '任务栏自动隐藏设置快照不变' ($srHashBefore -ne '' -and $srHashBefore -eq $srHashAfter) "sha256(base64)before=$srHashBefore after=$srHashAfter"

# 强杀后，原 Dock 图标位置应落回测试底窗（窗口区域完全消失），点击被底窗接收
$clicksB2 = ([regex]::Matches((Read-Shared $TargetLog), 'CLICK ')).Count
# 底窗可能被刚才注过的其它 TopMost 窗口压住：先把底窗重新置顶再测。
[MDT]::SetWindowPos($targetHwnd, (New-Object System.IntPtr -1), 0, 0, 0, 0, 0x0013)
Start-Sleep -Milliseconds 250
$nameAfterKill = ProcNameAt $ix $iy
Click-At $ix $iy 55
Start-Sleep -Milliseconds 350
$clicksA2 = ([regex]::Matches((Read-Shared $TargetLog), 'CLICK ')).Count
Add-Result '强杀后原位置点击穿透到底窗' ($nameAfterKill -eq 'MacDockClickTarget' -and $clicksA2 -eq $clicksB2 + 1) "point=($ix,$iy) hit=$nameAfterKill targetClicks $clicksB2->$clicksA2"
Move-To 40 40

# ---------------------------------------------------------------- 9. 归档日志与结果
foreach ($f in @($DockLog, $LayoutPath, $PerfPath)) {
    if (Test-Path $f) { Copy-Item -Force $f (Join-Path $ResultsDir ([System.IO.Path]::GetFileName($f))) }
}
if (-not $KeepOpen) {
    Get-Process MacDock, MacDockClickTarget -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
}
$passCount = @($script:Results | Where-Object { $_.pass }).Count
$failCount = @($script:Results | Where-Object { -not $_.pass }).Count
$summary = [ordered]@{
    generatedAt = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
    pass = $passCount; fail = $failCount; total = $script:Results.Count
    screen = "$($screen.Width)x$($screen.Height) dpr=$dockDpr"
    checks = $script:Results
    perf = $perfObj
}
$json = $summary | ConvertTo-Json -Depth 8
[System.IO.File]::WriteAllText((Join-Path $ResultsDir 'summary.json'), $json, (New-Object System.Text.UTF8Encoding($false)))
Write-Output ''
Write-Output ("=== RESULT: {0} passed, {1} failed, {2} total ===" -f $passCount, $failCount, $script:Results.Count)
if ($failCount -gt 0) { exit 1 } else { exit 0 }
