using System;
using System.Collections.Generic;
using System.IO;

namespace PyTools.Core
{
    /// <summary>当前目录里的一个条目（文件或文件夹）。</summary>
    public sealed class FolderItem
    {
        public string Name = "";
        public string FullPath = "";
        public bool IsDirectory;
        public string Detail = "";          // 右侧副信息：文件夹 / 大小

        internal string LowerName = "";                     // 名称小写，匹配用
        internal List<string> Initials = new List<string>(); // 拼音首字母串（开关开时才有）
        internal int Score;                                  // 本次过滤得分（越小越好）
    }

    /// <summary>
    /// 资源管理器「当前目录快搜」的数据层（2026-11-30）：只枚举当前这一层，不递归。
    /// 过滤口径与启动器搜索保持一致（精确 &gt; 前缀 &gt; 包含，拼音首字母另行加分），
    /// 结果目录优先——同一层里找目录远比找文件常见。
    /// 全部是纯函数式操作，便于自测，不依赖任何界面类型。
    /// </summary>
    internal static class FolderSearch
    {
        /// <summary>列表最多展示的条目数（超出部分截断，避免超长列表拖慢渲染）。</summary>
        internal const int MaxResults = 300;

        /// <summary>
        /// 枚举 dir 当前层的文件与文件夹。目录不可读时返回空表（不抛异常）。
        /// pinyinEnabled 为 false 时不触拼音表，只按名称匹配。
        /// </summary>
        public static List<FolderItem> Load(string dir, bool pinyinEnabled)
        {
            var items = new List<FolderItem>();
            if (string.IsNullOrEmpty(dir)) return items;

            try
            {
                var info = new DirectoryInfo(dir);
                if (!info.Exists) return items;

                foreach (var entry in info.EnumerateFileSystemInfos())
                {
                    var item = new FolderItem
                    {
                        Name = entry.Name,
                        FullPath = entry.FullName,
                        IsDirectory = (entry.Attributes & FileAttributes.Directory) == FileAttributes.Directory
                    };
                    item.LowerName = item.Name.ToLowerInvariant();
                    item.Detail = item.IsDirectory ? "文件夹" : FormatSize(entry);

                    if (pinyinEnabled && Pinyin.Ready)
                    {
                        foreach (var initials in Pinyin.Expand(item.Name))
                            item.Initials.Add(initials.ToLowerInvariant());
                    }
                    items.Add(item);
                }
            }
            catch (Exception ex)
            {
                Logger.Debug("folder search load failed: " + ex.Message);
            }
            return items;
        }

        /// <summary>
        /// 按查询词过滤。空查询返回空表（空态只显示输入框，这是产品设定）。
        /// 同一批条目可被反复过滤，Score 每次重算，不依赖上次状态。
        /// </summary>
        public static List<FolderItem> Filter(List<FolderItem> all, string query, bool pinyinEnabled)
        {
            var hits = new List<FolderItem>();
            var q = (query ?? "").Trim().ToLowerInvariant();
            if (q.Length == 0 || all == null || all.Count == 0) return hits;

            foreach (var item in all)
            {
                int score = int.MaxValue;

                if (item.LowerName == q) score = 0;
                else if (item.LowerName.StartsWith(q, StringComparison.Ordinal)) score = 1;
                else if (item.LowerName.IndexOf(q, StringComparison.Ordinal) >= 0) score = 2;

                if (pinyinEnabled && score > 0 && item.Initials.Count > 0)
                {
                    foreach (var initials in item.Initials)
                    {
                        int pinyinScore;
                        if (initials == q) pinyinScore = 10;
                        else if (initials.StartsWith(q, StringComparison.Ordinal)) pinyinScore = 11;
                        else continue;
                        if (pinyinScore < score) score = pinyinScore;
                    }
                }

                if (score == int.MaxValue) continue;
                item.Score = score;
                hits.Add(item);
            }

            hits.Sort(Compare);
            if (hits.Count > MaxResults) hits.RemoveRange(MaxResults, hits.Count - MaxResults);
            return hits;
        }

        /// <summary>得分优先 → 目录优先 → 名称（与资源管理器的直觉一致）。</summary>
        private static int Compare(FolderItem a, FolderItem b)
        {
            if (a.Score != b.Score) return a.Score.CompareTo(b.Score);
            if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
            return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
        }

        private static string FormatSize(FileSystemInfo entry)
        {
            var file = entry as FileInfo;
            if (file == null) return "文件";
            try
            {
                long bytes = file.Length;
                if (bytes < 1024) return bytes + " B";
                if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
                if (bytes < 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024)).ToString("0.#") + " MB";
                return (bytes / (1024.0 * 1024 * 1024)).ToString("0.##") + " GB";
            }
            catch
            {
                return "文件";
            }
        }
    }
}
