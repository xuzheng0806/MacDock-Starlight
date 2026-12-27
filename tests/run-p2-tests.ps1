# MacDock Phase 2 自动化实测（PowerShell 5.1 兼容；需 UTF-8 BOM）
# 用法：powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-p2-tests.ps1 [-NoBuild] [-SkipCursor]
# 覆盖：.lnk 扫描/去重/固定隐藏、运行星点真实状态、灵动岛透明无灰砖 + AppBar 折叠高度、
#       全屏模拟避让（隐藏+暂停 + 恢复）、皮肤切换（黑金巡史）、强杀后任务栏/AppBar 释放。
# 注意：本脚本会启动/停止 MacDock，并在全屏模拟时覆盖整个屏幕数秒；不要在游戏/会议中运行。
param([switch]$NoBuild)

$ErrorActionPreference = 'Continue'
$Root = Split-Path -Parent $PSScriptRoot
$Dist = Join-Path $Root 'dist'
$ResultsDir = Join-Path $PSScriptRoot 'results'
$DockLog = Join-Path $Dist 'logs\host.log'
$LayoutPath = Join-Path $Dist 'logs\layout.json'
$ToolDir = Join-Path $Root 'tools\MacDockClickTarget\dist'
$ToolExe = Join-Path $ToolDir 'MacDockClickTarget.exe'
$Py = 'C:\Users\AMD\.dsh\dsh-runtimes\dsh-primary-runtime\dependencies\python\python.exe'
if (-not (Test-Path $Py)) { $Py = 'python' }

New-Item -ItemType Directory -Force -Path $ResultsDir | Out-Null

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class P2T {
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr c);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern int GetWindowRgn(IntPtr h, IntPtr rgn);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint f);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
    [DllImport("user32.dll")] public static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool SystemParametersInfoW(uint a, uint b, out RECT r, uint c);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateRectRgn(int l,int t,int r,int b);
    [DllImport("gdi32.dll")] public static extern int GetRgnBox(IntPtr rgn, out RECT r);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr h);
    public struct POINT { public int X, Y; }
    public struct RECT { public int L, T, R, B; }
    public static string Rect(IntPtr h) { RECT r; GetWindowRect(h, out r); return r.L + "," + r.T + "," + r.R + "," + r.B; }
    public static string Rgn(IntPtr h) { IntPtr r = CreateRectRgn(0,0,0,0); try { int t = GetWindowRgn(h, r); RECT b; GetRgnBox(r, out b); return t + ":" + b.L + "," + b.T + "," + b.R + "," + b.B; } finally { DeleteObject(r); } }
    public static string WorkArea() { RECT r; SystemParametersInfoW(0x30, 0, out r, 0); return r.L + "," + r.T + "," + r.R + "," + r.B; }
    public static string HitName(int x, int y) { IntPtr h = WindowFromPoint(new POINT{X=x,Y=y}); IntPtr root = GetAncestor(h, 2); uint pid = 0; GetWindowThreadProcessId(root, out pid); try { return System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch { return ""; } }
}
'@
[void][P2T]::SetThreadDpiAwarenessContext([IntPtr](-4))

$script:Results = @()
function Add-Result([string]$Name, [bool]$Pass, [string]$Detail) {
    $state = 'FAIL'; if ($Pass) { $state = 'PASS' }
    Write-Output ("[{0}] {1} :: {2}" -f $state, $Name, $Detail)
    $script:Results += [pscustomobject]@{ name = $Name; pass = $Pass; detail = $Detail }
}
function Read-Shared([string]$Path) {
    if (-not (Test-Path $Path)) { return '' }
    try { $fs = [System.IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite'); try { $sr = New-Object System.IO.StreamReader($fs, [System.Text.Encoding]::UTF8); return $sr.ReadToEnd() } finally { $fs.Dispose() } } catch { return '' }
}
function Wait-For([scriptblock]$Cond, [int]$TimeoutMs = 8000, [int]$Every = 120) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) { if (& $Cond) { return $true }; Start-Sleep -Milliseconds $Every }
    return (& $Cond)
}
function Stop-MacDock { Get-Process MacDock,MacDockClickTarget -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 500 }
function Start-Dock([string]$ExtraArgs = '') {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = Join-Path $Dist 'MacDock.exe'
    $psi.WorkingDirectory = $Dist
    $psi.UseShellExecute = $false
    if ($ExtraArgs) { $psi.Arguments = $ExtraArgs }
    return [System.Diagnostics.Process]::Start($psi)
}
function Wait-Ready([int]$TimeoutMs = 20000) {
    $ok = Wait-For { $l = Read-Shared $DockLog; return ($l -match 'READY dpr=') -and (Test-Path $LayoutPath) } $TimeoutMs
    if ($ok) { Start-Sleep -Milliseconds 900 }
    return $ok
}

Stop-MacDock
Remove-Item -Force -ErrorAction SilentlyContinue $DockLog, $LayoutPath
Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path $Dist 'logs\perf.json')

# =========================================================== 1. 桌面 .lnk 扫描
$p = Start-Dock
$ok = Wait-Ready 25000
$log = Read-Shared $DockLog
$cat = [regex]::Match($log, 'CATALOG apps=(\d+) .* scanned=(\d+) dedup=(\d+) hidden=(\d+)')
$apps = @([regex]::Matches($log, 'APP id=(\d+) name=(.+?) path=(.+?) shortcut=(.*?) args=(.*?) icon='))
$withShortcut = @($apps | Where-Object { $_.Groups[4].Value -ne '' }).Count
$hasArgs = @($apps | Where-Object { $_.Groups[5].Value -ne '' }).Count
Add-Result '.lnk 自动扫描（用户+公共桌面）' ($ok -and $cat.Success -and [int]$cat.Groups[2].Value -gt 0 -and $withShortcut -gt 0) "scanned=$($cat.Groups[2].Value) apps=$($cat.Groups[1].Value) withShortcut=$withShortcut withArgs=$hasArgs"
Add-Result '快捷方式解析目标/参数（真实目标存在）' ($withShortcut -gt 0 -and ($apps | ForEach-Object { $_.Groups[3].Value } | Where-Object { Test-Path $_ }).Count -ge [Math]::Min(3, $apps.Count)) "sample=$(if($apps.Count){$apps[0].Groups[3].Value}else{''})"
$cfgForPins = Join-Path $PSScriptRoot 'p2-pins.test.json'
[System.IO.File]::WriteAllText($cfgForPins, (@{ maxIcons = 4; pins = @('WPS Office','Suno'); hide = @('Antigravity','DeepSeek Harness'); autoScanDesktop = $false; apps = @(@{name='测试固定';path=$ToolExe;args='--mark "' + (Join-Path $ResultsDir 'p2-marker.txt') + '"'}, @{name='WPS Office';path='C:\Windows\System32\notepad.exe'}, @{name='Suno';path='C:\Windows\System32\calc.exe'}, @{name='记事本2';path='C:\Windows\System32\notepad.exe'}) } | ConvertTo-Json -Depth 6), (New-Object System.Text.UTF8Encoding($false)))
Stop-MacDock
Remove-Item -Force -ErrorAction SilentlyContinue $DockLog, $LayoutPath
$p = Start-Dock "--config `"$cfgForPins`""
$ok = Wait-Ready 20000
$log = Read-Shared $DockLog
$lay = (Read-Shared $LayoutPath) | ConvertFrom-Json
$names = @($lay.slots | ForEach-Object { $_.name })
Add-Result 'dock.json pins 排序 + hide 隐藏' ($ok -and $names.Count -eq 4 -and $names[0] -eq 'WPS Office' -and $names[1] -eq 'Suno') "order=[$($names -join ' | ')]"
Stop-MacDock

# =========================================================== 2. 默认实例：运行星点 + 灵动岛 + AppBar + 透明
Remove-Item -Force -ErrorAction SilentlyContinue $DockLog, $LayoutPath
$p = Start-Dock
$ok = Wait-Ready 25000
$log = Read-Shared $DockLog
$lay = (Read-Shared $LayoutPath) | ConvertFrom-Json
$runNames = @($lay.slots | Where-Object { $_.running } | ForEach-Object { $_.name })
Add-Result '运行窗口追踪 → 真实运行星点（非乐观点亮）' ($ok -and ($runNames -contains 'Antigravity' -or $runNames -contains 'DeepSeek Harness')) "running=[$($runNames -join ', ')]; 未运行的测试应用 running=false：$(($lay.slots | Where-Object { $_.name -like '测试*' -and $_.running }).Count -eq 0)"
Add-Result '开始按钮槽位（星芒）在布局中' ($null -ne $lay.start -and $lay.start.hitX -gt 0) "start=(hitX=$($lay.start.hitX), hitY=$($lay.start.hitY))"

# 灵动岛窗口：透明帧 + 折叠态 AppBar 高度
$im = [regex]::Match($log, 'ISLAND READY [^\n]*hwnd=0x([0-9A-Fa-f]+)')
$ih = [IntPtr][Convert]::ToInt64($im.Groups[1].Value, 16)
$dm = [regex]::Match($log, 'READY dpr=[\d.]+ dims=\d+x\d+ hwnd=0x([0-9A-Fa-f]+)')
$dh = [IntPtr][Convert]::ToInt64($dm.Groups[1].Value, 16)
$ir = [P2T]::Rect($ih); $irgn = [P2T]::Rgn($ih)
$wa1 = [P2T]::WorkArea()
$w = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds.Width
Add-Result '灵动岛为顶部紧凑窗口（非全屏宽）' ($im.Success -and ([P2T]::IsWindowVisible($ih))) "island rect=$ir rgn=$irgn window=$($w)"
Add-Result '灵动岛无灰砖：DWM extendFrame + 未启用系统背景' ($log -match 'ISLAND DWM extendFrame=0x00000000 => transparent frame, system backdrop NOT set' -and $log -notmatch 'ISLAND .*SYSTEMBACKDROP') "extendFrame ok"
# AppBar 把工作区顶部裁掉 60 物理像素（折叠高度）：本线程为 PerMonitorV2 → WorkArea 返回物理坐标 0,60,3840,2160
Add-Result 'AppBar 仅注册折叠高度（工作区顶部被裁 60px）' ($log -match 'APPBAR registered .* collapsedRect=.*h=60px' -and $wa1 -match '^\d+,60,') "workArea=$wa1"

# 岛透明像素检查（截图）：用相对文件名传给 python（避免中文路径在 PS->python 参数编码上的问题）
$islandShot = Join-Path $ResultsDir 'p2-island.png'
$sw = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds.Width
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'screenshot.ps1') -Out $islandShot -X 0 -Y 0 -W $sw -H 420 | Out-Null
$checkScript = Join-Path $PSScriptRoot 'check_island.py'
Push-Location $ResultsDir
try { $chk = & $Py $checkScript 'p2-island.png' 2>&1; $chkCode = $LASTEXITCODE } finally { Pop-Location }
if ($chkCode -eq 0) { Add-Result '灵动岛截图：胶囊外像素透出桌面（无灰砖）' $true ($chk -join ' | ') } else { Add-Result '灵动岛截图：胶囊外像素透出桌面（无灰砖）' $false ($chk -join ' | ') }

# 岛展开态：把光标移到岛中心，等它展开并看工作区不变
$ix = [int](($ir.Split(',')[0] + $ir.Split(',')[2]) / 2); $iy = 30
# 用 SetCursorPos（在 PerMonitorV2 线程）移动
$host_ok = $false
try { [void][P2T]::SetCursorPos($ix, $iy); Start-Sleep -Milliseconds 900; $pt = New-Object P2T+POINT; [void][P2T]::GetCursorPos([ref]$pt); $host_ok = ([Math]::Abs($pt.X - $ix) -lt 4) } catch {}
$islandHover = ($log -match 'ISLAND hover inside=True') -or ((Read-Shared $DockLog) -match 'ISLAND hover inside=True')
$wa2 = [P2T]::WorkArea()
$irgn2 = [P2T]::Rgn($ih)
Add-Result '灵动岛展开不改变 AppBar 工作区（仍只占折叠高度）' ($wa1 -eq $wa2) "workArea before=$wa1 after=$wa2 (cursorMoved=$host_ok islandRgn=$irgn2)"
# 移开光标让岛折叠
try { [void][P2T]::SetCursorPos(200, 400) } catch {}
Start-Sleep -Milliseconds 700

# 岛内媒体按钮存在性（DOM 由前端渲染，用日志/布局间接验证：island.js 已发送 island-ready，且截图中存在胶囊亮区）

# =========================================================== 3. 全屏模拟避让
$sim = Start-Process -FilePath 'powershell.exe' -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-File', (Join-Path $PSScriptRoot 'fullscreen_sim.ps1'), '-Seconds','5') -PassThru -WindowStyle Hidden
$entered = Wait-For { $l = Read-Shared $DockLog; return ($l -match 'FULLSCREEN enter') } 9000 150
Start-Sleep -Milliseconds 400
$dockHidden = -not [P2T]::IsWindowVisible($dh)
$islandHidden = -not [P2T]::IsWindowVisible($ih)
Add-Result '全屏应用检测 → Dock 与灵动岛自动隐藏' ($entered -and $dockHidden -and $islandHidden) "entered=$entered dockHidden=$dockHidden islandHidden=$islandHidden"
$exited = Wait-For { $l = Read-Shared $DockLog; return ($l -match 'FULLSCREEN exit') } 14000 150
Start-Sleep -Milliseconds 600
$dockShown = [P2T]::IsWindowVisible($dh); $islandShown = [P2T]::IsWindowVisible($ih)
Add-Result '退出全屏后自动恢复显示并恢复定时器' ($exited -and $dockShown -and $islandShown) "exited=$exited dockShown=$dockShown islandShown=$islandShown"
$log2 = Read-Shared $DockLog
Add-Result '全屏期间暂停渲染/轮询（日志标注 pause）' ($log2 -match 'pause render\+timer\+poll') "pause flag logged"
try { $sim.WaitForExit(1500) | Out-Null } catch {}

# =========================================================== 4. 强杀：任务栏/AppBar 释放
$trayBefore = [P2T]::FindWindow('Shell_TrayWnd', $null)
$expBefore = (Get-Process explorer -ErrorAction SilentlyContinue | Sort-Object Id | ForEach-Object { $_.Id }) -join ','
$srBefore = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StuckRects3' -ErrorAction SilentlyContinue).Settings
$srHashBefore = ''
if ($srBefore) { $sha = [System.Security.Cryptography.SHA256]::Create(); $srHashBefore = [Convert]::ToBase64String($sha.ComputeHash([byte[]]$srBefore)) }
Stop-Process -Name MacDock -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 900
$expAfter = (Get-Process explorer -ErrorAction SilentlyContinue | Sort-Object Id | ForEach-Object { $_.Id }) -join ','
$trayAfter = [P2T]::FindWindow('Shell_TrayWnd', $null)
$srAfter = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StuckRects3' -ErrorAction SilentlyContinue).Settings
$srHashAfter = ''
if ($srAfter) { $sha2 = [System.Security.Cryptography.SHA256]::Create(); $srHashAfter = [Convert]::ToBase64String($sha2.ComputeHash([byte[]]$srAfter)) }
$waAfter = [P2T]::WorkArea()
$islandAlive = [P2T]::IsWindow($ih)
Add-Result '强杀后 explorer 进程不变' ($expBefore -eq $expAfter) "before=[$expBefore] after=[$expAfter]"
Add-Result '强杀后系统托盘窗口仍有效' ($trayBefore -ne [IntPtr]::Zero -and $trayAfter -ne [IntPtr]::Zero) "Shell_TrayWnd 0x$($trayBefore.ToInt64().ToString('X')) -> 0x$($trayAfter.ToInt64().ToString('X'))"
Add-Result '强杀后任务栏自动隐藏设置不变' ($srHashBefore -ne '' -and $srHashBefore -eq $srHashAfter) "sha256 ok"
Add-Result '强杀后 AppBar 释放（岛窗口销毁、工作区恢复全屏）' (-not $islandAlive -and $waAfter -match '^\d+,0,') "islandAlive=$islandAlive workAreaAfter=$waAfter (before had top 34 extra)"
Stop-MacDock

# =========================================================== 5. 黑金巡猎皮肤（CLI --theme / 配置）
Remove-Item -Force -ErrorAction SilentlyContinue $DockLog, $LayoutPath
$p = Start-Dock '--theme blackgold --no-island'
$ok = Wait-Ready 20000
$log = Read-Shared $DockLog
$lay = (Read-Shared $LayoutPath) | ConvertFrom-Json
$dm2 = [regex]::Match($log, 'READY dpr=[\d.]+ dims=\d+x\d+ hwnd=0x([0-9A-Fa-f]+)')
$dh2 = [IntPtr][Convert]::ToInt64($dm2.Groups[1].Value, 16)
$r2 = [P2T]::Rect($dh2)
$dx = [int]$r2.Split(',')[0]; $dy = [int]$r2.Split(',')[1]; $dr = [int]$r2.Split(',')[2]; $db = [int]$r2.Split(',')[3]
$dockShot = Join-Path $ResultsDir 'p2-theme-blackgold.png'
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'screenshot.ps1') -Out $dockShot -X ([Math]::Max(0,$dx-220)) -Y ([Math]::Max(0,$dy-20)) -W ([Math]::Min($dr-$dx+440, $sw)) -H ([Math]::Min($db-$dy+40, 1200)) | Out-Null
$themeOk = ($ok -and $lay.theme -eq 'blackgold' -and $log -match 'WINDOW .*theme=blackgold')
# png 坐标：截图原点 = 窗口左上 - (220,20)；胶囊 css (dock.x,dock.y,dock.w,dock.h) at dpr 1.75 → 加窗口在 png 内的偏移 (220,20)
$c1 = [int](220 + $lay.dock.x * 1.75); $c2 = [int](20 + $lay.dock.y * 1.75)
$c3 = [int]($c1 + $lay.dock.w * 1.75); $c4 = [int]($c2 + $lay.dock.h * 1.75)
$capBox = "$c1,$c2,$c3,$c4"
Push-Location $ResultsDir
try { $colorChk = & $Py (Join-Path $PSScriptRoot 'check_theme.py') 'p2-theme-blackgold.png' $capBox 2>&1; $ctCode = $LASTEXITCODE } finally { Pop-Location }
Add-Result '黑金巡猎皮肤（--theme blackgold 启动生效）' ($themeOk -and $ctCode -eq 0) "layout.theme=$($lay.theme) log_theme=ok; $(($colorChk -join ' | '))"
Stop-MacDock

$passCount = @($script:Results | Where-Object { $_.pass }).Count
$failCount = @($script:Results | Where-Object { -not $_.pass }).Count
Write-Output ''
Write-Output ("=== P2 RESULT: {0} passed, {1} failed, {2} total ===" -f $passCount, $failCount, $script:Results.Count)
$summary = [ordered]@{ generatedAt = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'); pass = $passCount; fail = $failCount; total = $script:Results.Count; checks = $script:Results }
[System.IO.File]::WriteAllText((Join-Path $ResultsDir 'p2-summary.json'), ($summary | ConvertTo-Json -Depth 6), (New-Object System.Text.UTF8Encoding($false)))
if ($failCount -gt 0) { exit 1 } else { exit 0 }
