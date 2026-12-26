# AGENTS.md — WallpaperChanger 代理须知

给 AI 编码代理的工作说明，**不是** README：只写"改代码前必须知道什么、规矩是什么、哪里会踩坑"。

- 本地工作笔记，**纳入 git 跟踪**（2026-12-22 用户要求）。**最后核实**：2026-12-26（native AOT 3.0.4）；过期内容比没有更糟，维护见 §8。
- 动手前读 §3；跨文件前读 §6。**代码是唯一事实来源**，文档/注释冲突以代码为准并回改本文。
- 唯一工程 `native\WallpaperChanger`（旧根 2.x 已删，查旧实现用 tag `v2.1.2`）；规范见 `DESIGN.md`/`PRODUCT.md`/`native\ARCHITECTURE.md`，内存报告 `docs\aot-OOP-REPORT.md`、`docs\measure-REPORT.md`。

## 1. 项目是什么

Windows 托盘壁纸轮换器：C# / .NET 8 **NativeAOT**，win-x64 单文件自包含（~7.7 MB，目标机免运行时），稳态工作集目标 ≤50 MB（**禁止人为 trim**）。不用 WinForms/WPF：`Shim\` 手写 Win32/GDI+/WIC/COM vtable；UI 全自绘，中/英/日三语，明暗双主题；托盘常驻（关窗只隐藏）、单实例；支持 jpg/jpeg/jfif/jpe/png/bmp/webp/gif/tif/tiff。三页概览/来源/常规，设置即时生效自动保存（页脚保存只在写盘失败时作重试）。测试见 §5。

## 2. 代码地图（`native\WallpaperChanger`）

| 文件 | 约行数 | 职责 |
|---|---:|---|
| `UiKit.cs` | 5200 | 自绘控件库：`Gfx` / `IconPainter` / `CardPanel` / `FlatButton` / `SegmentedControl` / `KitDropdown` / `ToggleSwitch` / `NavRail` / `StatusBar` / `TitleBar` / `PageStack` / `KitLabel` / `HistoryList` / `PreviewBox` / `SourceList` 等 |
| `MainForm.cs` | 4000 | 主窗口：外壳、三页、事件、轮换调度与顺序、DPI、无边框消息、更新卡片 |
| `Program.cs` | 3300 | 入口、CLI、单实例、托盘唤起、子进程入口、headless 断言测试 |
| `ManualPickerForm.cs` | 1140 | 选择器窗口（模态）：扫描、过滤、批量勾选、排序 |
| `Loc.cs` | 1050 | 三语文案（`BuildZh`/`BuildEn`/`BuildJa` 键一致） |
| `Theme.cs` | 990 | 明暗调色板、字体缓存、窗口尺寸常量、`IThemed`、主题应用 |
| `PickerCanvas.cs` | 930 | 选择器网格绘制与命中（列数按宽度自适应 `ColumnsFor`） |
| `Updater.cs` | 730 | 更新后端：清单解析、镜像切换、大小+SHA256 校验、静默安装 |
| `WallpaperEngine.cs` | 620 | 壁纸 API（SPI / IDesktopWallpaper）与回退 |
| `Config.cs` | 610 | ini 读写 + 设置字段 + `AppPaths` |
| `Helpers.cs` | 440 | 自启、`Log`、`SelfHost` |
| `ThumbCache.cs` | 430 | 缩略图缓存、`/thumb` 子进程入口 |
| `UpdatePromptForm.cs` | 410 | 自绘更新弹窗（立即更新 / 跳过此版本 / 稍后） |
| `Motion.cs` | 220 | 动效辅助 |
| `HotkeyManager.cs` | 210 | 全局热键注册与识别 |
| `ImageScanner.cs` | 170 | 图片扫描（白名单 + 魔数校验） |
| `Shim\*.cs` | — | `Control`/`Form`/`Application`/`NativeControls`/`Menus`/`Dialogs`/`Drawing`/`GdiPlus`/`Wic`/`Win32`/`TextRenderer`/`Misc`，模拟 WinForms/Drawing |
| `TestMode\*.cs` | — | 显式 `--test-mode` 进程内宿主：回环 HTTP、dry-run Apply、沙箱状态；协议见 `docs\test-mode.md` |
| `..\..\tests\*.py` | — | Python 黑盒回归，起 Debug exe；`tools\check_repo.py` 查版本/文档不变式 |

`UiKit.cs` / `MainForm.cs` / `Program.cs` 是巨型单文件：**用 grep 定位，别整体重排、重格式化或"顺手整理"**——diff 无法审阅且易撞并发会话。

## 3. 铁律

1. **禁止新增原生 WinForms 控件**；UI 一律 `UiKit` 自绘（native 的 `Shim` 原生兼容类型不要扩大使用）。刻意保留的原生控件只有托盘 `ContextMenuStrip`（配 `Theme.ApplyMenuStrip`）与文件选择对话框。
2. **DPI 单一口径**：设计像素经 `Gfx.S(control,v)`（`v*DeviceDpi/96`），字体走 `Theme.UiFont(...)`；自绘**不许 `new Font`**（600 权重用 `Segoe UI Variable Text Semibold`，缺则回退）。主窗 `AutoScaleMode.None` 刻意，别改回 `Dpi`；`ManualPickerForm` 用 `Dpi`+`AutoScaleDimensions=96,96`（最后赋）。跨屏 `SyncToCurrentDpi()`；末尾 `BeginInvoke(PageStack.RefreshLayout)` 别改同步；只重排可见页（隐藏页会被 `CardPanel` 压回设计高度），切页 `ShowPage` 再排。
3. **自绘控件**：`SetStyle(UserPaint|AllPaintingInWmPaint|OptimizedDoubleBuffer|ResizeRedraw,true)`；`class X:Control,IThemed`；`ApplyTheme()` 只 `Invalidate()`；无统一基类，`OnPaint` 先 `g.Clear(Parent?.BackColor??Theme.X)`+`Gfx.*`，空 `OnPaintBackground`；文字用 `Gfx.Text`/TextRenderer，**不用 `Graphics.DrawString`**；状态齐全 hover/press/disabled（`DisabledText/Border`）/焦点（仅 `InputMode.Keyboard` 画 `Gfx.FocusRing`）/键盘（Space、Enter、方向键）；可点控件 `Cursor=Hand`、`TabStop=true`。
4. **主题**：颜色只从 `Theme` 取。自绘控件实现 `IThemed.ApplyTheme()`，系统控件设 `Tag=Theme.RoleXxx`；新增颜色同步改三处：声明区、`Set()` Dark 分支、Light 分支（`Theme` 无事件，`ApplyTo(root)` 递归刷）。
5. **文案**：进 `Loc` 且三份字典键一致（`BuildZh`/`BuildEn`/`BuildJa`）；`T()` 回退 当前→En→原键。新文案挂 `MainForm.ApplyTexts()`；页头/卡片标题只在 `NewPage()`/`CardText()` 登记（`pageTextKeys`/`cardTextRefs`），别手写 `card.Title=Loc.T(...)`。`StyleNames()`/`IntervalNames()` 索引绑定枚举/分钟顺序不可改；`LanguageDisplayNames` 唯一不译。改完跑 `/langtest`。
6. **ini 只增不改**：键名/枚举值不改名不重排，解析容错。`sort=` 0..5；`rotate_order=` 0..2（越界 0）；`interval_minutes=` 上限 `Config.MaxIntervalMinutes=35791`（`*60000` 进 int，别回 525600）；`window_size=` 400x300..10000x10000。`manual_enabled` 忽略；`random=` 只写不读，仅 `rotate_order=` 缺失时映射（1 随机/0 最新）；`Config.RandomOrder` 派生只读。`last_applied=` 仅重启续走；`check_updates=` 默认开（仅 `1`/`true` 开）；`skip_version=` 只跳过完全同版本，非法回空不写空键；`autostart_minimized=` 默认开（仅 `0`/`false` 关）管 `/tray`，`auto_start=0` 置灰但照存；`rotation_paused=` 默认 0（仅 `1`/`true` 暂停），暂停跨重启不启计时器/不首换，手动仍可用。
7. **保存**：主窗改设置走 `ApplyLive(restartTimer)`（`ApplyFromUi()`→`Config.Save()`；失败标 dirty 显示页脚重试；成功按需 `RestartTimer()`；间隔/来源传 `true`）。`SaveFromFooter()`=失败重试+托盘退出，非常规保存。语言/主题/热键/`TogglePause`/`last_applied=`/`skip_version=` 立即 `Config.Save()`。构造期 `loadingUi=true` 抑制回调，末尾只 `SaveFromUi()` 一次；改顺序易把 `hotkey=` 覆盖成 -1。
8. **线程**：耗时 `Task.Run`（扫描/缩略图/应用壁纸），回 UI 走 `SafeUi`（吞异常）。不绕过 `SafeUi` 碰控件；`busy`/`workList`/`lastApplied` 共享可变无锁。**壁纸写入绝不回 UI 线程**：fresh pick、redo、上一张、时间线跳转四条成功路径全走 `ApplyOnWorkerThen`（工作线程 `Apply` → `SafeUi`；成功先 `CommitApplied` 持久化 `last_applied=`，再跑各路径回调；失败不改游标、不消费 redo 栈）。别 `SafeUi(Apply…)`，也别在回调里手写 `lastApplied`/`RememberApplied`；一次 Apply 2-5 秒，放 UI 线程会卡死并闪退。
9. **应用与证据**：先 `SystemParametersInfoW(SPI_SETDESKWALLPAPER, …, SPIF_UPDATEINIFILE|SPIF_SENDCHANGE)`，仅 Span 或失败才用 `IDesktopWallpaper`；`TrySetPosition` 失败只记录跳过，**绝不重放整张图**。成功只认 `EvidenceConfirms`（§4），mtime/`S_OK`/单独 read-back 不算；高频路径别重复 `Apply`。
10. **手工布局非 Dock**：`LayoutChrome()` 按 `GetClientRect` 摆四块；卡片坐标是 `CardPanel.Body` 设计坐标，内容宽 **684px**；固定宽用 `AddRightChild`；`AddHeaderControl` 可重复（从右往左），放了就设 `HeaderReservedWidth`。别给现有控件加 AutoScroll/Dock/缩放；`PageStack` 只纵向滚动；`PreviewBox`/`HistoryList`/`SourceList`/卡片高度自算。
11. **零依赖/不越界**：不引第三方 NuGet；不加 XAML；`Nullable`/`ImplicitUsings` 关闭，显式 using/类型，沿用匿名方法、老式 out 声明；不顺手升级 TFM/C#/依赖；不重写自绘控件换框架；不给主窗恢复缩放/最大化；不写死绝对路径。
12. **更新安全**：唯一可信源固定 `https://github.com/tiny-andr/WallpaperChanger/releases/latest/download/latest.json`（不走 REST API）。`version`/`notes`/`assets["windows-x64"]`（`name`/`url`/精确 `size`/`sha256`）为唯一来源；**缺 SHA-256 或有效大小直接抛错拒绝下载**。先写 `.part`，大小精确等于 `size` 且 SHA-256 匹配才 `File.Move`；失败删掉换镜像。镜像只搬安装包，清单直连 GitHub。首字节 6 秒超时；`TaskCanceledException` 也是 `OperationCanceledException`，只有 `ct.IsCancellationRequested` 才是取消。安装只由用户点立即更新/卡片触发；`check_updates=` 只管启动检查，无后台静默安装。
13. **git 门禁**：未经用户本轮明确同意，不 `git add/commit/push/tag`、不发 Release；没被要求就改完停下，改动留工作区并问一句。`AGENTS.md` 已跟踪，可随正常改动提交；不提交被忽略产物（`design/`、`bin/`、`obj/`、`dist/`、日志/ini/`tmp/`/`.tmp-*`），别放宽忽略清单。

### 规则矩阵

| 规则 | 强制 |
|---|---|
| 导航成功必持久化 `last_applied=`；失败不动游标/redo 栈 | `ApplyOnWorkerThen`→`CommitApplied`；`test_test_mode_apply` 失败注入 |
| 诊断不写真实 ini/启动项/缓存 | `Main` 在 `Config.Load` 前 `BeginDiagnosticSandbox`；`test_diagnostic_isolation` |
| 版本单一来源；当前文档/测试声明跟代码 | `version.txt`→csproj/.iss；`tools/check_repo.py`；`test_repo_invariants` |
| Apply 成功须内容或 SPI 证据，全显示器指向目标；不信 mtime/S_OK/单独 read-back | `EvidenceConfirms`+稳定轮询；`/wallverifytest`；`test_wallpaper_verification` |
| 本地=CI 门禁；新检查先证旧错失败 | `.github/workflows/ci.yml`；协议 `docs/test-mode.md` |

## 4. 关键机制

**启动 / 单实例 / CLI**（`Program.cs`）

- 顺序：视觉样式+`SetHighDpiMode(PerMonitorV2)`→子进程入口→`--test-mode`→`DiagnosticRun=IsDiagnosticRun(args)`，真则在 `Config.Load()` **之前**统一 `BeginDiagnosticSandbox()`→`Config.Load()`+`Loc.Init()`→CLI→单实例互斥体 `Local\WallpaperChanger_SingleInstance`（`WaitOne(0)`，`AbandonedMutexException` 当成功）→`MainForm`+`Application.Run`。
- 子进程入口必须在 `Config.Load()` **之前**分派：`/thumb <w> <h> <path>`、`/lnkcheck`、`/lnkset`、`/pickfolder`。
- `/tray` `/minimized` 启动即隐藏；`/apply [file|folder]` 不是诊断，必须用真实配置/桌面（退出码 0 成功 / 1 失败 / 2 参数错 / 3 无图）；`/current` 只读；其余 slash 开关都是诊断。**诊断隔离只在 Main 分派口做一次**：临时 `DataDirOverride`、清空源/勾选、禁自启/更新，退出清理；别在开关里依赖自己记得调用 `BeginDiagnosticSandbox`，也别让诊断写真实 ini/启动项/缓存。`/flowtest` 按设计会真的换壁纸。
- 第二实例经命名事件 `Local\WallpaperChanger_ShowWindow`（后台 `WaitOne` → `BeginInvoke(ShowFromTray)`），事件不存在回退 `Process`+`ShowWindow`；`Local\` 每登录会话。
- 全局异常兜底在 `Program.Main` 开头、任何窗口前注册：`SetUnhandledExceptionMode(CatchException)` + `ThreadException` + `AppDomain.UnhandledException`，只 `Log.Write("unhandled …")` 后继续。
- 已知：`ListenForShowRequests` 读 `form.Handle` 提前建句柄；`Config.Load()` 实际执行两次。

**轮换顺序 / 暂停**（`MainForm.PickNext`）

- `Config.RotateOrder`：0 随机/1 最新优先/2 最旧优先（下拉 index 同编码）。池子=启用源扫描∩`ManualPicked`。随机用 `workList/workIndex`，池子变才重洗；按时间每次按 `LastWriteTimeUtc` 重排（相同用 `NaturalCompare`），`NextInOrder` 从当前显示下一张续走，不在池子回第一张。**顺序模式别用 `workIndex`**；`SortByModTime`/`NextInOrder`/`InitialLastApplied` 供 `/ordertest`。
- **重启续走**：构造 `lastApplied = InitialLastApplied()`（← `Config.LastApplied` ← `last_applied=`）；唯一提交点 `CommitApplied()`（由 `ApplyOnWorkerThen` 成功时调用，立即 `RememberApplied()` → `Config.Save()`），fresh/redo/prev/jump 全覆盖；文件不在池子回第一张。回归 `test_test_mode_apply` 断言 redo 后 ini、失败不弹栈。
- **暂停跨重启**：唯一持久来源 `Config.RotationPaused`（`rotation_paused=`），`rotateTimer.Enabled` 只是运行态。`RestartTimer` 仅 `!RotationPaused && IntervalMinutes>0 && HasValidFolders()` 启动；`TogglePause` 立即 `Config.Save()`。启动首换、`SaveFromFooter` 首次有源切换、`AutoRotate` 都要 `!RotationPaused` 守卫。托盘 `miPause` 与 rail 由计时器派生，`SyncPauseMenuText()` 在 `RestartTimer`/`TogglePause`/语言切换后同步；`rotateTimer==null`（构造期）当运行中。暂停时无源点恢复报 `status.novalidfolder`。概览 rail 轮换卡整卡可点（绿 Rotating/红 Paused）。回归 `/pausetest`。

**壁纸引擎**（`WallpaperEngine.cs`）

- 生效证据：唯一谓词 `EvidenceConfirms`＝全显示器 read-back 指向目标且（`TranscodedWallpaper` SHA-256 较写前变化，或未变但 SPI 返回 TRUE）。约 40ms 轮询，两次 `Present/Length/mtime/hash` 相同才稳定；mtime、`S_OK`、单独 read-back 不算成功。超时 SPI/COM 1500/2500ms，失败 500ms。
- 路径/样式：非 Span 先 SPI，无证据才 COM（异步约 250ms），再无证据 SPI fallback；Span 直接 COM。逐台 `SetWallpaper`+`TrySetPosition`；`count==0`/Span 用空 monitorID；`WallpaperStyle{Fill,Fit,Stretch,Tile,Center,Span}`→DWP+注册表 `WallpaperStyle/TileWallpaper`（字符串）。
- COM 每次新建、不 `Marshal.ReleaseComObject`；`MeasureTrace` 静态可变（并发 `Apply` 互踩）。

**扫描 / 缩略图**

- `ImageScanner`：扩展名白名单 + Hidden/System 跳过 + 逐文件魔数校验；`Scan` 无缓存每次全量读盘；`StartSourceCounts` 用 `countGeneration` 丢过期结果，其余无取消。
- `ThumbCache`：键 `SHA256(path|len|mtimeUtc.Ticks|WxH)` 前 16 字节+`.png`，**无版本号**（改算法需换目录或并入版本）；prune 最多每 7 天一次，>400 MB 按 mtime 删到 75%，无访问 LRU。
- 防解压炸弹：`SourceSizeAllowed` 限 50 MP（`MaxSourcePixels`），先用 WIC 只读文件头（`TryGetSourceSize`），超限走 WIC 降采样；**别挪到 `Image.FromStream` 之后**。目录硬编码 `%LocalAppData%\WallpaperChanger\thumbs`，不跟便携模式。

**热键**（`HotkeyManager.cs`）

- `Set(next, prev)` 先 `Unregister()` 再注册；每个数字同时注册主/小键盘 `Ctrl+数字`，任一成功即成功；id 布局 `[next|prev][main|pad]`。
- 注册时机：构造尾部 `ApplyHotkey()` + **每次 `OnHandleCreated`**（DPI 变化重建句柄）。失败 `SetStatus(problem)` 显示页脚 8 秒自清。
- 历史：`history`（≤300）与 `forward` 重做栈；`PrevWallpaper` 取 `history[Count-2]` 并把离开那张压 `forward`，`NextWallpaper` 命中 `forward` 就 redo；**自动轮换一定 `forward.Clear()`**。

**自动更新**（`Updater.cs` + 常规页「软件更新」卡片）

- 镜像只搬安装包：直连→`ghfast.top`→`gh-proxy.com`→`ghproxy.net`→`ghproxy.site`，每个 `Range` 6 秒探测、整包读 30 秒；`.part` 双校验才改名，已校验复用，清旧 Setup。仅安装版静默安装（`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS`，退出后 `.iss [Run]` 拉起）；便携或缺摘要/大小只给下载页。
- `StartUpdateAutoCheck()` 延迟 4 秒，`DiagnosticRun` 不跑；新版且 `!=SkipVersion` 弹 `UpdatePromptForm`（托盘也弹）；跳过写 `skip_version=`，稍后保持 Available；手动检查只显卡片。**`ApplyTexts()` 必须调 `RenderUpdateCard()`**（`/updatewindow` 三语看）。

**路径 / 日志 / 自启**

- `AppPaths.DataDir`：**Program Files / Program Files (x86) / Windows 底下一律不用 exe 目录**（`InProtectedRoot`，提权也拒绝）；否则探测 exe 目录可写（`.wc_write_test`）→ 便携模式，再否则 `%LocalAppData%\WallpaperChanger`。ini 与日志都在此；`.iss` `[Run]` 带 `runasoriginaluser` 是第二道保险。
- `Log.Write` 追加写、`lock` 串行，异常全吞。
- 自启=启动文件夹 `WallpaperChanger.lnk`。判定走 `AutoStartHelper.AutoStartPointsHere()`（只认指向当前 exe、参数 `/tray` 或空），**别改回 `AutoStartExists()`**（只看存在会改指真实 Startup lnk）。`SetAutoStart(enable,minimizeToTray)` 经短命 helper `/lnkset <lnk> <exe> minimize|show` 写，参数没变不碰 lnk；测试用 `AutoStartHelper.lnkPathOverride`。General 首卡 `swAutoStart`+依赖 `swStartTray`，`SyncStartTrayEnabled()` 置灰保留勾选。启用态预览 `/dpiwindow <dpi> <png> 2 light - zh on`（`on`/`on-off` 只预览）。

**NativeAOT / Shim 要点**

- **COM 一律手写 vtable**（`CoCreateInstance`+函数指针；AOT 不支持 `Marshal.GetObjectForIUnknown`/`Activator.CreateInstance(Type.GetTypeFromCLSID(...))`）：DesktopWallpaper 用 `CLSCTX_LOCAL_SERVER=4`；`Shim\Dialogs.cs` `FolderBrowserDialog` 走 `CLSID_FileOpenDialog`/`IFileOpenDialog` `CLSCTX_INPROC_SERVER=1`（槽位见源码）；`AutoStartHelper` 用 `CLSID_ShellLink`+`IShellLinkW`+`IPersistFile`。别退回 RCW/`GetTypeFromProgID`/`InvokeMember`。
- **重型工作隔离子进程**：`Helpers.SelfHost.Create` 启自身（JIT 自动带 dll 参数）；`/lnkcheck`、`/lnkset`、`/thumb <w> <h> <path>` 走短命子进程，把 WIC/JPEG 重缓冲和 WebP codec 栈留在子进程，主进程只读缓存 PNG。详见 `docs\aot-OOP-REPORT.md`。
- **安装器退出**：`Shim\Control.cs` `WndProc` 处理 `WM_QUERYENDSESSION`（返回 1）、`WM_ENDSESSION`（wParam≠0 → `Application.Exit()`）；`.iss` `CloseApplications=force`/`RestartApplications=no` 只管升级；卸载 `[Code]` 强杀 `{app}` 进程等 signaled，失败中止。
- **DllImport 坑**：`SetViewportOrgEx`、`IntersectClipRect` 在 **gdi32.dll**（不是 user32）；`Control.Dock=Fill` 依赖 `OnLayout` 重摆；`Form.OnHandleCreated` 必须调基类（否则 `MainForm.ApplyHotkey()` 拿不到句柄）。

## 5. 构建 / 发布 / 版本

- **环境**：SDK 8.0.428 在 PATH（便携 `C:\Users\Administrator\.dotnet8\dotnet.exe`）；NuGet 还原代理 `HTTP_PROXY=HTTPS_PROXY=http://127.0.0.1:7897`；publish 报找不到 `vswhere.exe` 时把 VS Installer 目录前置 `PATH`。
- **Debug**：`dotnet build native\WallpaperChanger\WallpaperChanger.csproj -c Debug -p:PublishAot=false`（默认 `PublishAot=true`，必须显式关）。
- **发布**：`python tools\build_dist.py --notes-file <日志>`。**成品只在 `dist\`**：`WallpaperChanger-v<version>-win-x64.exe` + `latest.json`（实测大小/SHA-256），清旧，混入他物报错不删。publish 在 `native\WallpaperChanger\bin\Release\net8.0-windows\win-x64\publish\`（**不传 `-o`**，`.iss` 源在 `tools\`）。
- **版本号单一来源**：根 `version.txt`（`X.Y.Z`）。csproj `ReadAllText` 派生 Version/FileVersion/AssemblyVersion；`.iss` ISPP `FileOpen`/`FileRead` 得 `MyAppVersion`；界面读 `Application.ProductVersion`。改版本只动 `version.txt`、两份 README 版本行和本文「最后核实」，跑 `tools\check_repo.py`；别把字面版本抄回 csproj/.iss。`IncludeSourceRevisionInInformationalVersion=false` 不可删（否则带 `+gitsha`）。发版提交 `Release X.Y.Z`，tag 由 GitHub Release 创建（不自己 POST refs）；Release 传 `dist\` 的安装包 + `latest.json`（固定地址只跟 latest 正式版，schema 见 README）。
- **`.iss` 要点**：`AppId={{...}}` 双花括号是 Inno 转义，别改；输入为上方 publish 目录的 `WallpaperChanger.exe`，`OutputDir=..\dist`、`OutputBaseFilename=WallpaperChanger-v{#MyAppVersion}-win-x64` 产出安装包；`SetupIconFile=..\icon.ico`；无 `[UninstallDelete]`（卸载保留 `%LocalAppData%` 配置）。`[Run]` **不能加 `skipifsilent`**（静默更新装完靠它重启），要带 `runasoriginaluser`；`CloseApplications=force` / `RestartApplications=no`。
- **图标 / README**：`make_icon.py`（Pillow，7 尺寸 ico，写根 `icon.ico`）只在改图标时跑，之后跑 `build_dist.py`。中英 README 同步改；`docs/screenshot-overview.png` 共用，界面大改后重拍。`NuGet.config` 只留 `api.nuget.org`。
- **测试**：`--test-mode --test-ready-file <绝对路径>` 起隐藏真实 `MainForm`，回环 HTTP+令牌+dry-run，不碰真实配置/桌面/启动项/热键；协议/动作/隔离见 `docs\test-mode.md`。回归：Debug build，设 `WC_EXE`=`native\WallpaperChanger\bin\Debug\net8.0-windows\win-x64\WallpaperChanger.exe`，跑 `python -m unittest discover -s tests -t . -v`；静态门禁 `python tools\check_repo.py`；CI 同命令。不改断言迎合实现；失败注入也验状态/INI。
- **旧诊断**（退出 0 全过，Main 统一沙箱）：无窗口 `/cfgtest` `/updatetest` `/wallverifytest` `/langtest` `/ordertest` `/pickertest` `/startuptest` `/pausetest` `/foldertest` `/pickersort <0..5>` `/probe`；弹窗/截图 `/layout`、`/dpiwindow <dpi> <png> [page] [light|dark] [seed] [lang]`（page 0/1/2 走 `ShowPage`）、`/pickerwindow <dpi> <png>`、`/updatewindow <png> [state] [lang] [dpi] [dark]`、`/ddtest`。`/flowtest <folder> [n]` 量化耗时且真换壁纸；`/updatecheck`、`/updatedownload [dir] [--mirror] [--keep]` 真联网；`/current` 只读。新增诊断在 Main 加分支，别写真实配置/启动项。
- ⚠️ **真实窗口/托盘/对话框验证前须用户同意**，不可静默弹窗抢焦点。暗色托盘菜单弹层 `DrawToBitmap` 抓不到，只能目视。`/dpiwindow` `/updatewindow` 不覆盖 `UpdatePromptForm` 弹窗。内存测量见 `docs\measure-REPORT.md`（稳态 WS ≤50.0 MB，禁止人为 trim）。

## 6. 多会话协作（同一工作区可能有别的会话在改代码）

DSH 会话无通知/文件锁，只共享磁盘，后写覆盖先写。开工前 `git status --porcelain=v1`、`git log --oneline -5`、`git fetch --tags`；未提交改动可能是在途，别抢先问；落后远端且工作树干净就 `git merge --ff-only origin/main`。运行 exe 版本看 `VersionInfo.ProductVersion`。兄弟会话情报在 `%USERPROFILE%\.dsh\sessions\--<编码路径>--\<id>\session.v4.jsonl.zstd`（追加 zstd 帧）与 `%USERPROFILE%\.dsh\storages\workspace.json`；只是情报。

## 7. 已知债务 / 别照抄的地方

- `PickerCanvas.cs` 未实现 `IThemed`、零 `Gfx.S`（字体 9F/勾选框 18px 硬编码），切主题不重绘；别照抄。列数按宽度 `Relayout`/`ColumnsFor`；`ScrollableControl` 滚动条是真子控件占客户区，可用宽减 `VerticalScrollBarWidth`；瓦片 `258×sf`，缩放不重解缩略图。
- `ManualPickerForm.sf` 仅 `OnLoad` 取一次 `DeviceDpi/96`、无 `OnDpiChanged`；`Theme.ApplyTo(this)` 仅构造时。`sort=` 只影响 picker 显示，与轮换无关（只看 `rotate_order=`）；`ManualPicked` 的 ini 行序=保存时网格序。
- 幽灵勾选：`Save()` 保留本次扫描看不到的旧勾选；占满会空池报 `status.manual.emptypool`。「彻底关闭」走 `ClearAndSave()` 直接清+`Config.Save()`，**不能走 `Save()`**；`/pickertest` 有断言。
- 便携版无自动安装（`Updater.IsInstalledCopy()` 查 HKLM/Program Files）；`AppPaths.DataDirOverride` 仅测试 internal 钩子；DPI 迁移改 `Size` 不写 `WindowWidth/Height`（仅退出 `CaptureWindowSize` 写）。

## 8. 维护约定

**谁维护**：改代码的人；文档失真随改动回改，冲突以代码为准并清过期条目。**必须维护**：发版（§1/§5）、ini 键/枚举/CLI/退出码/配置位置（§3.6、§4）、新跨文件约定（§3）、环境变化（SDK/代理/Inno）、合并同类项。**不要写**一次性调试/短期状态/复述代码。**预算**：注入上限 65,536 字节，本文目标 **≤24 KB**，只压缩不追加。
