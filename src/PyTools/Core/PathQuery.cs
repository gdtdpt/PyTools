using System;
using System.Collections.Generic;
using System.IO;

namespace PyTools.Core
{
    /// <summary>
    /// 绝对路径查询（2026-11-30 用户需求，第二版「列表即动作」）：主搜索框里输入本机磁盘上
    /// 文件 / 目录的绝对路径时，不生成「一条结果 + 动作面板」，而是把每个可执行动作直接摊成一行。
    ///
    /// 行表：
    ///   存在的目录 → 打开目录 / 在 CMD 打开目录 / 在 PowerShell 打开目录
    ///   存在的文件 → 打开文件 / 打开文件所在目录（资源管理器里选中该文件）
    ///   不存在但父目录存在 → 打开所在目录（副标题标注输入的路径不存在）
    ///   父目录也不存在（或压根不是根路径、是相对路径、是「C:」这种半截盘符）→ 不出任何行
    ///
    /// 口径：只认「根路径」形态。相对路径、通配符一律不当路径查询，免得用户正常搜应用时
    /// 被莫名其妙插进几行「打开目录」。
    /// </summary>
    internal static class PathQuery
    {
        /// <summary>路径条目的 CommandId（App 启动分发共用同一常量）。</summary>
        internal const string CommandId = "path";

        /// <summary>CommandArg 的取值：决定该行执行什么（也决定行图标取文件夹还是文件自身）。</summary>
        internal const string KindDirectory = "dir";          // 打开目录
        internal const string KindFile = "file";              // 打开文件
        internal const string KindFileDir = "file-dir";       // 打开文件所在目录（并选中文件）
        internal const string KindMissingDir = "missing-dir"; // 输入的路径不存在 → 打开父目录
        internal const string KindCmd = "cmd-dir";            // 在 CMD 打开目录
        internal const string KindPowershell = "ps-dir";      // 在 PowerShell 打开目录

        /// <summary>
        /// 判断查询词是否「根路径」形态（**不要求存在**），脱掉资源管理器「复制路径」带出的成对引号。
        /// 「C:」这种没输完的盘符不算（它是「盘符当前目录」，不是绝对路径）。
        /// </summary>
        public static bool TryParseRooted(string query, out string path)
        {
            path = null;

            var text = (query ?? "").Trim();
            if (text.Length < 3) return false;              // 最短 C:\
            if (text[0] == '"' && text[text.Length - 1] == '"' && text.Length > 3)
                text = text.Substring(1, text.Length - 2).Trim();
            if (text.Length < 3) return false;
            if (text[text.Length - 1] == ':') return false;

            try
            {
                if (!Path.IsPathRooted(text)) return false;
            }
            catch
            {
                return false; // 非法字符（含通配符等）：不是路径查询
            }
            path = text;
            return true;
        }

        /// <summary>
        /// 构造路径行（0～3 行）。存在性判定全在这里做，调用方只管回贴列表。
        /// </summary>
        public static List<AppEntry> BuildRows(string query)
        {
            var rows = new List<AppEntry>(3);
            string path;
            if (!TryParseRooted(query, out path)) return rows;

            if (Directory.Exists(path))
            {
                // 目录：三个动作各占一行（终端两项与设置里的应用动作同名同义）
                rows.Add(Row("打开目录", path, path, "", KindDirectory));
                rows.Add(Row("在 CMD 打开目录", path, path, "", KindCmd));
                rows.Add(Row("在 PowerShell 打开目录", path, path, "", KindPowershell));
                return rows;
            }

            if (File.Exists(path))
            {
                rows.Add(Row("打开文件", path, path, path, KindFile));
                var parent = ParentOf(path);
                // Path（启动依据）= 文件本身：执行时用 explorer /select 选中它；TargetPath 供显示与回退打开目录
                if (parent.Length > 0)
                    rows.Add(Row("打开文件所在目录", parent, path, "", KindFileDir));
                return rows;
            }

            // 不存在：父目录还在就给一条「打开所在目录」，让打错一个字的输入不至于死路
            var parentDir = ParentOf(path);
            if (parentDir.Length > 0 && Directory.Exists(parentDir))
                rows.Add(Row("打开所在目录", parentDir, path, "", KindMissingDir));
            return rows;
        }

        /// <summary>是否路径条目（任何一行）。</summary>
        public static bool IsPathEntry(AppEntry entry)
        {
            return entry != null && entry.IsCommand
                && string.Equals(entry.CommandId, CommandId, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>该行是否是某个 Kind（大小写不敏感）。</summary>
        public static bool IsKind(AppEntry entry, string kind)
        {
            return IsPathEntry(entry) && string.Equals(entry.CommandArg, kind, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>是否取文件夹图标（打开目录类；「打开文件」那行取文件自身图标）。</summary>
        public static bool IsFolderRow(AppEntry entry)
        {
            if (!IsPathEntry(entry)) return false;
            return !string.Equals(entry.CommandArg, KindFile, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>条目目标路径（TargetPath 为空时回退 Path）。</summary>
        public static string TargetOf(AppEntry entry)
        {
            if (entry == null) return "";
            return string.IsNullOrEmpty(entry.TargetPath) ? entry.Path : entry.TargetPath;
        }

        /// <summary>列表副标题：目标路径；「路径不存在」那行额外标注，避免用户误以为输入本身有效。</summary>
        public static string SubtitleOf(AppEntry entry)
        {
            if (!IsPathEntry(entry)) return "";
            var target = TargetOf(entry);
            return IsKind(entry, KindMissingDir) ? target + "（输入的路径不存在）" : target;
        }

        /// <summary>路径条目的动作表恒为空：动作已经摊进列表行，不再重复进 Ctrl+Enter 面板。</summary>
        public static List<ActionItem> BuildActions(AppEntry entry)
        {
            return new List<ActionItem>();
        }

        private static AppEntry Row(string name, string targetPath, string launchPath, string iconPath, string kind)
        {
            return new AppEntry
            {
                Name = name,
                Path = launchPath,          // 启动依据（file-dir 行用它 /select 选中文件）
                TargetPath = targetPath,    // 显示与实际落点
                IconPath = iconPath,        // 非空 = 按文件自身提取图标（exe/lnk 出内嵌图标）
                IsCommand = true,
                CommandId = CommandId,
                CommandArg = kind
            };
        }

        /// <summary>父目录；盘符根（C:\）与取不到时返回空串。</summary>
        private static string ParentOf(string path)
        {
            try
            {
                var parent = Path.GetDirectoryName(path);
                return parent ?? "";
            }
            catch
            {
                return "";
            }
        }
    }
}
