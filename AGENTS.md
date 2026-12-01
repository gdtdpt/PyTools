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

同机测试前必须退出旧版 PyTools v1（全局热键 / 单实例 / 注册表右键三处冲突）。
