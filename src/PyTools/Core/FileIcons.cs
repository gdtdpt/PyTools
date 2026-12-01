using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace PyTools.Core
{
    /// <summary>
    /// 剪贴板 / 快速搜索条目的 shell 小图标。
    ///
    /// 两种取法，按场景分开：
    /// ① 按扩展名（<see cref="ForPath"/>）：全部走 SHGFI_USEFILEATTRIBUTES，文件已删除也照样出图标；
    /// ② 按真实路径（<see cref="ForFile"/>）：exe/lnk 这类「图标长在文件自己身上」的类型必须读文件本身，
    ///    用扩展名只能拿到通用图标（2026-11-30 用户反馈「可执行文件没读到它的图标」）。
    /// 只在内存里缓存，同一扩展名 / 同一文件一次会话内零成本。
    /// </summary>
    public static class FileIcons
    {
        private const uint SHGFI_ICON = 0x000000100;
        private const uint SHGFI_SMALLICON = 0x000000001;
        private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
        private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;

        /// <summary>图标长在文件自身、必须按路径取的类型（同一扩展名不同文件图标不同）。</summary>
        private static readonly string[] OwnIconExtensions =
            { ".exe", ".lnk", ".ico", ".scr", ".cpl", ".msi", ".pif", ".url" };

        private static readonly Dictionary<string, BitmapSource> Cache =
            new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);

        private static BitmapSource _fallback;
        private static bool _fallbackTried;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            public string szTypeName;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes,
            ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        /// <summary>按路径扩展名取小图标；取不到时退回通用文件图标，再取不到返回 null。</summary>
        public static BitmapSource ForPath(string path)
        {
            var extension = ExtensionOf(path);

            lock (Cache)
            {
                BitmapSource cached;
                if (Cache.TryGetValue(extension, out cached)) return cached;
                var icon = Load(extension);
                Cache[extension] = icon;
                return icon;
            }
        }

        /// <summary>
        /// 取某个真实文件的图标：exe/lnk 等按文件自身路径读（能出内嵌图标），
        /// 其余类型仍按扩展名（结果与读文件一致，还能共享缓存）。文件已不存在时退扩展名图标。
        /// </summary>
        public static BitmapSource ForFile(string path)
        {
            var extension = ExtensionOf(path);
            var perFile = OwnIcon(extension) && Exists(path);
            if (!perFile) return ForPath(path);

            lock (Cache)
            {
                BitmapSource cached;
                if (Cache.TryGetValue(path, out cached)) return cached;
                var icon = FromShell(path, 0, false, true) ?? Load(extension);
                Cache[path] = icon;
                return icon;
            }
        }

        /// <summary>同 <see cref="ForFile"/>，但取 32×32 大图标：主搜索列表按 28 DIP 展示，16×16 放大发虚。</summary>
        public static BitmapSource ForFileLarge(string path)
        {
            var extension = ExtensionOf(path);
            if (!OwnIcon(extension) || !Exists(path)) return Large(extension);

            lock (Cache)
            {
                var key = "L|" + path;
                BitmapSource cached;
                if (Cache.TryGetValue(key, out cached)) return cached;
                var icon = FromShell(path, 0, false, false) ?? Large(extension);
                Cache[key] = icon;
                return icon;
            }
        }

        /// <summary>按扩展名取 32×32 图标（缓存键与 16×16 分开）。</summary>
        private static BitmapSource Large(string extension)
        {
            lock (Cache)
            {
                var key = "L|" + (extension ?? "").ToLowerInvariant();
                BitmapSource cached;
                if (Cache.TryGetValue(key, out cached)) return cached;
                var probe = "file" + (string.IsNullOrEmpty(extension) ? "" : extension);
                var icon = FromShell(probe, FILE_ATTRIBUTE_NORMAL, true, false)
                           ?? FromShell("file", FILE_ATTRIBUTE_NORMAL, true, false);
                Cache[key] = icon;
                return icon;
            }
        }

        /// <summary>文件夹图标（整个会话缓存一份）。目录没有扩展名，走 ForPath 会落到通用文件图标。</summary>
        public static BitmapSource Folder()
        {
            const string key = "<directory>";
            lock (Cache)
            {
                BitmapSource cached;
                if (Cache.TryGetValue(key, out cached)) return cached;
                // 大图标（32×32）：列表按 24/28 DIP 展示，16×16 放大后发虚。
                // 必须带 USEFILEATTRIBUTES：探针名是假的「directory」，走真实路径解析会查不到文件
                var icon = FromShell("directory", FILE_ATTRIBUTE_DIRECTORY, true, false);
                Cache[key] = icon;
                return icon;
            }
        }

        private static string ExtensionOf(string path)
        {
            try { return Path.GetExtension(path ?? "") ?? ""; }
            catch { return ""; }
        }

        private static bool OwnIcon(string extension)
        {
            foreach (var candidate in OwnIconExtensions)
                if (string.Equals(extension, candidate, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool Exists(string path)
        {
            try { return !string.IsNullOrEmpty(path) && File.Exists(path); }
            catch { return false; }
        }

        private static BitmapSource Load(string extension)
        {
            var probe = "file" + (string.IsNullOrEmpty(extension) ? "" : extension);
            var icon = FromShell(probe, FILE_ATTRIBUTE_NORMAL, true, true);
            if (icon != null) return icon;

            if (!_fallbackTried)
            {
                _fallbackTried = true;
                _fallback = FromShell("file", FILE_ATTRIBUTE_NORMAL, true, true);
            }
            return _fallback;
        }

        private static BitmapSource FromShell(string probeName, uint attributes, bool useFileAttributes, bool small)
        {
            var info = new SHFILEINFO();
            var flags = SHGFI_ICON | (small ? SHGFI_SMALLICON : 0) | (useFileAttributes ? SHGFI_USEFILEATTRIBUTES : 0);
            var result = SHGetFileInfo(probeName, attributes, ref info,
                (uint)Marshal.SizeOf(typeof(SHFILEINFO)), flags);

            if (result == IntPtr.Zero || info.hIcon == IntPtr.Zero) return null;
            try
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            catch
            {
                return null;
            }
            finally
            {
                DestroyIcon(info.hIcon);
            }
        }
    }
}
