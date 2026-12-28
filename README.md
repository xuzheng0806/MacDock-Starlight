# MacDock Starlight · Windows 11 星光液态玻璃桌面全家桶

一套专为 **Windows 11（含 26H2 / 4K 高分屏）** 打造的轻量化、低占用（稳态 **< 1% CPU**、支持独显 / 核显按需切换）星光液态玻璃桌面系统，基于 **.NET 8 WinForms + 共享进程池 WebView2 + WPF UIAutomation** 构建。

## 核心组件

### 1. 底部星光液态玻璃 Dock & 启动台
- 完整替代/配合原生任务栏：开始菜单、9 点网格启动台（Launchpad）、自定义固定图标、动态运行中窗口跟踪（点击前台最小化/后台唤起）、系统托盘溢出弹窗、快捷设置、显示桌面。
- 内置 **Windows 原生任务栏锁定/解锁隐藏开关**，一键彻底隐藏原生任务栏防误触，退出时自动恢复。
- 顶部灵动岛 Windows 实时通知弹窗（`NotificationWatcher` + `NotifyForm`）。

### 2. 九张像素级对称桌面琉璃卡片
支持自由拖拽、四边四角缩放、星光/黑金双主题切换、位置持久化、全屏自动避让、隐藏于 `Alt+Tab`：
- **桌面时钟**：实时时间、农历、本地天气与外网出口时区。
- **四 AI 协作看板**：一键监控与切回本地 AI 工作台。
- **极简便签 & 番茄钟**：随时记灵感 + 专注倒计时。
- **小架子 & 剪贴板**：文件暂存架 + 剪贴板历史。
- **B 站速览 & 创作看板**：实时热搜（点击 Chrome 直达）+ 本地 `bili` CLI UP 主数据快照。
- **玻璃画廊**：递归扫描本地图库文件夹、预加载极速切换、自动轮播。
- **网易云音乐**：SMTC 实时歌名/封面/歌词同步与切歌控制。
- **性能监控**：CPU 型号/温度/波形、**RTX 独显（NVML）+ AMD 核显（LibreHardwareMonitor）双显卡监控**、内存、网速、全磁盘余量，顶部自带 **一键清理闲置内存 & ComfyUI 残留显存** 按钮。
- **原神日常**：支持只读同步 `ky3 Launcher` / Snap Hutao 本地 SQLite `daily_notes` 实时体力与委托/宝钱/派遣、`-20/-40/-60/清零` 快捷扣体力胶囊、以及米游社官方 API 实时限时活动到期倒计时。

### 3. 配套主题资产（`extras/`）
- **`extras/StarlightCursors/`**：4K 高清 64×64（4× 超采样抗锯齿）全套 15 枚星光琉璃鼠标指针生成器（含 12 帧 `.ani` 动态旋转星环）与一键应用/还原脚本。
- **`extras/BayDiaryWallpaper/`**：支持 **Lively Wallpaper & Wallpaper Engine** 的 7 时段全天候 4K 动态网页壁纸框架（放进 `assets/0300.png` ~ `2330.png` 即可随系统时间自动 2.6s 柔光溶图切换，附带分时窗光、灯塔脉冲、星尘微粒与鼠标视差）。

## 构建与运行

需要 **.NET 8 SDK** 与 **WebView2 Runtime**：

```powershell
dotnet publish MacDock.csproj -c Release -o dist --no-self-contained
.\dist\MacDock.exe
```

## 隐私与安全说明
- 本仓库不包含任何个人 Cookie、Token、账号数据、本地数据库或私人图库图片。
- 所有运行时状态均保存在本地 `dist/data/`（已被 `.gitignore` 忽略）。
