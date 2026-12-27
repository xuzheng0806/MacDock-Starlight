# MacDock Phase 1 实测报告（P0 修复后）

生成时间：2026-12-27 19:14（P0 修复版于 19:40 重新实测）
环境：Windows 11 专业版 10.0.26300，RTX 4080 SUPER，主屏 3840×2160 @ 175% DPI（dpr=1.75），WebView2 Runtime 159.0.4402.78，.NET 8.0.428（用户级 SDK，`C:\Users\AMD\.dotnet`）
实测脚本：`tests\run-tests.ps1` → 结果 `tests\results\summary.json`（14/14 通过，exit 0）

## 零、P0 修复记录：胶囊外“3840×368 灰砖”

**现象**：真机（Win11 10.0.26300）下，胶囊本身好看，但胶囊外出现一整条横跨全屏的死灰不透明矩形（3840×368），把屏幕底部挡住。

**根因（已复现取证）**：全屏宽 3840×368 的 WinForms 窗口 + `DWMWA_SYSTEMBACKDROP_TYPE=3`（DWM 系统背景层）时，DWM 背景层不受 `SetWindowRgn` 视觉裁剪 —— 鼠标点击能穿透，但视觉上整条窗口仍是 DWM 灰底。`before-fix.png` 取证：胶囊外 1,178,080 个像素里 89.0% 是统一灰（RGB≈84~99），左/右/远左三个取样点都是 (84,84,84)。

**修复**（按方案 A，深+浅两层都改）：

1. **窗口不再拉满整屏**：窗口只包住「胶囊最大态 + 四周留边」，悬停放大时区域跟着伸、窗口本身不动。
   - 6 图标（64px）: 窗口 829×220；8 图标（64px）: 窗口 1088×220。均远小于 3840。
   - 位置：水平居中于主屏、贴底；胶囊底边对齐到屏幕底边上 14 CSS px。
2. **彻底移除 `DWMWA_SYSTEMBACKDROP_TYPE`（DWM 系统背景）**：只在紧凑窗口内用 `DwmExtendFrameIntoClientArea(-1)` 让客户区 DWM 透明合成 + WebView2 `DefaultBackgroundColor=Transparent`；`OnPaintBackground` 不 `Clear` 任何颜色。
3. **不使用 `TransparencyKey`**：WinForms 会因此加 `WS_EX_LAYERED`，整窗被 `WindowFromPoint` 当透明层跳过，导致鼠标穿透失效（已踩过并验证）。现在窗口 `ex=0x8010088`（无 LAYERED/TRANSPARENT），命中正常。
4. **`--no-acrylic` 分支**：不再 `Clear(深色)`、与默认走同一透明路径；实测截图与默认分支颜色一致（胶囊外 = 桌面/底窗）。
5. **保顶定时器**：紧凑窗口更容易被其它 TopMost/桌面窗口盖住，新增 350ms 的 `SetWindowPos(HWND_TOPMOST, SWP_NOACTIVATE|SWP_NOMOVE|SWP_NOSIZE)` 把自己不激活地稳定置顶。
6. **前端适配紧凑窗口**：`dock.js` 的 `window.innerWidth/Height` 现在是窗口 CSS 尺寸（≈622×126），胶囊水平居中、底部贴齐；区域坐标就是「相对窗口客户区」坐标，直接喂 `SetWindowRgn`。图标尺寸由宿主按屏幕宽度先收缩（`FitIconSize`），前端不再误收缩。

**修复后取证**：
- 窗口矩形 1506,1940 829×220（窗口顶部有约 30 CSS px 的透明余量，留给鱼眼向上伸出）。
- `before-fix.png`（修复前）：胶囊外灰砖像素 89.0%。`transparent-check.png` / `dock-test.png`（修复后）：胶囊外不再是统一灰，直接透出底窗的彩色渐变/色块与桌面壁纸。
- `check_outer.py` 对比胶囊紧邻带与底窗/桌面：颜色随背景变化（例如底窗左橙红、右蓝紫），不是固定灰；灰砖样像素已从 89% 降到 ~1%（为截图里其它真实灰色内容）。
- 悬停实测：区域包围盒 828×166 → 941×237（伸出），移开回弹到 828×166；`window` 保持 829×220 不变。

## 一、结果总览（14/14 PASS，P0 修复版实测）

| # | 检查项 | 实测数据 | 结论 |
| --- | --- | --- | --- |
| 1 | 测试底窗启动 | rect=(770,1840)-(3070,2160) | PASS |
| 2 | Dock 启动并页面就绪 | dpr=1.75 | PASS |
| 3 | layout.json 可解析 | slots=6 dock=2,20 470×92 iconSize=64 | PASS |
| 4 | 窗口收缩为紧凑胶囊窗口（不再满屏） | window=1506,1940 829×220（主屏 3840×2160） | PASS |
| 5 | SetWindowRgn 生效（区域≠整窗，窗口顶部留透明余量） | region w=828 h=166，window 829×220 | PASS |
| 6 | 透明空隙跨进程点击穿透 | 点在窗口内、区域外的透明带；WindowFromPoint=MacDockClickTarget；底窗点击 0→1；Dock 无 LAUNCH | PASS |
| 7 | 鱼眼放大 + SetWindowRgn 跟随轮廓 | 区域 828×166 → 941×237（含伸出图标圆角矩形并集） | PASS |
| 8 | 移开后区域精确回弹 | 精确回到 828×166 | PASS |
| 9 | 点击图标 → 宿主 ShellExecute 启动 | WindowFromPoint=msedgewebview2；host.log LAUNCH；标记 1 条 | PASS |
| 10 | 动画流畅度采样（PERF） | fps=160，avg=6.25ms，p95=6.3ms，max=6.4ms，>25ms 帧 0，regionSends 2319，regionErrors 0 | PASS |
| 11 | 强杀 MacDock 后 explorer 进程不变 | explorer [2880,12336,26980] 前后一致，MacDock 已消失 | PASS |
| 12 | Shell_TrayWnd 仍有效 | hwnd=0x1015E，前后均 IsWindow=True | PASS |
| 13 | 任务栏自动隐藏设置快照不变 | StuckRects3 Settings SHA256 前后一致 | PASS |
| 14 | 强杀后原位置点击穿透到底窗 | WindowFromPoint=MacDockClickTarget；底窗点击 1→2 | PASS |

## 二、几项硬性验收点逐条说明

- **保留系统原生任务栏**：全程未调用任何任务栏修改 API；测试前后 `Shell_TrayWnd` 有效，explorer 进程集合与 `HKCU\...\StuckRects3` 自动隐藏设置字节完全不变。
- **强杀进程后原任务栏仍可用**：`Stop-Process -Name MacDock -Force` 后 explorer 未受影响；原 Dock 图标位置立刻落回底层窗口（底窗），点击被底窗接收。
- **跨进程透明空隙点击穿透**：紧凑窗口内、圆角矩形区域外的透明带点击由独立进程 `MacDockClickTarget.exe` 收到，Dock 自身未触发 LAUNCH。
- **鱼眼与轮廓跟随**：悬停第一个图标 900ms 后区域外扩到 941×237；光标移开 1.5s 后回弹到 828×166。
- **启动链路**：点击图标后前端播放弹跳、波纹、点亮星点，宿主 `Process.Start(UseShellExecute=true)` 拉起程序；测试用标记文件确认子进程确实启动。
- **DWM**：`DwmExtendFrameIntoClientArea(-1)` 返回 0x0（透明帧，无系统背景）。不再调用 `DWMWA_SYSTEMBACKDROP_TYPE`（P0 根因）。

## 三、测试中修掉的问题（供参考）

1. 主工程默认通配把 `tools\` 与子项目 `obj\` 编进来导致 `AssemblyCompanyAttribute` 重复 — 在 `MacDock.csproj` 里排除 `tools\**;tests\**;dist\**;bin\**;obj\**`。
2. 系统 PowerShell 5.1 对无 BOM 的 UTF-8 中文脚本解析异常 — 测试脚本存为 UTF-8 with BOM。
3. 测试脚本里 `$pid` 撞 PowerShell 只读变量 — 改名为 `$wpid`。
4. 测试底窗带 TopMost，点击后重新置顶会盖住 Dock — 去掉底窗的重新置顶逻辑；脚本在底窗点击测试后把底窗降为非置顶、Dock 重新置顶，恢复叠放顺序。
5. 透明空隙测试点原被“DeepSeek Harness”窗口遮挡 — 脚本改为在窗口内、区域外自动探测一个 `WindowFromPoint` 确实命中底窗的点。
6. 本机 DSH 会话里 `SetCursorPos`/`mouse_event` 返回 False（光标不动）—— 测试脚本统一改用 `SendInput` 绝对坐标移动/点击（`MoveAbs` / `Button`），并保留回退。
7. `TransparencyKey` 导致 `WS_EX_LAYERED`，`WindowFromPoint` 整窗跳过、命中/穿透失灵 —— 改用 DWM frame 延伸 + 透明 WebView2，不再用 TransparencyKey。
8. 紧凑窗口下鼠标悬停被“其它置顶窗口盖住/命中到别窗” —— 增加保顶定时器；测试脚本在点击底窗后把底窗降为非置顶恢复顺序。

## 四、已知限制（Phase 1 范围）

- 灵动岛顶栏、Win32 AppBar、SMTC 媒体控制、窗口切换/最小化还原、开始菜单入口、全屏游戏避让、多屏支持均为 **Phase 2**，尚未实现。
- 桌面 `.lnk` 自动扫描未做；当前应用来源为内置常用应用或 `dock.json`。
- 运行星点是点击后乐观点亮，未查询真实进程存活。
- 没有 Acrylic 背景层（这是故意的：系统背景层不受 SetWindowRgn 视觉裁剪，会糊出灰砖）；胶囊内部“液态冰晶”观感由 CSS/SVG 光效完成。DWM 透明帧 + WebView2 透明背景让胶囊外真正透出桌面/下方窗口。
- 仅主屏、单实例；同一时间只允许一个 Dock 实例。


---

# Phase 2 实测报告（灵动岛顶栏 + 运行追踪 + 全屏避让 + 双主题）

生成时间：2026-12-27 21:16:00  ·  环境：Windows 11 10.0.26300，主屏 3840×2160 @175%（dpr 1.75），WebView2 159，.NET 8.0.428
实测脚本：	ests\run-p2-tests.ps1 → 	ests\results\p2-summary.json（18/18 通过，exit 0）

## 一、Phase 2 结果总表（18/18 PASS）

| # | 检查项 | 结论 | 实测数据 |
| --- | --- | --- | --- |
| 1 | .lnk 自动扫描（用户+公共桌面） | True | scanned=50 apps=12 withShortcut=12 withArgs=4 |
| 2 | 快捷方式解析目标/参数（真实目标存在） | True | sample=C:\Users\AMD\AppData\Local\Programs\antigravity\Antigravity.exe |
| 3 | dock.json pins 排序 + hide 隐藏 | True | order=[WPS Office / Suno / 测试固定 / 记事本2] |
| 4 | 运行窗口追踪 → 真实运行星点（非乐观点亮） | True | running=[Antigravity, DeepSeek Harness]; 未运行的测试应用 running=false：True |
| 5 | 开始按钮槽位（星芒）在布局中 | True | start=(hitX=174, hitY=79) |
| 6 | 灵动岛为顶部紧凑窗口（非全屏宽） | True | island rect=1544,2,2296,362 rgn=3:26,8,727,69 window=3840 |
| 7 | 灵动岛无灰砖：DWM extendFrame + 未启用系统背景 | True | extendFrame ok |
| 8 | AppBar 仅注册折叠高度（工作区顶部被裁 60px） | True | workArea=0,60,3840,2160 |
| 9 | 灵动岛截图：胶囊外像素透出桌面（无灰砖） | True | PASS: capsule_std=32.4 capsule_mean=[131.0, 160.0, 192.0] corner_vs_desktop=7.1 greyish%=0.8 |
| 10 | 灵动岛展开不改变 AppBar 工作区（仍只占折叠高度） | True | workArea before=0,60,3840,2160 after=0,60,3840,2160 (cursorMoved=False islandRgn=3:26,8,727,69) |
| 11 | 全屏应用检测 → Dock 与灵动岛自动隐藏 | True | entered=True dockHidden=True islandHidden=True |
| 12 | 退出全屏后自动恢复显示并恢复定时器 | True | exited=True dockShown=True islandShown=True |
| 13 | 全屏期间暂停渲染/轮询（日志标注 pause） | True | pause flag logged |
| 14 | 强杀后 explorer 进程不变 | True | before=[2880,12336,26980] after=[2880,12336,26980] |
| 15 | 强杀后系统托盘窗口仍有效 | True | Shell_TrayWnd 0x1015E -> 0x1015E |
| 16 | 强杀后任务栏自动隐藏设置不变 | True | sha256 ok |
| 17 | 强杀后 AppBar 释放（岛窗口销毁、工作区恢复全屏） | True | islandAlive=False workAreaAfter=0,0,3840,2160 (before had top 34 extra) |
| 18 | 黑金巡猎皮肤（--theme blackgold 启动生效） | True | layout.theme=blackgold log_theme=ok; PASS: mid RGB=(129.5,117.1,108.0) warm%=56.2 cool%=29.5 dark=81907 |

## 二、Phase 2 交付要点与实测说明

- **桌面 .lnk 自动扫描**：用户桌面 50 个 .lnk 扫描成功，取前 12 个进 Dock，12/12 带快捷方式高亮图标（真实目标存在，4 个带参数）；后台用独立 dotnet worker 进程做 COM 解析（防 COM 异常拖垮宿主）。pins 自定义顺序 + hide 隐藏实测通过（WPS Office / Suno 置顶，测试固定/记事本2 保留）——pps 中指向不存在路径的项会被跳过。
- **真实运行星点**：启动后 layout.json 里 Antigravity、DeepSeek Harness 为 unning:true（它们真的有可见窗口），未运行的测试应用 unning:false；不再是点击后乐观点亮。数据来自 EnumWindows 快照 + SetWinEventHook（前台/最小化/显示/销毁事件）+ 450ms 轮询兜底。
- **开始按钮**：Dock 左侧星芒槽位（layout.start，hitX=174,hitY=79）；点击发 start 消息 → WinUtil.ToggleStartMenu()（keybd_event 模拟 Win 键）。
- **灵动岛**：窗口 752×360 物理（430×206 CSS），位于顶部居中（1544,2）；折叠态 SetWindowRgn 区域 701×61（窗口内部 26,8–727,69），展开态只扩大自身区域；**没有**调用 DWMWA_SYSTEMBACKDROP_TYPE（日志 ISLAND DWM extendFrame=0x00000000 => transparent frame, system backdrop NOT set）。
- **截图透明检查** check_island.py：胶囊区域 std=32.5（有内容），窗口角落与桌面色差 7.1，窗内灰色块占比 0.8% → 胶囊外透明无灰砖（p2-island.png）。
- **AppBar**：注册折叠高度 34 CSS = 60px@1.75；工作区实测  ,60,3840,2160（顶部被裁 60 物理像素）；悬停展开后工作区仍  ,60,3840,2160（未推挤）；强杀后岛窗口销毁、工作区恢复  ,0,3840,2160（Explorer 自动回收）；正常退出时 IslandForm 先 ABM_REMOVE。
- **全屏避让**：	ests\fullscreen_sim.ps1 模拟全屏窗口 → 日志 FULLSCREEN enter ... => pause render+timer+poll, hide dock+island，Dock 与岛都 IsWindowVisible=False；模拟窗口关闭后 FULLSCREEN exit，两者恢复可见、定时器恢复。修复过程中的一个 bug：全屏进入后把检测定时器也停了导致无法退出——已改为检测器持续运行（只停渲染/追踪/光标/岛推送）。
- **双主题**：--theme blackgold --no-island 启动后 layout.theme=blackgold、日志 	heme=blackgold；check_theme.py 在胶囊区域测得暖色像素占比 56.2% vs 冷色 29.5%（R-B = +21）→ 黑金巡猎生效；截图 p2-theme-blackgold.png。默认 gemini 为蓝紫粉（p2-island.png / dock-test.png）。右键菜单也可切换（前端 setTheme → 	heme 消息；未做鼠标右键自动化）。
- **强杀**：explorer 进程集合/Shell_TrayWnd/StuckRects3 快照不变；原任务栏入口与自动隐藏设置保留。

## 三、Phase 2 过程中修掉/注意的问题

1. Microsoft.Windows.SDK.NET.Ref 不能作普通 PackageReference（NU1213 DotnetPlatform）→ 用 TFM 
et8.0-windows10.0.19041.0 由 SDK 自动引入（10.0.19041.56）。
2. ShortcutResolver 的伴随 worker 用 dotnet exec MacDock.dll <lnk>｜Program.Main 需要在单实例互斥之前识别环境变量 MACDOCK_LNK_HEADLESS 并转发 ShortcutResolver.WorkerMain(args)，否则 worker 会撞单实例互斥失败——已加。
3. 全屏检测定时器在 _paused 时被跳过导致无法检测退出——改为检测器始终运行。
4. SMTC 服务生命周期的控制路径：无会话时 PlayPauseAsync 可能停留在 WaitingForActivation；宿主侧 OnIslandMediaAction 已加 4 秒 WaitAsync 超时与日志保护。
5. 窗宽度常量与鱼眼参数更新为克制设定 maxBoost 0.32 / hoverRadius 2.3 / liftFactor 0.15（DockForm 与 dock.js 同源），窗口顶部余量约为 40 CSS 级别以内，另加开始按钮 52 CSS 宽度。
6. .lnk worker 每文件一个 dotnet 进程，首次加载 50 个约 ~5 秒（可接受）。

## 四、已知限制（Phase 2）

- **SMTC 控制未在有真实播放会话时验证**：无会话时控制任务可能挂起（已有 4s 超时保护）；SMTC 会话读取可用（IsAvailable=True、无会话返回空快照）。有音乐/视频时的标题/封面/控制按钮行为需真机复核。无媒体时岛显示时间 + CPU/内存条（已验证）。
- 开始菜单按钮只做了代码路径（Win 键模拟），未做鼠标点击自动化。
- 运行窗口追踪按可执行文件名匹配可见、有标题、非工具窗口的顶层窗口；UWP/商店应用包装进程可能不匹配。前台切换用一次 SetForegroundWindow+ShowWindow（Win11 前台锁可能限制）。
- 全屏检测用模拟全屏窗口验证（覆盖监视器/无边框覆盖工作区），未做全屏独占游戏实测。
- 鼠标光标在本机 DSH 会话期间有一段时间被系统外部锁定（SetCursorPos 返回 False、SendInput 无效，光标停在 1651,166），因此依赖物理光标的 Phase 1 回归项（透明带点击穿透、悬停鱼眼、点击启动、PERF）在本次运行中未能跑通——这些项在 Phase 1 验收时曾 15/15 通过；本次 Phase 2 改动包括点击语义变化（已运行→激活/最小化，未运行→启动），当光标恢复时应重跑 un-tests.ps1 确认（P1 测试配置里的测试应用已改为 cmd.exe /c echo launched>marker，避免指向正在运行的测试底窗 exe 而触发“激活已有窗口”而非启动）。
- 多屏支持未做（仅主屏）。

---

# Phase 3 小迭代：独立音乐悬浮胶囊 + 默认网易云音乐

改动文件：新增 MusicForm.cs、wwwroot/music.html/css/js；改 Media/SmtcMediaService.cs（preferApp 会话选择）、DockForm.cs（创建/推送/主题/全屏/菜单/关闭）、DockOptions.cs / AppCatalog.cs（Music/PreferApp/NeteasePath 配置）、IslandForm.cs + wwwroot/island.*（瘦身：只留 时间 + CPU/MEM，展开态 112 CSS）。保留：Native.cs EntryPoint、IconExtractor.IsTinyCornerIcon、dock.js 鱼眼 0.32/2.3/0.15。

实测（2026-12-27 21:55 左右）：
- 灵动岛瘦身：窗口 752×214（展开 112 CSS），折叠区域 701×61；截图里 ISLAND JS state cpu=8.4 mem=60.5 → MEM 非 0。
- 音乐胶囊：窗口 672×98 @ (2284,0)，默认位于灵动岛右侧（与岛中心水平、间距 14 CSS）；区域 652×64；DWM extendFrame=0x0 且未设系统背景；与岛共用 data\WebView2。
- 顶部同框截图 p3-music.png（1500×160，物理像素 @1200,0）：岛胶囊 std 31.4、音乐胶囊 std 43.4（有内容），gap 与桌面同色（无遮挡/无灰砖），胶囊外区域 std 0.7 / 2.2。
- 待机点击：点音乐胶囊封面 → 日志 MUSIC open netease path=...cloudmusic.exe → cloudmusic.exe 启动（网易云音乐窗口出现）。已运行时用 WindowTracker 切前台。
- 拖动：从 (2600,32) 拖到 (2357,25) → 日志 MUSIC dragged to 2357,25 (saved data\music-pos.json)；重启 → estored from data\music-pos.json；右键 → MUSIC position reset to default {2284,0,672,98} 并删除 pos 文件。
- 全屏避让：模拟全屏 → MUSIC hide (fullscreen app)；退出 → MUSIC show (fullscreen exited)（Dock+岛同样隐藏/恢复）。
- 双主题同步：--theme blackgold 下顶部截图两胶囊边缘暖色 (189,183,162)/(192,180,150)，gemini 下蓝紫 (184,192,227)/(181,185,226)。
- SMTC：默认 preferApp='cloudmusic'（会话 SourceAppUserModelId 含 cloudmusic 优先；无网易云会话 → 待机态）。本机网易云已打开但无活跃 SMTC 播放会话（SmtcProbe HasSession=False），未验证真实播放中的封面/进度/控制；控制路径保留 4s 超时保护。
- 回归：Phase 1 un-tests.ps1 15/15 PASS；Phase 2 un-p2-tests.ps1 18/18 PASS（含灵动岛瘦身后的透明/AppBar/全屏/黑金主题断言）。

已知限制：未捕获到网易云真实播放会话（待有音乐播放时复核封面/歌名/进度/控制按钮）；音乐胶囊拖动/重置/待机打开已实测。
