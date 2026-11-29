using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using RemoteFlow.Core.Models;

namespace RemoteFlow.App.Views;

/// <summary>
/// 分组图标：双色实心文件夹（后片深、前片浅、前片顶沿一道高光），分组自选的图标以白色符号印在前片上。
/// 只用一个颜色资源键（<see cref="BrushKey"/>，与工作台资源树的分组色一致），深浅两片由同一颜色叠加明暗得到，
/// 随主题切换自动跟随。默认文件夹与「未分组」不印符号。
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

    private readonly Path _back = new() { Data = BackGeometry };
    private readonly Path _front = new() { Data = FrontGeometry };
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
        new PropertyMetadata(GroupIconCatalog.DefaultCustomKey, (d, _) => ((GroupFolderIcon)d).UpdateSymbol()));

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
        _folder.Children.Add(new Path { Data = BackGeometry, Fill = BackShade });
        _folder.Children.Add(_front);
        _folder.Children.Add(new Path { Data = FrontGeometry, Fill = FrontSheen });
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
        var key = string.IsNullOrEmpty(BrushKey) ? "Brand.Default" : BrushKey;
        _back.SetResourceReference(Shape.FillProperty, key);
        _front.SetResourceReference(Shape.FillProperty, key);
    }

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
