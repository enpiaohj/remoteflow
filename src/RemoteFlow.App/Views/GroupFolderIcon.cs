using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using RemoteFlow.Core.Models;

namespace RemoteFlow.App.Views;

/// <summary>
/// 分组图标：双色实心文件夹（后片深、前片浅、前片顶沿一道高光），分组自选的图标以白色符号印在前片上。
/// 颜色由 <see cref="BrushKey"/>（分组色板的语义键）选定，再映射到一组专门调过的文件夹配色
/// （前片上浅下深的渐变 + 更深的后片，与设计原型一致）；色板之外的键退回「主题色 + 叠加明暗」。
/// 默认文件夹与「未分组」不印符号。
/// 「我的设备」不画文件夹，改用与「所有设备」同一套的全彩资源图标（ResourceIcon.MyDevices）。
/// 在 24×24 的画布上绘制，外层 Viewbox 缩放到任意尺寸。
/// </summary>
public sealed class GroupFolderIcon : Viewbox
{
    private static readonly Geometry BackGeometry = Freeze(Geometry.Parse(
        "M2,6.5 A2.5,2.5 0 0 1 4.5,4 H8.7 C9.3,4 9.9,4.25 10.3,4.7 L11.6,6 H19.5 A2.5,2.5 0 0 1 22,8.5 V9 H2 Z"));

    private static readonly Geometry FrontGeometry = Freeze(Geometry.Parse(
        "M2,9 H22 V17.5 A2.5,2.5 0 0 1 19.5,20 H4.5 A2.5,2.5 0 0 1 2,17.5 Z"));

    private static readonly Geometry HighlightGeometry = Freeze(Geometry.Parse("M2,9 H22 V10.2 H2 Z"));

    private static readonly Brush BackShade = Freeze(new SolidColorBrush(Color.FromArgb(0x3A, 0, 0, 0)));

    private static readonly Brush FrontSheen = Freeze(new LinearGradientBrush(
        Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 90));

    private static readonly Brush Highlight = Freeze(new SolidColorBrush(Color.FromArgb(0x59, 0xFF, 0xFF, 0xFF)));

    /// <summary>
    /// 分组色板 → 文件夹配色（前片顶色、前片底色、后片色），取自设计原型。
    /// 色板键与 ConnectionGroupNodeViewModel.FolderPalette 一致：品牌蓝 / 紫 / 绿 / 琥珀 / 灰。
    /// </summary>
    private static readonly Dictionary<string, (Color Top, Color Bottom, Color Back)> FolderColors = new(StringComparer.Ordinal)
    {
        ["Brand.Default"] = (Rgb(0x7A, 0xA7, 0xFF), Rgb(0x4C, 0x7D, 0xF0), Rgb(0x3D, 0x66, 0xD6)),
        ["Protocol.Vnc"] = (Rgb(0xA9, 0x8B, 0xFF), Rgb(0x7C, 0x5C, 0xE8), Rgb(0x66, 0x46, 0xCF)),
        ["Status.Success"] = (Rgb(0x5F, 0xD0, 0x8B), Rgb(0x2F, 0xA8, 0x64), Rgb(0x23, 0x8A, 0x50)),
        ["Status.Warning"] = (Rgb(0xFF, 0xC7, 0x5A), Rgb(0xF0, 0xA2, 0x1F), Rgb(0xD5, 0x8A, 0x12)),
        ["Status.Idle"] = (Rgb(0xAE, 0xB7, 0xC5), Rgb(0x85, 0x92, 0xA6), Rgb(0x6E, 0x7B, 0x90)),
    };

    /// <summary>
    /// 预置图标各有固定颜色：选了某个图标，文件夹就是这个颜色（「编辑分组」里看到的就是建好后的样子）。
    /// 普通文件夹（默认）与「未分组」不在表里，仍按 <see cref="BrushKey"/>（分组编号散列的色板色）。
    /// 相邻图标错开颜色，避免选择器里一片同色。
    /// </summary>
    private static readonly Dictionary<string, string> IconColorKeys = new(StringComparer.Ordinal)
    {
        [GroupIconCatalog.CompanyKey] = "Status.Warning",
        [GroupIconCatalog.DataCenterKey] = "Protocol.Vnc",
        [GroupIconCatalog.ServerRackKey] = "Status.Success",
        [GroupIconCatalog.CloudKey] = "Brand.Default",
        [GroupIconCatalog.NetworkKey] = "Protocol.Vnc",
        [GroupIconCatalog.DatabaseKey] = "Status.Warning",
        [GroupIconCatalog.WebKey] = "Status.Success",
        [GroupIconCatalog.SecurityKey] = "Status.Warning",
        [GroupIconCatalog.DevelopmentKey] = "Brand.Default",
        [GroupIconCatalog.LabKey] = "Protocol.Vnc",
        [GroupIconCatalog.ArchiveKey] = "Status.Idle",
    };

    private readonly Path _back = new() { Data = BackGeometry };
    private readonly Path _backShade = new() { Data = BackGeometry, Fill = BackShade };
    private readonly Path _front = new() { Data = FrontGeometry };
    private readonly Path _frontSheen = new() { Data = FrontGeometry, Fill = FrontSheen };
    private readonly Canvas _folder = new() { Width = 24, Height = 24 };
    private readonly Image _deviceImage = new() { Width = 24, Height = 24 };

    private readonly Path _symbol = new()
    {
        Width = 9,
        Height = 9,
        Stretch = Stretch.Uniform,
        Fill = Brushes.White,
        Visibility = Visibility.Collapsed,
    };

    public static readonly DependencyProperty IconKeyProperty = DependencyProperty.Register(
        nameof(IconKey), typeof(string), typeof(GroupFolderIcon),
        new PropertyMetadata(GroupIconCatalog.DefaultCustomKey, (d, _) =>
        {
            var icon = (GroupFolderIcon)d;
            icon.UpdateSymbol();
            icon.UpdateBrush();
        }));

    public static readonly DependencyProperty BrushKeyProperty = DependencyProperty.Register(
        nameof(BrushKey), typeof(string), typeof(GroupFolderIcon),
        new PropertyMetadata("Brand.Default", (d, _) => ((GroupFolderIcon)d).UpdateBrush()));

    public GroupFolderIcon()
    {
        // 不在这里设 Width / Height：模板（DataTemplate）里写的尺寸优先级低于构造函数设的本地值，会被它压住。
        // 尺寸由使用处指定；没指定时随父级布局（Viewbox 等比缩放）。
        Stretch = Stretch.Uniform;
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;

        Canvas.SetLeft(_symbol, 7.5);
        Canvas.SetTop(_symbol, 10.4);
        _folder.Children.Add(_back);
        _folder.Children.Add(_backShade);
        _folder.Children.Add(_front);
        _folder.Children.Add(_frontSheen);
        _folder.Children.Add(new Path { Data = HighlightGeometry, Fill = Highlight });
        _folder.Children.Add(_symbol);
        RenderOptions.SetBitmapScalingMode(_deviceImage, BitmapScalingMode.HighQuality);
        Child = _folder;

        UpdateBrush();
        UpdateSymbol();
    }

    /// <summary>分组图标资源键（GroupIcon.*）。默认文件夹、「未分组」不印符号。</summary>
    public string IconKey
    {
        get => (string)GetValue(IconKeyProperty);
        set => SetValue(IconKeyProperty, value);
    }

    /// <summary>文件夹颜色的资源键（如 Brand.Default、Status.Success），与资源树分组色一致。</summary>
    public string BrushKey
    {
        get => (string)GetValue(BrushKeyProperty);
        set => SetValue(BrushKeyProperty, value);
    }

    private void UpdateBrush()
    {
        var key = IconKey is { } icon && IconColorKeys.TryGetValue(icon, out var iconColor)
            ? iconColor
            : string.IsNullOrEmpty(BrushKey) ? "Brand.Default" : BrushKey;
        if (FolderColors.TryGetValue(key, out var colors))
        {
            // 设计配色：渐变本身已有明暗，不再叠加阴影 / 光泽层。
            _back.Fill = Freeze(new SolidColorBrush(colors.Back));
            _front.Fill = Freeze(new LinearGradientBrush(colors.Top, colors.Bottom, 90));
            _backShade.Visibility = Visibility.Collapsed;
            _frontSheen.Visibility = Visibility.Collapsed;
            return;
        }

        // 色板之外的颜色：用主题色，深浅两片靠叠加明暗区分。
        _back.SetResourceReference(Shape.FillProperty, key);
        _front.SetResourceReference(Shape.FillProperty, key);
        _backShade.Visibility = Visibility.Visible;
        _frontSheen.Visibility = Visibility.Visible;
    }

    private static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);

    private void UpdateSymbol()
    {
        var key = IconKey;
        if (key == GroupIconCatalog.MyDevicesKey && TryFindResource(MyDevicesImageKey) is ImageSource image)
        {
            _deviceImage.Source = image;
            Child = _deviceImage;
            return;
        }

        Child = _folder;
        var plain = string.IsNullOrEmpty(key)
                    || key == GroupIconCatalog.DefaultCustomKey
                    || key == GroupIconCatalog.UngroupedKey;
        if (!plain && TryFindResource(key) is Geometry geometry)
        {
            _symbol.Data = geometry;
            _symbol.Visibility = Visibility.Visible;
        }
        else
        {
            _symbol.ClearValue(Path.DataProperty);
            _symbol.Visibility = Visibility.Collapsed;
        }
    }

    protected override void OnVisualParentChanged(DependencyObject oldParent)
    {
        base.OnVisualParentChanged(oldParent);
        // 资源在进入可视树后才能解析（TryFindResource 依赖父级资源链）。
        UpdateSymbol();
    }

    private const string MyDevicesImageKey = "ResourceIcon.MyDevices";

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
