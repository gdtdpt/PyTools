using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PyTools.Native;

namespace PyTools.Core
{
    /// <summary>
    /// --selftest 无界面自测：热键解析、配置兼容、单实例命名、前台恢复干跑、日志。
    /// 结果打 stdout（AttachConsole）与日志文件，exit code 0 = 全部通过。
    /// </summary>
    public static class SelfTest
    {
        private sealed class Result
        {
            public string Name; public bool Passed; public string Detail;
        }

        public static int Run()
        {
            NativeMethods.TryAttachConsole();
            var results = new List<Result>();

            results.Add(Test("热键解析：Ctrl+Shift+Space", () =>
            {
                uint mods, vk; string err;
                if (!HotkeyParser.TryParse("Ctrl+Shift+Space", out mods, out vk, out err)) return err;
                const uint expected = NativeMethods.ModControl | NativeMethods.ModShift;
                return (mods == expected && vk == 0x20) ? null : "mods=" + mods + " vk=" + vk;
            }));

            results.Add(Test("热键解析：非法串被拒绝", () =>
            {
                uint mods, vk; string err;
                return HotkeyParser.TryParse("NotAHotkey", out mods, out vk, out err) ? "非法串解析成功" : null;
            }));

            results.Add(Test("配置：缺文件回退默认值", () =>
            {
                var path = Path.Combine(Path.GetTempPath(), "pytools-selftest-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    var cfg = AppConfig.Load(path);
                    return cfg.Hotkey == "Ctrl+Shift+Space" ? null : "默认热键不符: " + cfg.Hotkey;
                }
                finally { try { File.Delete(path); } catch { } }
            }));

            results.Add(Test("配置：未知键与 v1 键写回保留", () =>
            {
                var path = Path.Combine(Path.GetTempPath(), "pytools-selftest-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    File.WriteAllText(path, "{\"hotkey\":\"Alt+Q\",\"v1onlyKey\":123,\"nested\":{\"a\":1}}");
                    var cfg = AppConfig.Load(path);
                    if (cfg.Hotkey != "Alt+Q") return "hotkey 未读入";
                    cfg.SaveBounds(1, 2, 3, 4);
                    var after = File.ReadAllText(path);
                    if (!after.Contains("v1onlyKey")) return "未知键丢失";
                    if (!after.Contains("nested")) return "嵌套未知键丢失";
                    if (!after.Contains("\"hotkey\":\"Alt+Q\"")) return "已知键被改写";
                    return null;
                }
                finally { try { File.Delete(path); } catch { } }
            }));

            results.Add(Test("简洁模式键：v2.liteMode 读取", () =>
            {
                var path = Path.Combine(Path.GetTempPath(), "pytools-selftest-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    File.WriteAllText(path, "{\"v2.liteMode\":true}");
                    var cfg = AppConfig.Load(path);
                    return cfg.LiteMode ? null : "v2.liteMode 未读入";
                }
                finally { try { File.Delete(path); } catch { } }
            }));

            results.Add(Test("多屏定位：ClampIntoWork 钳制口径", () =>
            {
                var work = new Rect(0, 0, 1920, 1040);
                var inBounds = ScreenLayout.ClampIntoWork(work, 100, 200, 640, 80, 120);
                if (inBounds.Item1 != 100 || inBounds.Item2 != 200) return "屏内位置被误钳";
                var overRight = ScreenLayout.ClampIntoWork(work, 1900, 200, 640, 80, 120);
                if (overRight.Item1 != 1840) return "右溢出未钳: " + overRight.Item1; // 1920-80
                var overBottom = ScreenLayout.ClampIntoWork(work, 100, 1200, 640, 80, 120);
                if (overBottom.Item2 != 920) return "下溢出未钳: " + overBottom.Item2; // 1040-120
                var neg = ScreenLayout.ClampIntoWork(work, -300, -500, 640, 80, 120);
                if (neg.Item1 != -300 || neg.Item2 != -500) return "上/左贴边被误钳"; // 只钳右/下
                var empty = ScreenLayout.ClampIntoWork(Rect.Empty, 50, 60, 640, 80, 120);
                if (empty.Item1 != 50 || empty.Item2 != 60) return "空工作区应原样返回";
                return null;
            }));

            results.Add(Test("多屏定位：TopRightInWork 右上角定位与级联", () =>
            {
                var work = new Rect(0, 0, 1920, 1040);
                var p = ScreenLayout.TopRightInWork(work, 470, 12, 12, 28, 0);
                if (p.Item1 != 1438 || p.Item2 != 12) return "首窗右上角错: " + p.Item1 + "," + p.Item2; // 1920-470-12
                var p2 = ScreenLayout.TopRightInWork(work, 470, 12, 12, 28, 2);
                if (p2.Item1 != 1438 || p2.Item2 != 68) return "级联错位: " + p2.Item1 + "," + p2.Item2; // 12+2*28
                var narrow = ScreenLayout.TopRightInWork(work, 2000, 12, 12, 28, 0);
                if (narrow.Item1 != 0) return "窗宽于工作区应钳到左缘: " + narrow.Item1;
                var deep = ScreenLayout.TopRightInWork(work, 470, 12, 12, 28, 100);
                if (deep.Item2 != 920) return "级联越界未钳: " + deep.Item2; // 1040-120
                var empty = ScreenLayout.TopRightInWork(Rect.Empty, 470, 12, 12, 28, 0);
                if (empty.Item1 != 0 || empty.Item2 != 0) return "空工作区应返回 0,0";
                return null;
            }));

            results.Add(Test("多屏定位：逐屏 DPI 换算（工作区 DIP = 物理 ÷ 该屏 Scale）", () =>
            {
                var screen = new ScreenInfo { Available = true, Work = new Rect(3840, 0, 2560, 1400), Dpi = 144, Scale = 1.5 };
                var dip = ScreenLayout.WorkAreaDip(screen);
                if (Math.Abs(dip.Left - 2560) > 0.001) return "DIP 原点错: " + dip.Left;
                if (Math.Abs(dip.Width - 2560 / 1.5) > 0.001) return "DIP 宽度错: " + dip.Width;
                if (!ScreenLayout.WorkAreaDip(new ScreenInfo()).IsEmpty) return "不可用显示器应返回空";
                // 实机自检：GetDpiForMonitor 返回 0 会让 Scale 变成 0 → 后续除零；区间失真也要报
                var real = ScreenLayout.CursorScreen();
                if (real.Available && (real.Scale < 0.5 || real.Scale > 4.0)) return "实机 Scale 异常: " + real.Scale;
                return null;
            }));

            results.Add(Test("多屏定位：每屏记忆键 = 设备名@整屏物理尺寸", () =>
            {
                var a = new ScreenInfo { Available = true, Device = @"\\.\DISPLAY1", Bounds = new Rect(0, 0, 2736, 1800) };
                var b = new ScreenInfo { Available = true, Device = @"\\.\DISPLAY1", Bounds = new Rect(0, 0, 1920, 1080) };
                var c = new ScreenInfo { Available = true, Device = @"\\.\DISPLAY2", Bounds = new Rect(0, 0, 2736, 1800) };
                if (a.Key == b.Key) return "同设备不同分辨率应产生不同键（改分辨率要回默认位）";
                if (a.Key == c.Key) return "同尺寸不同设备应产生不同键（两屏记忆不得互相污染）";
                if (a.Key != @"\\.\DISPLAY1@2736x1800") return "键格式不符: " + a.Key;
                if (new ScreenInfo().Key != "mon@0x0") return "退化键不符: " + new ScreenInfo().Key;
                return null;
            }));

            results.Add(Test("多屏定位：呼出偏移按屏独立记忆（互不覆盖 / 可整体清除）", () =>
            {
                var path = Path.Combine(Path.GetTempPath(), "pytools-selftest-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    // 旧配置（无偏移键）→ 无记忆
                    File.WriteAllText(path, "{\"v2.pageStep\":5}");
                    var cfg = AppConfig.Load(path);
                    double ox, oy;
                    if (cfg.TryGetSummonOffset(@"\\.\DISPLAY1@2736x1800", out ox, out oy)) return "旧配置不应有记忆";
                    cfg.SaveBounds(1, 2, 640, 420); // 无记忆期间落盘不得凭空写偏移键
                    if (File.ReadAllText(path).Contains("summonOffset")) return "无记忆时被写入了偏移键";
                    // 两块屏各存一份 → 互不覆盖，回读一致
                    cfg.SaveSummonOffset(@"\\.\DISPLAY1@2736x1800", 364, 300);
                    cfg.SaveSummonOffset(@"\\.\DISPLAY2@1280x1024", 320, 300);
                    var reloaded = AppConfig.Load(path);
                    if (!reloaded.TryGetSummonOffset(@"\\.\DISPLAY1@2736x1800", out ox, out oy) || ox != 364 || oy != 300)
                        return "屏1 记忆回读不符: " + ox + "," + oy;
                    if (!reloaded.TryGetSummonOffset(@"\\.\DISPLAY2@1280x1024", out ox, out oy) || ox != 320 || oy != 300)
                        return "屏2 记忆回读不符: " + ox + "," + oy;
                    if (reloaded.SummonOffsetCount != 2) return "记忆条数错: " + reloaded.SummonOffsetCount;
                    var json = File.ReadAllText(path);
                    if (!json.Contains("v2.summonOffsets")) return "偏移键未落盘";
                    if (!json.Contains("\"v2.summonOffsetVer\":3")) return "偏移版本键未落盘";
                    // 恢复默认位置 → 全部清除
                    reloaded.ResetBounds();
                    var cleared = AppConfig.Load(path);
                    if (cleared.SummonOffsetCount != 0) return "ResetBounds 未清偏移";
                    return null;
                }
                finally { try { File.Delete(path); } catch { } }
            }));

            results.Add(Test("多屏定位：旧版全局单一偏移（ver≤2 / 无版本键）作废并清理", () =>
            {
                var path = Path.Combine(Path.GetTempPath(), "pytools-selftest-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    // ver=2 的全局偏移（rc8 语义）：跨屏必然错位，必须作废
                    File.WriteAllText(path, "{\"v2.summonOffsetVer\":2,\"v2.summonOffsetX\":364,\"v2.summonOffsetY\":300,\"windowBounds\":{\"x\":364,\"y\":300,\"width\":640,\"height\":420}}");
                    var cfg = AppConfig.Load(path);
                    double ox, oy;
                    if (cfg.TryGetSummonOffset(@"\\.\DISPLAY1@2736x1800", out ox, out oy)) return "ver=2 的全局偏移未被作废";
                    if (cfg.SummonOffsetCount != 0) return "ver=2 的偏移仍留在记忆里";
                    // 无版本键（rc5 时代）同理
                    File.WriteAllText(path, "{\"v2.summonOffsetX\":10,\"v2.summonOffsetY\":10}");
                    var cfg2 = AppConfig.Load(path);
                    if (cfg2.SummonOffsetCount != 0) return "无版本键的旧偏移未被作废";
                    // 写回时必须顺手清掉旧扁平键，不留语义已废的坐标
                    cfg2.SaveSummonOffset(@"\\.\DISPLAY1@1920x1080", 100, 100);
                    if (File.ReadAllText(path).Contains("v2.summonOffsetX")) return "旧扁平键未清除";
                    return null;
                }
                finally { try { File.Delete(path); } catch { } }
            }));

            results.Add(Test("前台恢复：零句柄 no-op", () =>
            {
                var report = Foreground.Restore(IntPtr.Zero);
                return (report.Restored && report.Attempts == 0) ? null : "attempts=" + report.Attempts;
            }));

            results.Add(Test("前台 capture：句柄合法（空会话为 0 属正常）", () =>
            {
                // 注释与实现曾有矛盾：本意是「空会话句柄 0 合法」，实现却把 0 判成失败，
                // 于是在锁屏 / 无前台窗口时整份自测报红（2026-11-30 修）。
                var handle = Foreground.Capture();
                if (handle == IntPtr.Zero) return null;
                var tid = NativeMethods.GetWindowThreadProcessId(handle, IntPtr.Zero);
                return tid != 0 ? null : "句柄无法解析到线程：" + handle;
            }));

            // ---- M2a 启动器 ----

            results.Add(Test("拼音表：加载与多音字集合", () =>
            {
                if (!Pinyin.Ready) return "内嵌拼音表未加载";
                var zhong = Pinyin.LettersOf('重');
                if (zhong != "ctz") return "重 → " + zhong;
                var chang = Pinyin.LettersOf('长');
                if (chang != "cz") return "长 → " + chang;
                return null;
            }));

            results.Add(Test("拼音表：变体展开", () =>
            {
                var tx = Pinyin.Expand("腾讯会议");
                if (!tx.Contains("txhy")) return "腾讯会议 未含 txhy";
                var cq = Pinyin.Expand("重庆");
                if (!cq.Contains("cq") || !cq.Contains("zq")) return "重庆 变体 = " + string.Join(",", cq);
                var wps = Pinyin.Expand("WPS表格");
                if (!wps.Contains("wpsbg")) return "WPS表格 变体 = " + string.Join(",", wps);
                return null;
            }));

            results.Add(Test("分词：quote-aware splitArgs", () =>
            {
                var tokens = AppLauncher.SplitArgs("a \"b c\" d");
                if (tokens.Count != 3) return "count=" + tokens.Count;
                return tokens[1] == "b c" ? null : "token[1]=" + tokens[1];
            }));

            results.Add(Test("配置：v2.pinyinSearch / v2.pageStep", () =>
            {
                var path = Path.Combine(Path.GetTempPath(), "pytools-selftest-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    File.WriteAllText(path, "{\"v2.pinyinSearch\":false,\"v2.pageStep\":3}");
                    var cfg = AppConfig.Load(path);
                    if (cfg.PinyinSearch) return "pinyinSearch 未读入";
                    if (cfg.PageStep != 3) return "pageStep=" + cfg.PageStep;
                    return null;
                }
                finally { try { File.Delete(path); } catch { } }
            }));

            results.Add(Test("扫描：身份键合并与登记覆盖", () =>
            {
                var root = Path.Combine(Path.GetTempPath(), "pytools-selftest-scan-" + Guid.NewGuid().ToString("N"));
                var path = Path.Combine(Path.GetTempPath(), "pytools-selftest-apps-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    Directory.CreateDirectory(root);
                    var exe = Path.Combine(root, "foo.exe");
                    File.WriteAllText(exe, "dummy"); // 扫描不校验 PE 内容
                    var custom = new CustomApps(path);
                    var added = custom.Add(exe);
                    if (!added.Ok) return "登记失败: " + added.Reason;

                    // 同 target 同 args → 登记覆盖扫描（1 条，IsCustom）
                    var entries = AppScanner.Scan(new List<string> { root }, custom.Load());
                    if (entries.Count != 1) return "合并后 " + entries.Count + " 条（期望 1）";
                    if (!entries[0].IsCustom || entries[0].Name != "foo") return "覆盖未生效: " + entries[0].Name;

                    // 登记副本带参数 → 不同身份键 → 2 条
                    var data = custom.Load();
                    data.Add(new CustomApp { Name = "foo -x", Path = exe, Args = "-x", AddedAt = added.Path });
                    var two = AppScanner.Scan(new List<string> { root }, data);
                    if (two.Count != 2) return "带参副本后 " + two.Count + " 条（期望 2）";
                    return null;
                }
                finally
                {
                    try { Directory.Delete(root, true); } catch { }
                    try { File.Delete(path); } catch { }
                }
            }));

            results.Add(Test("启动：死条目移除登记（v1 1.8.1 语义）", () =>
            {
                var path = Path.Combine(Path.GetTempPath(), "pytools-selftest-dead-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    var custom = new CustomApps(path);
                    var ghost = Path.Combine(Path.GetTempPath(), "pytools-selftest-ghost-" + Guid.NewGuid().ToString("N") + ".exe");
                    File.WriteAllText(ghost, "dummy");
                    custom.Add(ghost); // 先登记真实存在的目标，再删除模拟"目标已消失"
                    var entry = new AppEntry { Name = "ghost", Path = ghost, TargetPath = ghost, IsCustom = true };
                    File.Delete(ghost);
                    var result = AppLauncher.Open(entry, new List<string>(), custom);
                    if (result == null || !result.Ok || !result.RemovedDeadEntry) return "未按移除语义返回";
                    if (custom.Load().Count != 0) return "登记未被移除";
                    return result.Message.Contains("移除") ? null : "提示文案: " + result.Message;
                }
                finally { try { File.Delete(path); } catch { } }
            }));

            results.Add(Test("启动：lnk 带参条目的启动依据取解析后真实目标", () =>
            {
                var lnk = new AppEntry
                {
                    Name = "Google Chrome",
                    Path = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Google Chrome.lnk",
                    TargetPath = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                    Args = "--source-shortcut-location=start-menu"
                };
                var real = AppLauncher.RealTarget(lnk);
                if (real == null || !real.EndsWith("chrome.exe", StringComparison.OrdinalIgnoreCase))
                    return "lnk 未取到真实目标: " + (real ?? "null");

                // 登记条目与扫描到的 exe 条目 Path==TargetPath，不应产生额外跳转
                var exe = new AppEntry { Path = @"C:\Apps\demo.exe", TargetPath = @"C:\Apps\demo.exe" };
                if (AppLauncher.RealTarget(exe) != null) return "exe 条目不应返回真实目标";

                // 未展开环境变量 / 空目标 → 不可用
                var env = new AppEntry { Path = @"C:\x\a.lnk", TargetPath = @"%ProgramFiles%\Google\Chrome\Application\chrome.exe" };
                if (AppLauncher.RealTarget(env) != null) return "未展开环境变量被当作真实目标";
                if (AppLauncher.RealTarget(new AppEntry { Path = @"C:\x\a.lnk" }) != null) return "空目标应返回 null";
                return null;
            }));

            results.Add(Test("启动：lnk 目标缺失按「目标不存在」处理（不再对 lnk 报 193）", () =>
            {
                var root = Path.Combine(Path.GetTempPath(), "pytools-selftest-lnk-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(root);
                    var lnk = Path.Combine(root, "Chrome.lnk");
                    File.WriteAllText(lnk, "dummy lnk");       // 只为让 lnk 本体存在
                    var gone = Path.Combine(root, "chrome.exe"); // 目标不存在
                    var entry = new AppEntry { Name = "Chrome", Path = lnk, TargetPath = gone, Args = "--source-shortcut-location=start-menu" };
                    var custom = new CustomApps(Path.Combine(Path.GetTempPath(), "pytools-selftest-none-" + Guid.NewGuid().ToString("N") + ".json"));
                    var result = AppLauncher.Open(entry, new List<string> { root }, custom);
                    if (result == null) return "目标缺失却报告启动成功";
                    if (result.Ok) return "目标缺失不应返回 Ok";
                    return result.Message.Contains("目标不存在") ? null : "文案: " + result.Message;
                }
                finally { try { Directory.Delete(root, true); } catch { } }
            }));

            results.Add(Test("授权：IsKnownApp 根目录前缀判定", () =>
            {
                var root = Path.Combine(Path.GetTempPath(), "pytools-selftest-known-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(root);
                    var inside = Path.Combine(root, "app.exe");
                    var custom = new CustomApps(Path.Combine(Path.GetTempPath(), "pytools-selftest-none-" + Guid.NewGuid().ToString("N") + ".json"));
                    if (!AppLauncher.IsKnownApp(inside, new List<string> { root }, custom)) return "根内未授权";
                    if (AppLauncher.IsKnownApp(inside + ".bak", new List<string> { root }, custom)) return "非法扩展名被授权";
                    var outside = Path.Combine(Path.GetTempPath(), "outside.exe");
                    if (AppLauncher.IsKnownApp(outside, new List<string> { root }, custom)) return "根外被授权";
                    return null;
                }
                finally { try { Directory.Delete(root, true); } catch { } }
            }));

            results.Add(Test("登记：目录目标返回 not-file（v1 语义）", () =>
            {
                var path = Path.Combine(Path.GetTempPath(), "pytools-selftest-dir-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    var custom = new CustomApps(path);
                    var result = custom.Add(Path.GetTempPath()); // 目录
                    return !result.Ok && result.Reason == "not-file" ? null : "reason=" + result.Reason;
                }
                finally { try { File.Delete(path); } catch { } }
            }));

            results.Add(Test("右键菜单：期望命令串与实况查询（只读）", () =>
            {
                var command = ContextMenuRegistry.ExpectedCommand();
                if (!command.StartsWith("\"") || !command.EndsWith("\" \"--add-app=%1\""))
                    return "command 格式异常: " + command;
                // Configured() 只读查询 HKCU，不写注册表；当前值不作为断言（随用户开关变化）
                ContextMenuRegistry.Configured();
                return null;
            }));

            results.Add(Test("自启：Run 项命令串格式（只读）", () =>
            {
                var value = Startup.CommandValue();
                return value.StartsWith("\"") && value.EndsWith("\"") && value.Length > 4 ? null : "value=" + value;
            }));

            results.Add(Test("自启：历史残留键名判定（S10）", () =>
            {
                if (!Startup.IsLegacyName("electron.app.pytools-1.6.0")) return "v1 版本漂移键应判为残留";
                if (!Startup.IsLegacyName("app.pytools")) return "v1 简式键应判为残留";
                if (Startup.IsLegacyName("PyTools")) return "本应用键名不得判为残留";
                if (Startup.IsLegacyName("pytools")) return "仅大小写不同视同本应用键名";
                if (Startup.IsLegacyName("OneDrive") || Startup.IsLegacyName("") || Startup.IsLegacyName(null))
                    return "无关键名/空名误判为残留";
                return null;
            }));

            results.Add(Test("单实例：add-app payload 文件写入与清理", () =>
            {
                var file = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, SingleInstance.AddAppFileName);
                try
                {
                    var payload = Path.Combine(Path.GetTempPath(), "probe.exe");
                    SingleInstance.SignalAddApp(payload); // 无首实例时信号 Set 失败，但文件应已写出
                    if (!File.Exists(file)) return "payload 文件未写出";
                    var text = File.ReadAllText(file);
                    return text == payload ? null : "payload 内容不符: " + text;
                }
                finally { try { File.Delete(file); } catch { } }
            }));

            // ---- M3 剪贴板历史 ----

            results.Add(Test("热键解析：Win+V / Alt+B", () =>
            {
                uint mods, vk; string err;
                if (!HotkeyParser.TryParse("Win+V", out mods, out vk, out err)) return "Win+V: " + err;
                if (mods != NativeMethods.ModWin || vk != 0x56) return "Win+V -> mods=" + mods + " vk=" + vk;
                if (!HotkeyParser.TryParse("Alt+B", out mods, out vk, out err)) return "Alt+B: " + err;
                return (mods == NativeMethods.ModAlt && vk == 0x42) ? null : "Alt+B -> mods=" + mods + " vk=" + vk;
            }));

            results.Add(Test("配置：剪贴板默认值（键位留空 / 未启用 / 隐私过滤开）", () =>
            {
                var path = Path.Combine(Path.GetTempPath(), "pytools-selftest-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    var cfg = AppConfig.Load(path);
                    if (cfg.ClipboardHotkey != "") return "默认热键应为空串，实为: " + cfg.ClipboardHotkey;
                    if (cfg.ClipboardHotkeyEnabled) return "默认应为未启用";
                    return cfg.ClipboardPrivacyFilter ? null : "默认应开启隐私过滤";
                }
                finally { try { File.Delete(path); } catch { } }
            }));

            results.Add(Test("配置：已有剪贴板键位原样读取（不迁移不改判）", () =>
            {
                var path = Path.Combine(Path.GetTempPath(), "pytools-selftest-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    File.WriteAllText(path, "{\"clipboardHotkey\":\"Alt+B\",\"clipboardHotkeyEnabled\":true}");
                    var cfg = AppConfig.Load(path);
                    if (cfg.ClipboardHotkey != "Alt+B") return "键位被改写: " + cfg.ClipboardHotkey;
                    return cfg.ClipboardHotkeyEnabled ? null : "启用状态丢失";
                }
                finally { try { File.Delete(path); } catch { } }
            }));

            results.Add(Test("剪贴板：文本捕获与同内容去重", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var history = new ClipboardHistory(dir);
                    string reason;
                    var data = new DataObject();
                    data.SetData(DataFormats.UnicodeText, "hello world");
                    if (history.Capture(data, out reason) == null) return "首次未捕获: " + reason;
                    if (history.Records.Count != 1) return "count=" + history.Records.Count;
                    if (history.Capture(data, out reason) != null || reason != "duplicate") return "重复未判重: " + reason;
                    return history.Records.Count == 1 ? null : "判重后 count=" + history.Records.Count;
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("剪贴板：超 100 条淘汰最旧", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var history = new ClipboardHistory(dir);
                    string reason;
                    for (var i = 0; i <= ClipboardHistory.MaxRecords; i++)
                    {
                        var data = new DataObject();
                        data.SetData(DataFormats.UnicodeText, "t" + i);
                        history.Capture(data, out reason);
                    }
                    if (history.Records.Count != ClipboardHistory.MaxRecords) return "count=" + history.Records.Count;
                    foreach (var record in history.Records)
                        if (record.Text == "t0") return "最旧记录未被淘汰";
                    var tail = history.Records[history.Records.Count - 1].Text;
                    return tail == "t1" ? null : "尾部应为 t1，实为 " + tail;
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("剪贴板：超长文本整条不记录", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var history = new ClipboardHistory(dir);
                    string reason;
                    var data = new DataObject();
                    data.SetData(DataFormats.UnicodeText, new string('x', (int)ClipboardHistory.MaxTextChars + 1));
                    var record = history.Capture(data, out reason);
                    if (record != null) return "超长文本被记录";
                    return reason == "text-too-large" ? null : "reason=" + reason;
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("剪贴板：隐私格式拦截与开关", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var history = new ClipboardHistory(dir) { PrivacyFilter = true };
                    string reason;
                    var data = new DataObject();
                    data.SetData(DataFormats.UnicodeText, "secret");
                    data.SetData(ClipboardHistory.ExcludeFormat, 1);
                    if (history.Capture(data, out reason) != null) return "隐私格式未被拦截";
                    if (reason != "privacy-exclude") return "reason=" + reason;
                    history.PrivacyFilter = false;
                    return history.Capture(data, out reason) != null ? null : "开关关闭后仍被拦截: " + reason;
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("剪贴板：图片捕获、PNG 落盘、缩略图解码", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var history = new ClipboardHistory(dir);
                    string reason;
                    var data = new DataObject();
                    data.SetData(DataFormats.Bitmap, new WriteableBitmap(8, 6, 96, 96, PixelFormats.Bgr32, null));
                    var record = history.Capture(data, out reason);
                    if (record == null) return "图片未捕获: " + reason;
                    if (record.Kind != ClipKind.Image) return "类型=" + record.Kind;
                    if (!File.Exists(history.ImageFile(record.Id))) return "PNG 未落盘";
                    var thumb = history.GetThumbnail(record);
                    if (thumb == null) return "缩略图解码失败";
                    if (thumb.PixelWidth > ClipboardHistory.ThumbDecodeEdge) return "缩略图未缩放: " + thumb.PixelWidth;
                    return record.Subtitle.Length > 0 ? null : "副标题为空";
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("剪贴板：无效 alpha 校正（a=0 且 RGB 完好 → 不透明，有效 alpha 不动）", () =>
            {
                const int width = 8, height = 6, stride = width * 4;
                // 模拟坏 DIB：RGB 有内容、alpha 全 0
                var pixels = new byte[stride * height];
                for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 30; pixels[i + 1] = 120; pixels[i + 2] = 200; pixels[i + 3] = 0; }
                var broken = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
                var fixedImage = ClipboardHistory.CoerceBrokenAlpha(broken);
                var check = new byte[stride * height];
                fixedImage.CopyPixels(check, stride, 0);
                for (var i = 3; i < check.Length; i += 4)
                    if (check[i] != 255) return "a=0 未校正为不透明";
                if (check[0] != 30 || check[2] != 200) return "RGB 内容被破坏";

                // 有效 alpha（部分透明）应原样保留，不被强制
                var validPixels = new byte[stride * height];
                for (var i = 0; i < validPixels.Length; i += 4) { validPixels[i] = 1; validPixels[i + 3] = 128; }
                var valid = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, validPixels, stride);
                var untouched = ClipboardHistory.CoerceBrokenAlpha(valid);
                var check2 = new byte[stride * height];
                untouched.CopyPixels(check2, stride, 0);
                return check2[3] == 128 ? null : "有效 alpha 被改写: " + check2[3];
            }));

            results.Add(Test("剪贴板：存量坏 PNG 惰性修复（缩略图触发重写 + sha1 更新）", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var images = Path.Combine(dir, "clipboard-history", "images");
                    Directory.CreateDirectory(images);
                    // 构造坏 PNG：Bgra32 RGB 内容 + alpha 全 0
                    const int width = 40, height = 30, stride = width * 4;
                    var pixels = new byte[stride * height];
                    for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 10; pixels[i + 1] = 20; pixels[i + 2] = 30; pixels[i + 3] = 0; }
                    var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(source));
                    byte[] brokenPng;
                    using (var stream = new MemoryStream()) { encoder.Save(stream); brokenPng = stream.ToArray(); }
                    File.WriteAllBytes(Path.Combine(images, "img-broken.png"), brokenPng);
                    File.WriteAllText(Path.Combine(dir, "clipboard-history.json"),
                        "{\"version\":1,\"records\":[{\"id\":\"img-broken\",\"type\":\"image\",\"createdAt\":1,\"updatedAt\":2,\"imageFile\":\"img-broken.png\"}]}");

                    var history = new ClipboardHistory(dir);
                    var record = history.Records[0];
                    var thumb = history.GetThumbnail(record);
                    if (thumb == null) return "缩略图解码失败";

                    // 磁盘 PNG 应已重写为不透明，且 RGB 内容保留
                    var redecoded = new BitmapImage();
                    redecoded.BeginInit();
                    redecoded.UriSource = new Uri(history.ImageFile("img-broken"), UriKind.Absolute);
                    redecoded.CacheOption = BitmapCacheOption.OnLoad;
                    redecoded.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                    redecoded.EndInit();
                    var stride2 = redecoded.PixelWidth * 4;
                    var check = new byte[stride2 * redecoded.PixelHeight];
                    redecoded.CopyPixels(check, stride2, 0);
                    for (var i = 3; i < check.Length; i += 4)
                        if (check[i] != 255) return "PNG 未修复为不透明";
                    if (check[0] != 10 || check[2] != 30) return "修复后 RGB 内容被破坏";
                    var sha1 = ClipboardHistory.Sha1Hex(File.ReadAllBytes(history.ImageFile("img-broken")));
                    return record.ImageSha1 == sha1 ? null : "sha1 未同步更新";
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("剪贴板：预览截断到 200 字", () =>
            {
                var record = new ClipRecord { Kind = ClipKind.Text, Text = new string('a', 300) };
                var preview = record.Preview;
                if (preview.Length != ClipboardHistory.MaxPreviewChars + 1) return "len=" + preview.Length;
                return preview.EndsWith("…") ? null : "缺少省略号";
            }));

            results.Add(Test("剪贴板：v1 数据兼容 + 孤儿 PNG 清理", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var images = Path.Combine(dir, "clipboard-history", "images");
                    Directory.CreateDirectory(images);
                    var png = MakePngBytes();
                    File.WriteAllBytes(Path.Combine(images, "img1.png"), png);
                    File.WriteAllBytes(Path.Combine(images, "orphan.png"), png);
                    File.WriteAllText(Path.Combine(dir, "clipboard-history.json"),
                        "{\"version\":1,\"records\":["
                        + "{\"id\":\"t1\",\"type\":\"text\",\"createdAt\":1,\"updatedAt\":3,\"text\":\"hi\"},"
                        + "{\"id\":\"img1\",\"type\":\"image\",\"createdAt\":1,\"updatedAt\":2,\"imageFile\":\"img1.png\"},"
                        + "{\"id\":\"bad\",\"type\":\"unknown\"}]}");

                    var history = new ClipboardHistory(dir);
                    if (history.Records.Count != 2) return "记录数=" + history.Records.Count;
                    if (history.Records[0].Id != "t1") return "排序错，首位=" + history.Records[0].Id;
                    if (File.Exists(Path.Combine(images, "orphan.png"))) return "孤儿 PNG 未清理";
                    return File.Exists(Path.Combine(images, "img1.png")) ? null : "有效 PNG 被误删";
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("VSCode 项目：file URI 解析（盘符大写 / 百分号解码）", () =>
            {
                var a = VscProjects.UriToPath("file:///c%3A/Users/me/My%20Code");
                if (a != @"C:\Users\me\My Code") return "解析结果=" + a;
                if (VscProjects.UriToPath("https://example.com/x") != null) return "非 file URI 未拒绝";
                return VscProjects.UriToPath("file:///d%3A/proj") == @"D:\proj" ? null : "D 盘解析失败";
            }));

            results.Add(Test("VSCode 项目：读取 workspaceStorage（mtime 降序 / 去重 / 多根工作区）", () =>
            {
                var root = Path.Combine(Path.GetTempPath(), "pytools-selftest-vsc-" + Guid.NewGuid().ToString("N"));
                try
                {
                    var s1 = Path.Combine(root, "s1");
                    var s2 = Path.Combine(root, "s2");
                    var s3 = Path.Combine(root, "s3");
                    foreach (var dir in new[] { s1, s2, s3 }) Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(s1, "workspace.json"), "{\"folder\":\"file:///c%3A/dev%2Falpha\"}");
                    File.WriteAllText(Path.Combine(s2, "workspace.json"), "{\"folder\":\"file:///c%3A/dev%2Falpha\"}");
                    File.WriteAllText(Path.Combine(s3, "workspace.json"), "{\"workspace\":\"file:///c%3A/dev%2Fbeta%2Fbeta.code-workspace\"}");
                    // 同目录只留最近一次：mtime s1 > s3 > s2
                    Directory.SetLastWriteTimeUtc(s1, new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc));
                    Directory.SetLastWriteTimeUtc(s2, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                    Directory.SetLastWriteTimeUtc(s3, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));

                    var list = VscProjects.LoadFrom(root);
                    if (list.Count != 2) return "条目数=" + list.Count;
                    if (list[0].Title != "alpha") return "排序错，首位=" + list[0].Title;
                    if (list[1].WorkspaceFile.Length == 0) return "多根工作区未识别";
                    if (list[1].Title != "beta") return "工作区标题=" + list[1].Title;
                    return list[1].Path.EndsWith("beta", StringComparison.OrdinalIgnoreCase) ? null : "工作区目录=" + list[1].Path;
                }
                finally { TryDeleteDir(root); }
            }));

            results.Add(Test("Git Bash：检测结果自洽（未安装可为 null，不得误判 WSL）", () =>
            {
                var root = TerminalLauncher.DetectGitBash();
                if (root == null) return null; // 未安装是合法结果
                if (!TerminalLauncher.LooksLikeGitRoot(root)) return "命中但不像 Git 安装根：" + root;
                if (root.IndexOf("System32", StringComparison.OrdinalIgnoreCase) >= 0) return "误判为 WSL bash：" + root;
                return null;
            }));

            results.Add(Test("管理员运行动作：仅 cmd/powershell 条目提供（lnk 展开目标判定）", () =>
            {
                var cmd = new AppEntry { Name = "cmd", Path = @"C:\Windows\System32\cmd.exe", TargetPath = @"C:\Windows\System32\cmd.exe" };
                if (!AppLauncher.IsElevatableTerminal(cmd)) return "cmd.exe 应提供管理员运行";
                var ps = new AppEntry { Name = "powershell", Path = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe" };
                if (!AppLauncher.IsElevatableTerminal(ps)) return "powershell.exe 应提供管理员运行";
                var lnk = new AppEntry { Name = "命令提示符", Path = @"C:\ProgramData\cmd.lnk", TargetPath = @"C:\Windows\System32\cmd.exe" };
                if (!AppLauncher.IsElevatableTerminal(lnk)) return "lnk 展开到 cmd.exe 应提供管理员运行";
                var notepad = new AppEntry { Name = "notepad", Path = @"C:\Windows\System32\notepad.exe" };
                if (AppLauncher.IsElevatableTerminal(notepad)) return "普通应用不应提供管理员运行";
                var command = new AppEntry { Name = "vsc", IsCommand = true, Path = @"C:\Windows\System32\cmd.exe" };
                if (AppLauncher.IsElevatableTerminal(command)) return "内置命令条目不应提供管理员运行";
                return null;
            }));

            results.Add(Test("内置命令：vsc 别名精确/前缀命中，无关查询不误命中", () =>
            {
                var exact = BuiltinCommands.Match("vsc");
                if (exact == null || !exact.IsCommand || exact.CommandId != "vsc") return "精确别名未命中";
                if (exact.Name.Length == 0 || exact.TargetPath.Length == 0) return "标题/副标题为空";
                var prefix = BuiltinCommands.Match("vs");
                if (prefix == null || prefix.CommandId != "vsc") return "前缀匹配失败";
                return BuiltinCommands.Match("zzz") == null ? null : "无关查询误命中";
            }));

            results.Add(Test("内置命令：剪贴板唤醒词（clipboard/剪贴板/标题拼音首字母）命中", () =>
            {
                var full = BuiltinCommands.Match("clipboard");
                if (full == null || !full.IsCommand || full.CommandId != "clipboard") return "clipboard 未命中";
                var prefix = BuiltinCommands.Match("clip");
                if (prefix == null || prefix.CommandId != "clipboard") return "前缀 clip 未命中";
                var cn = BuiltinCommands.Match("剪贴板");
                if (cn == null || cn.CommandId != "clipboard") return "中文别名未命中";
                if (Pinyin.Ready)
                {
                    var initials = BuiltinCommands.Match("jtbjl");
                    if (initials == null || initials.CommandId != "clipboard") return "标题拼音首字母未命中";
                }
                return BuiltinCommands.Match("vsc").CommandId == "vsc" ? null : "vsc 被误改";
            }));

            results.Add(Test("内置命令：format 同词双条目（面板在前、动作在后）", () =>
            {
                var all = BuiltinCommands.MatchAll("format");
                if (all.Count != 2) return "期望 2 条，实际 " + all.Count;
                if (all[0].CommandId != "format" || all[1].CommandId != "format-clipboard")
                    return "顺序错误：" + all[0].CommandId + "," + all[1].CommandId;
                var cn = BuiltinCommands.MatchAll("格式化");
                if (cn.Count != 2 || cn[0].CommandId != "format") return "中文词双条目未命中";
                return null;
            }));

            results.Add(Test("内置命令：tools 工具列表入口与 FilterToolList 口径", () =>
            {
                var entry = BuiltinCommands.Match("tools");
                if (entry == null || entry.CommandId != "tools") return "tools 入口未命中";
                var cn = BuiltinCommands.Match("工具");
                if (cn == null || cn.CommandId != "tools") return "中文别名「工具」未命中";

                var all = BuiltinCommands.All();
                var filtered = BuiltinCommands.FilterToolList("");
                if (filtered.Count != all.Count) return "空查询应列全部";
                foreach (var item in filtered)
                    if (item.CommandId == "tools") return "工具列表不应包含自身";
                if (!filtered.Any(e => e.CommandId == "clipboard")) return "工具清单缺剪贴板记录";
                if (Pinyin.Ready)
                {
                    var initials = BuiltinCommands.FilterToolList("jtbjl");
                    if (!initials.Any(e => e.CommandId == "clipboard")) return "工具列表拼音首字母未命中";
                }
                var cn2 = BuiltinCommands.FilterToolList("正则");
                if (!cn2.Any(e => e.CommandId == "regex")) return "工具列表中文别名未命中";
                var bySubtitle = BuiltinCommands.FilterToolList("json");
                if (!bySubtitle.Any(e => e.CommandId == "format")) return "副标题子串未命中";
                return null;
            }));

            results.Add(Test("内置命令：图标资源键全覆盖（Icons.xaml 与条目一一对应）", () =>
            {
                var icons = new ResourceDictionary { Source = new Uri("pack://application:,,,/Themes/Icons.xaml") };
                foreach (var command in BuiltinCommands.All())
                {
                    if (command.IconKey.Length == 0) return "工具缺图标键: " + command.CommandId;
                    if (!(icons[command.IconKey] is Geometry)) return "图标键无对应几何: " + command.IconKey;
                }
                var toolList = BuiltinCommands.Match("tools");
                if (toolList.IconKey.Length != 0) return "工具列表入口不应有图标（走首字回退）";
                return null;
            }));

            results.Add(Test("StructuredFormats：JSON 格式化 2 空格 / 压缩（键序保持）", () =>
            {
                var fmt = StructuredFormats.Process("{\"b\":1,\"a\":[1,2],\"s\":\"x\\n\\\"y\\\"\"}", "format", "auto", "2");
                var expect = "{\n  \"b\": 1,\n  \"a\": [\n    1,\n    2\n  ],\n  \"s\": \"x\\n\\\"y\\\"\"\n}";
                if (fmt.Format != "json" || fmt.Output != expect) return "格式化输出不符:\n" + fmt.Output;
                var min = StructuredFormats.Process("{\n  \"b\": 1,\n  \"a\": [1, 2]\n}", "minify", "json", "2");
                if (min.Output != "{\"b\":1,\"a\":[1,2]}") return "压缩输出不符: " + min.Output;
                var tab = StructuredFormats.Process("{\"a\":1}", "format", "auto", "tab");
                if (tab.Output != "{\n\t\"a\": 1\n}") return "Tab 缩进不符: " + tab.Output;
                return null;
            }));

            results.Add(Test("StructuredFormats：XML 保真格式化（注释/CDATA/混合内容）与压缩", () =>
            {
                var fmt = StructuredFormats.Process(
                    "<root><a x=\"1\">text</a><!-- 注释 --><![CDATA[cdata<raw>]]><b/></root>", "format", "auto", "2");
                var expect = "<root>\n  <a x=\"1\">text</a>\n  <!-- 注释 -->\n  <![CDATA[cdata<raw>]]>\n  <b/>\n</root>";
                if (fmt.Format != "xml" || fmt.Output != expect) return "格式化输出不符:\n" + fmt.Output;
                var min = StructuredFormats.Process(
                    "<root>\n  <a x = \"1\" > text </a>\n</root>", "minify", "xml", "2");
                if (min.Output != "<root><a x=\"1\"> text </a></root>") return "压缩输出不符: " + min.Output;
                return null;
            }));

            results.Add(Test("StructuredFormats：非法输入抛 FormatException（v1 语义）", () =>
            {
                try { StructuredFormats.Process("{bad json", "format", "auto", "2"); return "JSON 未报错"; }
                catch (FormatException) { }
                try { StructuredFormats.Process("<a><b></a>", "format", "auto", "2"); return "XML 层级未报错"; }
                catch (FormatException) { }
                try { StructuredFormats.Process("", "format", "auto", "2"); return "空串未报错"; }
                catch (FormatException) { }
                return null;
            }));

            results.Add(Test("TextEncoders：URL 保留字符集与往返（对齐 JS encodeURIComponent）", () =>
            {
                var enc = TextEncoders.Convert("中文 a!~*'()-._", "url", "encode");
                if (enc != "%E4%B8%AD%E6%96%87%20a!~*'()-._") return "编码输出不符: " + enc;
                var dec = TextEncoders.Convert(enc, "url", "decode");
                if (dec != "中文 a!~*'()-._") return "解码往返不符: " + dec;
                try { TextEncoders.Convert("%E4%B", "url", "decode"); return "不完整 % 序列未报错"; }
                catch (FormatException) { }
                try { TextEncoders.Convert("%ZZ", "url", "decode"); return "非法 hex 未报错"; }
                catch (FormatException) { }
                return null;
            }));

            results.Add(Test("TextEncoders：Base64 双向（UTF-8、去空白、容忍缺省 padding、严格解码报错）", () =>
            {
                var enc = TextEncoders.Convert("中文", "base64", "encode");
                if (enc != "5Lit5paH") return "编码输出不符: " + enc;
                if (TextEncoders.Convert("5Lit 5paH\t", "base64", "decode") != "中文") return "空白剥离失败";
                if (TextEncoders.Convert("QQ", "base64", "decode") != "A") return "缺省 padding 失败";
                try { TextEncoders.Convert("//8=", "base64", "decode"); return "非法 UTF-8 序列未报错"; }
                catch (FormatException) { }
                try { TextEncoders.Convert("!!", "base64", "decode"); return "非法字符未报错"; }
                catch (FormatException) { }
                return null;
            }));

            results.Add(Test("TextEncoders：Unicode 转义（UTF-16 码元、\\u 与 \\x、大小写）", () =>
            {
                var enc = TextEncoders.Convert("中A", "unicode", "encode");
                if (enc != "\\u4e2d\\u0041") return "编码输出不符: " + enc;
                var dec = TextEncoders.Convert("\\u4E2D\\x41", "unicode", "decode");
                if (dec != "中A") return "解码不符: " + dec;
                return null;
            }));

            results.Add(Test("TextEncoders：HTML 实体（5 字符编码；解码覆盖数字与命名实体）", () =>
            {
                var enc = TextEncoders.Convert("<a \"b\" 'c' &>", "html", "encode");
                if (enc != "&lt;a &quot;b&quot; &#39;c&#39; &amp;&gt;") return "编码输出不符: " + enc;
                var dec = TextEncoders.Convert("&lt;div&gt;&amp;&#x4E2D;&copy;<keep>", "html", "decode");
                if (dec != "<div>&中©<keep>") return "解码不符: " + dec;
                return null;
            }));

            results.Add(Test("TextEncoders：JSON 字面量双向（非 ASCII 保留、pretty 2 空格、类型约束）", () =>
            {
                var enc = TextEncoders.Convert("{\"a\":\"中\"}", "json", "encode");
                if (enc != "\"{\\\"a\\\":\\\"中\\\"}\"") return "编码输出不符: " + enc;
                var dec = TextEncoders.Convert("\"{\\\"a\\\":1}\"", "json", "decode");
                if (dec != "{\n  \"a\": 1\n}") return "字符串方向解码不符:\n" + dec;
                var decObj = TextEncoders.Convert("{\"a\":[1,2]}", "json", "decode");
                if (decObj != "{\n  \"a\": [\n    1,\n    2\n  ]\n}") return "对象方向解码不符:\n" + decObj;
                try { TextEncoders.Convert("123", "json", "encode"); return "数字输入未报错"; }
                catch (FormatException) { }
                return null;
            }));

            results.Add(Test("TextEncoders：Hex 双向（0x/空白/逗号剥离、奇数与非法报错）", () =>
            {
                var enc = TextEncoders.Convert("中", "hex", "encode");
                if (enc != "e4 b8 ad") return "编码输出不符: " + enc;
                var dec = TextEncoders.Convert("0xE4 0xB8,0xAD", "hex", "decode");
                if (dec != "中") return "解码不符: " + dec;
                try { TextEncoders.Convert("e4 b8", "hex", "decode"); return "奇数长度未报错"; }
                catch (FormatException) { }
                try { TextEncoders.Convert("", "hex", "decode"); return "空输入未报错"; }
                catch (FormatException) { }
                return null;
            }));

            results.Add(Test("内置命令：encode 唤醒词命中", () =>
            {
                var hit = BuiltinCommands.Match("encode");
                if (hit == null || !hit.IsCommand || hit.CommandId != "encode") return "encode 未命中";
                var cn = BuiltinCommands.Match("编码");
                if (cn == null || cn.CommandId != "encode") return "中文别名未命中";
                return null;
            }));

            // ---- Cron 表达式（M4，cron-core.js 移植）----

            results.Add(Test("Cron：六段/五段解析与摘要", () =>
            {
                var six = CronExpr.Parse("0 0 1,5 15,30 * *");
                if (!six.Ok) return "六段解析失败: " + six.Error.Message;
                if (!six.Summary.Contains("每月")) return "摘要不符: " + six.Summary;
                if (six.OrRule) return "日限周不限不应触发或规则";
                var five = CronExpr.Parse("30 4 * * *");
                if (!five.Ok) return "五段解析失败: " + five.Error.Message;
                if (five.Note == null || !five.Note.Contains("5 段")) return "五段说明缺失: " + five.Note;
                if (five.Fields[0].Values[0] != 0) return "五段秒应为固定 0";
                return null;
            }));

            results.Add(Test("Cron：宏与 @reboot、非法宏报错", () =>
            {
                var daily = CronExpr.Parse("@daily");
                if (!daily.Ok || daily.Note == null || !daily.Note.Contains("等价于")) return "@daily 说明缺失";
                var reboot = CronExpr.Parse("@reboot");
                if (!reboot.Ok || reboot.Fields != null) return "@reboot 应 ok 且无字段";
                var bad = CronExpr.Parse("@weeklyly");
                if (bad.Ok || bad.Error.Message.IndexOf("不支持的宏", StringComparison.Ordinal) < 0) return "非法宏未报错";
                return null;
            }));

            results.Add(Test("Cron：字段错误定位与段数错误", () =>
            {
                var badHour = CronExpr.Parse("0 0 99 * * *");
                if (badHour.Ok || badHour.Error.FieldKey != "hour") return "小时段错误未定位: "
                    + (badHour.Error != null ? badHour.Error.FieldKey : "null");
                var badCount = CronExpr.Parse("0 0 0 * * * *");
                if (badCount.Ok || badCount.Error.FieldKey != null) return "段数错误应无字段定位";
                if (badCount.Error.Message.IndexOf("段数不对", StringComparison.Ordinal) < 0) return "段数文案不符";
                return null;
            }));

            results.Add(Test("Cron：触发时间推算（六段固定起点）", () =>
            {
                var from = new DateTime(2026, 11, 3, 10, 0, 0);
                var result = CronExpr.NextRuns("0 0 1,5 15,30 * *", 5, from);
                if (!result.Ok) return "推算失败: " + result.Error.Message;
                if (result.Runs.Count < 4) return "推算条数不足: " + result.Runs.Count;
                if (result.Runs[0] != new DateTime(2026, 11, 15, 1, 0, 0)) return "第一次触发不符: " + result.Runs[0];
                // 小时段为 {1,5}：同一天 05:00 也是合法触发，再轮到 30 日
                if (result.Runs[1] != new DateTime(2026, 11, 15, 5, 0, 0)) return "第二次触发不符: " + result.Runs[1];
                if (result.Runs[2] != new DateTime(2026, 11, 30, 1, 0, 0)) return "第三次触发不符: " + result.Runs[2];
                if (result.Runs[3] != new DateTime(2026, 11, 30, 5, 0, 0)) return "第四次触发不符: " + result.Runs[3];
                if (result.Truncated) return "不应截断";
                return null;
            }));

            results.Add(Test("Cron：月末跳过与永不触发截断", () =>
            {
                var from = new DateTime(2026, 11, 3, 10, 0, 0);
                var month31 = CronExpr.NextRuns("0 0 0 31 * *", 5, from);
                if (!month31.Ok || month31.Runs.Count == 0) return "31 日推算失败";
                if (month31.Runs[0] != new DateTime(2026, 12, 31, 0, 0, 0)) return "11 月无 31 日应跳到 12 月: " + month31.Runs[0];
                var feb30 = CronExpr.NextRuns("0 0 0 30 2 *", 5, from);
                if (!feb30.Ok || feb30.Runs.Count != 0) return "2 月 30 日应有零次触发";
                if (feb30.Note == null || feb30.Note.IndexOf("不会触发", StringComparison.Ordinal) < 0) return "永不触发说明缺失";
                return null;
            }));

            results.Add(Test("Cron：日+周「或」规则匹配", () =>
            {
                var from = new DateTime(2026, 11, 3, 10, 0, 0); // 周二
                var result = CronExpr.NextRuns("0 0 0 1 * 1", 5, from); // 每月 1 日 或 周一
                if (!result.Ok) return "推算失败: " + result.Error.Message;
                if (result.Runs[0] != new DateTime(2026, 11, 9, 0, 0, 0)) return "下一个周一不符: " + result.Runs[0];
                foreach (var run in result.Runs)
                    if (run.Day != 1 && run.DayOfWeek != DayOfWeek.Monday) return "命中非或条件日期: " + run;
                return null;
            }));

            results.Add(Test("Cron：构造器状态往返（every/list/range/custom）", () =>
            {
                // every
                var every = CronExpr.Parse("*/5 * * * * *");
                var everyState = CronExpr.FieldToBuilder(every.Fields[0]);
                if (CronExpr.BuildField("second", everyState) != "*/5") return "every 往返不符";
                // list
                var list = CronExpr.Parse("0 1,3,5 * * * *");
                var listState = CronExpr.FieldToBuilder(list.Fields[1]);
                if (listState.Mode != "list" || CronExpr.BuildField("minute", listState) != "1,3,5") return "list 往返不符";
                // range
                var range = CronExpr.Parse("0 0 9-17/2 * * *");
                var rangeState = CronExpr.FieldToBuilder(range.Fields[2]);
                if (rangeState.Mode != "range" || CronExpr.BuildField("hour", rangeState) != "9-17/2") return "range 往返不符";
                // custom（混合段）
                var custom = CronExpr.Parse("0 0 0 1,3-5 * *");
                var customState = CronExpr.FieldToBuilder(custom.Fields[3]);
                if (customState.Mode != "custom" || CronExpr.BuildField("day", customState) != "1,3-5") return "custom 往返不符";
                // 通配
                var wild = CronExpr.Parse("0 0 0 * * *");
                var wildState = CronExpr.FieldToBuilder(wild.Fields[5]);
                if (wildState.Mode != "every" || wildState.Step.Length != 0) return "通配应还原为空 every";
                return null;
            }));

            results.Add(Test("Cron：BuildField 参数校验报错", () =>
            {
                try { CronExpr.BuildField("minute", new CronBuilderState { Mode = "every", Step = "0" }); return "步进 0 未报错"; }
                catch (CronException) { }
                try { CronExpr.BuildField("minute", new CronBuilderState { Mode = "list", Values = new List<string>() }); return "空列表未报错"; }
                catch (CronException) { }
                try { CronExpr.BuildField("hour", new CronBuilderState { Mode = "range", From = "20", To = "8" }); return "起点大于终点未报错"; }
                catch (CronException) { }
                try { CronExpr.BuildField("day", new CronBuilderState { Mode = "list", Values = new List<string> { "abc" } }); return "非整数未报错"; }
                catch (CronException) { }
                return null;
            }));

            results.Add(Test("内置命令：cron 唤醒词命中", () =>
            {
                var hit = BuiltinCommands.Match("cron");
                if (hit == null || !hit.IsCommand || hit.CommandId != "cron") return "cron 未命中";
                var partial = BuiltinCommands.Match("cro");
                if (partial == null || partial.CommandId != "cron") return "前缀未命中";
                return null;
            }));

            results.Add(Test("RegexTester：基础匹配与位置（g 全局收集）", () =>
            {
                var r = RegexTester.Evaluate(@"\d+", "a12b345x", true, false, false, false);
                if (!r.Ok) return "求值失败: " + r.Error;
                if (r.Matches.Count != 2) return "应为 2 条，实际 " + r.Matches.Count;
                if (r.Matches[0].Index != 1 || r.Matches[0].Value != "12") return "第 1 条错";
                if (r.Matches[1].Index != 4 || r.Matches[1].Value != "345") return "第 2 条错";
                return null;
            }));

            results.Add(Test("RegexTester：无 g 只收第一条（v1 语义）", () =>
            {
                var r = RegexTester.Evaluate(@"\d+", "a12b345x", false, false, false, false);
                if (r.Matches.Count != 1) return "应为 1 条，实际 " + r.Matches.Count;
                if (r.Truncated) return "不应截断";
                return null;
            }));

            results.Add(Test("RegexTester：标志位 i / m / s", () =>
            {
                var r = RegexTester.Evaluate("ABC", "xabcx", true, true, false, false);
                if (r.Matches.Count != 1) return "i 未生效";
                r = RegexTester.Evaluate("^b$", "a\nb\nc", true, false, true, false);
                if (r.Matches.Count != 1) return "m 未生效（^$ 应逐行）";
                r = RegexTester.Evaluate("a.b", "a\nb", true, false, false, true);
                if (r.Matches.Count != 1) return "s 未生效（. 应跨行）";
                r = RegexTester.Evaluate("^b$", "a\nb\nc", true, false, false, false);
                if (r.Matches.Count != 0) return "无 m 时 ^$ 不应命中";
                return null;
            }));

            results.Add(Test("RegexTester：捕获组与命名组展开顺序（命名在前、$1 起）", () =>
            {
                var r = RegexTester.Evaluate(@"(?<year>\d{4})-(\d{2})", "2026-11", true, false, false, false);
                if (r.Matches.Count != 1) return "应 1 条";
                var groups = r.Matches[0].Groups;
                if (groups.Count != 2) return "应展开 2 组，实际 " + groups.Count;
                if (groups[0].Label != "year (命名)" || groups[0].Value != "2026") return "命名组错: " + groups[0].Label;
                // .NET 实测：未命名组先编号（此模式未命名组=1）、命名组排后（year=2）→ $1="11" 与 JS 一致
                if (groups[1].Label != "$1" || groups[1].Value != "11") return "编号组错: " + groups[1].Label;
                // 纯编号组模式：$1/$2 序号照旧
                var plain = RegexTester.Evaluate(@"(\d{4})-(\d{2})", "2026-11", true, false, false, false);
                if (plain.Matches[0].Groups[0].Label != "$1" || plain.Matches[0].Groups[0].Value != "2026") return "纯编号组 $1 错";
                if (plain.Matches[0].Groups[1].Label != "$2" || plain.Matches[0].Groups[1].Value != "11") return "纯编号组 $2 错";
                return null;
            }));

            results.Add(Test("RegexTester：替换语义 $1 与 ${name}（无 g 只换第一处）", () =>
            {
                var out1 = RegexTester.Replace(@"(\d{4})-(\d{2})", "2026-11 2027-01", "$2/$1", true, false, false, false);
                if (out1 != "11/2026 01/2027") return "g 替换错: " + out1;
                var out2 = RegexTester.Replace(@"(?<m>\d{2})$", "a12", "${m}分", true, false, false, false);
                if (out2 != "a12分") return "命名替换错: " + out2;
                var out3 = RegexTester.Replace(@"\d+", "a1b2", "#", false, false, false, false);
                if (out3 != "a#b2") return "无 g 应只换第一处: " + out3;
                return null;
            }));

            results.Add(Test("RegexTester：无效正则报错与零长匹配推进不卡死", () =>
            {
                var r = RegexTester.Evaluate("([unclosed", "x", true, false, false, false);
                if (r.Ok || string.IsNullOrEmpty(r.Error)) return "无效正则未报错";
                var zero = RegexTester.Evaluate("a*", "bbb", true, false, false, false);
                if (!zero.Ok) return "零长匹配求值失败: " + zero.Error;
                if (zero.Matches.Count != 4) return "零长匹配应有限推进（b,b,b+尾），实际 " + zero.Matches.Count;
                return null;
            }));

            results.Add(Test("RegexTester：上限 200 条截断与空表达式", () =>
            {
                var text = new string('a', 500);
                var r = RegexTester.Evaluate("a", text, true, false, false, false);
                if (r.Matches.Count != RegexResult.MatchLimit || !r.Truncated) return "截断未生效";
                var empty = RegexTester.Evaluate("", text, true, false, false, false);
                if (!empty.Ok || empty.Matches.Count != 0) return "空表达式应 Ok 且 0 匹配";
                return null;
            }));

            results.Add(Test("内置命令：regex 唤醒词命中（regex/正则/前缀）", () =>
            {
                var hit = BuiltinCommands.Match("regex");
                if (hit == null || !hit.IsCommand || hit.CommandId != "regex") return "regex 未命中";
                var cn = BuiltinCommands.Match("正则");
                if (cn == null || cn.CommandId != "regex") return "正则 未命中";
                var partial = BuiltinCommands.Match("reg");
                if (partial == null || partial.CommandId != "regex") return "前缀未命中";
                return null;
            }));

            // ---- 文件差异对比（M4，diff-worker.js 移植）----

            results.Add(Test("DiffEngine：相同文本零差异、行号连续、CRLF 与 LF 等价", () =>
            {
                var same = DiffEngine.Compare("a\nb\nc", "a\nb\nc");
                if (same.DifferenceCount != 0) return "相同文本差异数=" + same.DifferenceCount;
                if (same.Rows.Count != 3) return "行数=" + same.Rows.Count;
                if (same.Rows[2].LeftNumber != 3 || same.Rows[2].RightNumber != 3) return "行号不连续";
                var crlf = DiffEngine.Compare("a\r\nb", "a\nb");
                if (crlf.DifferenceCount != 0) return "CRLF/LF 应等价（换行协议不计内容）";
                return null;
            }));

            results.Add(Test("DiffEngine：change 配对与行内差异（行尾 / 行头）", () =>
            {
                var tail = DiffEngine.Compare("timeout = 3000", "timeout = 5000");
                if (tail.Rows.Count != 1 || tail.Rows[0].Kind != DiffKind.Change) return "应为 1 个 change 行";
                var leftChanged = string.Concat(tail.Rows[0].LeftParts.Where(p => p.Changed).Select(p => p.Text));
                var rightChanged = string.Concat(tail.Rows[0].RightParts.Where(p => p.Changed).Select(p => p.Text));
                if (leftChanged != "3" || rightChanged != "5") return "行尾行内差异错：" + leftChanged + " / " + rightChanged;

                var head = DiffEngine.Compare("retries = 3", "max_retries = 3");
                if (head.Rows[0].Kind != DiffKind.Change) return "行头场景应为 change";
                var headAdded = string.Concat(head.Rows[0].RightParts.Where(p => p.Changed).Select(p => p.Text));
                if (headAdded != "max_") return "行头行内差异错：" + headAdded;
                var headRemoved = string.Concat(head.Rows[0].LeftParts.Where(p => p.Changed).Select(p => p.Text));
                if (headRemoved.Length != 0) return "行头左侧不应有删除段：" + headRemoved;
                return null;
            }));

            results.Add(Test("DiffEngine：纯增 / 纯删产生空档行且行号归零", () =>
            {
                var inserted = DiffEngine.Compare("a\nb", "a\nx\nb");
                if (inserted.Rows.Count != 3) return "插入场景行数=" + inserted.Rows.Count;
                var ins = inserted.Rows[1];
                if (ins.Kind != DiffKind.Insert || ins.Left != null || ins.Right != "x") return "插入行错位";
                if (ins.LeftNumber != 0 || ins.RightNumber != 2) return "空档行号应为 0";
                if (ins.LeftNumberText != "" || ins.RightNumberText != "2") return "行号文案错";

                var deleted = DiffEngine.Compare("a\nx\nb", "a\nb");
                var del = deleted.Rows[1];
                if (del.Kind != DiffKind.Delete || del.Right != null || del.Left != "x") return "删除行错位";
                if (del.LeftNumber != 2 || del.RightNumber != 0) return "删除行行号错";
                return null;
            }));

            results.Add(Test("DiffEngine：零归一化（空白与标签原样比较）", () =>
            {
                var space = DiffEngine.Compare("a", "a ");
                if (space.DifferenceCount != 1 || space.Rows[0].Kind != DiffKind.Change) return "行尾空格应算差异";
                var tag = DiffEngine.Compare("<b>x</b>", "x");
                if (tag.DifferenceCount != 1) return "<b> 标签应原样参与比较（v1 的剥标签补丁已废除）";
                var fullwidth = DiffEngine.Compare("ａ", "a");
                if (fullwidth.DifferenceCount != 1) return "全半角应算差异";
                return null;
            }));

            results.Add(Test("DiffEngine：重复行（无唯一锚点）不崩且逐行配对", () =>
            {
                var left = string.Join("\n", Enumerable.Repeat("same", 40));
                var right = string.Join("\n", Enumerable.Repeat("other", 40));
                var r = DiffEngine.Compare(left, right);
                if (r.Rows.Count != 40) return "行数=" + r.Rows.Count;
                if (r.DifferenceCount != 40) return "差异数=" + r.DifferenceCount;
                foreach (var row in r.Rows)
                    if (row.Kind != DiffKind.Change) return "应全部为 change：" + row.Kind;
                return null;
            }));

            results.Add(Test("TextFileLoader：编码检测（UTF-8 / BOM / GBK / UTF-16）", () =>
            {
                string name;
                if (TextFileLoader.Decode(Encoding.UTF8.GetBytes("中文"), out name) != "中文" || name != "UTF-8")
                    return "无 BOM UTF-8 检测失败: " + name;
                var bom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("中文")).ToArray();
                if (TextFileLoader.Decode(bom, out name) != "中文" || name != "UTF-8 BOM")
                    return "UTF-8 BOM 检测失败: " + name;
                var gbk = TextFileLoader.Decode(Encoding.GetEncoding(936).GetBytes("中文测试"), out name);
                if (gbk != "中文测试" || name != "GBK") return "GBK 检测失败: " + name + " / " + gbk;
                var utf16 = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("中文")).ToArray();
                if (TextFileLoader.Decode(utf16, out name) != "中文" || name != "UTF-16 LE")
                    return "UTF-16 LE BOM 检测失败: " + name;
                return null;
            }));

            results.Add(Test("内置命令：diff 唤醒词命中（diff/对比/前缀）", () =>
            {
                var hit = BuiltinCommands.Match("diff");
                if (hit == null || !hit.IsCommand || hit.CommandId != "diff") return "diff 未命中";
                var cn = BuiltinCommands.Match("对比");
                if (cn == null || cn.CommandId != "diff") return "对比 未命中";
                var partial = BuiltinCommands.Match("dif");
                if (partial == null || partial.CommandId != "diff") return "前缀未命中";
                return null;
            }));

            results.Add(Test("DiffEngine：差异跳转索引与前后查找（含回绕）", () =>
            {
                // 行模型：equal / change / equal / insert / equal / delete / equal
                var r = DiffEngine.Compare("a\nb\nc\nd\ne\nf\ng", "a\nX\nc\nNEW\ne\ng");
                var indexes = DiffEngine.DiffLineIndexes(r.Rows);
                if (indexes.Count != 3) return "差异行索引数=" + indexes.Count;

                bool wrapped;
                var first = DiffEngine.FindJumpTarget(indexes, 0, true, out wrapped);
                if (wrapped || indexes[first] != indexes[0]) return "从头向后应命中第一处";
                var second = DiffEngine.FindJumpTarget(indexes, indexes[0], true, out wrapped);
                if (wrapped || indexes[second] <= indexes[0]) return "第二处应大于第一处";
                var last = DiffEngine.FindJumpTarget(indexes, indexes[1], true, out wrapped);
                if (wrapped || indexes[last] != indexes[2]) return "第三处应为最后一个差异行";
                var loop = DiffEngine.FindJumpTarget(indexes, indexes[2], true, out wrapped);
                if (!wrapped || loop != 0) return "到底应回绕到第一处";

                var back = DiffEngine.FindJumpTarget(indexes, indexes[2], false, out wrapped);
                if (wrapped || indexes[back] >= indexes[2]) return "向前应命中上一个差异行";
                var loopBack = DiffEngine.FindJumpTarget(indexes, 0, false, out wrapped);
                if (!wrapped || loopBack != indexes.Count - 1) return "到顶应回绕到最后一处";
                return null;
            }));

            results.Add(Test("DiffEngine：无差异跳转返回 -1、不可见字符判定", () =>
            {
                bool wrapped;
                if (DiffEngine.FindJumpTarget(new List<int>(), 0, true, out wrapped) != -1) return "空索引应返回 -1";
                if (!DiffEngine.IsInvisibleChar('\u200B')) return "零宽空格应判为不可见";
                if (!DiffEngine.IsInvisibleChar('\uFEFF')) return "BOM/零宽不换行空格应判为不可见";
                if (!DiffEngine.IsInvisibleChar('\u00AD')) return "软连字符应判为不可见";
                if (DiffEngine.IsInvisibleChar(' ') || DiffEngine.IsInvisibleChar('\t') || DiffEngine.IsInvisibleChar('a'))
                    return "普通空格/Tab/字母不应判为不可见";
                return null;
            }));

            results.Add(Test("DiffEngine：不可见字符差异如实报告且片段标记 Changed", () =>
            {
                var r = DiffEngine.Compare("abc", "abc\u200Bdef");
                if (r.DifferenceCount != 1) return "零宽空格差异应算 1 处";
                var row = r.Rows[0];
                if (row.Kind != DiffKind.Change) return "应为 change 行";
                var rightChanged = row.RightParts.Where(delegate(DiffPart p) { return p.Changed && DiffEngine.ContainsInvisible(p.Text); }).ToList();
                if (rightChanged.Count == 0) return "右侧应有含不可见字符的差异片段";
                return null;
            }));

            // ---- AI 共享层（M4 AI 批，AiClient 离线部分；网络请求不进自测）----

            results.Add(Test("AiClient：Status 六态逐项给原因", () =>
            {
                var dir = Path.Combine(Path.GetTempPath(), "pytools-selftest-ai-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(dir);
                    string localPath = Path.Combine(dir, "ai-local.json");
                    if (AiClient.Status(dir).Available || AiClient.Status(dir).Reason != "未启用")
                        return "缺配置应判 未启用";
                    File.WriteAllText(localPath, "{\"enabled\":true}");
                    if (AiClient.Status(dir).Reason != "provider 不支持") return "缺 provider 应判 provider 不支持";
                    File.WriteAllText(localPath, "{\"enabled\":true,\"provider\":\"internal-openai-compatible\"}");
                    if (AiClient.Status(dir).Reason != "服务地址缺失") return "缺 baseUrl 应判 服务地址缺失";
                    File.WriteAllText(localPath, "{\"enabled\":true,\"provider\":\"internal-openai-compatible\",\"baseUrl\":\"http://x\"}");
                    if (AiClient.Status(dir).Reason != "模型缺失") return "缺 model 应判 模型缺失";
                    File.WriteAllText(localPath, "{\"enabled\":true,\"provider\":\"internal-openai-compatible\",\"baseUrl\":\"http://x\",\"model\":\"m\"}");
                    if (AiClient.Status(dir).Reason != "密钥缺失") return "缺 apiKey 应判 密钥缺失";
                    File.WriteAllText(localPath, "{\"enabled\":true,\"provider\":\"internal-openai-compatible\",\"baseUrl\":\"http://x\",\"model\":\"m\",\"apiKey\":\"k\"}");
                    if (!AiClient.Status(dir).Available) return "全字段齐应可用";
                    // v1 合并语义：config.json 的 ai.enabled 也能点亮
                    File.WriteAllText(localPath, "{\"provider\":\"internal-openai-compatible\",\"baseUrl\":\"http://x\",\"model\":\"m\",\"apiKey\":\"k\"}");
                    File.WriteAllText(Path.Combine(dir, "config.json"), "{\"ai\":{\"enabled\":true}}");
                    if (!AiClient.Status(dir).Available) return "config.json ai.enabled 合并判断失效";
                    return null;
                }
                finally { try { Directory.Delete(dir, true); } catch { } }
            }));

            results.Add(Test("AiClient：请求体构建（tools/tool_choice 可关、max_tokens、temperature）", () =>
            {
                var cfg = new AiClient.AiLocalConfig
                {
                    Model = "m1", BaseUrl = "http://x/", ApiKey = "k",
                    Temperature = 0.2, MaxTokens = 512,
                };
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
                var withTools = serializer.Serialize(AiClient.BuildChatPayload(cfg, "目标", true));
                if (!withTools.Contains("\"tool_choice\"")) return "tools 开时缺 tool_choice";
                if (!withTools.Contains("regex_generate")) return "缺函数名";
                if (!withTools.Contains("\"max_tokens\":512")) return "max_tokens 未带上";
                var noTools = serializer.Serialize(AiClient.BuildChatPayload(cfg, "目标", false));
                if (noTools.Contains("tool_choice") || noTools.Contains("tools")) return "tools 关时不应出现 tools 字段";
                if (!noTools.Contains("\"temperature\":0.2")) return "temperature 默认 0.2";
                return null;
            }));

            results.Add(Test("AiClient：响应解析 tool_calls 路径 + flags 过滤", () =>
            {
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
                var args = new Dictionary<string, object>
                {
                    { "pattern", @"\d+" }, { "flags", new object[] { "g", "x", "i" } },
                    { "confidence", 90 }, { "reason", "数字序列" },
                };
                var raw = serializer.Serialize(new Dictionary<string, object>
                {
                    {
                        "choices", new object[]
                        {
                            new Dictionary<string, object>
                            {
                                {
                                    "message", new Dictionary<string, object>
                                    {
                                        {
                                            "tool_calls", new object[]
                                            {
                                                new Dictionary<string, object>
                                                {
                                                    { "function", new Dictionary<string, object> { { "arguments", serializer.Serialize(args) } } },
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                });
                var parsed = AiClient.ParseResponseBody(raw);
                if (parsed.Error.Length > 0) return "tool_calls 解析报错: " + parsed.Error;
                if (parsed.Pattern != @"\d+") return "pattern = " + parsed.Pattern;
                if (parsed.Flags.Count != 2 || parsed.Flags[0] != "g" || parsed.Flags[1] != "i") return "flags 应过滤为 g,i";
                if (parsed.Confidence != 90 || parsed.Reason != "数字序列") return "confidence/reason 丢失";
                return null;
            }));

            results.Add(Test("AiClient：响应解析 content JSON（围栏）路径", () =>
            {
                var content = "```json\n{\"pattern\":\"[a-z]+\",\"flags\":[\"i\"],\"confidence\":50,\"reason\":\"字母\"}\n```";
                var raw = "{\"choices\":[{\"message\":{\"content\":" +
                          new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(content) + "}}]}";
                var parsed = AiClient.ParseResponseBody(raw);
                if (parsed.Error.Length > 0) return "content JSON 解析报错: " + parsed.Error;
                if (parsed.Pattern != "[a-z]+" || parsed.Confidence != 50) return "pattern/confidence 不符";
                return null;
            }));

            results.Add(Test("AiClient：响应解析 ```regex 围栏与行内正则兜底", () =>
            {
                var fence = AiClient.ParseContent("```regex\nabc\\s+\n```");
                if (fence == null || fence.Pattern != "abc\\s+") return "围栏路径: " + (fence == null ? "null" : fence.Pattern);
                var labeled = AiClient.ParseContent("```\nregex\n\\d{4}\n```");
                if (labeled == null || labeled.Pattern != "\\d{4}") return "regex 标签行未跳过";
                var inline = AiClient.ParseContent("  \\d{4}-\\d{2} 表示年月");
                if (inline == null || inline.Pattern != "\\d{4}-\\d{2} 表示年月") return "行内兜底: " + (inline == null ? "null" : inline.Pattern);
                return null;
            }));

            results.Add(Test("AiClient：服务端 error 提取与非 JSON 判定", () =>
            {
                var detail = AiClient.ParseResponseBody("{\"error\":{\"message\":\"余额不足\"}}");
                if (detail.Error != "余额不足") return "error.message 未提取: " + detail.Error;
                var codeOnly = AiClient.ParseResponseBody("{\"error\":{\"code\":\"rate_limited\"}}");
                if (codeOnly.Error != "rate_limited") return "error.code 未提取";
                var notJson = AiClient.ParseResponseBody("not json at all");
                if (notJson.Error != "AI 返回不是 JSON") return "非 JSON 判定: " + notJson.Error;
                var noPattern = AiClient.ParseResponseBody("{\"choices\":[{\"message\":{\"content\":\"普通文本\"}}]}");
                if (noPattern.Error != "AI 返回内容缺少 pattern") return "缺 pattern 判定: " + noPattern.Error;
                return null;
            }));

            results.Add(Test("AiClient：/models 清单解析（提取/去重/畸形）", () =>
            {
                var ok = AiClient.ParseModelList("{\"data\":[{\"id\":\"b-model\"},{\"id\":\"a-model\"},{\"id\":\"b-model\"},{},{}]}");
                if (ok.Error.Length > 0) return "正常清单报错: " + ok.Error;
                if (ok.Models.Count != 2 || ok.Models[0] != "a-model" || ok.Models[1] != "b-model") return "清单应为排序去重的 2 项; count=" + ok.Models.Count;
                var empty = AiClient.ParseModelList("{\"data\":[]}");
                if (empty.Error.Length > 0 || empty.Models.Count != 0) return "空清单应成功且为空";
                var bad = AiClient.ParseModelList("oops");
                if (bad.Error != "AI 返回不是 JSON") return "畸形响应判定: " + bad.Error;
                var err = AiClient.ParseModelList("{\"error\":{\"message\":\"denied\"}}");
                if (err.Error != "denied") return "服务端错误未透传";
                return null;
            }));

            results.Add(Test("AiClient：tool_choice 降级判断（2026-11-05 真机错误文本）", () =>
            {
                // DeepSeek 思考模型实测 400 错误体，Request 会把该文本包进 WebException.Message
                if (!AiClient.IsToolChoiceError("Thinking mode does not support this tool_choice (request_id: b1cab976-e0e5-41a1-82a2-0b330434)")) return "真机错误文本未命中降级";
                if (!AiClient.IsToolChoiceError("{\"error\":{\"message\":\"tool_choice is not supported\"}}")) return "错误 JSON 文本未命中降级";
                if (AiClient.IsToolChoiceError("连接超时（30s）")) return "超时错误不应触发降级";
                if (AiClient.IsToolChoiceError("无法解析服务地址")) return "网络错误不应触发降级";
                if (AiClient.IsToolChoiceError(null)) return "null 不应命中";
                return null;
            }));

            results.Add(Test("AiClient：SelectModel 写回保留未知键 + 只读失败", () =>
            {
                var dir = Path.Combine(Path.GetTempPath(), "pytools-selftest-ai-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(dir);
                    var path = Path.Combine(dir, "ai-local.json");
                    File.WriteAllText(path, "{\"enabled\":true,\"model\":\"a\",\"customKey\":123}");
                    if (AiClient.SelectModel("b", dir) != null) return "正常写回应成功";
                    var after = File.ReadAllText(path);
                    if (!after.Contains("\"model\":\"b\"")) return "model 未写回: " + after;
                    if (!after.Contains("customKey")) return "未知键丢失";
                    if (AiClient.CurrentModel(dir) != "b") return "CurrentModel 读不到新值";
                    File.SetAttributes(path, FileAttributes.ReadOnly);
                    var error = AiClient.SelectModel("c", dir);
                    if (error == null) return "只读文件应报错";
                    return null;
                }
                finally
                {
                    try
                    {
                        var path = Path.Combine(dir, "ai-local.json");
                        if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
                        Directory.Delete(dir, true);
                    }
                    catch { }
                }
            }));

            // ---- AI 图片识别（ai-ocr，M4 AI 批第二消费者；离线部分）----

            results.Add(Test("AiClient：OCR 请求体（图文 content 数组、无 tools、temperature 0）", () =>
            {
                var cfg = new AiClient.AiLocalConfig { Model = "m1", BaseUrl = "http://x", ApiKey = "k", MaxTokens = 2048 };
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
                var json = serializer.Serialize(AiClient.BuildOcrPayload(cfg, "data:image/png;base64,AAAA"));
                if (!json.Contains("\"image_url\"")) return "缺 image_url 内容块";
                if (!json.Contains("data:image/png;base64,AAAA")) return "dataUrl 未原样进入请求";
                if (!json.Contains("\"temperature\":0")) return "OCR 应固定 temperature=0";
                if (json.Contains("\"tools\"")) return "OCR 不应带 tools";
                if (!json.Contains("\"model\":\"m1\"")) return "缺 model";
                if (!json.Contains("\"max_tokens\":2048")) return "缺 max_tokens";
                return null;
            }));

            results.Add(Test("AiClient：OCR 响应解析（content JSON / 围栏 / 纯文本兜底 / error）", () =>
            {
                var direct = AiClient.ParseOcrResponse("{\"choices\":[{\"message\":{\"content\":\"{\\\"text\\\":\\\"发票号 1234\\\"}\"}}]}");
                if (direct.Text != "发票号 1234") return "content JSON 解析失败: " + direct.Error;

                var fenced = AiClient.ParseOcrResponse("{\"choices\":[{\"message\":{\"content\":\"```json\\n{\\\"text\\\":\\\"第二行\\\"}\\n```\"}}]}");
                if (fenced.Text != "第二行") return "围栏 JSON 未解析: " + fenced.Error;

                var plain = AiClient.ParseOcrResponse("{\"choices\":[{\"message\":{\"content\":\"模型直接吐了纯文本\"}}]}");
                if (plain.Text != "模型直接吐了纯文本") return "纯文本兜底失效: " + plain.Error;

                var modelError = AiClient.ParseOcrResponse("{\"choices\":[{\"message\":{\"content\":\"{\\\"text\\\":\\\"\\\",\\\"error\\\":\\\"图片过于模糊\\\"}\"}}]}");
                if (modelError.Text.Length > 0 || modelError.Error != "图片过于模糊") return "模型 error 字段未透出: " + modelError.Error;

                var serverError = AiClient.ParseOcrResponse("{\"error\":{\"message\":\"余额不足\"}}");
                if (serverError.Error != "余额不足") return "服务端 error 未透出";

                var notJson = AiClient.ParseOcrResponse("整段非 JSON 的识别正文");
                if (notJson.Text != "整段非 JSON 的识别正文") return "非 JSON 整段兜底失效";

                var empty = AiClient.ParseOcrResponse("{\"choices\":[{\"message\":{\"content\":\"\"}}]}");
                if (empty.Error.Length == 0) return "空内容应报错";
                return null;
            }));

            // ---- AI 翻译（ai-translate，M4 AI 批第三消费者；离线部分）----

            results.Add(Test("AiClient：翻译请求体（纯文本 content、无 tools、temperature 0）", () =>
            {
                var cfg = new AiClient.AiLocalConfig { Model = "m1", BaseUrl = "http://x", ApiKey = "k" };
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
                var json = serializer.Serialize(AiClient.BuildTranslatePayload(cfg, "", "zh-CN", "hello"));
                // user 字典作为字符串塞进 content，内层引号被转义（\"）：断言按转义后的形态匹配
                if (!json.Contains("sourceLang\\\":\\\"\\\"")) return "源语言未知应传空串（由模型自判）";
                if (!json.Contains("targetLang\\\":\\\"zh-CN\\\"")) return "缺 targetLang";
                if (!json.Contains("text\\\":\\\"hello\\\"")) return "缺 text";
                if (!json.Contains("\"temperature\":0")) return "翻译应固定 temperature=0";
                if (json.Contains("\"tools\"")) return "翻译不应带 tools";
                if (!json.Contains("\"model\":\"m1\"")) return "缺 model";
                return null;
            }));

            results.Add(Test("AiClient：翻译响应解析（content JSON / 围栏 / detectedLang / 纯文本兜底 / error）", () =>
            {
                var direct = AiClient.ParseTranslateResponse("{\"choices\":[{\"message\":{\"content\":\"{\\\"translation\\\":\\\"你好\\\",\\\"detectedLang\\\":\\\"en\\\"}\"}}]}");
                if (direct.Translation != "你好") return "content JSON 解析失败: " + direct.Error;
                if (direct.DetectedLang != "en") return "detectedLang 未透出: " + direct.DetectedLang;

                var fenced = AiClient.ParseTranslateResponse("{\"choices\":[{\"message\":{\"content\":\"```json\\n{\\\"translation\\\":\\\"第二行\\\"}\\n```\"}}]}");
                if (fenced.Translation != "第二行") return "围栏 JSON 未解析: " + fenced.Error;

                var plain = AiClient.ParseTranslateResponse("{\"choices\":[{\"message\":{\"content\":\"模型直接吐了译文\"}}]}");
                if (plain.Translation != "模型直接吐了译文") return "纯文本兜底失效: " + plain.Error;

                var modelError = AiClient.ParseTranslateResponse("{\"choices\":[{\"message\":{\"content\":\"{\\\"translation\\\":\\\"\\\",\\\"error\\\":\\\"原文为空\\\"}\"}}]}");
                if (modelError.Translation.Length > 0 || modelError.Error != "原文为空") return "模型 error 字段未透出: " + modelError.Error;

                var serverError = AiClient.ParseTranslateResponse("{\"error\":{\"message\":\"余额不足\"}}");
                if (serverError.Error != "余额不足") return "服务端 error 未透出";

                var notJson = AiClient.ParseTranslateResponse("整段非 JSON 的译文");
                if (notJson.Translation != "整段非 JSON 的译文") return "非 JSON 整段兜底失效";

                var empty = AiClient.ParseTranslateResponse("{\"choices\":[{\"message\":{\"content\":\"\"}}]}");
                if (empty.Error.Length == 0) return "空内容应报错";
                return null;
            }));

            // ---- AI 代码命名（code-naming，M4 AI 批第四消费者；离线部分）----

            results.Add(Test("AiClient：命名请求体（input/exclude 序列化、无 tools、temperature 0）+ 输入校验", () =>
            {
                var cfg = new AiClient.AiLocalConfig { Model = "m1", BaseUrl = "http://x", ApiKey = "k" };
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
                var json = serializer.Serialize(AiClient.BuildNamingPayload(cfg, "order time desc", new[] { "orderTime", "placedAt" }));
                if (!json.Contains("input\\\":\\\"order time desc")) return "缺 input";
                if (!json.Contains("orderTime")) return "exclude 未序列化";
                if (!json.Contains("\"temperature\":0")) return "命名应固定 temperature=0";
                if (json.Contains("\"tools\"")) return "命名不应带 tools";
                if (!json.Contains("\"model\":\"m1\"")) return "缺 model";

                if (AiClient.ValidateNamingInput("   ") != "请输入名词或业务描述") return "空白输入应拒绝";
                var tooLong = new string('x', AiClient.NamingMaxInput + 1);
                if (AiClient.ValidateNamingInput(tooLong).Length == 0) return "超长输入应拒绝";
                if (AiClient.ValidateNamingInput(new string('x', AiClient.NamingMaxInput)).Length != 0) return "上限内输入不应拒绝";

                var normalized = AiClient.NormalizeNamingExclude(new[] { " a ", "", "a", "b" });
                if (normalized.Count != 2 || normalized[0] != "a" || normalized[1] != "b")
                    return "exclude 规范化（trim/去空/去重）失效";
                return null;
            }));

            results.Add(Test("AiClient：命名响应解析（白名单过滤 / 非法取值 / 批内去重 / 组序重排）", () =>
            {
                var raw = "{\"choices\":[{\"message\":{\"content\":\"{\\\"core\\\":\\\"order time\\\",\\\"note\\\":\\\"动词+名词\\\","
                    + "\\\"items\\\":["
                    + "{\\\"group\\\":\\\"表名\\\",\\\"style\\\":\\\"snake_case\\\",\\\"value\\\":\\\"order_records\\\"},"
                    + "{\\\"group\\\":\\\"变量\\\",\\\"style\\\":\\\"camelCase\\\",\\\"value\\\":\\\"orderTime\\\"},"
                    + "{\\\"group\\\":\\\"颜色\\\",\\\"style\\\":\\\"camelCase\\\",\\\"value\\\":\\\"colorName\\\"},"
                    + "{\\\"group\\\":\\\"类\\\",\\\"style\\\":\\\"PascalCase\\\",\\\"value\\\":\\\"OrderRecord\\\"},"
                    + "{\\\"group\\\":\\\"字段\\\",\\\"style\\\":\\\"snake_case\\\",\\\"value\\\":\\\"order time\\\"},"
                    + "{\\\"group\\\":\\\"方法\\\",\\\"style\\\":\\\"camelCase\\\",\\\"value\\\":\\\"orderTime\\\"}]}\"}}]}";
                var parsed = AiClient.ParseNamingResponse(raw);
                if (parsed.Items.Count != 3) return "应过滤非白名单组/非法取值/重复值，实得 " + parsed.Items.Count + "（" + parsed.Error + "）";
                if (parsed.Items[0].Group != "变量" || parsed.Items[0].Value != "orderTime") return "组序重排失效（变量应在前）";
                if (parsed.Items[1].Group != "类") return "组序重排失效（类应在第二）";
                if (parsed.Items[2].Group != "表名") return "组序重排失效（表名应在第三）";
                if (parsed.Core != "order time" || parsed.Note.Length == 0) return "core/note 未透出";
                return null;
            }));

            results.Add(Test("AiClient：命名响应解析（围栏 / 服务端 error / 跨批去重 / 空候选报错）", () =>
            {
                var fenced = AiClient.ParseNamingResponse("{\"choices\":[{\"message\":{\"content\":\"```json\\n{\\\"items\\\":[{\\\"group\\\":\\\"常量\\\",\\\"style\\\":\\\"UPPER_SNAKE_CASE\\\",\\\"value\\\":\\\"MAX_RETRY\\\"}]}\\n```\"}}]}");
                if (fenced.Items.Count != 1 || fenced.Items[0].Value != "MAX_RETRY") return "围栏 items 未解析: " + fenced.Error;

                var dedup = AiClient.ParseNamingResponse("{\"choices\":[{\"message\":{\"content\":\"{\\\"items\\\":[{\\\"group\\\":\\\"变量\\\",\\\"style\\\":\\\"camelCase\\\",\\\"value\\\":\\\"orderTime\\\"},{\\\"group\\\":\\\"类\\\",\\\"style\\\":\\\"PascalCase\\\",\\\"value\\\":\\\"OrderRecord\\\"}]}\"}}]}", new[] { "orderTime" });
                if (dedup.Items.Count != 1 || dedup.Items[0].Value != "OrderRecord") return "跨批去重失效";

                var serverError = AiClient.ParseNamingResponse("{\"error\":{\"message\":\"余额不足\"}}");
                if (serverError.Error != "余额不足") return "服务端 error 未透出";

                var empty = AiClient.ParseNamingResponse("{\"choices\":[{\"message\":{\"content\":\"{\\\"items\\\":[]}\"}}]}");
                if (empty.Error != "AI 返回内容缺少可用命名") return "空候选应报错: " + empty.Error;

                var notJson = AiClient.ParseNamingResponse("这不是 JSON");
                if (notJson.Error.Length == 0) return "非 JSON 应报错";
                return null;
            }));

            results.Add(Test("OcrImage：文件白名单 + 大小上限 + 解码校验", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var pngPath = Path.Combine(dir, "shot.png");
                    File.WriteAllBytes(pngPath, MakePngBytes());
                    var ok = OcrImage.FromFile(pngPath);
                    if (!ok.Ok) return "合法 png 应可装载: " + ok.Error;
                    if (ok.Width != 2 || ok.Height != 2) return "尺寸读取错误: " + ok.Width + "x" + ok.Height;
                    if (ok.Mime != "image/png") return "mime 应为 image/png";
                    if (!ok.DataUrl.StartsWith("data:image/png;base64,")) return "dataUrl 前缀错误";

                    var gifPath = Path.Combine(dir, "x.gif");
                    File.WriteAllBytes(gifPath, MakePngBytes());
                    if (OcrImage.FromFile(gifPath).Ok) return "非白名单扩展名应拒绝";

                    var broken = Path.Combine(dir, "broken.jpg");
                    File.WriteAllText(broken, "not an image");
                    if (OcrImage.FromFile(broken).Ok) return "损坏图片应拒绝";

                    if (OcrImage.FromFile(Path.Combine(dir, "missing.png")).Ok) return "不存在的文件应拒绝";
                    if (OcrImage.FromFile(dir).Ok) return "文件夹应拒绝";

                    var big = new byte[OcrImage.MaxBytes + 1];
                    if (OcrImage.FromBytes(big, "image/png").Ok) return "超过 10MB 应拒绝";
                    return null;
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("OcrImage：DIB 死 alpha（全 0）自动展平为不透明", () =>
            {
                // 复刻剪贴板 GetImage() 兜底链的产物：Bgra32 且 alpha 全 0（GDI 截图工具不写 alpha 字节）。
                // 修复前：解码正常但渲染全透明（「载入成功但卡片空白」）；修复后：应自动展平为 Bgr32。
                var source = new System.Windows.Media.Imaging.WriteableBitmap(3, 2, 96, 96,
                    System.Windows.Media.PixelFormats.Bgra32, null);
                var pixels = new byte[3 * 2 * 4];
                for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = 30; pixels[i + 1] = 60; pixels[i + 2] = 200; }
                source.WritePixels(new System.Windows.Int32Rect(0, 0, 3, 2), pixels, 3 * 4, 0);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source));
                byte[] deadAlphaPng;
                using (var ms = new MemoryStream()) { encoder.Save(ms); deadAlphaPng = ms.ToArray(); }

                var fixedRecord = OcrImage.FromBytes(deadAlphaPng, "image/png");
                if (!fixedRecord.Ok) return "死 alpha 图应修复后通过: " + fixedRecord.Error;
                if (fixedRecord.Width != 3 || fixedRecord.Height != 2) return "尺寸应保持 3x2";

                var frame = BitmapDecoder.Create(new MemoryStream(fixedRecord.Bytes),
                    BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                // WPF 转换可能选 Bgr32 或 Bgr24，只要无 alpha 通道即视为展平成功
                if (frame.Format != System.Windows.Media.PixelFormats.Bgr32
                    && frame.Format != System.Windows.Media.PixelFormats.Bgr24)
                {
                    return "应展平为无 alpha 格式，实际 " + frame.Format;
                }

                var bitmap = fixedRecord.ToBitmap();
                if (bitmap == null) return "修复后应可生成预览位图";
                if (bitmap.Format == System.Windows.Media.PixelFormats.Bgra32
                    || bitmap.Format == System.Windows.Media.PixelFormats.Pbgra32)
                {
                    return "预览位图仍带 alpha 通道: " + bitmap.Format;
                }

                // 正常带 alpha 的 PNG（alpha=255）不得被误伤
                var normalRecord = OcrImage.FromBytes(MakePngBytes(), "image/png");
                if (!normalRecord.Ok) return "正常 png 应通过: " + normalRecord.Error;
                if (normalRecord.Bytes.Length != MakePngBytes().Length) return "正常 png 不应被重编码";
                return null;
            }));

            results.Add(Test("ClipboardHistory：文件条目捕获/去重/落盘往返/失效判定", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var a = Path.Combine(dir, "alpha.txt");
                    var b = Path.Combine(dir, "beta.txt");
                    File.WriteAllText(a, "a");
                    File.WriteAllText(b, "b");

                    var drop = new System.Collections.Specialized.StringCollection();
                    drop.Add(a);
                    drop.Add(b);
                    var data = new DataObject();
                    data.SetFileDropList(drop);

                    var history = new ClipboardHistory(dir);
                    string skip;
                    var record = history.Capture(data, out skip);
                    if (record == null) return "文件条目应被捕获: " + skip;
                    if (record.Kind != ClipKind.Files) return "类型应为 Files";
                    if (record.Files.Count != 2) return "文件数应为 2，实际 " + record.Files.Count;
                    if (record.Files[0].Name != "alpha.txt") return "文件名解析错误: " + record.Files[0].Name;
                    if (record.Signature == null || record.Signature != record.Signature.ToLowerInvariant())
                        return "签名应为小写路径串: " + record.Signature;
                    if (record.Preview != "alpha.txt") return "标题应取首个文件名";

                    // 同路径再复制一次：不新增，只置顶
                    var duplicate = history.Capture(data, out skip);
                    if (duplicate != null || skip != "duplicate") return "重复文件应判重，实际 skip=" + skip;
                    if (history.Records.Count != 1) return "判重后记录数应仍为 1";

                    // 副标题：多文件同目录 → 「共 2 个文件 · 目录」
                    var subtitle = record.Subtitle;
                    if (subtitle.IndexOf("共 2 个文件", StringComparison.Ordinal) < 0) return "多文件副标题缺个数: " + subtitle;
                    if (subtitle.IndexOf(dir, StringComparison.OrdinalIgnoreCase) < 0) return "多文件副标题缺目录: " + subtitle;

                    // 落盘往返：重新打开同一目录应读回同一条
                    var reloaded = new ClipboardHistory(dir);
                    if (reloaded.Records.Count != 1) return "重启后记录数应为 1，实际 " + reloaded.Records.Count;
                    var restored = reloaded.Records[0];
                    if (restored.Kind != ClipKind.Files || restored.Files.Count != 2) return "往返后文件条目丢失";
                    if (!string.Equals(restored.Files[1].Path, b, StringComparison.OrdinalIgnoreCase)) return "往返后路径不一致";

                    // 失效判定：删掉文件 → 灰显 + 副标题提示 + 写回前筛选
                    File.Delete(a);
                    File.Delete(b);
                    var missing = new ClipboardHistory(dir).Records[0];
                    if (!missing.IsMissing) return "文件删除后应判为失效";
                    if (missing.Subtitle != "文件已不存在") return "失效副标题应为「文件已不存在」，实际 " + missing.Subtitle;
                    if (ClipboardHistory.ExistingPaths(missing.Files).Count != 0) return "失效路径应被写回筛掉";

                    File.WriteAllText(a, "a");
                    if (ClipboardHistory.ExistingPaths(missing.Files).Count != 1) return "存活路径应保留";
                    return null;
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("Theme：Dark 覆盖层与浅色颜色键集合一致（防漏键白屏）", () =>
            {
                var light = new ResourceDictionary { Source = new Uri("pack://application:,,,/Themes/Theme.xaml") };
                var dark = new ResourceDictionary { Source = new Uri("pack://application:,,,/Themes/Theme.Dark.xaml") };
                var lightColors = new System.Collections.Generic.SortedSet<string>();
                var darkColors = new System.Collections.Generic.SortedSet<string>();
                foreach (var k in light.Keys)
                    if (light[k] is SolidColorBrush) lightColors.Add(k.ToString());
                foreach (var k in dark.Keys)
                {
                    if (!(dark[k] is SolidColorBrush)) continue; // 阴影等非颜色覆盖不计入
                    if (!lightColors.Contains(k.ToString())) return "Dark 多出浅色没有的颜色键: " + k;
                    darkColors.Add(k.ToString());
                }
                foreach (var k in lightColors)
                    if (!darkColors.Contains(k)) return "Dark 缺少颜色键: " + k;
                if (darkColors.Count < 30) return "颜色键数量异常: " + darkColors.Count;
                return null;
            }));

            results.Add(Test("Theme：动效令牌两形态齐全且简洁模式为 0（防直切失效）", () =>
            {
                var light = new ResourceDictionary { Source = new Uri("pack://application:,,,/Themes/Theme.xaml") };
                var lite = new ResourceDictionary { Source = new Uri("pack://application:,,,/Themes/Theme.Lite.xaml") };
                var keys = new[] { "Motion.HoverMs", "Motion.SelectMs", "Motion.FadeMs", "Motion.MoveMs", "Motion.PopMs", "Motion.ListMs" };
                foreach (var key in keys)
                {
                    if (!(light[key] is double)) return "浅色缺动效令牌: " + key;
                    if ((double)light[key] <= 0) return "浅色动效令牌应为正数: " + key;
                    if (!(lite[key] is double)) return "简洁模式缺动效令牌: " + key;
                    if ((double)lite[key] != 0) return "简洁模式动效令牌应为 0（直切）: " + key;
                }
                // 既有令牌两形态都必须在，且简洁模式仍为 0
                foreach (var key in new[] { "Motion.SummonMs", "Motion.HideMs", "Motion.ToolResizeMs", "Motion.CollapseMs" })
                {
                    if (!(light[key] is double)) return "浅色缺既有动效令牌: " + key;
                    if (!(lite[key] is double)) return "简洁模式缺既有动效令牌: " + key;
                    if ((double)lite[key] != 0) return "简洁模式既有动效令牌应为 0: " + key;
                }
                if (!(light["Motion.Ease"] is System.Windows.Media.Animation.IEasingFunction))
                    return "缺统一缓动资源 Motion.Ease";
                if (!(light["Motion.EaseSym"] is System.Windows.Media.Animation.IEasingFunction))
                    return "缺对称缓动资源 Motion.EaseSym";
                return null;
            }));

            results.Add(Test("Naming：截断气泡——被省略号截断才挂 ToolTip", () =>
            {
                var text = "依据：下单时间在中文业务语境通常指订单创建时刻，英文常用 placedAt / orderCreatedAt / createdAt 等命名";
                var face = new Typeface("Microsoft YaHei UI");
                var brush = System.Windows.Media.Brushes.Black;
                if (!PyTools.Views.NamingView.IsTextTruncated(text, face, 12, brush, 1.0, 100))
                    return "宽 100px 装不下长文本却判为未截断";
                if (PyTools.Views.NamingView.IsTextTruncated("短文本", face, 12, brush, 1.0, 300))
                    return "宽 300px 装得下短文本却判为截断";
                if (PyTools.Views.NamingView.IsTextTruncated("", face, 12, brush, 1.0, 10))
                    return "空文本应判为未截断";
                return null;
            }));

            // ---- 网页搜索（2026-11-19）：别名前缀 / URL 拼接 / URL 直开 / 兜底条目 / 配置往返 ----

            results.Add(Test("网页搜索：预置引擎与别名（g / bd / bi）+ URL 模板", () =>
            {
                var engines = WebSearch.Defaults();
                if (engines.Count != 3) return "预置引擎数应为 3，实际 " + engines.Count;
                if (engines[0].Alias != "g" || engines[1].Alias != "bd" || engines[2].Alias != "bi")
                    return "预置别名不符: " + engines[0].Alias + "/" + engines[1].Alias + "/" + engines[2].Alias;
                if (engines[0].Url.IndexOf(WebSearch.Placeholder, StringComparison.Ordinal) < 0) return "Google 模板缺 %s";
                return null;
            }));

            results.Add(Test("网页搜索：别名前缀匹配（开头 + 空格 + 不分大小写 + 最长优先 + 禁用不触发）", () =>
            {
                var engines = WebSearch.Defaults();
                WebSearchEngine engine; string query;
                if (!WebSearch.TryMatchAlias("g cmd", engines, out engine, out query)) return "「g cmd」应命中";
                if (engine.Name != "Google" || query != "cmd") return "命中结果不符: " + engine.Name + "/" + query;
                if (!WebSearch.TryMatchAlias("G cmd", engines, out engine, out query) || engine.Name != "Google")
                    return "别名应不分大小写";
                if (!WebSearch.TryMatchAlias("bd ", engines, out engine, out query) || engine.Name != "百度" || query != "")
                    return "「bd 」应命中且查询为空";
                if (WebSearch.TryMatchAlias("google chrome安装", engines, out engine, out query))
                    return "「google …」不应命中（g 后不是空格）";
                if (WebSearch.TryMatchAlias("g", engines, out engine, out query)) return "「g」缺空格不应命中";
                if (WebSearch.TryMatchAlias("gcmd", engines, out engine, out query)) return "「gcmd」不应命中";

                var custom = new List<WebSearchEngine>
                {
                    new WebSearchEngine { Name = "G1", Alias = "g", Url = "https://a/?q=" + WebSearch.Placeholder },
                    new WebSearchEngine { Name = "G2", Alias = "google", Url = "https://b/?q=" + WebSearch.Placeholder }
                };
                if (!WebSearch.TryMatchAlias("google x", custom, out engine, out query) || engine.Name != "G2" || query != "x")
                    return "最长别名优先失效";

                var disabled = WebSearch.Defaults();
                disabled[0].Enabled = false;
                if (WebSearch.TryMatchAlias("g x", disabled, out engine, out query)) return "禁用引擎不应触发别名";

                if (!WebSearch.IsAliasValid("")) return "空别名应合法";
                if (WebSearch.IsAliasValid("g x")) return "含空格别名应非法";
                if (WebSearch.AliasConflict("BD", null, engines) == null) return "别名唯一性应不分大小写";
                return null;
            }));

            results.Add(Test("网页搜索：URL 拼接（编码 / 无 %s 直开 / 非法模板拒绝）", () =>
            {
                var google = new WebSearchEngine { Name = "Google", Url = "https://www.google.com/search?q=%s" };
                string url, error;
                if (!WebSearch.TryBuildUrl(google, "a b&c", out url, out error)) return "合法模板应拼出 URL: " + error;
                if (url != "https://www.google.com/search?q=a%20b%26c") return "编码不符: " + url;

                var chat = new WebSearchEngine { Name = "Chat", Url = "https://chat.deepseek.com/" };
                if (!WebSearch.TryBuildUrl(chat, "随便说点什么", out url, out error)) return "无 %s 模板应原样放行: " + error;
                if (url != "https://chat.deepseek.com/") return "无 %s 应原样返回: " + url;

                if (WebSearch.TryBuildUrl(new WebSearchEngine { Url = "ftp://x" }, "q", out url, out error))
                    return "非 http(s) 模板应拒绝";
                if (WebSearch.TryBuildUrl(new WebSearchEngine { Url = "" }, "q", out url, out error))
                    return "空模板应拒绝";
                if (error != "搜索地址为空") return "错误文案不符: " + error;
                return null;
            }));

            results.Add(Test("网页搜索：URL 直开判定（仅 http/https 前缀，不做域名模糊判定）", () =>
            {
                if (!WebSearch.IsUrl("https://example.com/a?b=1")) return "https URL 应识别";
                if (!WebSearch.IsUrl("http://intranet.local")) return "http URL 应识别";
                if (WebSearch.IsUrl("www.example.com")) return "裸域名不应识别";
                if (WebSearch.IsUrl("ftp://example.com")) return "ftp 不应识别";
                if (WebSearch.IsUrl("https://exa mple.com")) return "含空格不应识别";
                if (WebSearch.IsUrl("cmd")) return "普通词不应识别";

                var entry = WebSearch.BuildUrlEntry("https://example.com/x");
                if (!entry.IsCommand || entry.CommandId != "web-open" || entry.CommandArg != "https://example.com/x")
                    return "URL 直开条目未带命令参数";
                if (entry.Name != "用浏览器打开") return "URL 直开条目标题不符: " + entry.Name;
                return null;
            }));

            results.Add(Test("网页搜索：兜底条目（默认引擎在前 / 禁用不出现 / 空查询不出条目）", () =>
            {
                var engines = WebSearch.Defaults();
                engines[2].Enabled = true; // Bing 也算上，校验默认引擎排首
                var entries = WebSearch.BuildFallbackEntries(engines, "百度", "cmd");
                if (entries.Count != 3) return "启用 3 个引擎应出 3 条，实际 " + entries.Count;
                if (entries[0].Name.IndexOf("百度", StringComparison.Ordinal) < 0) return "默认引擎应排最前: " + entries[0].Name;
                if (entries[0].CommandId != "web-open" || !WebSearch.IsUrl(entries[0].CommandArg)) return "条目应带可打开的 URL";
                if (entries[0].TargetPath.IndexOf("默认", StringComparison.Ordinal) < 0) return "默认引擎副标题应标「默认」";

                if (WebSearch.BuildFallbackEntries(engines, "百度", "   ").Count != 0) return "空查询不应出兜底条目";

                engines[0].Enabled = false;
                foreach (var entry in WebSearch.BuildFallbackEntries(engines, "百度", "cmd"))
                    if (entry.Name.IndexOf("Google", StringComparison.Ordinal) >= 0) return "禁用引擎不应出现";
                return null;
            }));

            results.Add(Test("网页搜索：未完成的引擎行不参与（别名/兜底，新增空行场景）", () =>
            {
                var engines = WebSearch.Defaults();
                engines.Add(new WebSearchEngine { Name = "", Alias = "new", Url = "", Enabled = true });   // 全空新行
                engines.Add(new WebSearchEngine { Name = "",   Alias = "u",  Url = "https://a.example.com/?q=%s", Enabled = true }); // 只填了地址

                WebSearchEngine hit; string query;
                if (WebSearch.TryMatchAlias("new x", engines, out hit, out query)) return "URL 未填的新行不应触发别名";
                if (WebSearch.TryMatchAlias("u x", engines, out hit, out query)) return "名称未填的行不应触发别名";
                if (!WebSearch.TryMatchAlias("g x", engines, out hit, out query)) return "预置引擎不应受影响";
                if (hit.Name != "Google") return "命中引擎不符: " + hit.Name;

                var entries = WebSearch.BuildFallbackEntries(engines, "Google", "cmd");
                foreach (var entry in entries)
                    if (entry.Name.IndexOf("a.example.com", StringComparison.Ordinal) >= 0 || entry.Name.Trim() == "用  搜索「cmd」")
                        return "名称未填的行不应出现在兜底条目: " + entry.Name;
                if (entries.Count != 2) return "应只有 2 个有效引擎出条目，实际 " + entries.Count;
                return null;
            }));

            results.Add(Test("网页搜索：配置往返（引擎表 ArrayList 解析 / 开关 / 默认引擎 / 删空不回落预置）", () =>
            {
                var path = Path.Combine(Path.GetTempPath(), "pytools-selftest-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    var cfg = AppConfig.Load(path);
                    if (cfg.WebSearchEnabled) return "网页搜索默认应关闭";
                    if (cfg.WebSearchEngines.Count != 3) return "未配置时应回预置 3 个引擎，实际 " + cfg.WebSearchEngines.Count;

                    cfg.WebSearchEnabled = true;
                    cfg.WebSearchEngines[1].Alias = "baidu";
                    cfg.WebSearchEngines[2].Enabled = true;
                    cfg.WebSearchDefault = "百度";
                    cfg.SaveWebSearch();

                    var reloaded = AppConfig.Load(path);
                    if (!reloaded.WebSearchEnabled) return "开关未持久化";
                    if (reloaded.WebSearchEngines.Count != 3) return "引擎表未持久化，实际 " + reloaded.WebSearchEngines.Count;
                    if (reloaded.WebSearchEngines[1].Alias != "baidu") return "别名未持久化";
                    if (!reloaded.WebSearchEngines[2].Enabled) return "启用状态未持久化";
                    if (reloaded.WebSearchDefault != "百度") return "默认引擎未持久化: " + reloaded.WebSearchDefault;

                    reloaded.WebSearchEngines.Clear();
                    reloaded.SaveWebSearch();
                    if (AppConfig.Load(path).WebSearchEngines.Count != 0) return "删空后不应回落预置";
                    return null;
                }
                finally { try { File.Delete(path); } catch { } }
            }));

            // ---- 工作流（2026-11-25）：存储往返 / 参数档案 / 模板构建 / 匹配条目 / 引擎校验失败路径 ----

            results.Add(Test("工作流：存储往返（ArrayList 解析 / 延时 / 未知类型跳过 / 畸形容忍）", () =>
            {
                var path = Path.Combine(Path.GetTempPath(), "pytools-selftest-wf-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    if (WorkflowStore.Load(path).Count != 0) return "文件不存在应得空清单";
                    var workflows = new List<WorkflowDef>
                    {
                        new WorkflowDef
                        {
                            Name = "前端开发环境",
                            Steps = new List<WorkflowStep>
                            {
                                new WorkflowStep { Type = WorkflowStepType.App, Exe = "C:\\Program Files\\Git\\git-bash.exe", ArgsTemplate = "--cd={path}", OpenPath = "C:\\proj", DelaySeconds = 2 },
                                new WorkflowStep { Type = WorkflowStepType.Cmd, Dir = "C:\\proj", Command = "npm run dev", RunAsAdmin = true, DelaySeconds = 30 },
                                new WorkflowStep { Type = WorkflowStepType.Path, Target = "https://example.com" },
                                new WorkflowStep { Type = "unknown", Exe = "x" }, // 未知类型应跳过
                            }
                        }
                    };
                    WorkflowStore.Save(path, workflows);
                    var reloaded = WorkflowStore.Load(path);
                    if (reloaded.Count != 1) return "工作流数不符: " + reloaded.Count;
                    var def = reloaded[0];
                    if (def.Name != "前端开发环境") return "名称不符: " + def.Name;
                    if (def.Steps.Count != 3) return "未知类型应被跳过，实际 " + def.Steps.Count + " 步";
                    if (def.Steps[0].ArgsTemplate != "--cd={path}" || def.Steps[0].DelaySeconds != 2) return "app 步骤字段不符";
                    if (def.Steps[1].Command != "npm run dev" || def.Steps[1].DelaySeconds != 30) return "cmd 步骤字段不符";
                    if (!def.Steps[1].RunAsAdmin) return "cmd 步骤 runAsAdmin 往返丢失";
                    if (def.Steps[0].RunAsAdmin || def.Steps[2].RunAsAdmin) return "非管理员步骤不应被误置位";
                    if (def.Steps[2].Target != "https://example.com" || def.Steps[2].DelaySeconds != 0) return "path 步骤字段不符";

                    File.WriteAllText(path, "{不是 JSON");   // 畸形容忍
                    if (WorkflowStore.Load(path).Count != 0) return "畸形 JSON 应得空清单";
                    return null;
                }
                finally { try { File.Delete(path); } catch { } }
            }));

            results.Add(Test("工作流：有效判定（无步骤 / 全空步骤 / 有命令即有效）", () =>
            {
                if (new WorkflowDef { Name = "X" }.IsValid()) return "无步骤应无效";
                if (new WorkflowDef { Name = "X", Steps = new List<WorkflowStep> { new WorkflowStep() } }.IsValid())
                    return "全空步骤应无效";
                if (new WorkflowDef { Name = "X", Steps = new List<WorkflowStep> { new WorkflowStep { Type = WorkflowStepType.App } } }.IsValid())
                    return "未设 exe 的 app 步骤应无效";
                if (!new WorkflowDef { Name = "X", Steps = new List<WorkflowStep> { new WorkflowStep { Type = WorkflowStepType.Cmd, Command = "dir" } } }.IsValid())
                    return "有命令的 cmd 步骤应有效";
                if (new WorkflowDef { Steps = new List<WorkflowStep> { new WorkflowStep { Type = WorkflowStepType.Path, Target = "C:\\" } } }.IsValid())
                    return "名称为空应无效";
                return null;
            }));

            results.Add(Test("工作流：CMD 管理员步骤（Clone / 旧配置默认 false / 摘要标记 / 宽容解析）", () =>
            {
                var admin = new WorkflowStep { Type = WorkflowStepType.Cmd, Command = "npm run dev", RunAsAdmin = true };
                if (!admin.Clone().RunAsAdmin) return "Clone 未保留 RunAsAdmin";
                var plain = new WorkflowStep { Type = WorkflowStepType.Cmd, Command = "npm run dev" };
                if (plain.Clone().RunAsAdmin) return "普通步骤 Clone 误置位";
                if (admin.Summary().IndexOf("管理员", StringComparison.Ordinal) < 0) return "管理员步骤摘要缺标记";
                if (plain.Summary().IndexOf("管理员", StringComparison.Ordinal) >= 0) return "普通步骤摘要不应有管理员标记";

                // 旧配置（无 runAsAdmin 字段）默认 false —— 向后兼容
                var oldSteps = new System.Collections.ArrayList();
                oldSteps.Add(new Dictionary<string, object> { { "type", "cmd" }, { "dir", "C:\\" }, { "command", "dir" } });
                var oldRoot = new System.Collections.ArrayList();
                oldRoot.Add(new Dictionary<string, object> { { "name", "old" }, { "steps", oldSteps } });
                var oldList = WorkflowStore.ParseList(oldRoot);
                if (oldList.Count != 1 || oldList[0].Steps.Count != 1) return "旧配置解析失败";
                if (oldList[0].Steps[0].RunAsAdmin) return "旧配置无 runAsAdmin 字段应默认 false";

                // 新字段：JSON 原生 bool 与字符串 "1" 都识别
                var newSteps = new System.Collections.ArrayList();
                newSteps.Add(new Dictionary<string, object> { { "type", "cmd" }, { "dir", "C:\\" }, { "command", "dir" }, { "runAsAdmin", true } });
                newSteps.Add(new Dictionary<string, object> { { "type", "cmd" }, { "dir", "C:\\" }, { "command", "echo" }, { "runAsAdmin", "1" } });
                var newRoot = new System.Collections.ArrayList();
                newRoot.Add(new Dictionary<string, object> { { "name", "new" }, { "steps", newSteps } });
                var newList = WorkflowStore.ParseList(newRoot);
                if (newList.Count != 1 || newList[0].Steps.Count != 2) return "新配置解析失败";
                if (!newList[0].Steps[0].RunAsAdmin || !newList[0].Steps[1].RunAsAdmin) return "runAsAdmin true/1 未解析";
                return null;
            }));

            results.Add(Test("工作流：CMD 参数显式 cd 到工作目录（提权路径目录不丢）", () =>
            {
                var normal = WorkflowArgs.BuildCmdArguments("C:\\proj", "npm run dev");
                if (normal != "/d /k cd /d \"C:\\proj\" & npm run dev") return "普通目录参数不符: " + normal;
                var spaced = WorkflowArgs.BuildCmdArguments("C:\\Program Files\\My App", "dir");
                if (spaced != "/d /k cd /d \"C:\\Program Files\\My App\" & dir") return "含空格目录参数不符: " + spaced;
                var root = WorkflowArgs.BuildCmdArguments("C:\\", "cd");
                if (root != "/d /k cd /d \"C:\\\" & cd") return "根目录反斜杠被截断: " + root;
                return null;
            }));

            results.Add(Test("工作流：参数档案预填（code/git-bash/chrome 命中 / 未知默认 / lnk 参数叠加）", () =>
            {
                if (WorkflowArgs.PresetTemplate("C:\\x\\CODE.EXE", null) != "{path}") return "code.exe 应命中 {path}（不分大小写）";
                if (WorkflowArgs.PresetTemplate("C:\\Git\\git-bash.exe", null) != "--cd={path}") return "git-bash.exe 应命中 --cd={path}";
                if (WorkflowArgs.PresetTemplate("C:\\Chrome\\chrome.exe", null) != "{path}") return "chrome.exe 应命中 {path}";
                if (WorkflowArgs.PresetTemplate("C:\\未知\\app.exe", null) != "{path}") return "未知应用应默认 {path}";
                if (WorkflowArgs.PresetTemplate("C:\\x\\app.exe", "/a /b") != "/a /b {path}") return "lnk 参数应叠加 {path}";
                if (WorkflowArgs.PresetTemplate("C:\\x\\app.exe", "--f={path}") != "--f={path}") return "lnk 参数已含 {path} 不应重复叠加";
                if (!WorkflowArgs.IsKnownPreset("c:\\a\\git-bash.exe")) return "IsKnownPreset 应命中";
                if (WorkflowArgs.IsKnownPreset("c:\\a\\other.exe")) return "未知应用不应命中档案";
                if (WorkflowArgs.PresetNote("C:\\Git\\git-bash.exe").IndexOf("Git Bash", StringComparison.Ordinal) < 0)
                    return "档案说明应含 Git Bash 语义";
                return null;
            }));

            results.Add(Test("工作流：参数模板构建（替换 / 空格引号 / 多占位 / 无占位 / 空路径）", () =>
            {
                if (WorkflowArgs.BuildArgs("{path}", "C:\\proj") != "C:\\proj") return "简单替换失败";
                if (WorkflowArgs.BuildArgs("--cd={path}", "C:\\my proj") != "--cd=\"C:\\my proj\"") return "含空格路径应加引号";
                if (WorkflowArgs.BuildArgs("--cd={path}", "C:\\proj") != "--cd=C:\\proj") return "无空格路径不应加引号";
                if (WorkflowArgs.BuildArgs("{path} --x={path}", "a") != "a --x=a") return "多占位应全部替换";
                if (WorkflowArgs.BuildArgs("--new-window", "C:\\x") != "--new-window") return "无占位模板应原样返回";
                if (WorkflowArgs.BuildArgs("{path}", "") != "") return "空路径应得空参数";
                if (WorkflowArgs.BuildArgs(null, "x") != "") return "null 模板应得空参数";
                return null;
            }));

            results.Add(Test("工作流：WorkingDirectory 推断（文件夹=本身 / 文件=父目录 / 网址=空）", () =>
            {
                var temp = Path.Combine(Path.GetTempPath(), "pytools-selftest-wfdir-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(temp);
                    if (WorkflowArgs.WorkingDirFor(temp) != temp) return "文件夹应取本身";
                    var file = Path.Combine(temp, "a.txt");
                    File.WriteAllText(file, "x");
                    if (WorkflowArgs.WorkingDirFor(file) != temp) return "文件应取父目录";
                    if (WorkflowArgs.WorkingDirFor("https://example.com") != "") return "网址应为空串";
                    if (WorkflowArgs.WorkingDirFor("C:\\不存在\\" + Guid.NewGuid().ToString("N")) != "") return "不存在路径应为空串";
                    if (WorkflowArgs.WorkingDirFor("") != "") return "空路径应为空串";
                    return null;
                }
                finally { try { Directory.Delete(temp, true); } catch { } }
            }));

            results.Add(Test("工作流：搜索匹配与条目（前缀优先 / 包含 / 拼音首字母 / 无效不出条目）", () =>
            {
                var defs = new List<WorkflowDef>
                {
                    new WorkflowDef { Name = "前端开发环境", Steps = new List<WorkflowStep> { new WorkflowStep { Type = WorkflowStepType.Cmd, Command = "dir" } } },
                    new WorkflowDef { Name = "测试前端流程", Steps = new List<WorkflowStep> { new WorkflowStep { Type = WorkflowStepType.Cmd, Command = "dir" } } },
                    new WorkflowDef { Name = "日报环境", Steps = new List<WorkflowStep> { new WorkflowStep { Type = WorkflowStepType.Path, Target = "C:\\" } } },
                    new WorkflowDef { Name = "空壳", Steps = new List<WorkflowStep>() },
                };
                var hits = WorkflowCatalog.Match(defs, "前端");
                if (hits.Count != 2 || hits[0].Name != "前端开发环境") return "前缀命中应排前: " + string.Join(",", hits.ConvertAll(h => h.Name));
                hits = WorkflowCatalog.Match(defs, "rb"); // 拼音首字母（日报→rb，Pinyin.Ready 时）
                if (Pinyin.Ready && (hits.Count == 0 || hits[0].Name != "日报环境")) return "首字母 rb 应命中日报环境";
                if (WorkflowCatalog.Match(defs, "   ").Count != 0) return "空查询不应命中";
                if (WorkflowCatalog.Match(defs, "空壳").Count != 0) return "无效工作流不应参与匹配";

                var entries = WorkflowCatalog.BuildEntries(defs, "前端");
                if (entries.Count != 2) return "条目数不符: " + entries.Count;
                if (!entries[0].IsCommand || entries[0].CommandId != "workflow-run") return "条目 CommandId 不符";
                if (entries[0].CommandArg != "前端开发环境") return "条目应携带工作流名";
                if (entries[0].IconKey != "Icon.Workflow") return "条目图标键不符";
                if (entries[0].TargetPath != "CMD 1 · 共 1 步") return "副标题摘要不符: " + entries[0].TargetPath;

                var mix = new WorkflowDef
                {
                    Name = "混合",
                    Steps = new List<WorkflowStep>
                    {
                        new WorkflowStep { Type = WorkflowStepType.App, Exe = "code.exe" },
                        new WorkflowStep { Type = WorkflowStepType.Cmd, Command = "npm run dev" },
                        new WorkflowStep { Type = WorkflowStepType.App, Exe = "git-bash.exe" },
                        new WorkflowStep { Type = WorkflowStepType.Path, Target = "C:\\" },
                    }
                };
                var mixSummary = WorkflowCatalog.Summarize(mix);
                if (mixSummary != "应用 2 · CMD 1 · 文件夹/网址 1 · 共 4 步") return "混合摘要不符: " + mixSummary;
                if (WorkflowCatalog.Summarize(defs[3]) != "空流程") return "空流程摘要不符";
                return null;
            }));

            results.Add(Test("工作流：引擎失败路径与登记（校验失败即中止 / 重试语义 / 同名登记）", () =>
            {
                // 只走校验失败路径，绝不真实启动进程
                var missing = Path.Combine(Path.GetTempPath(), "pytools-selftest-noexe-" + Guid.NewGuid().ToString("N") + ".exe");
                var def = new WorkflowDef
                {
                    Name = "自测工作流",
                    Steps = new List<WorkflowStep>
                    {
                        new WorkflowStep { Type = WorkflowStepType.App, Exe = missing },
                        new WorkflowStep { Type = WorkflowStepType.Cmd, Dir = "C:\\", Command = "" }, // 空命令：单步点火走校验失败，不真启动
                    }
                };
                var engine = new WorkflowEngine(def, Path.GetTempPath());
                var events = 0;
                engine.Changed += delegate { events++; };
                WorkflowRunner.Register("自测工作流", engine);
                WorkflowEngine hit;
                if (!WorkflowRunner.TryGetActive("自测工作流", out hit) || hit != engine) return "登记应可取回";

                engine.Start();
                if (engine.Phase != WorkflowEngine.RunPhase.Failed) return "rooted 不存在 exe 应校验失败，实际 " + engine.Phase;
                if (engine.FailedIndex != 0) return "失败步骤应为 #0";
                if (engine.Status[0] != WorkflowEngine.StepStatus.Failed) return "步骤 0 状态应为 Failed";
                if (engine.Status[1] != WorkflowEngine.StepStatus.Pending) return "步骤 1 应保持 Pending";
                if (events == 0) return "引擎应触发 Changed 事件";
                if (engine.LastError.IndexOf("找不到应用", StringComparison.Ordinal) < 0) return "失败原因不符: " + engine.LastError;

                engine.RetryStep(1); // 非 Failed 节点重试应无操作（且绝不真实启动）
                if (engine.Status[1] != WorkflowEngine.StepStatus.Pending) return "重试非失败节点不应生效";

                engine.StepSingle(1); // Failed 相位允许单步点火未执行节点 → 空命令走校验失败
                if (engine.Status[1] != WorkflowEngine.StepStatus.Failed) return "单步点火空命令应标记失败";
                if (engine.FailedIndex != 1) return "单步失败后 FailedIndex 应为 #1";
                if (engine.LastError != "命令为空") return "失败原因不符: " + engine.LastError;

                engine.RetryStep(0); // 重试步骤 0（rooted 不存在 exe）→ 仍失败且不启动
                if (engine.Phase != WorkflowEngine.RunPhase.Failed || engine.FailedIndex != 0)
                    return "重试失败节点应回到该节点的失败态";

                engine.Abort();
                if (engine.Phase != WorkflowEngine.RunPhase.Aborted) return "Abort 后应为 Aborted";
                if (engine.IsBusy) return "Aborted 不应算 Busy";
                WorkflowRunner.Remove("自测工作流", engine);
                WorkflowEngine gone;
                if (WorkflowRunner.TryGetActive("自测工作流", out gone)) return "Remove 后不应再取回";
                return null;
            }));

            results.Add(Test("工作流：引擎空命令失败 + Abort + 登记移除", () =>
            {
                var def = new WorkflowDef
                {
                    Name = "自测工作流2",
                    Steps = new List<WorkflowStep> { new WorkflowStep { Type = WorkflowStepType.Cmd, Dir = "C:\\", Command = "" } }
                };
                var engine = new WorkflowEngine(def, Path.GetTempPath());
                WorkflowRunner.Register("自测工作流2", engine);
                engine.Start();
                if (engine.Phase != WorkflowEngine.RunPhase.Failed) return "空命令应校验失败，实际 " + engine.Phase;
                if (engine.LastError != "命令为空") return "失败原因不符: " + engine.LastError;
                engine.Abort();
                if (engine.Phase != WorkflowEngine.RunPhase.Aborted) return "Abort 后应为 Aborted";
                if (engine.IsBusy) return "Aborted 不应算 Busy";
                WorkflowRunner.Remove("自测工作流2", engine);
                WorkflowEngine gone;
                if (WorkflowRunner.TryGetActive("自测工作流2", out gone)) return "Remove 后不应再取回";
                return null;
            }));

            results.Add(Test("工作流：配置开关往返（v2.workflowEnabled 默认关 / 持久化）", () =>
            {
                var path = Path.Combine(Path.GetTempPath(), "pytools-selftest-wfcfg-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    var cfg = AppConfig.Load(path);
                    if (cfg.WorkflowEnabled) return "工作流默认应关闭";
                    cfg.SaveWorkflowEnabled(true);
                    if (!AppConfig.Load(path).WorkflowEnabled) return "开关未持久化";
                    AppConfig.Load(path).SaveWorkflowEnabled(false);
                    if (AppConfig.Load(path).WorkflowEnabled) return "关闭未持久化";
                    return null;
                }
                finally { try { File.Delete(path); } catch { } }
            }));

            results.Add(Test("快搜：过滤（空查询/精确/前缀/包含/目录优先）", () =>
            {
                var dir = Path.Combine(Path.GetTempPath(), "pytools-selftest-fs-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "alpha.txt"), "x");
                    Directory.CreateDirectory(Path.Combine(dir, "alpine"));
                    File.WriteAllText(Path.Combine(dir, "beta.log"), "x");

                    var all = FolderSearch.Load(dir, false);
                    if (all.Count != 3) return "枚举数量不符：" + all.Count;

                    if (FolderSearch.Filter(all, "", false).Count != 0) return "空查询应返回空表";

                    var exact = FolderSearch.Filter(all, "alpha.txt", false);
                    if (exact.Count != 1 || exact[0].Name != "alpha.txt") return "精确匹配不符";

                    var prefix = FolderSearch.Filter(all, "alp", false);
                    if (prefix.Count != 2) return "前缀匹配应为 2 项，实际 " + prefix.Count;
                    if (!prefix[0].IsDirectory) return "同分时应目录优先（alpine）";

                    if (FolderSearch.Filter(all, "eta", false).Count != 1) return "包含匹配失败";
                    if (FolderSearch.Filter(all, "zzz", false).Count != 0) return "无匹配应返回空表";
                    return null;
                }
                finally { try { Directory.Delete(dir, true); } catch { } }
            }));

            results.Add(Test("快搜：拼音首字母匹配（开关生效）", () =>
            {
                if (!Pinyin.Ready) return null; // 拼音表不可用时跳过（不算失败）
                var dir = Path.Combine(Path.GetTempPath(), "pytools-selftest-fsp-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(Path.Combine(dir, "报告"));
                    var all = FolderSearch.Load(dir, true);
                    if (all.Count != 1) return "枚举数量不符：" + all.Count;
                    if (all[0].Initials.Count == 0) return "未生成拼音首字母";

                    var key = all[0].Initials[0];
                    if (string.IsNullOrEmpty(key)) return "首字母串为空";
                    var head = key.Substring(0, 1);

                    if (FolderSearch.Filter(all, head, true).Count != 1) return "拼音开时应能匹配 " + head;
                    if (FolderSearch.Filter(all, head, false).Count != 0) return "拼音关时不应匹配首字母";
                    return null;
                }
                finally { try { Directory.Delete(dir, true); } catch { } }
            }));

            results.Add(Test("快搜：右下角定位（正常/过宽贴左/过高贴顶/空工作区）", () =>
            {
                var work = new Rect(100, 50, 1000, 800);
                var pos = ScreenLayout.BottomRightInWork(work, 400, 300, 16);
                if (Math.Abs(pos.Item1 - (work.Right - 400 - 16)) > 0.01) return "left 不符：" + pos.Item1;
                if (Math.Abs(pos.Item2 - (work.Bottom - 300 - 16)) > 0.01) return "top 不符：" + pos.Item2;

                if (ScreenLayout.BottomRightInWork(work, 2000, 300, 16).Item1 != work.Left)
                    return "超宽时应贴工作区左缘";
                if (ScreenLayout.BottomRightInWork(work, 400, 2000, 16).Item2 != work.Top)
                    return "超高时应贴工作区顶边";

                var empty = ScreenLayout.BottomRightInWork(Rect.Empty, 400, 300, 16);
                if (empty.Item1 != 0 || empty.Item2 != 0) return "空工作区应返回 (0,0)";
                return null;
            }));

            results.Add(Test("快搜：触发判定（裸 / + 资源管理器 + 非输入框）", () =>
            {
                const uint slash = 0xBF;
                if (!ExplorerSlashHook.ShouldTrigger(slash, false, false, false, false, "CabinetWClass", "DirectUIHWND"))
                    return "资源管理器文件列表里的裸 / 应接管";
                if (ExplorerSlashHook.ShouldTrigger(slash, false, false, false, true, "CabinetWClass", "DirectUIHWND"))
                    return "Shift+/ 是问号，应放行";
                if (ExplorerSlashHook.ShouldTrigger(slash, true, false, false, false, "CabinetWClass", "DirectUIHWND"))
                    return "Ctrl+/ 应放行";
                if (ExplorerSlashHook.ShouldTrigger(slash, false, true, false, false, "CabinetWClass", "DirectUIHWND"))
                    return "Alt+/ 应放行";
                if (ExplorerSlashHook.ShouldTrigger(slash, false, false, true, false, "CabinetWClass", "DirectUIHWND"))
                    return "Win+/ 应放行";
                if (ExplorerSlashHook.ShouldTrigger(slash, false, false, false, false, "Notepad", ""))
                    return "非资源管理器前台应放行";
                if (ExplorerSlashHook.ShouldTrigger(slash, false, false, false, false, "CabinetWClass", "Edit"))
                    return "焦点在地址栏/搜索框时应放行";
                if (ExplorerSlashHook.ShouldTrigger(0x41, false, false, false, false, "CabinetWClass", "DirectUIHWND"))
                    return "非 / 键应放行";
                return null;
            }));

            results.Add(Test("路径条目：行表（目录 3 行 / 文件 2 行 / 不存在 → 父目录 / 非路径不出行）", () =>
            {
                var dir = Path.Combine(Path.GetTempPath(), "pytools-selftest-pq-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(dir);
                    var file = Path.Combine(dir, "note.txt");
                    File.WriteAllText(file, "x");

                    // 目录：打开目录 + 两个终端
                    var dirRows = PathQuery.BuildRows(dir);
                    if (dirRows.Count != 3) return "目录应有 3 行，实际 " + dirRows.Count;
                    if (dirRows[0].Name != "打开目录" || dirRows[0].CommandArg != PathQuery.KindDirectory)
                        return "首行应为「打开目录」";
                    if (dirRows[1].Name != "在 CMD 打开目录" || dirRows[1].CommandArg != PathQuery.KindCmd)
                        return "次行应为「在 CMD 打开目录」";
                    if (dirRows[2].Name != "在 PowerShell 打开目录" || dirRows[2].CommandArg != PathQuery.KindPowershell)
                        return "末行应为「在 PowerShell 打开目录」";
                    foreach (var row in dirRows)
                        if (!PathQuery.IsPathEntry(row) || PathQuery.TargetOf(row) != dir)
                            return "目录各行都应指向该目录";

                    // 文件：打开文件 + 所在目录（后者 Path 存文件，TargetPath 存父目录）
                    var fileRows = PathQuery.BuildRows(file);
                    if (fileRows.Count != 2) return "文件应有 2 行，实际 " + fileRows.Count;
                    if (fileRows[0].Name != "打开文件" || fileRows[0].CommandArg != PathQuery.KindFile)
                        return "首行应为「打开文件」";
                    if (fileRows[0].IconPath != file) return "「打开文件」行应带图标路径";
                    if (PathQuery.IsFolderRow(fileRows[0])) return "「打开文件」行不应取文件夹图标";
                    if (fileRows[1].Name != "打开文件所在目录" || fileRows[1].CommandArg != PathQuery.KindFileDir)
                        return "次行应为「打开文件所在目录」";
                    if (PathQuery.TargetOf(fileRows[1]) != dir || fileRows[1].Path != file)
                        return "所在目录行应「显示父目录 + 记住文件」";
                    if (!PathQuery.IsFolderRow(fileRows[1])) return "所在目录行应取文件夹图标";

                    // 带引号（资源管理器「复制路径」）：同样识别
                    if (PathQuery.BuildRows("\"" + file + "\"").Count != 2) return "带引号的路径应脱壳后识别";

                    // 不存在但父目录在：一行「打开所在目录」，副标题标注路径不存在
                    var missingRows = PathQuery.BuildRows(Path.Combine(dir, "nope.txt"));
                    if (missingRows.Count != 1) return "不存在的路径应给 1 行（打开所在目录），实际 " + missingRows.Count;
                    if (missingRows[0].CommandArg != PathQuery.KindMissingDir) return "不存在路径的行应为 missing-dir";
                    if (PathQuery.TargetOf(missingRows[0]) != dir) return "不存在路径应落到父目录";
                    if (PathQuery.SubtitleOf(missingRows[0]).IndexOf("路径不存在", StringComparison.Ordinal) < 0)
                        return "不存在路径的副标题应标注「路径不存在」";

                    // 非路径 / 半截盘符 / 父目录也没有：不出行
                    if (PathQuery.BuildRows("notepad").Count != 0) return "普通查询词不应出路径行";
                    if (PathQuery.BuildRows("C:").Count != 0) return "盘符单独输入不应出路径行";
                    if (PathQuery.BuildRows(Path.Combine(dir, "nope", "x.txt")).Count != 0)
                        return "父目录不存在的路径不应出路径行";
                    return null;
                }
                finally { try { Directory.Delete(dir, true); } catch { } }
            }));

            results.Add(Test("收藏：缺文件回退空库（不抛异常）", () =>
            {
                var path = Path.Combine(Path.GetTempPath(), "pytools-selftest-fav-" + Guid.NewGuid().ToString("N") + ".json");
                var favs = Favorites.Load(path);
                if (favs.Groups.Count != 0) return "空库应无组，实际 " + favs.Groups.Count;
                if (favs.Find("素材") != null) return "空库里不该找到组";
                return null;
            }));

            results.Add(Test("收藏：组名校验（空 / 保留字 / 含空格 / 重名）", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var favs = Favorites.Load(Path.Combine(dir, "collections.json"));
                    var g = favs.Create("素材");
                    string error;
                    if (favs.NameAvailable("", null, out error)) return "空名应被拒";
                    if (favs.NameAvailable(Favorites.ReservedWord, null, out error)) return "保留字应被拒";
                    if (favs.NameAvailable("我的 素材", null, out error)) return "含空格应被拒";
                    if (favs.NameAvailable("素材", null, out error)) return "其它新名与已有组重名应被拒";
                    if (!favs.NameAvailable("素材", g, out error)) return "自身改名（同名）应放行";
                    if (!favs.NameAvailable("SuCai", null, out error)) return "不同名应放行";
                    return null;
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("收藏：组名大小写不敏感，重名只认第一条", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var path = Path.Combine(dir, "collections.json");
                    File.WriteAllText(path, "{\"groups\":[{\"name\":\"Assets\"},{\"name\":\"assets\"}]}");
                    var favs = Favorites.Load(path);
                    if (favs.Groups.Count != 1) return "重名组应只保留一条，实际 " + favs.Groups.Count;
                    if (favs.Find("ASSETS") == null) return "查找应大小写不敏感";
                    return null;
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("收藏：JSON 往返 + 顶层与组内未知键保留 + view 持久化", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var path = Path.Combine(dir, "collections.json");
                    File.WriteAllText(path,
                        "{\"v1Key\":1,\"groups\":[{\"name\":\"素材\",\"futureFlag\":true,\"items\":[]}]}");
                    var favs = Favorites.Load(path);
                    var group = favs.Find("素材");
                    if (group == null) return "组未读入";
                    group.View = "grid";
                    var added = favs.AddItems(group, new[] { dir });
                    if (added.Added != 1) return "加入条目失败 dup=" + added.Duplicates + " bad=" + added.Invalid;
                    favs.Save();

                    var text = File.ReadAllText(path);
                    if (text.IndexOf("v1Key", StringComparison.Ordinal) < 0) return "顶层未知键丢失";
                    if (text.IndexOf("futureFlag", StringComparison.Ordinal) < 0) return "组内未知键丢失";

                    var again = Favorites.Load(path);
                    var reloaded = again.Find("素材");
                    if (reloaded == null) return "回读失败";
                    if (reloaded.View != "grid") return "view 未持久化：" + reloaded.View;
                    if (reloaded.Items.Count != 1) return "条目数回读不符 " + reloaded.Items.Count;
                    return null;
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("收藏：同组同路径去重（大小写不敏感）与别名缺省", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var favs = Favorites.Load(Path.Combine(dir, "collections.json"));
                    var group = favs.Create("常用");
                    var first = favs.AddItems(group, new[] { dir });
                    if (first.Added != 1) return "首次加入应为 1 项";
                    if (first.Duplicates != 0 || first.Invalid != 0) return "首次加入不该有重复/无效";
                    var second = favs.AddItems(group, new[] { dir.ToUpperInvariant() });
                    if (second.Added != 0) return "同路径大写应判重复";
                    if (second.Duplicates != 1) return "重复计数不符 " + second.Duplicates;
                    var third = favs.AddItems(group, new[] { Path.Combine(dir, "不存在-" + Guid.NewGuid().ToString("N")) });
                    if (third.Added != 0) return "不存在路径不该加入";
                    if (third.Invalid != 1) return "无效计数不符 " + third.Invalid;
                    if (group.Items.Count != 1) return "去重后条目数应为 1，实际 " + group.Items.Count;

                    var name = Favorites.DisplayName(group.Items[0]);
                    var expected = Path.GetFileName(dir.TrimEnd('\\', '/'));
                    if (name != expected) return "别名缺省应取目录名 " + expected + "，实际 " + name;
                    return null;
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("匹配度：档位（精确 / 前缀 / 词首 / 包含 / 不命中）", () =>
            {
                if (MatchScore.TierOf("weixin", "weixin") != MatchScore.Exact) return "完全相同应是 Exact 档";
                if (MatchScore.TierOf("weixin", "WEIXIN") != MatchScore.Exact) return "档位应不区分大小写";
                if (MatchScore.TierOf("weixin", "wei") != MatchScore.Prefix) return "开头命中应是 Prefix 档";
                if (MatchScore.TierOf("visual studio code", "studio") != MatchScore.WordStart)
                    return "命中词首应是 WordStart 档";
                if (MatchScore.TierOf("weixin", "xin") != MatchScore.Contains) return "中间命中应是 Contains 档";
                // 汉字之间没有分隔符：中文只会落到「包含」档
                if (MatchScore.TierOf("微信电脑版", "电脑") != MatchScore.Contains) return "中文中间命中应是 Contains 档";
                if (MatchScore.TierOf("weixin", "qq") != MatchScore.None) return "不命中应是 None 档";
                if (MatchScore.TierOf("", "qq") != MatchScore.None) return "空文本应是 None 档";
                return null;
            }));

            results.Add(Test("匹配度：扣分（显示名 > exe 名 > 目录名，档位压过扣分）", () =>
            {
                var appExact = MatchScore.ForApp(MatchScore.Exact, 0);
                var appExe = MatchScore.ForApp(MatchScore.Exact, 1);
                var appFolder = MatchScore.ForApp(MatchScore.Exact, 2);
                var appPrefix = MatchScore.ForApp(MatchScore.Prefix, 0);
                var initialsExact = MatchScore.ForInitials(MatchScore.Exact);
                if (!(appExact > appExe && appExe > appFolder)) return "同档里应 显示名 > exe 名 > 目录名";
                if (!(appFolder > appPrefix)) return "档位应压倒扣分：目录名精确必须高于显示名前缀";
                if (initialsExact != appExe) return "拼音首字母精确应与 exe 名精确同分";
                if (MatchScore.ForApp(MatchScore.None, 0) != 0 || MatchScore.ForInitials(MatchScore.None) != 0)
                    return "不命中应得 0 分";
                return null;
            }));

            results.Add(Test("匹配度：稳定排序（同分保持入池次序）", () =>
            {
                var appWeak = new AppEntry { Name = "弱应用" };
                var favSame = new AppEntry { Name = "同分收藏" };
                var appStrong = new AppEntry { Name = "强应用" };
                var pool = new List<MatchHit>
                {
                    new MatchHit(appWeak, 400, MatchScore.Prefix),
                    new MatchHit(favSame, 400, MatchScore.Exact),
                    new MatchHit(appStrong, 500, MatchScore.Exact)
                };
                var sorted = MatchScore.Sort(pool);
                if (sorted.Count != 3) return "排序后条目数不对";
                if (sorted[0].Entry != appStrong) return "高分应排第一";
                if (sorted[1].Entry != appWeak) return "同分时应保持入池次序（应用在前）";
                if (sorted[2].Entry != favSame) return "同分收藏应排在其后";
                if (MatchScore.Sort(null).Count != 0) return "空池应返回空表";
                return null;
            }));

            results.Add(Test("收藏：入口查询（收藏 / favorites / fav）只出「浏览 + 新建」两条入口行", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var favs = Favorites.Load(Path.Combine(dir, "collections.json"));
                    favs.Create("素材");
                    favs.Create("文档");
                    foreach (var query in new[] { "收藏", "favorites", "FAV", "收藏夹" })
                    {
                        if (!Favorites.IsEntryQuery(query)) return "入口查询未识别：" + query;
                        var rows = Favorites.BuildPinnedRows(query, favs);
                        if (rows.Count != 2) return query + " 应有「浏览」+「新建」两行，实际 " + rows.Count;
                        if (!Favorites.IsKind(rows[0], Favorites.BrowseId)) return "首行应是浏览收藏夹（进专属状态）";
                        if (!Favorites.IsKind(rows[1], Favorites.KindNew)) return "次行应是新建收藏夹";
                    }
                    if (Favorites.IsEntryQuery("素材")) return "组名不该被当成入口查询";
                    if (Favorites.BuildPinnedRows("素材", favs).Count != 0) return "非入口查询不该出钉死行";
                    return null;
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("收藏：组列表（新建行 + 全组；组名/条目命中都算，过滤词按需带入）", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var favs = Favorites.Load(Path.Combine(dir, "collections.json"));
                    var group = favs.Create("素材");
                    favs.AddItems(group, new[] { dir });
                    group.Items[0].Alias = "图标包";
                    group.Items.Add(new FavoriteItem { Path = dir + "2", Alias = "旧图标" });
                    favs.Create("文档");

                    // 空过滤：首行新建 + 两个组，声明序
                    var all = Favorites.BuildGroupRows(favs, "");
                    if (all.Count != 3) return "空过滤应有新建行 + 2 组，实际 " + all.Count;
                    if (!Favorites.IsKind(all[0], Favorites.KindNew)) return "首行应是新建收藏夹";
                    if (!Favorites.IsKind(all[1], Favorites.KindOpenGroup)) return "其后应是组行";

                    // 组名命中：只带该组，且不把过滤词带进组内（否则进组一片空）
                    var byName = Favorites.BuildGroupRows(favs, "素");
                    if (byName.Count != 1) return "「素」应只命中 1 组，实际 " + byName.Count;
                    if (byName[0].Args != "") return "组名命中时进组不该带过滤词，实际「" + byName[0].Args + "」";

                    // 条目命中：组名里没有「图标」，但组内有 2 条命中 → 该组留下，过滤词带进组
                    var byItem = Favorites.BuildGroupRows(favs, "图标");
                    if (byItem.Count != 1) return "「图标」应只命中「素材」1 组，实际 " + byItem.Count;
                    if (byItem[0].Args != "图标") return "条目命中时应把过滤词带进组，实际「" + byItem[0].Args + "」";
                    if (Favorites.SubtitleOf(byItem[0]).IndexOf("命中 2 项", StringComparison.Ordinal) < 0)
                        return "副标题应标出命中条数：" + Favorites.SubtitleOf(byItem[0]);

                    // 组名 + 空格 + 过滤词：一步到位，只出那一行，过滤词是空格后的部分
                    var pinnedGroup = Favorites.BuildGroupRows(favs, "素材 图标");
                    if (pinnedGroup.Count != 1) return "「素材 图标」应只出 1 行，实际 " + pinnedGroup.Count;
                    if (pinnedGroup[0].Args != "图标") return "空格后的过滤词未带上，实际「" + pinnedGroup[0].Args + "」";
                    if (Favorites.BuildGroupRows(favs, "不存在 图标").Count != 0) return "空格前不是组名时不该出钉死行";
                    return null;
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("收藏：组视图行表（条目 + 修改行 + 失效清理行）", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var favs = Favorites.Load(Path.Combine(dir, "collections.json"));
                    var group = favs.Create("素材");
                    favs.AddItems(group, new[] { dir });
                    // 手工塞一条死链（AddItems 会拒掉不存在的路径，死链只可能来自「加过之后被删」）
                    group.Items.Add(new FavoriteItem { Path = Path.Combine(dir, "已删除-" + Guid.NewGuid().ToString("N")) });

                    var rows = Favorites.BuildItemRows(group, "");
                    if (rows.Count != 4) return "应为 2 条目 + 修改行 + 清理行，实际 " + rows.Count;
                    if (!Favorites.IsKind(rows[2], Favorites.KindEditGroup)) return "倒数第二行应是修改收藏夹";
                    if (!Favorites.IsKind(rows[3], Favorites.KindCleanup)) return "末行应是清理失效";

                    var deadRow = rows[1];
                    if (Favorites.SubtitleOf(deadRow).IndexOf("路径不存在", StringComparison.Ordinal) < 0)
                        return "死链行副标题应标注「路径不存在」";

                    if (Favorites.BuildItemRows(group, "xyz").Count != 0) return "无匹配过滤时应不出行（也不出管理行）";
                    return null;
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("专属状态别名：别名+空格进入（最长别名优先），整串即入口查询", () =>
            {
                string rest;
                // 收藏：fav / favorites / 收藏 / 收藏夹
                if (!Favorites.TryMatchModeAlias("fav 图标", out rest) || rest != "图标") return "「fav 图标」应进收藏态并带过滤词";
                if (!Favorites.TryMatchModeAlias("收藏 ", out rest) || rest != "") return "「收藏 」应进收藏态、过滤词为空";
                if (!Favorites.TryMatchModeAlias("收藏夹 素材", out rest) || rest != "素材") return "「收藏夹 素材」应进收藏态";
                if (Favorites.TryMatchModeAlias("收藏夹", out rest)) return "不带空格不算进入专属状态";
                if (Favorites.TryMatchModeAlias("favicon", out rest)) return "别名后必须紧跟空格";
                if (!Favorites.IsEntryQuery("fav")) return "「fav」应是入口查询";

                // 工作流：wf / workflow / 工作流
                if (!WorkflowCatalog.TryMatchModeAlias("wf 打包", out rest) || rest != "打包") return "「wf 打包」应进工作流态";
                if (!WorkflowCatalog.TryMatchModeAlias("workflow ", out rest)) return "「workflow 」应进工作流态";
                if (!WorkflowCatalog.IsEntryQuery("wf")) return "「wf」应是入口查询";
                if (WorkflowCatalog.IsEntryQuery("打包")) return "流程名不该被当成入口查询";
                return null;
            }));

            results.Add(Test("工作流：专属状态行表（管理行 + 全部流程；有过滤则收敛且管理行收起）", () =>
            {
                var flows = new List<WorkflowDef>
                {
                    new WorkflowDef { Name = "打包发布", Steps = new List<WorkflowStep> { new WorkflowStep { Type = WorkflowStepType.Cmd, Command = "echo hi" } } },
                    new WorkflowDef { Name = "重装依赖", Steps = new List<WorkflowStep> { new WorkflowStep { Type = WorkflowStepType.Cmd, Command = "echo hi" } } }
                };
                var all = WorkflowCatalog.BuildModeRows(flows, "", pinyinEnabled: false);
                if (all.Count != 3) return "空过滤应是管理行 + 2 流程，实际 " + all.Count;
                if (!string.Equals(all[0].CommandId, WorkflowCatalog.ManageId, StringComparison.OrdinalIgnoreCase))
                    return "首行应是工作流管理（直达设置页）";
                if (!string.Equals(all[1].CommandId, "workflow-run", StringComparison.OrdinalIgnoreCase)) return "其后应是可运行的流程行";
                if (all[1].Name != "打包发布") return "行名应直接用流程名，实际 " + all[1].Name;

                var filtered = WorkflowCatalog.BuildModeRows(flows, "打包", pinyinEnabled: false);
                if (filtered.Count != 1) return "「打包」应只留 1 条，实际 " + filtered.Count;
                if (string.Equals(filtered[0].CommandId, WorkflowCatalog.ManageId, StringComparison.OrdinalIgnoreCase))
                    return "有过滤词时管理行应收起（否则回车会落在管理上）";
                return null;
            }));

            results.Add(Test("窗口排布：别名解析与入口行", () =>
            {
                string rest;
                if (!WindowArrange.TryMatchModeAlias("win ", out rest) || rest != "") return "「win␣」应进排布态";
                if (!WindowArrange.TryMatchModeAlias("win 左", out rest) || rest != "左") return "「win 左」过滤词应为「左」";
                if (!WindowArrange.TryMatchModeAlias("窗口 ", out rest)) return "「窗口␣」应进排布态";
                if (WindowArrange.TryMatchModeAlias("win", out rest)) return "「win」不带空格不该进排布态";
                if (!WindowArrange.IsEntryQuery("win") || !WindowArrange.IsEntryQuery("窗口")) return "整串别名应是入口查询";
                if (!WindowArrange.IsArrangeAction(WindowArrange.IdRestore)) return "恢复应是排布动作";
                if (WindowArrange.IsArrangeAction(WindowArrange.BrowseId))
                    return "入口行不该被判成排布动作";
                var row = WindowArrange.BuildEntryRow();
                if (!row.IsCommand || row.CommandId != WindowArrange.BrowseId) return "入口行 CommandId 不符";
                return null;
            }));

            results.Add(Test("窗口排布：清单行表（五动作全可执行；过滤；无快照恢复灰置；placeholder 信息行）", () =>
            {
                var hwnd = new IntPtr(0x51F00); // 伪句柄：行构建只按快照表查，不触 native
                var noSnap = WindowArrange.BuildRows(hwnd, "");
                if (noSnap.Count != 5) return "空过滤应为 5 动作行（信息行已取消），实际 " + noSnap.Count;
                if (noSnap[0].CommandId != WindowArrange.IdLeft || noSnap[1].CommandId != WindowArrange.IdRight
                    || noSnap[2].CommandId != WindowArrange.IdMax || noSnap[3].CommandId != WindowArrange.IdCenter)
                    return "动作行顺序应为 左/右/最大化/居中/恢复";
                if (noSnap[4].CommandId != WindowArrange.IdRestore || !noSnap[4].Disabled)
                    return "无快照时恢复行应灰置";
                if (noSnap[3].Disabled) return "伪句柄（读不到几何）下居中行不该灰置";
                if (WindowArrange.TargetAppName(new IntPtr(0)) != "") return "无效句柄的应用名应为空串";
                if (!WindowArrange.InfoLine(hwnd).StartsWith("排布当前窗口：", StringComparison.Ordinal))
                    return "placeholder 信息行口径不符";
                // 目标解析：有效的外部窗口原样返回；自己进程的窗口（或无效句柄）回退 Z 序最近的非本进程窗口
                var resolved = WindowArrange.ResolveTarget(new IntPtr(0));
                if (resolved != IntPtr.Zero)
                {
                    NativeMethods.GetWindowThreadProcessId(resolved, out var resolvedPid);
                    if (resolvedPid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id)
                        return "ResolveTarget 回退候选不该指向自己进程的窗口";
                }

                var filtered = WindowArrange.BuildRows(hwnd, "左");
                if (filtered.Count != 1 || filtered[0].CommandId != WindowArrange.IdLeft)
                    return "「左」应只剩左半屏一行";
                // 英文别名过滤（2026-12-01 验收反馈：系统贴靠肌肉记忆词；每动作只留一个最简别名）
                foreach (var pair in new[] {
                    new[] { "left", WindowArrange.IdLeft }, new[] { "right", WindowArrange.IdRight },
                    new[] { "max", WindowArrange.IdMax },
                    new[] { "center", WindowArrange.IdCenter }, new[] { "restore", WindowArrange.IdRestore } })
                {
                    var hit = WindowArrange.BuildRows(hwnd, pair[0]);
                    if (hit.Count != 1 || hit[0].CommandId != pair[1])
                        return "英文别名「" + pair[0] + "」应只命中对应动作，实际 " + hit.Count + " 行";
                }
                // 已裁撤的多余别名不再命中（每动作只保留最左一个）
                foreach (var gone in new[] { "lhalf", "rhalf", "maximize", "fullscreen", "full", "maxscreen", "middle", "revert", "undo" })
                {
                    if (WindowArrange.BuildRows(hwnd, gone).Count != 0)
                        return "已裁撤的别名「" + gone + "」不应再命中任何动作";
                }

                WindowArrange.StoreSnapshot(hwnd, new NativeMethods.NativeRect { Left = 0, Top = 0, Right = 800, Bottom = 600 });
                try
                {
                    var withSnap = WindowArrange.BuildRows(hwnd, "");
                    if (withSnap.Count != 5) return "有快照后行数不该变";
                    if (withSnap[4].Disabled) return "有快照后恢复行不该灰置";
                    if (!WindowArrange.TrySwapSnapshot(hwnd, new NativeMethods.NativeRect { Left = 0, Top = 0, Right = 1920, Bottom = 1080 }, out var prev))
                        return "TrySwapSnapshot 应取到快照";
                    if (prev.Right != 800 || prev.Bottom != 600) return "快照内容不符";
                    // 互换两态：第二次 swap 取回的应是上一次存入的「当前」
                    if (!WindowArrange.TrySwapSnapshot(hwnd, prev, out var prev2) || prev2.Right != 1920)
                        return "恢复互换两态语义不符";
                    return null;
                }
                finally { WindowArrange.ClearSnapshot(hwnd); }
            }));

            results.Add(Test("窗口排布：五个图标资源键齐备", () =>
            {
                var icons = new ResourceDictionary { Source = new Uri("pack://application:,,,/Themes/Icons.xaml") };
                foreach (var key in new[] { "Icon.WinLeft", "Icon.WinRight", "Icon.WinMax", "Icon.WinCenter", "Icon.WinRestore" })
                    if (!(icons[key] is Geometry)) return "缺图标几何: " + key;
                return null;
            }));

            results.Add(Test("收藏：清理失效路径只删死链", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var favs = Favorites.Load(Path.Combine(dir, "collections.json"));
                    var group = favs.Create("素材");
                    favs.AddItems(group, new[] { dir });
                    group.Items.Add(new FavoriteItem { Path = Path.Combine(dir, "gone") });
                    if (group.DeadCount != 1) return "死链计数应为 1，实际 " + group.DeadCount;
                    if (favs.CleanupDead(group) != 1) return "应清理 1 条";
                    if (group.Items.Count != 1) return "活条目应保留";
                    if (group.DeadCount != 0) return "清理后不该还有死链";
                    return null;
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("收藏：条目动作表（文件 3 项 / 目录多终端两项，不含「新窗口打开」）与管理行零动作", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var file = Path.Combine(dir, "note.txt");
                    File.WriteAllText(file, "x");
                    var favs = Favorites.Load(Path.Combine(dir, "collections.json"));
                    var group = favs.Create("素材");
                    favs.AddItems(group, new[] { file, dir });
                    var rows = Favorites.BuildItemRows(group, "");
                    var fileActions = Favorites.BuildActions(rows[0]);
                    if (fileActions.Count != 3) return "文件条目应有 3 项动作（显示/复制/移除），实际 " + fileActions.Count;
                    foreach (var action in fileActions)
                        if (action.Id == "fav-cmd" || action.Id == "fav-ps") return "文件条目不该有终端动作：" + action.Title;
                    var dirActions = Favorites.BuildActions(rows[1]);
                    if (dirActions.Count != 5) return "目录条目应有 5 项动作（含 CMD/PowerShell），实际 " + dirActions.Count;
                    if (dirActions[2].Id != "fav-cmd" || dirActions[2].Hint != "T") return "目录条目第 3 项应为 CMD（T）";
                    if (dirActions[3].Id != "fav-ps" || dirActions[3].Hint != "S") return "目录条目第 4 项应为 PowerShell（S）";
                    foreach (var action in dirActions)
                    {
                        if (action.Id == "open-new" || action.Title.IndexOf("新窗口", StringComparison.Ordinal) >= 0)
                            return "收藏条目不该提供新窗口打开：" + action.Title;
                    }
                    if (Favorites.BuildActions(rows[2]).Count != 0)
                        return "管理行（修改收藏夹）不该有动作";

                    // 组行：修改收藏夹 + （有死链时）清理——P1 的「打开常驻窗」以后插这张表
                    var groupRow = Favorites.BuildGroupRows(favs, "")[1];
                    var groupActions = Favorites.BuildActions(groupRow, groupDeadCount: 0);
                    if (groupActions.Count != 1 || groupActions[0].Id != "fav-edit-group") return "组行应只有「修改收藏夹」一项";
                    groupActions = Favorites.BuildActions(groupRow, groupDeadCount: 2);
                    if (groupActions.Count != 2 || groupActions[1].Id != "fav-cleanup-group") return "有死链时组行应多一条清理";
                    return null;
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("收藏：删除条目与删除组", () =>
            {
                var dir = TempClipDir();
                try
                {
                    var favs = Favorites.Load(Path.Combine(dir, "collections.json"));
                    var group = favs.Create("素材");
                    favs.AddItems(group, new[] { dir });
                    if (!favs.RemoveItem(group, dir)) return "删除条目应成功";
                    if (group.Items.Count != 0) return "删除后应为空";
                    if (favs.RemoveItem(group, dir)) return "重复删除应返回 false";
                    if (!favs.Remove(group)) return "删除组应成功";
                    if (favs.Find("素材") != null) return "删除后不该还能找到组";
                    return null;
                }
                finally { TryDeleteDir(dir); }
            }));

            results.Add(Test("列表导航：上下移动在两端回环", () =>
            {
                bool wrapped;
                if (ListNav.Next(0, 3, out wrapped) != 1 || wrapped) return "中间向下应正常前进";
                if (ListNav.Next(2, 3, out wrapped) != 0 || !wrapped) return "末项向下应回到首项并标记回环";
                if (ListNav.Prev(0, 3, out wrapped) != 2 || !wrapped) return "首项向上应跳到末项并标记回环";
                if (ListNav.Prev(1, 3, out wrapped) != 0 || wrapped) return "中间向上应正常后退";
                if (ListNav.Next(0, 1, out wrapped) != 0 || !wrapped) return "单项列表向下应原地并标记回环";
                if (ListNav.Prev(0, 1, out wrapped) != 0 || !wrapped) return "单项列表向上应原地并标记回环";
                if (ListNav.Next(0, 0, out wrapped) != -1 || wrapped) return "空列表应返回 -1";
                if (ListNav.Prev(0, 0, out wrapped) != -1 || wrapped) return "空列表应返回 -1";
                return null;
            }));

            results.Add(Test("收藏：默认标题取目录名 / 文件名", () =>
            {
                if (Favorites.NameOfPath(@"D:\assets\icons\图标包B") != "图标包B") return "目录名取值不对";
                if (Favorites.NameOfPath(@"D:\assets\specs\设计规范.pdf") != "设计规范.pdf") return "文件名取值不对";
                if (Favorites.NameOfPath(@"D:\assets\icons\图标包B\") != "图标包B") return "尾部分隔符应被忽略";
                if (Favorites.NameOfPath(@"D:\") != @"D:\") return "盘符根应回退整条路径";
                if (Favorites.DisplayName(new FavoriteItem { Path = @"D:\a\b", Alias = "别名" }) != "别名")
                    return "别名应优先于默认标题";
                return null;
            }));

            results.Add(Test("路径条目：动作表为空（动作已摊进列表行，不再进 Ctrl+Enter 面板）", () =>
            {
                var entry = new AppEntry
                {
                    Name = "打开目录",
                    Path = @"C:\Windows",
                    TargetPath = @"C:\Windows",
                    IsCommand = true,
                    CommandId = PathQuery.CommandId,
                    CommandArg = PathQuery.KindDirectory
                };
                if (!PathQuery.IsPathEntry(entry)) return "路径行未标记为路径条目";
                if (PathQuery.BuildActions(entry).Count != 0) return "路径条目不应再有动作面板项";
                return null;
            }));

            results.Add(Test("图标：可执行文件按文件自身提取（不是通用 exe 图标）", () =>
            {
                var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");
                if (!File.Exists(exe)) return null; // 环境没有 notepad：跳过，不算失败
                var real = FileIcons.ForFile(exe);
                var generic = FileIcons.ForPath("probe.exe");
                if (real == null || generic == null) return null;
                return SamePixels(real, generic) ? "exe 图标仍是通用图标（未按文件提取）" : null;
            }));

            var failed = 0;
            var lines = new List<string>();
            foreach (var r in results)
            {
                var line = (r.Passed ? "[PASS] " : "[FAIL] ") + r.Name + (r.Detail != null ? "  → " + r.Detail : "");
                Console.WriteLine(line);
                lines.Add(line);
                if (!r.Passed) failed++;
            }
            var summary = failed == 0 ? "selftest: ALL PASS (" + results.Count + ")" : "selftest: " + failed + " FAILED";
            Console.WriteLine(summary);
            lines.Add(summary);
            try
            {
                // stdout 在部分宿主下不可见（GUI 进程），落盘一份供自动化读取（带 BOM，PowerShell 5.1 按 ANSI 读会乱码）
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "pytools-selftest-last.txt"), string.Join(Environment.NewLine, lines) + Environment.NewLine, new UTF8Encoding(true));
            }
            catch { /* 落盘失败不影响退出码语义 */ }
            return failed == 0 ? 0 : 1;
        }

        private static string TempClipDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "pytools-selftest-clip-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDir(string dir)
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        private static byte[] MakePngBytes()
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(new WriteableBitmap(2, 2, 96, 96, PixelFormats.Bgr32, null)));
            using (var stream = new MemoryStream())
            {
                encoder.Save(stream);
                return stream.ToArray();
            }
        }

        /// <summary>两张图标是否像素级相同（尺寸不同即不同）。图标取自 shell，转 BGRA32 后逐字节比对。</summary>
        private static bool SamePixels(BitmapSource a, BitmapSource b)
        {
            if (a.PixelWidth != b.PixelWidth || a.PixelHeight != b.PixelHeight) return false;
            var left = new FormatConvertedBitmap(a, PixelFormats.Bgra32, null, 0);
            var right = new FormatConvertedBitmap(b, PixelFormats.Bgra32, null, 0);
            var stride = left.PixelWidth * 4;
            var leftBytes = new byte[stride * left.PixelHeight];
            var rightBytes = new byte[stride * right.PixelHeight];
            left.CopyPixels(leftBytes, stride, 0);
            right.CopyPixels(rightBytes, stride, 0);
            for (var i = 0; i < leftBytes.Length; i++)
                if (leftBytes[i] != rightBytes[i]) return false;
            return true;
        }

        private static Result Test(string name, Func<string> body)
        {
            try
            {
                var detail = body();
                return new Result { Name = name, Passed = detail == null, Detail = detail };
            }
            catch (Exception ex)
            {
                return new Result { Name = name, Passed = false, Detail = ex.Message };
            }
        }
    }
}
