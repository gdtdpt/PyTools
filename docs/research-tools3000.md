# Tools3000 参考调研（2026-12-07）

对象：<https://github.com/yuan278501381/Tools3000>（v1.6.29 / 2026-12-06 提交，GPL-3.0）。
栈差异先摆明：**C++20 + Rust + Direct2D + WebView2(React) + Slint**，我们 **.NET 4.6.2 / WPF / 零依赖单 exe**。
所以下面按「机制可借 / 数值可借 / 不可借」三级判断，不按「人家有什么我们也抄一个」来列。

调研口径：README 原文 + 源码（`src/ui/*`、`src/search/*`、`ui/src/*`）。每条结论都标了出处文件。

---

## 一句话结论

**它的动效哲学和我们 dev8 收敛到的完全一致，但它的搜索窗形态是另一条路：窗口不跟内容变高，而是固定视口 + 内部滚动 + 可拖拽尺寸。**
我们八轮真机返工全在「`SizeToContent=Height` 窗口怎么跟内容」，它干脆不跟 —— 这是本次调研最值钱的一条。

功能面上最值得借的三样：**系统命令目录**（零成本）、**IME 组字保护**（我们必然有这个 bug）、**粘贴队列 + 秒贴**（剪贴板真实痛点）。

---

## 一、动效

| # | 他们的做法 | 出处 | 我们的现状 | 判断 |
|---|---|---|---|---|
| 1 | 搜索窗**固定视口**（默认 760×520），可拖拽底角/边、可最大化、尺寸记忆；列表在视口内滚动 | `ui/src/SearchApp.tsx`（`windowSize` 默认 760×520、`search.startResize`、`search.getWindowSize/setWindowSize`）、`src/ui/SearchWindow.h` | `SizeToContent=Height` 贴合内容，变高变矮全靠直切/补间 | **值得作为「窗口排布 P0」的候选形态**，见第三节 |
| 2 | 窗口出现**不做动画**：DWM `DWMWA_CLOAK` 隐身热身 → 前端双 `requestAnimationFrame` 确认真实首帧 → 原子揭幕（无淡入、无位移），机械盘兜底 1500ms | `src/ui/SearchWindow.h` L100-190 | `Opacity` 淡入（`Motion.FadeMs` 120） | **不借**（WPF 暖启动已 0 延迟，自绘合成链风险 >> 收益）；但「首帧就绪才出现」的诉求我们靠淡入满足，可接受 |
| 3 | 动效令牌：`--transition-fast 150ms` / `normal 240ms` / `slow 360ms`，统一缓动 `cubic-bezier(.215,.61,.355,1)`；另有 `--ease-spring (.34,1.56,.64,1)`（轻微过冲，给小件）与 `--ease-smooth (.16,1,.3,1)`（极快起步长尾） | `ui/src/index.css` L97-101 | `Motion.ListMs 200 / FilterMs 160 / MoveMs 150 / FadeMs 120 / HoverMs 90`，缓动是 WPF 默认 | **借曲线，不借数值**：把「线性/默认 ease」换成 `EaseSmooth` 语义（起步快、收尾长），窗口与列表统一；小件（徽章、图标）可用轻微过冲 |
| 4 | 临界阻尼物理弹簧 + `DwmFlush` VSync 自帧驱动，220ms 推近 / 180ms 拉回，**0 过冲** | `src/ui/CinemaZoomEngine.h` 头注释 + `stepCriticallyDampedSpring` | `MotionFx.SlideXY`：`CompositionTarget.Rendering` + `Stopwatch` 自帧、线性推进 | **机制相同、曲线可借**：线性推进换临界阻尼，收尾自然且天然无过冲；同样不依赖 WPF 动画时钟（这点两边都踩过） |
| 5 | 查询调度**按代价分级防抖**：文件名 `≤1 字 45ms / 2~3 字 20ms / ≥4 字 16ms`；内容搜索 `≤2 字 500ms / ≥3 字 350ms`；查询编号严格递增供服务端丢过期请求 | `ui/src/searchScheduling.ts`（注释原文：“此前防抖固定 25ms，正常打字间隔基本都超过这个值，等于每敲一字符就发一次查询”） | 每键立即异步过滤 + 立即回贴 + 代号取消 | **反向印证 dev8 决策**：几何跟内容直切，查询防抖只服务 I/O 昂贵路径。将来若做全文搜索，再按它的 350/500ms 分级 |
| 6 | 降级分两类：`prefers-reduced-motion`（全动效 0.01ms）与 `prefers-reduced-transparency`（关背景模糊）各自独立 | `ui/src/index.css` L556-566 | `--reduce-motion` + 简洁模式（Lite 令牌全 0），两类揉在一个模式里 | **可借**：简洁模式现在同时关动效和换视觉；可拆成「减动效」「减透明/阴影」两个独立开关 |
| 7 | Toast 玻璃双态令牌：暗态 bg alpha 0.62/0.56、亮态 0.74/0.66，明令「禁 alpha≥0.85 的死黑膏药块」，带内高光环 | `src/ui/ToastStyle.h` | 提示条走 Theme 令牌 | **可核**：核一下我们提示条/Toast 的透明度与内描边，是否在深色背景上偏「实心块」 |

---

## 二、工具功能

### 值得做（低成本、贴合定位）

| 功能 | 它的实现 | 我们怎么落 |
|---|---|---|
| **系统命令目录** | 37 条：`env / services / devmgmt / ncpa / regedit / cmd / wt / powershell / taskmgr / resmon / perfmon / diskmgmt / compmgmt / eventvwr / gpedit / secpol / mstsc …`，每条带别名 + 图标 + i18n 键（`SystemCommandCatalog.cpp`） | 纯配置表，零依赖。精选 12~18 条（内网 1709 上真会用的），走现有内置命令框架 + `Icons.xaml` |
| **IME 预输入保护** | Esc / ArrowDown 在 `isComposing` 或 `keyCode 229` 时**不处理**，否则打字中途关窗/跳选（`ui/src/searchKeyboard.test.ts` 里 6 条用例专测） | ✅ **已做，dev9**：`Core/ImeGuard.cs` + 三处过滤框接入，见下方「IME 两件事」 |
| **粘贴后秒贴（`Alt+1..9`）** | `Alt+1..9` 直贴；条目显示**真实来源应用彩色图标 + 友好名** | ❌ **2026-12-07 用户否决**：`Alt+数字` 已被其他工具占用，不做秒贴。来源应用图标这一半仍可做 |
| **快捷键冲突检测** | 设置页录入时实时检测冲突并提示 | `RegisterHotKey` 失败已有日志，补成 UI 提示「可能被 X 占用」 |
| **诊断包导出** | 侧栏 Feedback 按钮，**本地先脱敏**（用户名/邮箱/IP/token）再打包最近 1000 行日志 | 我们有 `logs` + `config.json`；加一个「导出诊断包」= 脱敏路径/用户名 + 版本 + DPI/屏数，内网支持场景很实用 |
| **性能基线协议** | 固定场景（冷启/搜索首开/空闲 10 分钟/覆盖层 100 次）+ ETW + P50/P95/max + **首尾泄漏差值**，且有脚本一键跑（`docs/performance-baseline.md`） | 我们已有 `Bench` + `UiLagMonitor`；缺的是「脚本化 + 多次取 P95 + 泄漏差值」这套口径，可照抄场景表 |

### 值得做但要先设计（中等成本）

| 功能 | 它的实现 | 顾虑 |
|---|---|---|
| **粘贴队列** | 攒多条内容逐个粘贴：悬浮胶囊（粘贴下一条 / Tab 连填 / 跳过 / 关闭），`WS_EX_NOACTIVATE` + `MA_NOACTIVATE` **100% 不抢目标焦点**，Direct2D 自绘 | 我们的独立窗壳是这个模式（动作面板已是独立 Popup HWND），技术路径现成；要设计的是「队列状态挂在哪个视图」 |
| **空格快速预览** | 无插件预览 Office/PDF/代码/CAD/PSD/3D/ZIP/字体/媒体（`QuickLookWindow.cpp` 132KB） | 我们零依赖：文本/代码/图片/文件夹清单可行，Office/PDF 不行。做「精简版」先解决 80% |
| **全文搜索** | `content:` 前缀，Rust SIMD 扫 PDF/Office/代码，带高亮片段 + 一键复制行 | 零依赖下只能扫纯文本/代码（PDF 解析要自己写）。**只做纯文本 + 代码**，别承诺 Office |
| **CLI + MCP 暴露工具** | 350KB 纯 Rust 零依赖 CLI + MCP Server，让 Claude/Cursor 直接调本地搜索与内容 | 我们是 .NET：`PyTools.exe --cli <tool> <args>` + stdio MCP 都不难，**和已有 AI 面板天然衔接**，价值很高 |
| **模块独立开关** | 28 项原子能力各自开关，关掉 = 0 进程 / 0 hook / 0 内存（`DEMAND_START`） | 我们部分做到（剪贴板/工作流可关）；可补一页「模块」统一呈现 + 明确「关闭即不建索引/不注册钩子」 |
| **窗口排布数据模型** | Workspaces：**文件夹与 IDE 工程感知**的窗口快照 + 可钉住的快捷中心 + `.lnk` 桌面快捷方式 | 我们不抄 SnapZones/Alt+Tab（超出定位），但 P0 设计稿正缺「按文件夹/工程归类快照」这层，可直接借概念 |

### 附：IME 两件事（结论已落地，dev9）

**① Esc 没问题，虚惊一场。** 查代码时看到 `SummonWindowBase.OnPreviewKeyDown` 只判
`e.Key == Key.Escape`，而 WPF 在中文输入法下把 `Key` 报成 `Key.ImeProcessed`（真实键在
`ImeProcessedKey`），于是怀疑「中文状态下 Esc 会整体失效」。**2026-12-07 用户实测否掉了这个猜测**：
中文输入法下按 Esc 不会连窗口一起收掉、也没有收不掉窗的问题。不修。

**② 预输入期间不该匹配 —— 这是真 bug，已修。** 用户发现「输入法预输入时主界面依然会做匹配」，
并指出 v1 专门做过这个适配（Electron 的 `compositionstart` 期间忽略 input 事件），v2 迁移时漏了。

实测确认的两件事：

- **跨进程投递 `WM_IME_STARTCOMPOSITION` 到窗口，用户钩子收不到**；同一钩子收自定义 `WM_APP`
  消息正常。⇒ WPF 的 `HwndSource` 在用户钩子之前就把 IME 消息消化了，**WM_IME_\* 这条路在 WPF 下走不通**。
- **`TextInputStart` 普通打字也发**（起→止间隔 ~2ms），**`TextInputUpdate` 只有输入法组字才发**
  （打 `w`、`wf` 全程 0 条 update 日志）。⇒ 判定只能靠这两个 + `TextInput`。

实现：新增 `Core/ImeGuard.cs`，三件套——
`TextInputStart` 起、`TextInputUpdate` 续（顺带推后自愈计时）、`TextInput` 止；
「止」在 Preview 侧拿到后**延后一拍**（`DispatcherPriority.Normal`）执行，让 `TextChanged` 先跑完、
`Ended` 拿到最终文本只补一次刷新；兜底：焦点离开立即解除、2.5s 自愈。

接入三处文本即过滤的面：主搜索（`SummonView`）、剪贴板过滤（`ClipboardView`）、动作面板过滤（`ActionPanel`）。
各视图只需两行：入口判 `IsComposing` 挂起、`Ended` 补刷新。

实测（本机 200%，无中文输入法可用，走普通打字对照）：

```
空态 242 → 打 w 立即 1259 → 打 wf 变 731 → 退格清空 242
日志：起 54.257 / 止 54.268 / filter 'w' 54.279（每键只过滤一次，用的是上屏后的最终文本）
```

代价：每个字符的实际过滤晚 ~3ms（同一输入节拍内），换来「组字期间零刷新」。


### 不学（明确写下来，避免以后反复讨论）

| 做法 | 理由 |
|---|---|
| WebView2 + React 前端 | 违背「WPF 单 exe 零部署」；内网 Win10 1709 不保证有 WebView2 运行时 |
| 全局键盘钩子短语展开（Text Expander） | 常驻 `WH_KEYBOARD_LL` + 注入，安全软件易误报，与「零部署、免管理员」冲突。同类需求走工作流 |
| 文件对话框助手（内联搜索条） | 依赖对系统对话框注入 UI，1709↔Win11 差异大、维护成本高 |
| DWM cloak 原子揭幕 | WPF 下要接管合成链，风险远大于收益 |
| 50 语言离线 OCR 模型 / GPU 三级降级 | 模型体积与单 exe 不可兼得；现有本地视觉模型接口够用 |
| 三大件窗口管理套件 | 超出启动器定位 |

---

## 三、窗口形态：看过就够，不改

八轮返工（dev1→dev8）的根因是同一个：**`SizeToContent=Height` 的窗口要跟内容一起变**，而 WPF 在这条路上有一堆硬坑（冻结时机、钉高、测量口径、动画时钟饿死）。

Tools3000 的选择是**不跟**：搜索窗固定 760×520，结果多了在视口里滚，用户想大就自己拖底角（尺寸记忆）。

两条路的产品观感不同：

- **贴合内容**（我们现走 + Raycast/Alfred/Flow Launcher）：空态窗口只有一行高，最省屏幕；代价是每次结果数变化都要动窗口。
- **固定视口**（Tools3000）：窗口像一块「面板」，永远一样大；代价是空态也占 520 高，且必须做内部滚动与虚拟化。

🔴 **2026-12-07 用户决定：列表不改动、窗口不做可改尺寸，这条路关掉。**
留着这条记录只为以后不再重复讨论——发生过的问题是「窗口跟内容」的实现细节，不是在形态上选错。

---

## 四、若要做，建议的落地顺序

1. ~~IME 组字保护~~ → **已做，dev9**（见下节）
2. **系统命令目录**（12~18 条，纯配置）
3. **动效缓动令牌统一**（`EaseSmooth` / `EaseSpring` 两条曲线进 Theme，替换零散 ease）
4. ~~剪贴板秒贴~~（用户否决，`Alt+数字` 被占用）；来源应用图标可单独做
5. **诊断包导出 + 快捷键冲突提示**
6. 再谈：粘贴队列、空格预览、CLI/MCP

---

## 出处

- README（15 模块 / 28 原子能力 / 各模块行为）：<https://github.com/yuan278501381/Tools3000>
- 查询防抖分级：`ui/src/searchScheduling.ts`
- 动效令牌与降级：`ui/src/index.css`（L97-101、L497-566）
- 首帧揭幕与呼出策略：`src/ui/SearchWindow.h`（L100-190）
- 临界阻尼弹簧：`src/ui/CinemaZoomEngine.h`
- 剪贴板弹层策略（失焦白名单、1200ms 粘贴宽限）：`src/ui/ClipboardPopupPolicy.h`
- 粘贴队列胶囊：`src/ui/PasteQueueOverlay.h`
- 系统命令目录：`src/search/SystemCommandCatalog.cpp`
- IME 保护用例：`ui/src/searchKeyboard.test.ts`
- 性能基线协议：`docs/performance-baseline.md`
- Toast 色彩令牌：`src/ui/ToastStyle.h`
