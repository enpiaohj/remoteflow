using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace RemoteFlow.App.Services;

/// <summary>
/// 取 Windows 资源管理器同款原生外壳图标：
/// • 远端文件：按扩展名 / 文件夹 / 盘符用 <c>SHGFI_USEFILEATTRIBUTES</c> 或真实系统图标查询；
/// • 本地文件：盘符、特殊文件夹、可执行文件与快捷方式按真实路径取系统原生图标（桌面/下载/硬盘/EXE 自带图标），
///   常规文件按扩展名高速缓存，兼顾大目录流畅度与 100% 原生视觉一致。
/// </summary>
public static class ShellIconProvider
{
    private const uint ShgfiIcon = 0x100;
    private const uint ShgfiLargeIcon = 0x0;
    private const uint ShgfiSmallIcon = 0x1;
    private const uint ShgfiUseFileAttributes = 0x10;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeNormal = 0x80;

    private const uint SiidDriveFixed = 8;
    private const uint SiidDesktopPc = 94;
    private const uint ShgsiIcon = 0x100;
    private const uint ShgsiSmallIcon = 0x1;

    private const string DirectoryKey = "<dir>";
    private const string DriveKey = "<drive>";
    private const string NoExtensionKey = "<file>";

    private static readonly ConcurrentDictionary<string, BitmapSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static BitmapSource? Get(string name, bool isDirectory)
    {
        if (isDirectory && LooksLikeDriveEntry(name))
        {
            return GetDriveIcon();
        }

        var key = isDirectory ? DirectoryKey : CacheKey(name);
        return Cache.GetOrAdd(key, static (_, state) => LoadVirtual(state.Name, state.IsDirectory), (Name: name, IsDirectory: isDirectory));
    }

    public static BitmapSource? GetLocal(string fullPath, string name, bool isDirectory, bool isDrive)
    {
        if (isDrive)
        {
            return Cache.GetOrAdd("local-drive:" + fullPath, static (_, p) => LoadRealPath(p, small: false) ?? GetDriveIcon(), fullPath);
        }

        if (!isDirectory)
        {
            var ext = Path.GetExtension(name);
            // 可执行文件 / 快捷方式 / 图标文件各自拥有独立图标，按路径查询（上限保护防缓存无限增长）
            if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".ico", StringComparison.OrdinalIgnoreCase))
            {
                if (Cache.Count > 512)
                {
                    return LoadRealPath(fullPath, small: false) ?? Get(name, isDirectory: false);
                }

                return Cache.GetOrAdd("local-file:" + fullPath, static (_, p) => LoadRealPath(p, small: false), fullPath)
                    ?? Get(name, isDirectory: false);
            }

            return Get(name, isDirectory: false);
        }

        // 常见特殊系统目录（桌面/下载/文档/图片/音乐/视频）拥有系统定制彩色图标，按路径取一次并缓存
        if (IsKnownSpecialFolderPath(fullPath))
        {
            return Cache.GetOrAdd("local-dir:" + fullPath, static (_, p) => LoadRealPath(p, small: false), fullPath)
                ?? Get(name, isDirectory: true);
        }

        return Get(name, isDirectory: true);
    }

    /// <summary>快捷目录胶囊（此电脑 / 桌面 / 下载 / 文档 / 主目录）的系统原生图标。</summary>
    public static BitmapSource? GetQuickPlace(string kind, string? path)
    {
        return Cache.GetOrAdd($"quick:{kind}:{path}", static (_, state) =>
        {
            if (state.Kind == "computer")
            {
                return LoadStockIcon(SiidDesktopPc) ?? GetDriveIcon();
            }

            // 远端快捷目录路径是虚拟路径（如 /Users/foo/Desktop），映射到本地同类型系统特殊目录以呈现原汁原味的 Windows 图标
            var realProbe = ResolveQuickPlaceProbePath(state.Kind, state.Path);
            if (!string.IsNullOrWhiteSpace(realProbe) && Directory.Exists(realProbe))
            {
                var icon = LoadRealPath(realProbe, small: true);
                if (icon is not null)
                {
                    return icon;
                }
            }

            return LoadVirtual("folder", isDirectory: true);
        }, (Kind: kind, Path: path));
    }

    private static BitmapSource? GetDriveIcon()
    {
        return Cache.GetOrAdd(DriveKey, static _ =>
            LoadStockIcon(SiidDriveFixed)
            ?? LoadRealPath(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\", small: false)
            ?? LoadVirtual("folder", isDirectory: true));
    }

    private static bool LooksLikeDriveEntry(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var t = name.Trim().Trim('/');
        // Windows 虚拟盘符 "C:" / "D:" 或 SMB 共享 "C$" / "D$"
        return t.Length == 2 && char.IsLetter(t[0]) && t[1] is ':' or '$';
    }

    private static bool IsKnownSpecialFolderPath(string fullPath)
    {
        var trimmed = fullPath.TrimEnd('\\', '/');
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/');
        if (string.IsNullOrEmpty(home)) return false;
        return string.Equals(trimmed, home, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, Path.Combine(home, "Downloads"), StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, Environment.GetFolderPath(Environment.SpecialFolder.MyPictures).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, Environment.GetFolderPath(Environment.SpecialFolder.MyVideos).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, Environment.GetFolderPath(Environment.SpecialFolder.MyMusic).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveQuickPlaceProbePath(string kind, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
        {
            return path;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return kind switch
        {
            "desktop" => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "downloads" => string.IsNullOrWhiteSpace(home) ? null : Path.Combine(home, "Downloads"),
            "home" => home,
            _ => null,
        };
    }

    private static string CacheKey(string name)
    {
        var extension = Path.GetExtension(name);
        return string.IsNullOrEmpty(extension) ? NoExtensionKey : extension;
    }

    private static BitmapSource? LoadRealPath(string path, bool small)
    {
        var info = new ShFileInfo();
        var flags = ShgfiIcon | (small ? ShgfiSmallIcon : ShgfiLargeIcon);
        var result = SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<ShFileInfo>(), flags);
        return FromHIcon(result != IntPtr.Zero ? info.hIcon : IntPtr.Zero);
    }

    private static BitmapSource? LoadVirtual(string name, bool isDirectory)
    {
        // 目录与无扩展名文件用固定占位名，避免远端文件名里的特殊字符影响查询。
        var probe = isDirectory ? "folder" : Path.GetExtension(name) is { Length: > 0 } ext ? "file" + ext : "file";
        var info = new ShFileInfo();
        var result = SHGetFileInfo(
            probe,
            isDirectory ? FileAttributeDirectory : FileAttributeNormal,
            ref info,
            (uint)Marshal.SizeOf<ShFileInfo>(),
            ShgfiIcon | ShgfiLargeIcon | ShgfiUseFileAttributes);
        return FromHIcon(result != IntPtr.Zero ? info.hIcon : IntPtr.Zero);
    }

    private static BitmapSource? LoadStockIcon(uint stockId)
    {
        var sii = new ShStockIconInfo { cbSize = (uint)Marshal.SizeOf<ShStockIconInfo>() };
        if (SHGetStockIconInfo(stockId, ShgsiIcon | ShgsiSmallIcon, ref sii) != 0)
        {
            return null;
        }

        return FromHIcon(sii.hIcon);
    }

    private static BitmapSource? FromHIcon(IntPtr hIcon)
    {
        if (hIcon == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShStockIconInfo
    {
        public uint cbSize;
        public IntPtr hIcon;
        public int iSysImageIndex;
        public int iIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szPath;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(
        string pszPath, uint dwFileAttributes, ref ShFileInfo psfi, uint cbFileInfo, uint uFlags);

    [DllImport("shell32.dll")]
    private static extern int SHGetStockIconInfo(uint siid, uint uFlags, ref ShStockIconInfo psii);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
