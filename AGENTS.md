# PyTools 协作约定（AGENTS）

AI 代理动手前必须读完本文件，并按需读 `docs/v2-plan.md`、`docs/v2-rewrite-matrix.md` 与 `docs/conventions.md`、`docs/task-workflow.md`。

## 项目一句话

PyTools：启动器 + 常用工具集，.NET Framework 4.6.2 / WPF，单 exe 零部署，面向 Windows 10 x64。前身是 Electron 版 PyTools（旧仓库 `pytools`，冻结于 tag `v1-final`，仅修致命缺陷）；本仓库由其 `v2/` 子目录剥离而来，提交历史连续。

## 硬性不变量（违反即返工）

1. **.NET Framework 4.6.2 锁定**，传统格式 csproj（非 SDK 风格），目标机无任何运行时安装。
2. **零 NuGet / 零第三方依赖**：引用仅 BCL（WPF 三件套 + System.Windows.Forms + System.Web.Extensions）。
3. **单 exe 拷贝即用**；asInvoker 免管理员；数据文件（`config.json` / `custom-apps.json` / `workflows.json` / `collections.json` / `clipboard-history` / `ai-local.json`）与 exe 同目录。
4. **含中文的源文件必须 UTF-8 with BOM**（.cs / .xaml 一律），否则 csc 按 ANSI 解码、中文字符串全乱。
5. **config.json 键名与 v1 兼容**：沿用 v1 键名；v2 新增键加 `v2.` 前缀；写回保留未知键（`Core/AppConfig.cs` 负责，不许绕过它直写配置文件）。
6. **样式只用令牌**：颜色/字号/间距/圆角/阴影/动效全部走 `Themes/Theme.xaml`；**简洁模式（Theme.Lite.xaml）只允许覆盖「窗口底视觉/阴影/动效」三类令牌**，其余令牌两形态强制同值——保证风格统一的机制，不许在控件里写死颜色绕过。
7. **前台恢复必须走 `Native/Foreground.cs`**（采样验证 + 升档重试 + 落日志），不许裸调 SetForegroundWindow。
8. **关键路径强制打日志**（热键注册、呼出/收起耗时、恢复尝试），日志初始化失败必须静默降级、绝不崩溃。
9. PowerShell 交付脚本 UTF-8 with BOM + `[Console]::OutputEncoding = UTF8`；param 不给依赖 `$PSScriptRoot` 的默认值。
10. 版本号纪律沿用全局约定：`<下一正式号>-devN` 为中间包（用完即作废），正式号只留给真机验证通过的那次构建；发布需用户明确说「可以发布」，远端 tag 一经发布即永久占用。
11. **GitHub Release 信息形式一律按 `docs/release-template.md`**（2026-12-01 起定稿）：标题 `v<版本>`，正文 `# PyTools <版本>` + 修复/新增/改进/升级章节，使用者视角措辞，不含部署环境细节；正文存 `dist/release-notes-<版本>.md`，摘要并入 `docs/release-notes.md`。

## 目录职责

| 路径 | 职责 |
|---|---|
| `src/PyTools/Native/` | Win32 P/Invoke（热键、前台、控制台、ShellLink/lnk 解析、DWM）；纯静态，无 WPF 依赖 |
| `src/PyTools/Core/` | 配置、日志、单实例、自测、启动器（AppIndex/AppScanner/AppLauncher/CustomApps/IconCache/Pinyin）、搜索匹配度（MatchScore）、专属清单态（ModeAlias/ListNav/Favorites/Workflow）、系统注册面（ContextMenuRegistry 右键菜单、Startup 自启） |
| `src/PyTools/Themes/` | 令牌层（基础 + 简洁覆盖） |
| `src/PyTools/Views/` | 共用视图（被多种窗壳复用） |
| `src/PyTools/Windows/` | 窗壳（透明/不透明，不含业务逻辑）+ `SettingsWindow`（设置窗，自身承载表单逻辑，交互只调 Core 的公共入口） |
| `src/PyTools/Tray/` | 托盘与气泡 |
| `src/PyTools/Assets/` | 图标 + 内嵌拼音首字母表（EmbeddedResource，勿改编码） |
| `tools/build.ps1` | 构建（vswhere 定位 MSBuild） |

## 构建与自测

```powershell
.\tools\build.ps1 -Configuration Debug        # 构建
.\src\PyTools\bin\Debug\PyTools.exe --selftest # 逻辑自测（exit 0 = 全过）
.\src\PyTools\bin\Debug\PyTools.exe --debug    # 调试：启动即显示、禁失焦隐藏
.\src\PyTools\bin\Debug\PyTools.exe --debug --query=wx  # 调试 + 呼出即预填搜索词（UI 截图自验结果态）
.\src\PyTools\bin\Debug\PyTools.exe --settings          # 调试：启动即开设置窗口（可加 --settings-page=<tag> 直达分类）
```

专属清单态的截图自验开关（都要配合 `--probe --debug` 用独立单实例锁，且**在呼出之后**执行，否则会被 `ResetForSummon` 清掉）：

```powershell
.\src\PyTools\bin\Debug\PyTools.exe --probe --debug --fav-list --query=图标   # 收藏清单，--query 作过滤词
.\src\PyTools\bin\Debug\PyTools.exe --probe --debug --wf-list  --query=打包   # 工作流清单
.\src\PyTools\bin\Debug\PyTools.exe --probe --debug --fav-window=素材         # 收藏夹配置窗（--fav-window=<new> 开空态）
.\src\PyTools\bin\Debug\PyTools.exe --probe --debug --fav-group=素材          # 组内条目视图
```

动效自验开关（2026-12-02，条目见 `docs/active-task.md`「界面动效优化」）：

```powershell
.\src\PyTools\bin\Debug\PyTools.exe --probe --debug --win-list --toast       # Toast 淡入态
.\src\PyTools\bin\Debug\PyTools.exe --probe --debug --clipboard --query=cl  # 剪贴板视图（--query 预填过滤词）
.\src\PyTools\bin\Debug\PyTools.exe --probe --debug --query=a --action-panel  # 动作面板展开态（自动跳过无动作的内置命令行）
.\src\PyTools\bin\Debug\PyTools.exe --probe --debug --reduce-motion           # 按「系统关闭动画」口径跑，免改系统设置
.\src\PyTools\bin\Debug\PyTools.exe --probe --debug --tool-resize             # 启动 600ms 后切 cron 工具窗，看尺寸过渡
.\src\PyTools\bin\Debug\PyTools.exe --probe --debug --settings                # 设置窗（--settings 单跑会被正式实例的单实例锁挡掉，必须带 --probe）
```

资源管理器快搜窗（`/` 键，独立窗，与主呼出壳无关）——**必须带 `--debug`**，否则走不到自验分支：

```powershell
.\src\PyTools\bin\Debug\PyTools.exe --debug --folder-search=C:\Windows\System32 --folder-query=ms
```

验动效（dev21 起**窗口 rect 恒定**，别再拿它当动效指标）：窗口标题 `PyTools.FolderSearch`；
面板内容变化看日志 `fs body expand/target` 与 `fs header offset`（应恒 −1.0）。
要量化「输入框有没有动」：固定拍窗口底部 200 物理像素那条带，逐帧与稳定后的终帧求平均绝对差
（dev21 实测 ≤0.08，dev20 是 118/85）。`--reduce-motion` 下应在 1 帧内直切。
⚠ 探针脚本必须 `SetProcessDpiAwareness(2)`，否则 `GetWindowRect` 给虚拟化值、截图只剩左上 1/4。

⚠ 动作面板是**独立 Popup HWND**，`PrintWindow` 截主窗截不到它，必须按 PID 枚举窗口另截（宽度 = 300 DIP × 屏缩放）。

🔴 **WPF 的 `Window` 同时动画 `Width` 与 `Height` 只吃一轴**（2026-12-02 逐帧探针实测）：宽度逐帧生效，
高度一路停在上一次布局值、直到动画结束才跳。写本地值也一样。窗口几何补间一律走 Win32 `SetWindowPos`
（物理像素一次写四轴），别再用 `BeginAnimation` 或逐帧赋值去动 `Window.Left/Top/Width/Height`。
同理：`BeginAnimation` 默认 `FillBehavior.HoldEnd`，动画结束后局部赋值 `Opacity` 是**设不进去**的，
补间收尾要 `BeginAnimation(prop, null)` 再落基值。

🔴 **窗口几何补间会把 WPF 动画时钟饿死**（2026-12-03 逐帧探针实测，用户反馈「横移卡顿」的真根因）：
`StepBounds` 里每调一次 `SetWindowPos` 都会强制整窗重新合成，而重新合成又会再次触发
`CompositionTarget.Rendering` → 自激成 3~4ms 一次的整窗重合成风暴。这段期间：
① 窗口边缘照样 60fps 推进（12 步 / 17ms），但同期用 `DoubleAnimation` 驱动的属性只按约 37fps 走（7 步 / 27ms）；
② 风暴更凶时动画时钟**直接停摆**——实测位移在起点冻结 190ms 后一帧跳到终点。
⇒ **与几何补间并存的位移/尺寸动画，一律不要用 `DoubleAnimation`**，改成像 `MotionFx.SlideXY` 那样
按 `CompositionTarget.Rendering` + `Stopwatch` 自己逐帧写值（16ms `DispatcherTimer` 兜底，窗口不可见时 Rendering 会停），
并且**首帧才起表**（切层那一刻 UI 线程还要布局/冻结/起补间 40~55ms，提前起表会被算进时长 → 第一帧就跳到中途）。
另：`StepBounds` 必须节流到 ≥10ms 一次（`BoundsStepMinMs`），否则自激风暴会白烧 CPU 并拖垮同期所有 UI 动画。

🔴 **`BeginAnimation(prop, null)` 会让属性立刻跳回基值**（2026-12-03 踩）：动画期间 `Opacity` 读的是当前动画值，
一撤动画就回到基值（通常是 0）。所以「先撤再补间」的写法等于每次调用都「归零重淡入」——
`MotionFx.Fade` 早先就是这么写的，表现为悬停块每次跨行都消失再亮（用户连报两轮）。
**凡是要从当前状态继续的补间，必须先读有效值、落成基值，再以它为 `From` 起动画。**

🔴 **交回 `SizeToContent=Height` 之前必须先把「待清的内容」清掉**：交回那一刻窗口按当前内容重排，
列表还挂着就又把窗口撑回去（实测退出清单时 626→563→242→**627**→242 的回弹帧，
用户看到的就是「列表项滞留一闪」）。清延迟计时器、清 `ItemsSource` 要挂在收尾回调上，不能靠猜毫秒数。

🔴 **`SizeToContent=Height` 的窗口没有「高度补间」可言**（2026-12-02 第三轮验收踩坑）：内容一变，
WPF 在**下一次布局**就直接把窗口撑到自然高，等补间回调跑起来时 `from` 已经等于 `to`，表现就是直切/闪一下。
要做高度过渡必须**在改内容之前同步冻结**（`SizeToContent=Manual` + `Height=当前 ActualHeight`），
再量自然高、再补。测量口径有两个坑：① `FrameworkElement.DesiredSize` **已含 `Margin`**，再加一次会高出阴影呼吸区（76 DIP）；
② 被窗口高钳着的元素只能靠「无限高 `Measure`」量（星号行在无限约束下按内容自然排布）。
补间期间窗口比内容矮时，星号行会把 `ListBox` 压扁 → 内部滚动条闪一下就消失，需要把列表区 `Height` 钉成自然高、靠 `ClipToBounds` 裁。
**例外：内容本身全是 `Auto` 行时不用钉**（资源管理器快搜窗，2026-12-07）——外层一个 `Border(ClipToBounds)` 动画 `Height`，
内部 `Grid` 的 `Auto` 行在 `Measure` 时拿到的是无限高，自然不会被压扁；这比主搜索的「冻结 + 钉高」省掉一整层协议
（但**别顺手拿这次 `Measure` 的结果当目标高度** —— 里面装着虚拟化列表，见下面那条）。

🔴 **数值补间一律走 `MotionFx.Drive`，别在视图里裸写 `DoubleAnimation`**（2026-12-07）：它按
`CompositionTarget.Rendering` + `Stopwatch` 自帧推进（16ms 定时器兜底、首帧才起表），
正好避开「改窗口尺寸 → 整窗重合成 → 动画时钟饿死」那条死路。`host` 参数是去重键，
同一目标上没走完的补间会被顶掉（不写旧终值，否则两段补间互相打架）。

🔴 **快搜窗（资源管理器 `/`）尺寸与内容彻底解耦：呼出时一次定死窗口，过滤期间只动内容**（2026-12-08 第二十一轮定稿）：
`AllowsTransparency=True` 的窗口每改一次尺寸都要重建整块 redirection surface 并重新光栅化全部视觉
（单次实测 **15~55ms**）。这段时间 HWND 已按新尺寸重排、画面上还是旧尺寸那块表面 —— 底边锚定的内容
会在窗口里「滑一下再归位」，用户报的就是「**不闪了，但列表高度变化时输入框在上下移动**」。
当时探针实测窗口底边恒定 ±1 物理像素、头部偏移恒 −1.0 DIP，**几何完全正确**，动的是渲染。
⇒ 窗口高度 = 头部 + 结果区上限（视图 `BodyCeiling`），`ShowForDirectory` 在 `Opacity=0` 阶段一次算好
（`ApplyWindowSize`）；之后过滤、增删条目、清空**全都不碰窗口几何**。没有 resize 就没有那个窗口期，
连带的 UI 线程 15~55ms 阻塞也一起消失（补间才真跑 60fps）。
⇒ 内容比窗口矮时多出来的是**顶部透明区**：根 `Border` 必须 `VerticalAlignment="Bottom"` 只画自己那块
（默认 `Stretch` 会把底色铺满整窗 = 一大片不透明空白），窗口 `Background="Transparent"`。
⇒ 透明区（alpha=0）本来就不吃鼠标，点上去照旧打到下层窗口 → 本窗失焦收起，手感与「窗口只有内容那么大」一致。
⚠️ 历史路线（别再走）：逐帧一枪 `SetWindowPos` 让窗口跟着内容长/缩（dev17~dev20）。它解决了
「先向下长再弹上去」，代价是每帧 15~55ms 的表面重建 + 内容滑移；方向分流、`_lastCy/_lastY/_lastX` 去重、
`BodyHeightRequest` 闸门都是给这条路线打的补丁，dev21 整段删除（净减 80 余行）。
⚠️ 仍成立的老教训：别用 `SizeToContent` + `SizeChanged → 改 Top`（两步操作，屏幕上看得到「先撑后弹」）；
底边锚点必须等 `Show()` + `UpdateLayout()` 之后再读（之前 `GetWindowRect` 返回的还是**上一屏**的矩形，副屏会钉错）。
⚠️ 「窗口一次撑到目标高 + 内容在里面补间」这个反例依然成立：中间那块是空底色，帧差 `53.8% / 65.0%`。
dev21 能定死窗口，是因为**多出来的部分在顶部且是透明的**，不是被底色填出来的。
⚠️ **补间期撤 `DropShadowEffect` 没有收益**（实测推翻第十九轮结论）：撤不撤都逃不过那次 surface 重建，
却多两次整窗重绘（撤一次、恢复一次），反而更闪。快搜窗已停用。

🔴 **收缩补间在分层窗口上没有好看的时候**（同上）：条目会从贴着输入框那一侧被逐帧吃掉，看起来像
输入框在吞内容。清空查询 / 收结果区一律**直切**。

🔴 **工具视图退回主搜索：落差 > 200 DIP 时不要补间，一枪到位**（2026-12-08 第二十五轮，用户报
「tools 进工具后退出闪」）：补间期窗口还是一整个工具大小，内容已经换成只占 121 DIP 的主搜索空态 ——
剩下那几百 DIP **只有窗口底色**，浅色主题下整块白、深色下整块深灰；逐帧看就是「工具界面先整块空掉、
再慢慢缩成小窗」。判据 `App._toolExitToSummon` + `ToolExitSnapThreshold`（200 DIP），
`format`（531→121）、`cron`（560→121）走 `SnapWindowHeight` / `SnapRestoreBounds` 一帧跳完。
⚠️ 别一刀切：`translate`（192→121）、`clipboard`（165→121）落差小，补间期内容基本铺满，反而更顺。
⚠️ `_toolExitToSummon` 必须在 `ShowShell` 换 Content **之前**算，并在补间的**延迟回调**里消费
（那笔补间是 `DispatcherPriority.Loaded` 延后一拍跑的，在 `ShowShell` 里清会导致永远读不到）。
⚠️ 探针结论：两条入口（tools 列表 / 直接命令）退出的帧序列与高度轨迹**完全一致**，用户感知到的
「只有 tools 入口闪」在逐帧数据里不成立 —— 别照着「入口差异」去改，问题在退出过程本身。

🔴 **隐藏过再呼出的窗口，必须遮住 DWM 那张旧表面**（2026-12-08 第二十二轮，用户报快搜窗「再按 `/`
还是会有上一轮的列表残留闪一下」）：`Hide()` 后 DWM 保留隐藏前那张合成表面，下次 `Show()` 到 WPF
提交首帧之间（几十毫秒）屏幕上就是它。主搜索壳第十五轮已用 `SetWindowRgn` 裁空解决，**快搜窗当时漏了**。
三件事缺一不可：
① `Show()` **之前** `SetWindowRgn(hwnd, CreateRectRgn(0,0,0,0), true)` 把区域裁空（首次显示 DWM 里没有旧表面，不必遮）；
② 呼出起点用 `Opacity = 0.01` 而不是 `0` —— WPF 在 `0` 时**跳过整帧提交**，缓存永远换不掉；
③ 80ms 后 `SetWindowRgn(hwnd, IntPtr.Zero, true)` 恢复再淡入（渲染事件比实际提交早 40~60ms，只能等固定时长）。
收起路径（含 80ms 内按 Esc 的 instant 收起）必须先 `UnparkRegion()` 再 `Hide()`，否则空区域留到下次呼出 =
窗口整个不可见。
⚠️ **「折叠结果区」不等于「清列表」**：收起只是 `PART_Body.Height = 0` + `Collapsed`，
`_shown`（`ItemsSource`）里的旧条目一直挂在可视树上；换目录 / 再呼出时 body 只要短暂可见就会露出来。
`FolderSearchView.Load` 里必须 `_shown.Clear()`。
⚠️ 分层窗口的「白」不一定是渲染缺陷：`.log` 打出 `fs bg header=#FFFFFFFF root=#FFF7F8FA` 就是**浅色主题**
的正常值。判「是不是坏了」先看刷子颜色，别对着截图猜。

🔴 **几何补间的节流判据别用 `Environment.TickCount`**（第二十轮，主壳落位同样适用）：它分辨率 15.6ms，
判 `now - last < 10` 实际等价于「同一 tick 内才拒绝」，几何会退化成每 16~32ms 才落一次
（实测 200ms 展开只发 5 帧，肉眼一跳一跳）。用 `Stopwatch.ElapsedMilliseconds`。

🔴 **`MotionFx.StopDrive` 之后仍会有一帧排队回调执行**（同上）：事件退订只能挡住后续触发，已经进了
Dispatcher 队列的那一拍照跑不误，会在新补间跑到更远处时把旧值写回去（实测 `cy=1097 → 1059 → 1099` 的回退帧）。
`StepDrive` 入口必须查活体（`DriveJobs[host]` 不是自己就丢弃）。


🔴 **虚拟化列表的自然高不能用「`Height=Auto` + `Measure(∞)`」量**（2026-12-08 第十八轮实测）：
`VirtualizingStackPanel` 在无限高约束下只按**当前已实现的那一段**报 `DesiredSize`，与 `Items.Count` 无关。
表现是「同一份查询两次进窗高度不同」：实测敲 `p`（5 条）得 803、改成 `py`（1 条）**完全不缩**、
退格回 `p` 只给 483、再敲 `p` 只给 403 —— 用户看到的就是「有时列表显示不全、有时一大片空白」。
行数与行高都是确定的，**直接乘出来**：`min(条数 × 行高 + 列表内边距, MaxHeight) + 提示条高`；
行高 = 模板里写死的 `Grid Height` + `Layout.ItemMargin` 的上下和。只有「从不虚拟化」的元素（提示条、
空提示）才去 `Measure`，各量一次缓存。
⚠️ 头部面板的分隔线只在某一形态出现时，**必须用内边距把它的高度抵掉**（`BorderThickness 1` ↔ `Padding` 减 1），
否则两种形态差 1 DIP，钉在窗口最底的输入框会随之上下挪。

🔴 **贴屏幕角落的呼出窗，布局方向要按「哪条边固定」来排**（2026-12-07 第十七轮）：快搜窗底边锚定，
输入框就必须钉在最底部（`提示条 → 列表 → 搜索框 → 目录`），否则打字时输入框一路往上跑、视线要追。
主搜索顶边锚定，所以是 `搜索框 → 列表`。改了行序记得同步翻面「哪两个角圆」和分隔线在哪条边。

⚠ **读「当前高度」不要一律用 `ActualHeight`**：补间期间它要等下一次 `Arrange`，会滞后一帧
（表现为打断时从旧值重新起跑、跳一下）。口径：`double.IsNaN(Height) ? ActualHeight : Height`。

⚠ **`ItemContainerStyle` 的 `Setter` 按声明序应用**：附加属性行为在容器 `Loaded` 时读同一样式里**后面**才声明的 Setter，
读到的是默认值（`MotionFx.SuppressHoverRow` 踩过：`RowFade` 在前、`SuppressHoverRow` 在后 → 读到 false，
行自带悬停淡入与滑移块双层叠加 = 闪烁）。判定要放在**事件发生时**，或给属性补变更回调做后置纠正，别在挂载期一次性读。

🔴 **列表高度过渡必须按方向分流**（2026-12-03 第五轮验收）：「变少」只能**直切**（`ListHeightChanged(0, 0)`
交回 `SizeToContent`），补间方向天生会留空白——内容已按新条目数排好、窗口还停在旧高，补间越长空白越久
（用户原话「项目已经变少了、下面一段空白，然后才缩」）。「变多」反着来：不补间就是「长列突然变长」。方向用
**条目数**判断，不要量高度（内容刚换时 `Measure` 链还没失效完，量回来还是旧高）。
剪贴板视图同口径，事件带 `bool shrinking`。

🔴 **UI 线程上不许写「重试 + `Thread.Sleep`」的同步等待**（2026-12-03 第五轮）：`Foreground.Restore` 原为
`3 次尝试 × 5 采样 × 100ms`，恢复验证失败时最坏把消息泵堵 1.5 秒，窗口早已隐藏，表象就是「下次呼出没反应」
（用户报「cron 多次开关后主界面卡住一段时间」，且因取决于焦点竞争而**不易复现**）。采样收紧到 `3×30ms`
并给整条链 300ms 总预算；超过 120ms 记 `WARN`（正常使用也落盘）。同类风险点：`ClipboardHistory.SetClipboardWithRetry`
（5 × 120ms，只在剪贴板被占用时触发）。

⚠ **屏幕 `BitBlt` 拍透明 WPF 壳可能整帧拍空**（只剩壁纸，且连续 6 帧稳定为空，不是偶发）：`IsWindowVisible`
为真、`GetWindowRect` 正常也照样拍空。抓壳内视图一律用 `PrintWindow(PW_RENDERFULLCONTENT)`；
只有抓**独立 Popup HWND**（动作面板）才必须走整屏 `BitBlt`。

🔴 **判「是否白闪」必须用 `GetPixel` 复核，不能只看 `BitBlt` 均值**（2026-12-07 第十四轮，差点据此改错代码）：
DWM 表面重建的瞬间，桌面 DC 的 `BitBlt` 会返回**全白空缓冲区**（采样 mean=255 / stddev=0，稳定复现 3 次），
而同一时刻 `GetPixel` 直接读屏幕三点都是 `(28,33,40)` = `#1C2128` 窗口底色 —— **显示器上是正确的，白帧是抓屏伪影**。
这类伪影与背景色、Topmost、列表刷新、`Opacity` 全部无关，会把人引向「换 Background / 关 DWM 属性 / 加首帧隐藏」
一类无效甚至有害的改法。抓帧判定闪烁：`BitBlt` 找可疑帧 → `GetPixel` 复核同一点位 → 两者不一致即工具伪影。

🔴 **切到另一个窗口时，呼出壳不要淡出**（2026-12-07 第十四轮真根因）：`Motion.HideMs` 的 100ms 淡出期间壳是
半透明的，后台窗口文字透过来糊成一片（逐帧实测 151ms 那一帧：列表 + 后台文字重叠），紧接着壳消失、
新窗口才出现 —— 用户观感就是「打开时闪一下」。`HideSummon(restoreFocus, afterHide, instant: true)` 跳过淡出；
淡出只对「收起回桌面」有意义。

🔴 **从呼出壳打开独立窗口：先转交前台，再藏壳**（2026-12-08 第二十四轮）：用户报「打开设置窗前焦点在主搜索 /
上一个焦点窗口 / 设置窗口之间跳，上一个窗口标题栏颜色闪」。旧写法 `HideSummon(false, () => OpenSettings())`
是**先藏壳、再开窗** —— 壳一 `Hide()`，系统立刻把前台交给 z 序里的下一个窗口（逐 4ms 采 `GetForegroundWindow`
实测有 **20~35ms** 落在非目标窗口上；真机接住的就是上一个应用，标题栏先变活动色再变回去），
设置窗随后再 `Activate()` 抢回来 = 肉眼可见的**第二次**切换。
正解：壳**仍持有前台**时先 `Show()` + `Activate()` 新窗（本进程此刻就是前台，系统必然允许，不需要 Topmost 兜底），
随后再 `HideSummon` —— 壳已经不是前台，藏它不引发任何转移，全程只有 1 次切换（实测 2 次 → 1 次）。
- 配套旗标 `_instantHideOnce`：转交期间任何收起都升格为直切（壳是被新窗顶掉的，淡出会让后台内容糊在新窗上）。
- 壳被新窗顶掉会触发 `Deactivated` 那条收起，所以实现里要能重入（`_hiding` 守卫 + 幂等 `HideSummon`）。
- `ForceFrontOnce`（一拍 Topmost 强露）在这条路径上改成**按需**：`Activate()` 后核 `GetForegroundWindow`，
  没抢到才用 —— 它当初是为了救「藏壳后失去前台权限」那个场景，新顺序下不该常态翻 z 序。

🔴 **DWM 会给新显示的窗口做 ~200ms 整体淡入**（2026-12-07）：这是系统级过渡，WPF 侧改 `Opacity` 治不了。
设置窗一次实测：窗口可见后内容区亮度 27.8 → 45.1 爬了 333ms，期间半透明、后台透出。
开关是 `DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED=3, &1, 4)`。
另：`Window.Loaded` 触发时窗口**已经呈现过一帧**，此刻再把页面 `Opacity` 从 0 拉起来 = 「空壳 → 渐显」，
首次显示必须直切，淡入只留给页内导航切换。

⚠ **`WindowInteropHelper.EnsureHandle()` 之后 `Show()+Activate()` 会抛异常**（2026-12-07）：报
「显示 Window 之前，无法调用 DragMove 或 Activate」。想预热独立窗口就把**构造**提前（开销大头在构建控件），
不要提前建 HWND；并且预热后窗口对象非 null 但未显示，判活一律用 `IsVisible`，别用 `!= null`。

🔴 **首次显示的窗口会先亮一帧纯白**（2026-12-08 第二十三轮，设置窗三条入口都复现）：`Show()` 建好 HWND 后，
到 WPF 提交第一个内容帧之间要经过一次布局 + 光栅化（实测一帧 ~16~70ms），这段屏幕上就是**整块纯白**。
判据（`BitBlt` 同一帧分别拍「窗口内部」与「窗口左侧的桌面」）：窗口块 `255.0 / std 0.00` 而桌面块 `236.9` 正常
⇒ 真白帧；若两者同时变 255 才是抓屏伪影。
- ❌ 改 `Window.Background` 无效（那管的是内容，管不到首帧之前）。
- ❌ 改 `HwndSource.CompositionTarget.BackgroundColor`（默认白）**实测无效**：改完仍是 `255.0 / std 0.00`。
  白块不是 WPF 画的，是 **DWM 给「还没呈现过内容的窗口」垫的白色表面**。
- ✅ 正解：`SourceInitialized` 里 `DwmSetWindowAttribute(hwnd, DWMWA_CLOAK=13, &1, 4)` 把窗口从合成里摘出去，
  `ContentRendered` 后的**下一拍** `CompositionTarget.Rendering`（或 400ms 兜底定时器）再置 0 解除。
  cloak 期间窗口仍 `WS_VISIBLE`、照常渲染、照常收消息，
  `Activate()` 也照常生效（实测 cloak 后前台仍是设置窗），只是屏幕上什么都不出现。
  ⚠ **别在 `ContentRendered` 里直接解**（2026-12-08 复测）：那只代表排版完成，合成表面那一刻可能还是白底 ——
  三次里仍有一次在解除点后露一帧 `255.0 / std 0.00`；多等一帧后连跑 5 次全干净。
- 代价是窗口出现晚 ~40~70ms（原本那段时间在显示白块），观感上就是「直接出现」，没有过渡。
- ⚠ 只做过设置窗（`SettingsWindow`）。`SummonOpaqueWindow`（简洁模式的普通窗口壳）原理相同、还没验，动之前先拍帧。

🔴 **`Hide()` → `Show()` 会先显示 DWM 缓存里的「上一张表面」**（2026-12-07 第十五轮真根因）：
用户报「关闭设置窗后再呼出会闪」，逐帧抓到呼出 10ms 时屏幕上还是上一轮的搜索词 + 选中行，60ms 才变空。
机理：DWM 保留隐藏前最后一张合成表面，`Show()` 后到 WPF 提交新帧之间（实测 40~60ms）显示的就是它。
**普通收起看不出来，因为淡出到 0 再隐藏，缓存表面是透明的；`instant: true` 的瞬间隐藏则缓存完全不透明的一帧。**
几条死路（别再试）：`Opacity = 0`（WPF 整帧跳过提交，缓存不变）、`Opacity = 0.01` + `Loaded` 后淡入
（首帧仍要 40~60ms）、`ContentRendered`（冷启动 9ms 就来，切窗后又迟迟不来）、
`CompositionTarget.Rendering` 数两帧（两次回调实测 3ms 内跑完，帧还没合成）、
给主壳加 `DWMWA_TRANSITIONS_FORCEDISABLED`（旧表面 blit 不算过渡动画）、
把窗口停到屏幕外再落位（有效但屏外渲染被节流，`ContentRendered` 要 150ms）。
**可行解**：呼出瞬间用 `SetWindowRgn(hwnd, CreateRectRgn(0,0,0,0), true)` 把窗口裁成空
（窗口仍在屏内 → WPF 正常按帧渲染，不节流；但一个像素都不画），80ms 后 `SetWindowRgn(hwnd, NULL, true)`
恢复区域再淡入。只对「隐藏过至少一次」的呼出做（首次显示没有旧表面）。

🔴 **失焦收起不要恢复焦点**（2026-12-07 第十五轮）：`Deactivated → HideSummon()` 默认
`restoreFocus: true`，会把「呼出前的前台窗口」`SetForegroundWindow` 回来。用户的动作是**点了另一个窗口**，
那个窗口就是他要的焦点 —— 拉回旧窗口会让几个窗口来回跳。失焦路径必须 `restoreFocus: false`；
Esc 收起保留 `true`（用户主动结束，回原窗口是期望行为）。

🔴 **`ItemsControl.ContainerFromElement` 收到 null 参数会抛 `ArgumentNullException`**（2026-12-03 第五轮抓到，
就是「进列表功能有机率崩溃」的真根因）：`HoverSlider.OnGeneratorStatusChanged` 把
`InputHitTest(p) as DependencyObject` 直接传了进去，鼠标落在列表空白/行间空隙/滚动条上时它就是 null，
而回调本身是在 `MeasureOverrideImpl → ItemContainerGenerator.SetStatus` 里触发的 → 异常从布局里抛出，一次布局报废。
命中测试一律先判 null；并且**这类在布局中途触发的回调体要 `Dispatcher.BeginInvoke(Background)` 挪出布局**，
一拍之后再重新确认生成状态与命中。

⚠ **探针环境的两个盲点**（2026-12-03 实测）：
① `--probe --debug` 冷启动时窗口 **Opacity 停在 0**（没走 `ShowShell` 的淡入），屏幕 `BitBlt` 只拍到壁纸、
`WindowFromPoint` 也命不中它 —— 抓画面必须 `PrintWindow(PW_RENDERFULLCONTENT)`；
② 桌面会话锁屏时 `GetCursorPos` 恒 `0,0`、`SetCursorPos` 返回 0、`OpenInputDesktop` 返回 0，
真实悬停/键盘交互全部无效。跑探针前先确认这两点，否则「验证通过」是假象。
③ **探针脚本必须先声明 DPI 感知**（2026-12-08 第 21 轮踩）：未声明的 python 从 `GetWindowRect`
拿到的是**虚拟化值**——1280×1099 的窗口被报成 640×550，`PrintWindow` 只画出左上四分之一块，
看上去像「窗口尺寸错了」。开头加 `ctypes.windll.shcore.SetProcessDpiAwareness(2)`。
④ **`EnumWindows` 的 ctypes 回调在本机不可靠**（2026-12-08 第 24 轮踩）：回调拿到的句柄再查
`IsWindowVisible` / `GetWindowTextW` 全判空（235 个窗口里「可见有名」为 0），但同一句柄在回调外直接查是正常的。
枚举顶层窗口改用 z 序链：`h = GetTopWindow(None)` → `h = GetWindow(h, GW_HWNDNEXT=2)`；
顺带一提「无主顶层窗口」的判据是 `GetWindow(h, GW_OWNER=4) == 0`，写成 `== h` 会一个都选不出来。

🔴 **输入法预输入只认 `TextComposition` 事件，别用「停手时间」猜**（2026-12-07 三轮实证）：
① 别碰 `WM_IME_*` —— 给窗口 `AddHook` 收 `WM_IME_STARTCOMPOSITION` **收不到**（同一钩子收自定义
`WM_APP` 正常），WPF 在用户钩子之前就把 IME 消息消化了；②「`TextInputUpdate` 只有组字才发」**只对走
composition 的输入法成立**；不建 composition 的输入法（亨利五笔）每键只发 `start` + `input`、无
CompositionText，与英文打字**逐字节相同**；③ **这类输入法拦不住也不该拦**：dev10 试过「`ImeState.On`
+ 非 Alphanumeric + 末尾 ASCII 字母 + 320ms 静默窗」，结果是中文模式下每个字符都延迟、两键间隔大于
静默窗时分别响应、停手后静默窗与 `Ended` 双路径重复刷新 ⇒ 列表弹跳、窗口停在中间态被裁（dev11 整段回退）。
⇒ 宿主无法用时间区分「还在编码」与「已经打完」，只能要求输入法在编码期间维持 `ITfComposition`。

🔴 **别给「窗口几何」加防抖/合并窗——内容和列表必须同一条时间轴**（2026-12-03 第七轮试过，
2026-12-04 第八轮整段回退）：当初为让 `w→wf` 不在中途反向，把「变高」推迟到连打停顿后一次性落地。
三条副作用全中：① 等待期每键同步 `Measure` + 钉高，UI 线程被占，**搜索框光标慢半拍**；
② 等待期 `_lastItemCount` 不更新，变矮被判成变高，**结果变少列表却不变短**；
③ 窗口冻在空态高，列表区没空间，**列表显示不完整**。
⇒ 内容与列表同步：**变矮直切、变高短补间**（`Motion.FilterMs`），不要引入第二套时间轴。
同类启动器（Raycast / Alfred / PowerToys Run / Flow Launcher）都不给窗口高度做补间，高度跟随内容瞬间贴合。

🔴 **变矮直切前必须先解除 `PinListAreaHeight` 的钉高**（2026-12-04 第八轮真根因）：补间期列表被钉成
旧自然高，直切分支只发 `ListHeightChanged(0,0)` 交回 `SizeToContent` —— 窗口按**钉住的旧高**重排，
看起来就是「结果已经变少、列表却不变短」。`ApplyListGeometry` 入口统一
`if (_pinTimer != null) _pinTimer.Stop(); UnpinListAreaHeight();`。

🔴 **换完 `Content` / 清完列表之后不能立刻做「无限高测量」**（2026-12-07 第十三轮真根因）：
此时整棵树的 `DesiredSize` 还停在**上一轮内容**上，量回来就是旧值——实测列表已 `Collapsed`、
子元素 `DesiredSize` 已归零，`ContentGrid.DesiredSize` 仍返回 `183.2`（43 搜索栏 + 112 列表 + 28.2 让位）。
后果：窗口先补到错的目标（313 / 261），再被 `SizeToContent` 拉到真实值（121），看着就是「缩到一半跳一下」。
⇒ 量之前先 `fe.InvalidateMeasure(); _window.UpdateLayout();` 跑一次真实布局（`App.MeasureContentHeight`），
主搜索一律走 `SummonView.ProbeNaturalHeight()`（直接量 `ContentGrid`），不要量 `UserControl` 自己。

🔴 **视图里的「切换期静默旗标」必须罩住整段重置**（2026-12-07 第十三轮）：`ResetForSummon` 早先把
`_resetting = true` 只放在最后一句 `SetListVisible(false)` 之前，而它上面的 `SearchBox.Text = ""`
已经同步触发了列表变空 ⇒ 走的是**正常收起路径**（`DeferCollapse` + 钉高 + 朝收起态补间），
于是从剪贴板/工具按 Esc 回主搜索时，上一轮的搜索结果还挂在搜索框下面跟着窗口一起缩——
用户原话「列表一边收缩一边闪烁」。旗标要 try/finally 罩住整个方法。

🔴 **给浮层让位不能用 `ActualHeight`**（2026-12-07 第十二轮真根因）：提示条刚从 `Collapsed` 变可见时，
`ActualHeight` 还是**上一次 Arrange 的空壳值**（11 DIP = `Padding 5+5` + 上边框 1），真实高 28.2。
拿它去设 `ListArea.Margin.Bottom` 就少让 17.2 DIP → 最后一行被提示条压住、窗口跟着矮 17.2；
而且留白**只在提示条显隐时重算**，算错就一直留着（用户截图里的「列表最后一项显示不全」）。
⇒ 一律 `HintBar.Measure(new Size(∞, ∞))` 后读 `DesiredSize.Height`（主搜索 `UpdateBarReserve` /
剪贴板 `UpdateHintBar` 两处同款）。

🔴 **`InvalidateMeasure()` 只标脏自己，不作废子链**（2026-12-07 第十二轮，同一 bug 的另一半）：
同一 tick 内第二次「无限高 `Measure`」会命中缓存、原样交回上一次的 `DesiredSize`；
`UserControl` 的模板层（`ContentPresenter`）最明显——子元素全 `Collapsed` 了，量回来还是展开时的 629.2，
`ContentGrid.DesiredSize` 停在 551.2 不动。窗口按这个值重排，高度就**永久**偏短/偏长
（快速连打时量成 244.0 而非 261.2，正好少 17.2）。⇒ 换约束重量之前把测量链**整段**作废
（`SummonView.InvalidateSizeChain()`：`RootBorder` / `ContentGrid` / `ListContent` / `ListArea` /
`PART_List` / `HintBar` + 自身），并且**直接量 `ContentGrid`** 而不是量 `UserControl` 自己；
量完再作废一次，别让无限高那次的缓存去参与真实布局。

🔴 **工具尺寸过渡按「左上角锚定」，不要按中心**（2026-12-04 第八轮）：中心锚定会让
「主搜索小窗 → 工具大窗」先上移再展开，与「在 tools 列表里进入工具」的观感不一致。
`TargetRectFor` 改为保持 `Left/Top`、向右下长，只有右下越界才回退。

⚠ **切走主搜索前先清掉它的列表**（2026-12-04 第八轮）：进工具 / 剪贴板 / 设置时 `_view` 只是被换出
`Content`，列表还挂着；ESC 回来会在搜索框下面闪一帧旧结果。
`ShowShell` 里 `if (!ReferenceEquals(content, _view)) _view.PrepareForHide();`

同机测试前必须退出旧版 PyTools v1（全局热键 / 单实例 / 注册表右键三处冲突）。
