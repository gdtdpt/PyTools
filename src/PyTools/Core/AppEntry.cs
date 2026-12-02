using System.Collections.Generic;

namespace PyTools.Core
{
    /// <summary>
    /// 启动器条目（扫描 / 登记 同构，v1 app-loader.js 的内存模型等价）。
    /// Path 是启动依据（.lnk 原路径或 exe），TargetPath 是解析后的真实目标。
    /// </summary>
    public sealed class AppEntry
    {
        public string Name = "";
        public string Path = "";        // .lnk 或 exe 原路径
        public string TargetPath = "";  // 解析后的目标（lnk 展开）
        public string TargetDir = "";
        public string Args = "";        // 仅登记条目（同 exe 不同参数视为不同条目）
        public string IconPath = "";
        public bool IsCustom;           // 用户显式登记（同一 target 覆盖扫描条目）

        /// <summary>内置工具入口条目（非文件路径，回车切视图而不是启动程序）。</summary>
        public bool IsCommand;
        public string CommandId = "";

        /// <summary>内置命令参数（如 web-open 要打开的 URL；普通条目恒为空）。</summary>
        public string CommandArg = "";

        /// <summary>收藏条目所属组名（仅 fav 条目使用；其余恒为空）。</summary>
        public string GroupName = "";

        /// <summary>矢量图标资源键（Themes/Icons.xaml 的 Icon.<Id>；空 = 走列表行首字头像回退）。</summary>
        public string IconKey = "";

        /// <summary>灰置行（2026-12-01 窗口排布：恢复动作无快照时）：行仍在、可选中，回车不执行。</summary>
        public bool Disabled;

        /// <summary>搜索词：小写关键词（name/targetName/targetFolder）。</summary>
        public List<string> Keywords = new List<string>();

        /// <summary>拼音首字母串变体（多音字展开，见 Pinyin.Expand）。</summary>
        public List<string> Initials = new List<string>();
    }
}
