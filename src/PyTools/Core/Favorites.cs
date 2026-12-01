using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace PyTools.Core
{
    /// <summary>收藏条目：只存路径索引，绝不搬动真实文件。</summary>
    public sealed class FavoriteItem
    {
        public string Path = "";
        public string Alias = "";      // 空则用目录/文件名
        public string AddedAt = "";    // yyyy-MM-ddTHH:mm:ss（只用于排序与展示，不参与判定）
    }

    /// <summary>收藏组：一组路径索引 + 展示形式。</summary>
    public sealed class FavoriteGroup
    {
        public string Name = "";
        public string Color = "teal";
        public string View = "list";   // list / grid
        public List<FavoriteItem> Items = new List<FavoriteItem>();

        public int DeadCount { get { return Favorites.CountDead(this); } }
    }

    /// <summary>
    /// 收藏（2026-12-01，2.4.0 P0）：数据模型 + collections.json 往返 + 查询行构建。
    ///
    /// 口径：
    ///  - 组名唯一（大小写不敏感），显示保留用户输入的写法；「收藏」是保留字，不可作组名。
    ///  - 同组同路径去重（大小写不敏感）；别名可为空（空则取目录/文件名）。
    ///  - 写回保留顶层未知键（与 AppConfig 同规矩），组内未知键按组名匹配后保留。
    ///  - 绝不搬动/复制真实文件，只存路径。路径失效（死链）只做标注与清理，不自动修复。
    /// </summary>
    public sealed class Favorites
    {
        /// <summary>收藏条目的 CommandId（App 启动分发共用）。</summary>
        public const string CommandId = "fav";

        /// <summary>CommandArg 取值。</summary>
        public const string KindNew = "new";              // ＋ 新建收藏夹
        public const string KindOpenGroup = "open-group"; // 打开收藏夹
        public const string KindEditGroup = "edit-group"; // 修改收藏夹（组视图末尾）
        public const string KindCleanup = "cleanup";      // 清理失效条目（组视图末尾，仅死链>0）
        public const string KindItem = "item";            // 收藏条目本身

        /// <summary>保留字：输入它永远进库清单，不能用作组名。</summary>
        public const string ReservedWord = "收藏";

        /// <summary>默认组名（首次「随手拖入」时自动建）。</summary>
        public const string DefaultGroupName = "常用";

        /// <summary>新建行的显示名（用户输入 收藏 / favorites 时出现）。加号由图标（Icon.FavNew）表达，文字不再重复。</summary>
        public const string NewRowName = "新建收藏夹…";

        private readonly string _path;
        private readonly JavaScriptSerializer _serializer = new JavaScriptSerializer();
        private Dictionary<string, object> _raw = new Dictionary<string, object>();
        private readonly List<FavoriteGroup> _groups = new List<FavoriteGroup>();

        private Favorites(string path) { _path = path; }

        public string FilePath { get { return _path; } }

        public List<FavoriteGroup> Groups { get { return _groups; } }

        public static Favorites Load(string path)
        {
            var favs = new Favorites(path);
            try
            {
                if (File.Exists(path))
                {
                    var json = File.ReadAllText(path);
                    favs._raw = favs._serializer.Deserialize<Dictionary<string, object>>(json)
                                ?? new Dictionary<string, object>();
                }
            }
            catch
            {
                favs._raw = new Dictionary<string, object>(); // 损坏/不可读 → 空库，不抛
            }
            favs.MapFromRaw();
            return favs;
        }

        /// <summary>从 _raw 映射到内存模型（容忍缺字段、类型不对、条目非字典）。</summary>
        private void MapFromRaw()
        {
            _groups.Clear();
            foreach (var rawGroup in AsDictList(Get(_raw, "groups")))
            {
                var group = new FavoriteGroup
                {
                    Name = (Get(rawGroup, "name") as string ?? "").Trim(),
                    Color = Get(rawGroup, "color") as string ?? "teal",
                    View = NormalizeView(Get(rawGroup, "view") as string)
                };
                if (group.Name.Length == 0) continue;
                if (Find(group.Name) != null) continue; // 重名只认第一条

                foreach (var rawItem in AsDictList(Get(rawGroup, "items")))
                {
                    var itemPath = (Get(rawItem, "path") as string ?? "").Trim();
                    if (itemPath.Length == 0) continue;
                    if (IndexOf(group, itemPath) >= 0) continue; // 同组同路径去重
                    group.Items.Add(new FavoriteItem
                    {
                        Path = itemPath,
                        Alias = (Get(rawItem, "alias") as string ?? "").Trim(),
                        AddedAt = Get(rawItem, "addedAt") as string ?? ""
                    });
                }
                _groups.Add(group);
            }
        }

        // ---- 持久化 ----

        /// <summary>写回磁盘：保留顶层未知键；组内未知键按组名匹配后保留（同名组才合并）。</summary>
        public void Save()
        {
            var rawGroups = new ArrayList();
            foreach (var group in _groups)
            {
                var source = FindRawGroup(group.Name);
                var dict = source != null
                    ? new Dictionary<string, object>(source, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                dict["name"] = group.Name;
                dict["color"] = group.Color;
                dict["view"] = group.View;

                var rawItems = new ArrayList();
                foreach (var item in group.Items)
                {
                    var itemSource = FindRawItem(source, item.Path);
                    var itemDict = itemSource != null
                        ? new Dictionary<string, object>(itemSource, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    itemDict["path"] = item.Path;
                    itemDict["alias"] = item.Alias;
                    itemDict["addedAt"] = item.AddedAt;
                    rawItems.Add(itemDict);
                }
                dict["items"] = rawItems;
                rawGroups.Add(dict);
            }
            _raw["groups"] = rawGroups;

            var json = _serializer.Serialize(_raw);
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_path, json, new UTF8Encoding(false));
        }

        private Dictionary<string, object> FindRawGroup(string name)
        {
            foreach (var dict in AsDictList(Get(_raw, "groups")))
            {
                if (string.Equals(Get(dict, "name") as string, name, StringComparison.OrdinalIgnoreCase))
                    return dict;
            }
            return null;
        }

        private static Dictionary<string, object> FindRawItem(Dictionary<string, object> rawGroup, string path)
        {
            if (rawGroup == null) return null;
            foreach (var dict in AsDictList(Get(rawGroup, "items")))
            {
                if (string.Equals(Get(dict, "path") as string, path, StringComparison.OrdinalIgnoreCase))
                    return dict;
            }
            return null;
        }

        // ---- 组操作 ----

        public FavoriteGroup Find(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var text = name.Trim();
            foreach (var group in _groups)
                if (string.Equals(group.Name, text, StringComparison.OrdinalIgnoreCase)) return group;
            return null;
        }

        /// <summary>组名可用性：非空、非保留字、不与他人重名。</summary>
        public bool NameAvailable(string name, FavoriteGroup except, out string error)
        {
            error = null;
            var text = (name ?? "").Trim();
            if (text.Length == 0) { error = "收藏夹名称不能为空"; return false; }
            if (string.Equals(text, ReservedWord, StringComparison.OrdinalIgnoreCase))
            { error = "「" + ReservedWord + "」是保留字，换一个名字"; return false; }
            if (text.IndexOf(' ') >= 0) { error = "名称不能包含空格（前缀词用空格分隔）"; return false; }
            var hit = Find(text);
            if (hit != null && !ReferenceEquals(hit, except))
            { error = "已存在同名收藏夹「" + hit.Name + "」"; return false; }
            return true;
        }

        /// <summary>新建组（名称已存在则直接返回现有组，避免调用方重复建）。</summary>
        public FavoriteGroup Create(string name)
        {
            var text = (name ?? "").Trim();
            var exists = Find(text);
            if (exists != null) return exists;
            var group = new FavoriteGroup { Name = text, Color = "teal", View = "list" };
            _groups.Add(group);
            return group;
        }

        public bool Remove(FavoriteGroup group)
        {
            return group != null && _groups.Remove(group);
        }

        public FavoriteGroup EnsureDefaultGroup()
        {
            var group = Find(DefaultGroupName);
            if (group == null) group = Create(DefaultGroupName);
            return group;
        }

        /// <summary>批量加入路径的统计（文件与目录都收）。</summary>
        public sealed class AddResult
        {
            public int Added;
            public int Duplicates;
            public int Invalid;
        }

        /// <summary>批量加入路径（文件与目录都收）；同组同路径去重，不存在的路径计入 Invalid。</summary>
        public AddResult AddItems(FavoriteGroup group, IEnumerable<string> paths)
        {
            var result = new AddResult();
            if (group == null || paths == null) return result;
            var stamp = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss");
            foreach (var raw in paths)
            {
                var path = (raw ?? "").Trim();
                if (path.Length == 0) continue;
                bool isDir, isFile;
                try { isDir = Directory.Exists(path); isFile = File.Exists(path); }
                catch { isDir = false; isFile = false; }
                if (!isDir && !isFile) { result.Invalid++; continue; }
                if (IndexOf(group, path) >= 0) { result.Duplicates++; continue; }
                group.Items.Add(new FavoriteItem { Path = path, Alias = "", AddedAt = stamp });
                result.Added++;
            }
            return result;
        }

        public bool RemoveItem(FavoriteGroup group, string path)
        {
            if (group == null || string.IsNullOrEmpty(path)) return false;
            var index = IndexOf(group, path);
            if (index < 0) return false;
            group.Items.RemoveAt(index);
            return true;
        }

        /// <summary>清理失效条目，返回清掉的条数。</summary>
        public int CleanupDead(FavoriteGroup group)
        {
            if (group == null) return 0;
            var removed = 0;
            for (var i = group.Items.Count - 1; i >= 0; i--)
            {
                if (Exists(group.Items[i].Path)) continue;
                group.Items.RemoveAt(i);
                removed++;
            }
            return removed;
        }

        public static int CountDead(FavoriteGroup group)
        {
            if (group == null) return 0;
            var dead = 0;
            foreach (var item in group.Items) if (!Exists(item.Path)) dead++;
            return dead;
        }

        private static int IndexOf(FavoriteGroup group, string path)
        {
            for (var i = 0; i < group.Items.Count; i++)
                if (string.Equals(group.Items[i].Path, path, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        public static bool Exists(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try { return Directory.Exists(path) || File.Exists(path); }
            catch { return false; }
        }

        // ---- 条目 → 行 ----

        public static bool IsFavEntry(AppEntry entry)
        {
            return entry != null && entry.IsCommand
                && string.Equals(entry.CommandId, CommandId, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsKind(AppEntry entry, string kind)
        {
            return IsFavEntry(entry)
                && string.Equals(entry.CommandArg, kind, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 收藏专属状态的别名（别名 + 空格进入，2026-12-01）：`fav ` / `收藏 ` / `收藏夹 `。
        /// 最长别名优先，所以「收藏夹 」不会被「收藏 」截走。
        /// </summary>
        public static readonly string[] ModeAliases = { "fav", "favorites", "收藏", "收藏夹" };

        /// <summary>进入专属状态的行（App 路由到 EnterFavoriteList）。</summary>
        public const string BrowseId = "browse";

        /// <summary>整串就是别名（收藏 / fav …）：主搜索出「浏览 + 新建」两条入口行。</summary>
        public static bool IsEntryQuery(string query)
        {
            return ModeAlias.IsExact(query ?? "", ModeAliases);
        }

        /// <summary>别名 + 空格：进入专属状态，返回过滤词。</summary>
        public static bool TryMatchModeAlias(string text, out string filter)
        {
            return ModeAlias.TryMatch(text ?? "", ModeAliases, out filter);
        }

        /// <summary>
        /// 主搜索的收藏入口行（只在整串就是别名时出现）：浏览收藏夹（N 个组）+ 新建。
        /// 收藏条目与组行都不再混进主搜索结果（2026-12-01 定稿）。
        /// </summary>
        public static List<AppEntry> BuildPinnedRows(string query, Favorites favs)
        {
            var rows = new List<AppEntry>();
            if (favs == null || !IsEntryQuery(query)) return rows;
            rows.Add(Row("浏览收藏夹（" + favs.Groups.Count + " 个组）", "输入组名过滤，回车进入条目列表", "",
                BrowseId, "", "Icon.Favorite"));
            rows.Add(Row(NewRowName, "", "", KindNew, "", "Icon.FavNew"));
            return rows;
        }

        /// <summary>
        /// 收藏组列表（专属状态第一层）：空过滤 → 新建行 + 全部组；有过滤 → 只留命中的组。
        /// 组名命中或组内条目命中都算命中，副标题标出命中条数，回车进组时把过滤词一并带进去
        /// （跨组找一个文件的能力因此不丢）。有过滤词时新建行收起，否则回车会落在「新建」上。
        /// </summary>
        public static List<AppEntry> BuildGroupRows(Favorites favs, string filter)
        {
            var rows = new List<AppEntry>();
            if (favs == null) return rows;
            var text = (filter ?? "").Trim();

            if (text.Length == 0)
            {
                rows.Add(Row(NewRowName, "", "", KindNew, "", "Icon.FavNew"));
                foreach (var group in favs.Groups) rows.Add(OpenGroupRow(group));
                return rows;
            }

            // 「组名 + 空格 + 过滤词」：一步到位钉第一（组名不许含空格，首个空格前必然是组名）。
            // 例：`fav 素材 图标` = 进「素材」并附带过滤词「图标」。
            var pinned = GroupBeforeSpace(favs, text, out var rest);
            if (pinned != null) { rows.Add(OpenGroupRow(pinned, rest)); return rows; }

            var hits = new List<KeyValuePair<int, AppEntry>>(); // 档位 → 行（同档保持声明序，稳定排序）
            foreach (var group in favs.Groups)
            {
                var tier = MatchScore.TierOf(group.Name, text);
                var itemHits = 0;
                foreach (var item in group.Items)
                    if (MatchItem(item, text)) itemHits++;
                if (tier == MatchScore.None && itemHits == 0) continue;
                // 组名自己命中 → 进组时清掉过滤词（否则打「素」进组后还在拿「素」过滤条目，一片空）；
                // 只有「靠组内条目命中」的组才把过滤词带进去（跨组找一个文件的能力靠这条）。
                var carry = tier == MatchScore.None ? text : "";
                hits.Add(new KeyValuePair<int, AppEntry>(tier, OpenGroupRow(group, carry, itemHits)));
            }
            hits.Sort(delegate(KeyValuePair<int, AppEntry> a, KeyValuePair<int, AppEntry> b)
            {
                return b.Key.CompareTo(a.Key);
            });
            foreach (var hit in hits) rows.Add(hit.Value);
            return rows;
        }

        /// <summary>组视图的行表（条目 + 末尾管理行）。filter 为空则整组。</summary>
        public static List<AppEntry> BuildItemRows(FavoriteGroup group, string filter)
        {
            var rows = new List<AppEntry>();
            if (group == null) return rows;
            var text = (filter ?? "").Trim();

            foreach (var item in group.Items)
            {
                if (text.Length > 0 && !MatchItem(item, text)) continue;
                rows.Add(ItemRow(group, item));
            }
            // 末尾管理行：始终给「修改收藏夹」；有死链时补一条清理（过滤态下不给，避免干扰）
            if (text.Length == 0)
            {
                rows.Add(Row("修改收藏夹…", group.Name, group.Name, KindEditGroup, group.Name, "Icon.FavEdit"));
                var dead = CountDead(group);
                if (dead > 0)
                    rows.Add(Row("清理 " + dead + " 项失效路径", group.Name, group.Name, KindCleanup, group.Name, "Icon.FavEdit"));
            }
            return rows;
        }

        /// <summary>条目显示名：别名优先，其次目录/文件名（盘符根取路径本身）。</summary>
        public static string DisplayName(FavoriteItem item)
        {
            if (item == null) return "";
            if (!string.IsNullOrEmpty(item.Alias)) return item.Alias;
            return NameOfPath(item.Path);
        }

        /// <summary>路径的默认显示名：目录名 / 文件名；盘符根这类取不到文件名的回退整条路径。</summary>
        public static string NameOfPath(string path)
        {
            var trimmed = (path ?? "").TrimEnd('\\', '/');
            try
            {
                var name = Path.GetFileName(trimmed);
                if (!string.IsNullOrEmpty(name)) return name;
            }
            catch { }
            return path ?? "";
        }

        /// <summary>列表副标题：路径；失效条目额外标注（不弹窗、不打断）。</summary>
        public static string SubtitleOf(AppEntry entry)
        {
            if (!IsFavEntry(entry)) return "";
            if (IsKind(entry, KindOpenGroup))
                return string.IsNullOrEmpty(entry.TargetPath) ? "空收藏夹" : entry.TargetPath;
            if (IsKind(entry, KindItem))
            {
                var path = entry.Path;
                return Exists(path) ? path : "路径不存在 · " + path;
            }
            if (IsKind(entry, KindNew))
                return "输入名称，再把文件或文件夹拖进配置窗";
            if (IsKind(entry, KindEditGroup))
                return "改名、增删条目、设置收藏窗的显示形式";
            return entry.TargetPath ?? "";
        }

        /// <summary>
        /// 收藏行的动作表。
        /// 条目行：路径行口径（不含任何「新窗口打开」）；
        /// 组行：改名 / 清理失效（P1 的「打开常驻窗」以后插在这张表里）。
        /// </summary>
        public static List<ActionItem> BuildActions(AppEntry entry, int groupDeadCount = 0)
        {
            var actions = new List<ActionItem>();
            if (IsKind(entry, KindItem))
            {
                actions.Add(new ActionItem("fav-reveal", "在资源管理器中显示", "F"));
                actions.Add(new ActionItem("fav-copy-path", "复制路径", "P"));
                // 目录条目：终端两项（标题/热键与路径行动作面板同款，2026-12-01）
                bool isDir = false;
                try { isDir = Directory.Exists(entry.Path); } catch { }
                if (isDir)
                {
                    actions.Add(new ActionItem("fav-cmd", "在 CMD 打开目录", "T"));
                    actions.Add(new ActionItem("fav-ps", "在 PowerShell 打开目录", "S"));
                }
                actions.Add(new ActionItem("fav-remove", "从收藏移除", "D"));
                return actions;
            }
            if (IsKind(entry, KindOpenGroup))
            {
                actions.Add(new ActionItem("fav-edit-group", "修改收藏夹…", "E"));
                if (groupDeadCount > 0)
                    actions.Add(new ActionItem("fav-cleanup-group", "清理 " + groupDeadCount + " 项失效路径", "C"));
            }
            return actions;
        }

        /// <summary>
        /// 「组名 + 空格 + 过滤词」一步到位：组名不许含空格，所以首个空格前必然是组名。
        /// 命中返回该组，否则 null（此时整段查询词照常参与过滤）。
        /// </summary>
        private static FavoriteGroup GroupBeforeSpace(Favorites favs, string text, out string rest)
        {
            rest = "";
            var space = text.IndexOf(' ');
            if (space <= 0) return null;
            var head = text.Substring(0, space).Trim();
            if (head.Length == 0) return null;
            var group = favs.Find(head);
            if (group == null) return null;
            rest = text.Substring(space + 1).Trim();
            return group;
        }

        private static bool MatchItem(FavoriteItem item, string text)
        {
            if (DisplayName(item).IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return (item.Path ?? "").IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static AppEntry OpenGroupRow(FavoriteGroup group, string filter = "", int itemHits = 0)
        {
            var subtitle = group.Items.Count + " 项" + (group.DeadCount > 0 ? " · " + group.DeadCount + " 项失效" : "");
            if (itemHits > 0) subtitle += " · 命中 " + itemHits + " 项";
            if (!string.IsNullOrEmpty(filter)) subtitle += " · 过滤「" + filter + "」";
            var row = Row("打开收藏夹「" + group.Name + "」", subtitle, group.Name, KindOpenGroup, group.Name, "Icon.Favorite");
            row.Args = filter ?? ""; // 进组时带进去的过滤词（`fav 素材 图标` 一步到位）
            return row;
        }

        private static AppEntry ItemRow(FavoriteGroup group, FavoriteItem item)
        {
            var path = item.Path;
            return new AppEntry
            {
                Name = DisplayName(item),
                Path = path,
                TargetPath = path,
                IconPath = path,          // 非空 = 按真实路径取图标（exe/lnk 出内嵌图标，目录出文件夹图标）
                IsCommand = true,
                CommandId = CommandId,
                CommandArg = KindItem,
                GroupName = group.Name
            };
        }

        private static AppEntry Row(string name, string targetPath, string launchPath, string kind, string groupName,
            string iconKey = "")
        {
            return new AppEntry
            {
                Name = name,
                Path = launchPath,
                TargetPath = targetPath,
                IsCommand = true,
                CommandId = CommandId,
                CommandArg = kind,
                GroupName = groupName,
                IconKey = iconKey
            };
        }

        private static string NormalizeView(string view)
        {
            return string.Equals(view, "grid", StringComparison.OrdinalIgnoreCase) ? "grid" : "list";
        }

        // ---- JSON 弱类型读取（JavaScriptSerializer 的嵌套数组是 ArrayList）----

        private static object Get(Dictionary<string, object> dict, string key)
        {
            if (dict == null) return null;
            object value;
            return dict.TryGetValue(key, out value) ? value : null;
        }

        private static IEnumerable<Dictionary<string, object>> AsDictList(object value)
        {
            var list = value as IEnumerable;
            if (list == null || value is string) yield break;
            foreach (var item in list)
            {
                var dict = item as Dictionary<string, object>;
                if (dict != null) yield return dict;
            }
        }
    }
}
