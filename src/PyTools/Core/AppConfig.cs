using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace PyTools.Core
{
    /// <summary>
    /// 配置：exe 旁 config.json，键名与 v1 完全兼容（同一个文件两版都能读写）。
    /// v2 新增键使用 "v2." 前缀；写回时保留全部未知键，避免破坏 v1 的数据。
    /// </summary>
    public sealed class AppConfig
    {
        // ---- v1 沿用键 ----
        public string Hotkey = "Ctrl+Shift+Space";
        public bool AutoStart = true;
        public bool ClipboardHotkeyEnabled = false;
        // M3：默认留空（不预设键位）。config.json 里已有的值原样读取，不迁移不改判——键位是用户数据，
        // 哪怕来自旧版本的默认值也让用户自己判断（2026-10-30 用户拍板）。空串 = 未设置、不注册。
        public string ClipboardHotkey = "";
        public List<string> AppDirs = new List<string>();
        public bool AddAppContextMenu = false;
        // 2026-12-15 取消位置记忆：BoundsX/Y/Width/Height（windowBounds）与每屏偏移（v2.summonOffsets*）
        // 全部退休——呼出几何每次按当前屏计算（ScreenLayout.SummonWidthDip + 默认位），不再持久化。
        // 旧键在 Load 时物理清理（见 MapFromRaw）。

        // ---- v2 新增键（v2. 前缀）----
        public bool LiteMode = false;
        public bool PinyinSearch = true;   // 拼音首字母搜索（M2a，L7）
        public int PageStep = 5;           // Ctrl+N/P 步进条数（M2a，L6）
        public bool ClipboardPrivacyFilter = true; // 剪贴板隐私格式过滤（M3）
        public string EncodeFormat = "url";        // 编码转换记住上次格式（M4，2026-11-02 用户拍板）
        public string EncodeDirection = "encode";  // 编码转换记住上次方向（M4）
        public string Theme = "light";             // 主题：light / dark / system（启动读一次注册表，不实时监听，2026-11-05 拍板）

        // 网页搜索（2026-11-19）：主搜索框的引擎别名前缀模式与列表末尾兜底条目都受 Enabled 管；
        // URL 直开条目（http/https 输入）**不受**开关控制（用户指定）。
        public bool WebSearchEnabled = false;
        public List<WebSearchEngine> WebSearchEngines = WebSearch.Defaults();
        public string WebSearchDefault = WebSearch.DefaultEngineName;

        // 工作流（2026-11-25）：开关关闭时搜索框不出现工作流条目、设置页仍可编辑；
        // 工作流定义存独立 workflows.json，不走 config.json。
        public bool WorkflowEnabled = false;

        private readonly string _path;
        private Dictionary<string, object> _raw = new Dictionary<string, object>();
        private readonly JavaScriptSerializer _serializer = new JavaScriptSerializer();

        private AppConfig(string path) { _path = path; }

        public string FilePath { get { return _path; } }

        public static AppConfig Load(string path)
        {
            var cfg = new AppConfig(path);
            try
            {
                var json = File.ReadAllText(path);
                cfg._raw = cfg._serializer.Deserialize<Dictionary<string, object>>(json) ?? new Dictionary<string, object>();
            }
            catch
            {
                cfg._raw = new Dictionary<string, object>(); // 首次运行 / 文件损坏 → 默认值
            }
            cfg.MapFromRaw();
            return cfg;
        }

        private void MapFromRaw()
        {
            Hotkey = GetString("hotkey", Hotkey);
            AutoStart = GetBool("autoStart", AutoStart);
            ClipboardHotkeyEnabled = GetBool("clipboardHotkeyEnabled", ClipboardHotkeyEnabled);
            ClipboardHotkey = GetString("clipboardHotkey", ClipboardHotkey);
            AddAppContextMenu = GetBool("addAppContextMenu", AddAppContextMenu);
            LiteMode = GetBool("v2.liteMode", LiteMode);
            PinyinSearch = GetBool("v2.pinyinSearch", PinyinSearch);
            PageStep = (int)GetNumber(_raw, "v2.pageStep", PageStep);
            if (PageStep < 1) PageStep = 1;
            ClipboardPrivacyFilter = GetBool("v2.clipboardPrivacyFilter", ClipboardPrivacyFilter);
            EncodeFormat = GetString("v2.encodeFormat", EncodeFormat);
            EncodeDirection = GetString("v2.encodeDirection", EncodeDirection);
            Theme = GetString("v2.theme", Theme);
            if (Theme != "dark" && Theme != "system") Theme = "light"; // 宽容：未知值回浅色
            // 网页搜索：引擎表**键存在就照实读**（用户删空即空表），键缺失才回预置 —— 否则删空会被预置顶回来
            WebSearchEnabled = GetBool("v2.webSearchEnabled", WebSearchEnabled);
            object enginesNode;
            if (_raw.TryGetValue("v2.webSearchEngines", out enginesNode))
                WebSearchEngines = WebSearch.ParseList(enginesNode);
            else
                WebSearchEngines = WebSearch.Defaults();
            WebSearchDefault = GetString("v2.webSearchDefault", WebSearchDefault);
            WorkflowEnabled = GetBool("v2.workflowEnabled", WorkflowEnabled);
            // 位置记忆退休键（windowBounds / v2.summonOffsets*）：Load 即从 raw 移除，
            // 之后任何 WriteBack 都不再写出——先例同 summonOffsetX/Y 扁平键（语义已废，留着会被误读）。
            _raw.Remove("windowBounds");
            _raw.Remove("v2.summonOffsets");
            _raw.Remove("v2.summonOffsetX");
            _raw.Remove("v2.summonOffsetY");
            _raw.Remove("v2.summonOffsetVer");
        }

        // 2026-12-15：SaveBounds / ResetBounds / TryGetSummonOffset / SaveSummonOffset /
        // SummonOffsetCount / LoadSummonOffsets 随位置记忆一并删除。

        public void SaveLiteMode(bool lite)
        {
            LiteMode = lite;
            try { _raw["v2.liteMode"] = lite; WriteBack(); }
            catch (Exception ex) { Logger.Error("save liteMode failed: " + ex.Message); }
        }

        /// <summary>主题三态（设置窗口点击即热切换，App.ApplyTheme 负责重挂字典）。</summary>
        public void SaveTheme(string theme)
        {
            if (theme != "dark" && theme != "system") theme = "light";
            Theme = theme;
            try { _raw["v2.theme"] = theme; WriteBack(); }
            catch (Exception ex) { Logger.Error("save theme failed: " + ex.Message); }
        }

        /// <summary>编码转换记住上次格式/方向（EncodeView 选项变更时调用，M4）。</summary>
        public void SaveEncodeChoice(string format, string direction)
        {
            if (format != EncodeFormat || direction != EncodeDirection)
            {
                EncodeFormat = format;
                EncodeDirection = direction;
            }
            try { _raw["v2.encodeFormat"] = EncodeFormat; _raw["v2.encodeDirection"] = EncodeDirection; WriteBack(); }
            catch (Exception ex) { Logger.Error("save encode choice failed: " + ex.Message); }
        }

        /// <summary>网页搜索配置写回（开关 / 引擎表 / 默认引擎，设置窗口改动后立即调用）。</summary>
        public void SaveWebSearch()
        {
            try
            {
                _raw["v2.webSearchEnabled"] = WebSearchEnabled;
                _raw["v2.webSearchEngines"] = WebSearch.ToRaw(WebSearchEngines);
                _raw["v2.webSearchDefault"] = WebSearchDefault;
                WriteBack();
            }
            catch (Exception ex) { Logger.Error("save web search failed: " + ex.Message); }
        }

        /// <summary>工作流开关写回（设置窗口改动后调用；工作流定义本体在 workflows.json）。</summary>
        public void SaveWorkflowEnabled(bool enabled)
        {
            WorkflowEnabled = enabled;
            try { _raw["v2.workflowEnabled"] = WorkflowEnabled; WriteBack(); }
            catch (Exception ex) { Logger.Error("save workflow enabled failed: " + ex.Message); }
        }

        /// <summary>把当前全部字段写回（设置窗口各项统一走这里，M2b）。</summary>
        public void Save()
        {
            try { WriteBack(); }
            catch (Exception ex) { Logger.Error("save config failed: " + ex.Message); }
        }

        private void WriteBack()
        {
            // 已知键同步回 raw（v1 键名），未知键原样保留
            _raw["hotkey"] = Hotkey;
            _raw["autoStart"] = AutoStart;
            _raw["clipboardHotkeyEnabled"] = ClipboardHotkeyEnabled;
            _raw["clipboardHotkey"] = ClipboardHotkey;
            _raw["appDirs"] = AppDirs;
            _raw["addAppContextMenu"] = AddAppContextMenu;
            _raw["v2.liteMode"] = LiteMode;
            _raw["v2.pinyinSearch"] = PinyinSearch;
            _raw["v2.pageStep"] = PageStep;
            _raw["v2.clipboardPrivacyFilter"] = ClipboardPrivacyFilter;
            _raw["v2.encodeFormat"] = EncodeFormat;
            _raw["v2.encodeDirection"] = EncodeDirection;
            _raw["v2.theme"] = Theme;
            _raw["v2.webSearchEnabled"] = WebSearchEnabled;
            _raw["v2.webSearchEngines"] = WebSearch.ToRaw(WebSearchEngines);
            _raw["v2.webSearchDefault"] = WebSearchDefault;
            _raw["v2.workflowEnabled"] = WorkflowEnabled;
            // 位置记忆键已于 Load 时从 raw 移除（2026-12-15），这里无需再处理
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
            File.WriteAllText(_path, _serializer.Serialize(_raw));
        }

        // ---- 取值辅助（宽容处理类型）----
        private string GetString(string key, string fallback)
        {
            object v; if (!_raw.TryGetValue(key, out v) || v == null) return fallback;
            return v.ToString();
        }

        private bool GetBool(string key, bool fallback)
        {
            object v; if (!_raw.TryGetValue(key, out v) || v == null) return fallback;
            if (v is bool) return (bool)v;
            bool parsed; if (bool.TryParse(v.ToString(), out parsed)) return parsed;
            return fallback;
        }

        private static double GetNumber(Dictionary<string, object> source, string key, double fallback)
        {
            object v; if (!source.TryGetValue(key, out v) || v == null) return fallback;
            try { return Convert.ToDouble(v); }
            catch { return fallback; }
        }
    }
}
