using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Threading;
using System.Web.Script.Serialization;

namespace PyTools.Core
{
    /// <summary>步骤类型常量（workflows.json 里的 type 字段）。</summary>
    public static class WorkflowStepType
    {
        public const string App = "app";   // 打开应用：exe + 参数模板 + 打开路径
        public const string Cmd = "cmd";   // 运行 CMD 命令：目录 + 命令（新开窗口）
        public const string Path = "path"; // 打开文件夹 / 网址
    }

    /// <summary>单个步骤。延时 = 本步点火后等 N 秒再执行下一步（不是独立等待节点）。</summary>
    public sealed class WorkflowStep
    {
        public string Type = WorkflowStepType.App;
        // app
        public string Exe = "";
        public string ArgsTemplate = "{path}";
        public string OpenPath = "";
        // cmd
        public string Dir = "";
        public string Command = "";
        public bool RunAsAdmin = false; // cmd 步骤以管理员身份启动（ShellExecute runas 触发 UAC；默认 false 兼容旧配置）
        // path
        public string Target = "";
        public int DelaySeconds = 0;

        public WorkflowStep Clone()
        {
            return new WorkflowStep
            {
                Type = Type, Exe = Exe, ArgsTemplate = ArgsTemplate, OpenPath = OpenPath,
                Dir = Dir, Command = Command, RunAsAdmin = RunAsAdmin, Target = Target, DelaySeconds = DelaySeconds
            };
        }

        /// <summary>运行窗/编辑器里的一句话摘要。</summary>
        public string Summary()
        {
            if (Type == WorkflowStepType.Cmd)
            {
                var cmd = string.IsNullOrEmpty(Command) ? "(空命令)" : Command;
                return "运行 CMD 命令" + (RunAsAdmin ? "（管理员）" : "") + " · " + cmd;
            }
            if (Type == WorkflowStepType.Path)
            {
                return "打开 " + (string.IsNullOrEmpty(Target) ? "(未设置)" : Target);
            }
            var name = string.IsNullOrEmpty(Exe) ? "(未设置应用)" : Path.GetFileName(Exe);
            return "打开应用 · " + name;
        }
    }

    /// <summary>一个工作流定义 = 有序步骤数组。</summary>
    public sealed class WorkflowDef
    {
        public string Name = "";
        public List<WorkflowStep> Steps = new List<WorkflowStep>();

        /// <summary>
        /// 名称拼音首字母变体缓存（惰性，2026-11-27）：主搜索每键都会对全部工作流做匹配，
        /// Expand 的多音字展开不再逐键现算——首次算好挂本字段，后续键直接复用。
        /// 后台计算线程与 UI 同步路径可能并发首算：写等价对象、引用覆盖，无害。
        /// </summary>
        public List<string> PinyinInitials;

        /// <summary>有效 = 名称非空且至少一个可执行步骤（步骤四项全空视为未完成行，不参与）。</summary>
        public bool IsValid()
        {
            if (string.IsNullOrWhiteSpace(Name)) return false;
            foreach (var s in Steps)
            {
                if (s.Type == WorkflowStepType.Cmd && !string.IsNullOrWhiteSpace(s.Command)) return true;
                if (s.Type == WorkflowStepType.Path && !string.IsNullOrWhiteSpace(s.Target)) return true;
                if (s.Type == WorkflowStepType.App && !string.IsNullOrWhiteSpace(s.Exe)) return true;
            }
            return false;
        }
    }

    /// <summary>
    /// 工作流清单：exe 旁 workflows.json，独立于 config.json（与 custom-apps.json 同模式）。
    /// 文件不存在 / JSON 损坏 → 空清单；未知字段忽略。
    /// </summary>
    public static class WorkflowStore
    {
        public static string DefaultPath(string baseDir)
        {
            return Path.Combine(baseDir, "workflows.json");
        }

        public static List<WorkflowDef> Load(string path)
        {
            try
            {
                var json = File.ReadAllText(path);
                return ParseList(new JavaScriptSerializer().Deserialize<object>(json));
            }
            catch
            {
                return new List<WorkflowDef>();
            }
        }

        public static void Save(string path, List<WorkflowDef> workflows)
        {
            var serializer = new JavaScriptSerializer();
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, serializer.Serialize(ToRaw(workflows)));
        }

        /// <summary>JSON 节点 → 工作流清单（宽容解析：畸形条目跳过不抛异常）。</summary>
        public static List<WorkflowDef> ParseList(object node)
        {
            var result = new List<WorkflowDef>();
            // JavaScriptSerializer：数组随目标类型可能是 ArrayList 或 object[]（顶层 Deserialize<object>
            // 与逐层取值的组合下两者都出现过），统一转 ArrayList 再遍历
            var root = node as Dictionary<string, object>;
            var raw = root != null && root.ContainsKey("workflows") ? root["workflows"] : node;
            var list = AsList(raw);
            if (list == null) return result;
            foreach (var item in list)
            {
                var dict = item as Dictionary<string, object>;
                if (dict == null) continue;
                var def = new WorkflowDef { Name = Str(Get(dict, "name")) };
                var steps = AsList(Get(dict, "steps"));
                if (steps != null)
                {
                    foreach (var s in steps)
                    {
                        var sd = s as Dictionary<string, object>;
                        if (sd == null) continue;
                        var step = new WorkflowStep
                        {
                            Type = Str(Get(sd, "type")),
                            Exe = Str(Get(sd, "exe")),
                            ArgsTemplate = Str(Get(sd, "argsTemplate")),
                            OpenPath = Str(Get(sd, "openPath")),
                            Dir = Str(Get(sd, "dir")),
                            Command = Str(Get(sd, "command")),
                            RunAsAdmin = Bool(Get(sd, "runAsAdmin")),
                            Target = Str(Get(sd, "target")),
                        };
                        var delay = Get(sd, "delaySeconds");
                        double n;
                        if (delay != null && double.TryParse(Convert.ToString(delay), out n)) step.DelaySeconds = Math.Max(0, (int)n);
                        if (step.Type != WorkflowStepType.App && step.Type != WorkflowStepType.Cmd && step.Type != WorkflowStepType.Path) continue;
                        def.Steps.Add(step);
                    }
                }
                if (def.Name.Length > 0) result.Add(def);
            }
            return result;
        }

        private static ArrayList AsList(object node)
        {
            if (node is ArrayList) return (ArrayList)node;
            var array = node as object[];
            return array != null ? new ArrayList(array) : null;
        }

        public static object ToRaw(List<WorkflowDef> workflows)
        {
            var list = new ArrayList();
            foreach (var def in workflows)
            {
                var steps = new ArrayList();
                foreach (var s in def.Steps)
                {
                    steps.Add(new Dictionary<string, object>
                    {
                        { "type", s.Type }, { "exe", s.Exe }, { "argsTemplate", s.ArgsTemplate },
                        { "openPath", s.OpenPath }, { "dir", s.Dir }, { "command", s.Command },
                        { "runAsAdmin", s.RunAsAdmin }, { "target", s.Target }, { "delaySeconds", s.DelaySeconds },
                    });
                }
                list.Add(new Dictionary<string, object> { { "name", def.Name }, { "steps", steps } });
            }
            return new Dictionary<string, object> { { "workflows", list } };
        }

        private static string Str(object v) { return v == null ? "" : v.ToString(); }
        /// <summary>宽容布尔解析：JSON 原生 true/false 与字符串 "true"/"1" 均识别；缺省/畸形一律 false（兼容旧配置）。</summary>
        private static bool Bool(object v)
        {
            if (v == null) return false;
            if (v is bool) return (bool)v;
            var s = v.ToString().Trim();
            return string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || s == "1";
        }
        private static object Get(Dictionary<string, object> dict, string key)
        {
            object v; return dict.TryGetValue(key, out v) ? v : null;
        }
    }

    /// <summary>
    /// 「打开应用」参数档案：按 exe 文件名（不分大小写）预填参数模板，只负责预填、永不覆盖用户手改值。
    /// .lnk 以快捷方式自带 Arguments 为基础（无 {path} 占位则追加到末尾）。
    /// </summary>
    public static class WorkflowArgs
    {
        private sealed class Preset
        {
            public string Exe; public string Template; public string Note;
            public Preset(string exe, string template, string note) { Exe = exe; Template = template; Note = note; }
        }

        private static readonly Preset[] Presets = new Preset[]
        {
            new Preset("code.exe", "{path}", "VS Code 将打开「打开路径」所指的文件夹或文件"),
            new Preset("git-bash.exe", "--cd={path}", "Git Bash 将在「打开路径」目录启动"),
            new Preset("chrome.exe", "{path}", "浏览器将以「打开路径」（网址或文件夹）打开"),
            new Preset("msedge.exe", "{path}", "浏览器将以「打开路径」（网址或文件夹）打开"),
            new Preset("firefox.exe", "{path}", "浏览器将以「打开路径」（网址或文件夹）打开"),
            new Preset("explorer.exe", "{path}", "资源管理器将打开「打开路径」"),
        };

        /// <summary>是否命中已知档案（exe 文件名不分大小写）。</summary>
        public static bool IsKnownPreset(string exePath)
        {
            return FindPreset(exePath) != null;
        }

        /// <summary>档案说明文案；未知应用返回默认说明。</summary>
        public static string PresetNote(string exePath)
        {
            var p = FindPreset(exePath);
            return p != null ? p.Note : "路径将作为参数追加给应用";
        }

        /// <summary>
        /// 预填参数模板：已知档案用档案模板；lnk 带参数的以 lnk 参数为基础；
        /// 其余默认 {path}（路径直接追加）。
        /// </summary>
        public static string PresetTemplate(string exePath, string lnkArgs)
        {
            var p = FindPreset(exePath);
            if (p != null) return p.Template;
            var args = (lnkArgs ?? "").Trim();
            if (args.Length > 0 && args.IndexOf("{path}", StringComparison.OrdinalIgnoreCase) >= 0) return args;
            if (args.Length > 0) return args + " {path}";
            return "{path}";
        }

        /// <summary>
        /// 参数模板 → 实际 Arguments：{path} 全部替换为「打开路径」（含空格自动加引号）；
        /// 路径为空时占位符替换为空串；模板不含占位符则原样返回。结果两端 trim。
        /// </summary>
        public static string BuildArgs(string template, string openPath)
        {
            var t = template ?? "";
            if (t.IndexOf("{path}", StringComparison.OrdinalIgnoreCase) < 0) return t.Trim();
            var path = openPath ?? "";
            var quoted = path.Length > 0 && path.IndexOf(' ') >= 0 ? "\"" + path + "\"" : path;
            t = t.Replace("{path}", quoted).Replace("{PATH}", quoted);
            return t.Trim();
        }

        /// <summary>WorkingDirectory：文件夹 = 本身；文件 = 父目录；空/网址 = 空串（用系统默认）。</summary>
        public static string WorkingDirFor(string openPath)
        {
            var p = (openPath ?? "").Trim();
            if (p.Length == 0) return "";
            if (p.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || p.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "";
            try
            {
                if (Directory.Exists(p)) return p;
                var dir = Path.GetDirectoryName(p);
                return dir != null && Directory.Exists(dir) ? dir : "";
            }
            catch { return ""; }
        }

        /// <summary>
        /// CMD 步骤启动参数：显式 cd /d 到项目目录后再执行用户命令。
        /// ShellExecuteEx 走 runas verb 提权时不传递 lpDirectory（新进程落在 System32），
        /// 目录必须在 cmd 命令行里自携，不能只靠 ProcessStartInfo.WorkingDirectory。
        /// </summary>
        public static string BuildCmdArguments(string dir, string command)
        {
            var d = (dir ?? "").Trim();
            var c = (command ?? "").Trim();
            // 引号包裹兼容空格路径；目录末尾反斜杠保留（C:\ 根不能被截断）
            return "/d /k cd /d \"" + d + "\" & " + c;
        }

        private static Preset FindPreset(string exePath)
        {
            var name = ExeFileName(exePath);
            if (name.Length == 0) return null;
            foreach (var p in Presets)
                if (string.Equals(p.Exe, name, StringComparison.OrdinalIgnoreCase)) return p;
            return null;
        }

        public static string ExeFileName(string exePath)
        {
            var p = (exePath ?? "").Trim().Trim('"');
            if (p.Length == 0) return "";
            try { return Path.GetFileName(p); }
            catch { return p; }
        }
    }

    /// <summary>
    /// 工作流执行引擎（每个运行窗一个实例，UI 线程 DispatcherTimer 驱动倒计时）。
    /// 语义（2026-11-25 定稿）：按序点火 → 步骤延时倒计时 → 下一步；失败中止、窗口保留；
    /// 失败节点重试成功后恢复自动；未执行节点单步点火后停下（该步延时对下一步不生效）。
    /// </summary>
    public sealed class WorkflowEngine
    {
        public enum RunPhase { Idle, Running, PausedManual, Failed, Completed, Aborted }
        public enum StepStatus { Pending, Running, Done, Failed }

        public readonly WorkflowDef Def;
        public StepStatus[] Status;
        public RunPhase Phase = RunPhase.Idle;
        public int Countdown = 0;          // 当前步骤剩余秒数（倒计时中 >0）
        public string LastError = "";      // 失败原因（运行窗横幅）
        public int FailedIndex = -1;

        /// <summary>任何状态变化（含每秒倒计时）都触发；UI 绑定整体刷新。</summary>
        public event Action Changed;
        /// <summary>流程终态（Completed / Failed），后台执行模式用于托盘气泡报告。</summary>
        public event Action<WorkflowEngine> Finished;

        private DispatcherTimer _timer;
        private readonly string _appDir;

        public WorkflowEngine(WorkflowDef def, string appDir)
        {
            Def = def;
            _appDir = appDir;
            Status = new StepStatus[def.Steps.Count];
            for (var i = 0; i < Status.Length; i++) Status[i] = StepStatus.Pending;
        }

        public bool IsBusy
        {
            get { return Phase == RunPhase.Running; }
        }

        /// <summary>从第一步开始自动执行。</summary>
        public void Start()
        {
            Phase = RunPhase.Running;
            Raise();
            AdvanceFrom(-1);
        }

        /// <summary>中止流程（停止计时器，窗口可关）。</summary>
        public void Abort()
        {
            StopTimer();
            Phase = RunPhase.Aborted;
            Raise();
        }

        /// <summary>重试失败步骤：成功后恢复自动执行（含本步延时）。仅 Failed 相位的失败节点有效。</summary>
        public void RetryStep(int index)
        {
            if (Phase != RunPhase.Failed || index < 0 || index >= Def.Steps.Count) return;
            if (Status[index] != StepStatus.Failed) return; // 只重试失败节点，避免误触发其他步骤
            LastError = "";
            FireStep(index, resumeAuto: true);
        }

        /// <summary>单步执行未执行步骤：只点火该步，之后停下等下一次手动。Running 相位无效。</summary>
        public void StepSingle(int index)
        {
            if (Phase == RunPhase.Running || Phase == RunPhase.Completed || Phase == RunPhase.Aborted) return;
            if (index < 0 || index >= Def.Steps.Count) return;
            if (Status[index] == StepStatus.Done) return;
            LastError = "";
            FireStep(index, resumeAuto: false);
        }

        // ---- 内部 ----

        private void FireStep(int index, bool resumeAuto)
        {
            var step = Def.Steps[index];
            Status[index] = StepStatus.Running;
            Raise();
            string error;
            try { error = Launch(step); }
            catch (Exception ex) { error = ex.Message; }
            if (error != null)
            {
                Fail(index, error);
                return;
            }
            Logger.Info("workflow step fired: " + Def.Name + " #" + (index + 1) + " " + step.Summary());
            if (resumeAuto)
            {
                AfterFired(index); // 正常推进（含延时倒计时）
            }
            else
            {
                // 单步：点火成功即完成、停下（延时对下一步不生效）
                Status[index] = StepStatus.Done;
                Phase = RunPhase.PausedManual;
                Raise();
            }
        }

        /// <summary>点火成功后的自动推进：有延时走倒计时，无延时立即完成并推进。</summary>
        private void AfterFired(int index)
        {
            var delay = Math.Max(0, Def.Steps[index].DelaySeconds);
            if (delay > 0)
            {
                Countdown = delay;
                StartTimer(); // 每秒 tick 递减，归零后 Done → AdvanceFrom(index)
                Raise();
            }
            else
            {
                Status[index] = StepStatus.Done;
                Raise();
                AdvanceFrom(index);
            }
        }

        private void AdvanceFrom(int index)
        {
            var next = index + 1;
            if (next >= Def.Steps.Count)
            {
                StopTimer();
                Phase = RunPhase.Completed;
                Raise();
                OnFinished();
                return;
            }
            if (Phase != RunPhase.Running) return; // 期间被中止/失败
            FireStep(next, resumeAuto: true);
        }

        private void Fail(int index, string error)
        {
            StopTimer();
            Status[index] = StepStatus.Failed;
            FailedIndex = index;
            LastError = error;
            Phase = RunPhase.Failed;
            Logger.Info("workflow step failed: " + Def.Name + " #" + (index + 1) + " " + error);
            Raise();
            OnFinished();
        }

        private void OnFinished()
        {
            var handler = Finished;
            if (handler != null) handler(this);
        }

        private void StartTimer()
        {
            if (_timer == null)
            {
                _timer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromSeconds(1)
                };
                _timer.Tick += OnTick;
            }
            _timer.Start();
        }

        private void StopTimer()
        {
            Countdown = 0;
            if (_timer != null) _timer.Stop();
        }

        private void OnTick(object sender, EventArgs e)
        {
            if (Phase != RunPhase.Running) { StopTimer(); return; }
            if (Countdown > 0) Countdown--;
            Raise();
            if (Countdown == 0)
            {
                _timer.Stop();
                // 找到正在倒计时的步骤（状态 Running 的最后一个），标记完成并推进
                for (var i = Def.Steps.Count - 1; i >= 0; i--)
                {
                    if (Status[i] == StepStatus.Running)
                    {
                        Status[i] = StepStatus.Done;
                        Raise();
                        AdvanceFrom(i);
                        return;
                    }
                }
            }
        }

        private void Raise()
        {
            var handler = Changed;
            if (handler != null) handler();
        }

        /// <summary>点火一个步骤。返回 null = 成功，否则为可读失败原因。</summary>
        private string Launch(WorkflowStep step)
        {
            if (step.Type == WorkflowStepType.Cmd)
            {
                if (string.IsNullOrWhiteSpace(step.Command)) return "命令为空";
                if (string.IsNullOrWhiteSpace(step.Dir)) return "未设置项目目录";
                if (!Directory.Exists(step.Dir)) return "目录不存在：" + step.Dir;
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = WorkflowArgs.BuildCmdArguments(step.Dir, step.Command),
                        WorkingDirectory = step.Dir,
                        UseShellExecute = true,
                        // 管理员步骤（2026-11-30）：runas 触发 UAC；Verb 仅在 UseShellExecute=true 下生效。
                        Verb = step.RunAsAdmin ? "runas" : null
                    });
                    return null;
                }
                catch (System.ComponentModel.Win32Exception ex) when (step.RunAsAdmin && ex.NativeErrorCode == 1223)
                {
                    return "已取消提权（UAC 未确认）"; // ERROR_CANCELLED：用户点了「否」→ 本步失败，可点失败节点重试
                }
                catch (Exception ex)
                {
                    return "启动 CMD 失败：" + ex.Message;
                }
            }

            if (step.Type == WorkflowStepType.Path)
            {
                var target = (step.Target ?? "").Trim();
                if (target.Length == 0) return "未设置路径";
                var isUrl = target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                         || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                if (!isUrl && !Directory.Exists(target) && !File.Exists(target)) return "路径不存在：" + target;
                Process.Start(new ProcessStartInfo
                {
                    FileName = target,
                    UseShellExecute = true
                });
                return null;
            }

            // app
            var exe = (step.Exe ?? "").Trim().Trim('"');
            if (exe.Length == 0) return "未设置应用";
            if (Path.IsPathRooted(exe) && !File.Exists(exe) && !Directory.Exists(exe)) return "找不到应用：" + exe;
            var args = WorkflowArgs.BuildArgs(step.ArgsTemplate, step.OpenPath);
            var workDir = WorkflowArgs.WorkingDirFor(step.OpenPath);
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = true
            };
            if (workDir.Length > 0) psi.WorkingDirectory = workDir;
            Process.Start(psi);
            return null;
        }
    }

    /// <summary>
    /// 搜索匹配与条目构建：主搜索框搜工作流名（含拼音首字母）出工作流条目。
    /// 受 v2.workflowEnabled 开关控制（SummonView 持 provider，开关判断在调用侧）。
    /// </summary>
    public static class WorkflowCatalog
    {
        /// <summary>
        /// 按查询词匹配：名称包含（不分大小写）或拼音首字母串包含。
        /// 排序 = 名称前缀命中在前，其余保持定义序。
        /// pinyinEnabled=false 时只做名称匹配——与 AppIndex.PinyinEnabled 同语义：拼音开关关闭时
        /// 不触碰拼音表（2026-11-27：工作流匹配此前绕过开关，首次在 UI 线程同步加载全字表，是
        /// 「2.2.0 比 2.1.1 搜索卡」的主要差异来源之一）。
        /// </summary>
        public static List<WorkflowDef> Match(List<WorkflowDef> workflows, string query)
        {
            return Match(workflows, query, pinyinEnabled: true);
        }

        public static List<WorkflowDef> Match(List<WorkflowDef> workflows, string query, bool pinyinEnabled)
        {
            var q = (query ?? "").Trim();
            if (q.Length == 0) return new List<WorkflowDef>();
            var lower = q.ToLowerInvariant();
            var prefix = new List<WorkflowDef>();
            var contains = new List<WorkflowDef>();
            foreach (var def in workflows)
            {
                if (def == null || !def.IsValid()) continue;
                var name = def.Name ?? "";
                if (name.StartsWith(q, StringComparison.OrdinalIgnoreCase)) { prefix.Add(def); continue; }
                if (name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) { contains.Add(def); continue; }
                if (pinyinEnabled && Pinyin.Ready)
                {
                    if (def.PinyinInitials == null) def.PinyinInitials = Pinyin.Expand(name); // 惰性缓存（见字段注释）
                    foreach (var initials in def.PinyinInitials)
                    {
                        if (initials != null && initials.ToLowerInvariant().Contains(lower)) { contains.Add(def); break; }
                    }
                }
            }
            prefix.AddRange(contains);
            return prefix;
        }

        /// <summary>匹配结果 → 搜索条目（CommandId=workflow-run，名称放 CommandArg；副标题为节点构成摘要）。</summary>
        public static string Summarize(WorkflowDef def)
        {
            if (def == null || def.Steps.Count == 0) return "空流程";
            var app = 0; var cmd = 0; var path = 0;
            foreach (var s in def.Steps)
            {
                if (s.Type == WorkflowStepType.App) app++;
                else if (s.Type == WorkflowStepType.Cmd) cmd++;
                else path++;
            }
            // 类型文案与设置页步骤徽章一致（应用/CMD/文件夹·网址），只列非零项。
            // Path 类型语义 = 打开文件夹/网址（explorer 或默认浏览器），文案避免「路径」歧义（2026-11-25 用户反馈）
            var parts = new List<string>(4);
            if (app > 0) parts.Add("应用 " + app);
            if (cmd > 0) parts.Add("CMD " + cmd);
            if (path > 0) parts.Add("文件夹/网址 " + path);
            parts.Add("共 " + def.Steps.Count + " 步");
            return string.Join(" · ", parts);
        }

        /// <summary>
        /// 工作流专属状态的别名（别名 + 空格进入；整串则主搜索出入口行）。
        /// `wf` 是短口令；`workflow` / `工作流` 沿用内置命令原有的说法。
        /// </summary>
        public static readonly string[] ModeAliases = { "wf", "workflow", "工作流" };

        /// <summary>进入专属状态的行（CommandId 由 App 路由到 EnterWorkflowMode）。</summary>
        public const string BrowseId = "workflow-browse";

        /// <summary>管理行复用内置命令的路由（直达设置「工作流」页）。</summary>
        public const string ManageId = "workflow";

        /// <summary>整串就是别名：主搜索出「浏览 + 管理」两条入口行。</summary>
        public static bool IsEntryQuery(string query)
        {
            return ModeAlias.IsExact(query ?? "", ModeAliases);
        }

        /// <summary>别名 + 空格：进入专属状态，返回过滤词。</summary>
        public static bool TryMatchModeAlias(string text, out string filter)
        {
            return ModeAlias.TryMatch(text ?? "", ModeAliases, out filter);
        }

        /// <summary>主搜索入口行：浏览工作流（N 个）。</summary>
        public static AppEntry BuildBrowseRow(List<WorkflowDef> workflows)
        {
            var count = 0;
            if (workflows != null)
                foreach (var def in workflows) if (def != null && def.IsValid()) count++;
            return new AppEntry
            {
                Name = "浏览工作流（" + count + " 个）",
                TargetPath = "输入工作流名过滤，回车直接运行",
                IsCommand = true,
                CommandId = BrowseId,
                IconKey = "Icon.Workflow"
            };
        }

        /// <summary>专属状态的管理行：直达设置「工作流」页（与内置命令 workflow 同一路由）。</summary>
        public static AppEntry BuildManageRow()
        {
            return new AppEntry
            {
                Name = "工作流管理…",
                TargetPath = "编辑工作流与启用搜索条目（直达设置「工作流」页）",
                IsCommand = true,
                CommandId = ManageId,
                IconKey = "Icon.Workflow"
            };
        }

        /// <summary>
        /// 专属状态的行表：空过滤 → 管理行 + 全部工作流；有过滤 → 只留命中的工作流
        /// （此时管理行收起，否则 `wf 打包` 回车会落在「工作流管理」上）。
        /// 行名直接用流程名，不再套「运行工作流「X」」——状态里没有歧义。
        /// </summary>
        public static List<AppEntry> BuildModeRows(List<WorkflowDef> workflows, string filter, bool pinyinEnabled)
        {
            var rows = new List<AppEntry>();
            if (workflows == null) return rows;
            var text = (filter ?? "").Trim();
            if (text.Length == 0)
            {
                rows.Add(BuildManageRow());
                foreach (var def in workflows)
                    if (def != null && def.IsValid()) rows.Add(RunRow(def));
                return rows;
            }
            foreach (var def in Match(workflows, text, pinyinEnabled)) rows.Add(RunRow(def));
            return rows;
        }

        private static AppEntry RunRow(WorkflowDef def)
        {
            return new AppEntry
            {
                Name = def.Name,
                TargetPath = Summarize(def),
                IsCommand = true,
                CommandId = "workflow-run",
                CommandArg = def.Name,
                IconKey = "Icon.Workflow"
            };
        }

        public static List<AppEntry> BuildEntries(List<WorkflowDef> workflows, string query)
        {
            return BuildEntries(workflows, query, pinyinEnabled: true);
        }

        public static List<AppEntry> BuildEntries(List<WorkflowDef> workflows, string query, bool pinyinEnabled)
        {
            var result = new List<AppEntry>();
            foreach (var def in Match(workflows, query, pinyinEnabled))
            {
                result.Add(new AppEntry
                {
                    Name = "运行工作流「" + def.Name + "」",
                    Path = "",
                    TargetPath = Summarize(def), // 副标题：节点构成摘要（与搜索条目「默认引擎 · 别名」同展示位）
                    IsCommand = true,
                    CommandId = "workflow-run",
                    CommandArg = def.Name,
                    IconKey = "Icon.Workflow"
                });
            }
            return result;
        }
    }

    /// <summary>
    /// 运行实例登记：同一工作流已有运行实例（含失败保留窗）时激活旧窗而不重复起流程。
    /// 键 = 工作流名（不分大小写）。窗口关闭/流程作废时 Remove。
    /// </summary>
    public static class WorkflowRunner
    {
        private static readonly Dictionary<string, WorkflowEngine> Active =
            new Dictionary<string, WorkflowEngine>(StringComparer.OrdinalIgnoreCase);

        private static readonly object Gate = new object();

        public static bool TryGetActive(string name, out WorkflowEngine engine)
        {
            lock (Gate)
            {
                return Active.TryGetValue(name ?? "", out engine);
            }
        }

        public static void Register(string name, WorkflowEngine engine)
        {
            lock (Gate) { Active[name ?? ""] = engine; }
        }

        public static void Remove(string name, WorkflowEngine engine)
        {
            lock (Gate)
            {
                WorkflowEngine current;
                if (Active.TryGetValue(name ?? "", out current) && current == engine) Active.Remove(name ?? "");
            }
        }

        /// <summary>活跃实例数（自测/诊断用）。</summary>
        public static int ActiveCount
        {
            get { lock (Gate) { return Active.Count; } }
        }
    }
}
