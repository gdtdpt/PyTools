using System;

namespace PyTools.Core
{
    /// <summary>
    /// 「功能别名 + 空格」的触发判定（2026-12-01）：与网页搜索引擎别名同款规则——
    /// 文本以「别名 + 一个空格」开头即进入该功能的专属状态，空格后的剩余部分是过滤词。
    /// 最长别名优先（`收藏夹 ` 不能被 `收藏 ` 截走）。
    ///
    /// 用意：收藏与工作流退场主搜索后，靠这套状态进去浏览/过滤，而不是把它们的每一行混进应用列表。
    /// </summary>
    public static class ModeAlias
    {
        /// <summary>别名 + 空格 → 进专属状态，返回空格后的过滤词（可为空串）。</summary>
        public static bool TryMatch(string text, string[] aliases, out string rest)
        {
            rest = "";
            if (string.IsNullOrEmpty(text) || aliases == null) return false;
            var best = -1;
            foreach (var alias in aliases)
            {
                if (string.IsNullOrEmpty(alias)) continue;
                if (text.Length <= alias.Length) continue;                 // 必须还有空格（或被更长别名覆盖）
                if (text[alias.Length] != ' ') continue;
                if (alias.Length <= best) continue;
                if (string.Compare(text, 0, alias, 0, alias.Length, StringComparison.OrdinalIgnoreCase) != 0) continue;
                best = alias.Length;
            }
            if (best < 0) return false;
            rest = text.Substring(best + 1);
            return true;
        }

        /// <summary>整串就是某个别名（不带空格）——主搜索出「入口行」的判据。</summary>
        public static bool IsExact(string text, string[] aliases)
        {
            if (string.IsNullOrEmpty(text) || aliases == null) return false;
            foreach (var alias in aliases)
                if (!string.IsNullOrEmpty(alias) && text.Trim().Equals(alias, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }
}
