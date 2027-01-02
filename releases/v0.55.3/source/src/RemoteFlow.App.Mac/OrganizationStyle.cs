using AppKit;
using RemoteFlow.Core.Models;

namespace RemoteFlow.App.Mac;

/// <summary>
/// 分组 / 标签语义图标键到 SF Symbols 的映射。与 Windows 的 OrganizationIcons.xaml 共用同一套键，
/// 共享层只存键，平台各自选择最贴近的原生符号。
/// </summary>
internal static class OrganizationStyle
{
    private static readonly IReadOnlyDictionary<string, string> GroupSymbols = new Dictionary<string, string>
    {
        ["GroupIcon.MyDevices"] = "laptopcomputer.and.iphone",
        ["GroupIcon.Ungrouped"] = "tray",
        ["GroupIcon.Folder"] = "folder.fill",
        ["GroupIcon.Company"] = "building.2.fill",
        ["GroupIcon.DataCenter"] = "server.rack",
        ["GroupIcon.ServerRack"] = "externaldrive.fill",
        ["GroupIcon.Cloud"] = "cloud.fill",
        ["GroupIcon.Network"] = "network",
        ["GroupIcon.Database"] = "cylinder.split.1x2.fill",
        ["GroupIcon.Web"] = "globe",
        ["GroupIcon.Security"] = "lock.shield.fill",
        ["GroupIcon.Development"] = "chevron.left.forwardslash.chevron.right",
        ["GroupIcon.Lab"] = "flask.fill",
        ["GroupIcon.Archive"] = "archivebox.fill",
    };

    private static readonly IReadOnlyDictionary<string, string> TagSymbols = new Dictionary<string, string>
    {
        ["TagIcon.Tag"] = "tag.fill",
        ["TagIcon.Production"] = "bolt.fill",
        ["TagIcon.Test"] = "testtube.2",
        ["TagIcon.Important"] = "star.fill",
        ["TagIcon.Security"] = "shield.fill",
        ["TagIcon.Location"] = "mappin.and.ellipse",
        ["TagIcon.Project"] = "briefcase.fill",
        ["TagIcon.Team"] = "person.2.fill",
        ["TagIcon.Network"] = "point.3.connected.trianglepath.dotted",
        ["TagIcon.Maintenance"] = "wrench.and.screwdriver.fill",
    };

    public static NSImage? GroupSymbol(string? key)
        => Symbol(GroupSymbols.TryGetValue(key ?? string.Empty, out var name) ? name : "folder.fill", "folder");

    public static NSImage? TagSymbol(string? key)
        => Symbol(TagSymbols.TryGetValue(TagIconCatalog.Normalize(key), out var name) ? name : "tag.fill", "tag");

    /// <summary>分组图标着色：与 Windows FolderBrushKey 同语义。</summary>
    public static NSColor GroupTint(string brushKey) => brushKey switch
    {
        "Brand.Default" => NSColor.FromSrgb(0x4C / 255f, 0x7D / 255f, 0xF0 / 255f, 1f),
        "Protocol.Vnc" => NSColor.FromSrgb(0x7C / 255f, 0x5C / 255f, 0xE8 / 255f, 1f),
        "Status.Success" => NSColor.FromSrgb(0x2F / 255f, 0xA8 / 255f, 0x64 / 255f, 1f),
        "Status.Warning" => NSColor.FromSrgb(0xF0 / 255f, 0xA2 / 255f, 0x1F / 255f, 1f),
        _ => NSColor.FromSrgb(0x85 / 255f, 0x92 / 255f, 0xA6 / 255f, 1f),
    };

    private static readonly Dictionary<string, NSImage> FolderIconCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Windows 原版双色立体分组文件夹图标（对齐 <c>GroupFolderIcon.cs</c>）：
    /// 「我的设备」直接使用全彩 <c>ResourceIcon.MyDevices</c>；其余按色板绘制双片渐变文件夹。
    /// </summary>
    public static NSImage GroupFolderImage(string? iconKey, string brushKey)
    {
        if (iconKey == GroupIconCatalog.MyDevicesKey
            && DeviceIconCatalog.Get("ResourceIcon.MyDevices") is { } myDev)
        {
            return myDev;
        }

        var colorKey = iconKey switch
        {
            GroupIconCatalog.CompanyKey or GroupIconCatalog.DatabaseKey or GroupIconCatalog.SecurityKey => "Status.Warning",
            GroupIconCatalog.DataCenterKey or GroupIconCatalog.NetworkKey or GroupIconCatalog.LabKey => "Protocol.Vnc",
            GroupIconCatalog.ServerRackKey or GroupIconCatalog.WebKey => "Status.Success",
            GroupIconCatalog.CloudKey or GroupIconCatalog.DevelopmentKey => "Brand.Default",
            GroupIconCatalog.ArchiveKey => "Status.Idle",
            _ => string.IsNullOrEmpty(brushKey) ? "Brand.Default" : brushKey,
        };

        if (FolderIconCache.TryGetValue(colorKey, out var cached))
        {
            return cached;
        }

        var (topHex, botHex, backHex) = colorKey switch
        {
            "Brand.Default" => (0x7AA7FF, 0x4C7DF0, 0x3D66D6),
            "Protocol.Vnc" => (0xA98BFF, 0x7C5CE8, 0x6646CF),
            "Status.Success" => (0x5FD08B, 0x2FA864, 0x238A50),
            "Status.Warning" => (0xFFC75A, 0xF0A21F, 0xD58A12),
            _ => (0xAEB7C5, 0x8592A6, 0x6E7B90),
        };

        static NSColor Rgb(int h, float a = 1f) => NSColor.FromSrgb(
            ((h >> 16) & 0xFF) / 255f, ((h >> 8) & 0xFF) / 255f, (h & 0xFF) / 255f, a);

        var img = NSImage.ImageWithSize(new CoreGraphics.CGSize(20, 20), flipped: false, rect =>
        {
            // 后片（含左上标签耳）
            var back = new NSBezierPath();
            back.MoveTo(new CoreGraphics.CGPoint(1.5f, 14.5f));
            back.LineTo(new CoreGraphics.CGPoint(1.5f, 16.0f));
            back.CurveTo(new CoreGraphics.CGPoint(3.5f, 17.5f), new CoreGraphics.CGPoint(1.5f, 17.0f), new CoreGraphics.CGPoint(2.4f, 17.5f));
            back.LineTo(new CoreGraphics.CGPoint(7.6f, 17.5f));
            back.LineTo(new CoreGraphics.CGPoint(9.6f, 15.6f));
            back.LineTo(new CoreGraphics.CGPoint(16.8f, 15.6f));
            back.CurveTo(new CoreGraphics.CGPoint(18.5f, 13.9f), new CoreGraphics.CGPoint(17.8f, 15.6f), new CoreGraphics.CGPoint(18.5f, 14.9f));
            back.LineTo(new CoreGraphics.CGPoint(18.5f, 11.5f));
            back.LineTo(new CoreGraphics.CGPoint(1.5f, 11.5f));
            back.ClosePath();
            Rgb(backHex).SetFill();
            back.Fill();

            // 前片（渐变主体）
            var frontRect = new CoreGraphics.CGRect(1.5f, 2.5f, 17.0f, 10.6f);
            var front = NSBezierPath.FromRoundedRect(frontRect, 2.2f, 2.2f);
            using (var grad = new NSGradient(Rgb(botHex), Rgb(topHex)))
            {
                grad.DrawInBezierPath(front, 90f);
            }

            // 顶沿高光线
            Rgb(0xFFFFFF, 0.36f).SetFill();
            NSBezierPath.FillRect(new CoreGraphics.CGRect(2.2f, 12.1f, 15.6f, 0.9f));
            return true;
        });
        img.Template = false;
        FolderIconCache[colorKey] = img;
        return img;
    }

    public static NSColor? ColorFromHex(string? hex)
    {
        var s = (hex ?? string.Empty).TrimStart('#');
        if (s.Length != 6 || !int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var v))
        {
            return null;
        }

        return NSColor.FromRgb(((v >> 16) & 0xFF) / 255f, ((v >> 8) & 0xFF) / 255f, (v & 0xFF) / 255f);
    }

    /// <summary>构造「图标 + 名称」弹出菜单，用于 AppKit 分组 / 标签编辑器。</summary>
    public static NSPopUpButton IconPopup(
        IReadOnlyList<OrganizationIconInfo> options,
        string selectedKey,
        Func<string, NSImage?> symbol)
    {
        var popup = new NSPopUpButton(new CoreGraphics.CGRect(0, 0, 220, 26), pullsDown: false);
        foreach (var option in options)
        {
            popup.AddItem(option.Name);
            if (popup.LastItem is { } item)
            {
                item.Image = symbol(option.Key);
            }
        }

        var index = options.ToList().FindIndex(o => o.Key == selectedKey);
        popup.SelectItem(index < 0 ? 0 : index);
        return popup;
    }

    private static NSImage? Symbol(string name, string fallback)
        => NSImage.GetSystemSymbol(name, null) ?? NSImage.GetSystemSymbol(fallback, null);
}
