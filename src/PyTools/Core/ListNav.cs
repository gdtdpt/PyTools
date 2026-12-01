namespace PyTools.Core
{
    /// <summary>
    /// 列表上下移动的索引运算（2026-12-01，2.4.0）：到顶/到底回环。
    ///
    /// 主搜索、收藏夹组视图、剪贴板三处列表共用同一套口径（v1 就是回环的，v2 初版漏了）：
    /// 末项再按 ↓ 回到首项、首项再按 ↑ 跳到末项，wrapped 标记供调用方提示「已开始循环」。
    /// 翻页（Ctrl+N/P）不回环，仍按夹取处理——整屏跳动时回环会让用户失去位置感。
    /// </summary>
    public static class ListNav
    {
        /// <summary>向下一步；列表为空返回 -1。</summary>
        public static int Next(int current, int count, out bool wrapped)
        {
            wrapped = false;
            if (count <= 0) return -1;
            if (current < 0) return 0;
            var index = current + 1;
            if (index >= count) { index = 0; wrapped = true; }
            return index;
        }

        /// <summary>向下一步；列表为空返回 -1。</summary>
        public static int Prev(int current, int count, out bool wrapped)
        {
            wrapped = false;
            if (count <= 0) return -1;
            if (current < 0) return 0;
            var index = current - 1;
            if (index < 0) { index = count - 1; wrapped = true; }
            return index;
        }
    }
}
