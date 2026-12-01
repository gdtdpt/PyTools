using System;
using System.Collections.Generic;

namespace PyTools.Core
{
    /// <summary>带分数的命中行：应用、收藏组行、收藏条目行共用同一根轴。</summary>
    public sealed class MatchHit
    {
        public readonly AppEntry Entry;

        /// <summary>已含扣分，越大越靠前。</summary>
        public readonly int Score;

        /// <summary>原始档位（1～5），逐条自测断言用。</summary>
        public readonly int Tier;

        public MatchHit(AppEntry entry, int score, int tier)
        {
            Entry = entry;
            Score = score;
            Tier = tier;
        }
    }

    /// <summary>
    /// 主搜索的匹配度评分（2026-12-01 定稿）。
    ///
    /// 一根轴：<c>档位 × 100 − 扣分</c>。档位管「匹配得多准」，扣分管「命中的是名字还是捎带字段、
    /// 属于哪一类」。两件事分开，才不用为每种组合硬编码一个次序。
    ///
    ///   Exact 5 完全相同 · Prefix 4 前缀 · WordStart 3 词首 · Contains 2 包含 · Weak 1 拼音/路径兜底
    ///
    /// 扣分：应用命中显示名 0、命中 exe 名或拼音首字母 20、命中目录名 40；收藏类（组行 + 条目行）一律 50（半档）。
    ///
    /// 这个 50 是关键：组名精确命中 450 压在「应用前缀命中 400」之上、又输给「应用精确命中 500」——
    /// 也就是用户要的那两条：匹配都很勉强时收藏夹先出，有精确的应用命中时应用先出。
    /// 改 -50 这一个常量就能整体调收藏夹的存在感，不需要动排序结构。
    /// </summary>
    public static class MatchScore
    {
        public const int None = 0;
        public const int Weak = 1;
        public const int Contains = 2;
        public const int WordStart = 3;
        public const int Prefix = 4;
        public const int Exact = 5;

        /// <summary>命中 exe 名 / 拼音首字母的扣分（显示名优先）。</summary>
        public const int KeywordPenalty = 20;

        /// <summary>命中目录名的扣分。</summary>
        public const int FolderPenalty = 40;

        /// <summary>收藏类半档折扣：让同档匹配下应用优先，但压不住更准的收藏命中。</summary>
        public const int FavoritePenalty = 50;

        // ---- 应用 ----

        /// <summary>应用关键词打分：rank 0 = 显示名，1 = exe 名，2 = 目录名（与 AppScanner 的 Keywords 顺序一致）。</summary>
        public static int ForApp(int tier, int keywordRank)
        {
            if (tier == None) return 0;
            var penalty = keywordRank <= 0 ? 0 : (keywordRank == 1 ? KeywordPenalty : FolderPenalty);
            return tier * 100 - penalty;
        }

        /// <summary>拼音首字母串：视同 exe 名档（不做 rank 递增）。</summary>
        public static int ForInitials(int tier)
        {
            return tier == None ? 0 : tier * 100 - KeywordPenalty;
        }

        // ---- 收藏 ----

        /// <summary>收藏组行 / 收藏条目行：一律半档折扣。</summary>
        public static int ForFavorite(int tier)
        {
            return tier == None ? 0 : tier * 100 - FavoritePenalty;
        }

        // ---- 档位 ----

        /// <summary>通用档位（不区分大小写）：精确 → 前缀 → 词首 → 包含。</summary>
        public static int TierOf(string text, string query)
        {
            return TierCore(text, query, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 热路径专用：双方必须都已 <c>ToLowerInvariant</c>（AppIndex 的关键词建索引时就小写了）。
        /// 用 Ordinal 而不是 OrdinalIgnoreCase —— 每次键入要把全部应用 × 全部关键词过一遍。
        /// </summary>
        public static int TierOfLower(string textLower, string queryLower)
        {
            return TierCore(textLower, queryLower, StringComparison.Ordinal);
        }

        private static int TierCore(string text, string query, StringComparison comparison)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(query)) return None;
            if (text.Equals(query, comparison)) return Exact;
            if (text.StartsWith(query, comparison)) return Prefix;
            var at = text.IndexOf(query, comparison);
            if (at < 0) return None;
            // 词首：命中点前一个字符是分隔符。汉字之间没有分隔符，所以中文查询只会落到「包含」档——
            // 这符合直觉：「电脑版」在「微信电脑版」里不算词首，只是包含。
            return IsBoundary(text[at - 1]) ? WordStart : Contains;
        }

        private static bool IsBoundary(char c)
        {
            return char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSymbol(c);
        }

        // ---- 排序 ----

        /// <summary>
        /// 稳定排序：分数降序，同分保持入池次序（调用方先把应用放进池子，于是同分时应用在前）。
        /// <c>List.Sort</c> 是非稳定排序，同分条目会随键入乱跳位，所以显式带序号比较。
        /// </summary>
        public static List<MatchHit> Sort(List<MatchHit> hits)
        {
            var sorted = new List<MatchHit>(hits != null ? hits.Count : 0);
            if (hits == null || hits.Count == 0) return sorted;

            var indexed = new List<KeyValuePair<int, MatchHit>>(hits.Count);
            for (var i = 0; i < hits.Count; i++) indexed.Add(new KeyValuePair<int, MatchHit>(i, hits[i]));
            indexed.Sort(delegate(KeyValuePair<int, MatchHit> a, KeyValuePair<int, MatchHit> b)
            {
                var byScore = b.Value.Score.CompareTo(a.Value.Score);
                return byScore != 0 ? byScore : a.Key.CompareTo(b.Key);
            });
            foreach (var pair in indexed) sorted.Add(pair.Value);
            return sorted;
        }
    }
}
