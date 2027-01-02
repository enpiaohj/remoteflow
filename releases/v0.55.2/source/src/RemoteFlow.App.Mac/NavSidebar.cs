using AppKit;

namespace RemoteFlow.App.Mac;

/// <summary>
/// 主窗口第一列：纯图标导航栏（1:1 对齐 Windows 版左侧窄轨）：
/// <list type="bullet">
///   <item>直接融入整窗统一机身底色，右侧一条 1px 发丝线分隔，不再叠加独立侧栏模糊块；</item>
///   <item>顶部放业务导航（首页 / 我的连接 / 虚拟化 / 反向隧道 / 凭据），底部放工具导航（帮助 / 关于 / 设置）；</item>
///   <item>选中态采用 Windows Fluent 标志性左侧 3pt 品牌靛蓝竖条 + 柔和淡蓝圆角底 + 品牌色图标。</item>
/// </list>
/// </summary>
public sealed class NavSidebar : NSViewController
{
    public enum Item { Home, Connections, Vmware, Tunnels, Credentials, Settings, Help, About }

    private static readonly (Item Item, string Title, string Symbol)[] TopRows =
    {
        (Item.Home, "首页", "house"),
        (Item.Connections, "我的连接", "rectangle.stack"),
        (Item.Vmware, "虚拟化", "server.rack"),
        (Item.Tunnels, "反向隧道", "arrow.left.arrow.right.circle"),
        (Item.Credentials, "凭据", "key"),
    };

    private static readonly (Item Item, string Title, string Symbol)[] BottomRows =
    {
        (Item.Help, "帮助", "questionmark.circle"),
        (Item.About, "关于", "info.circle"),
        (Item.Settings, "设置", "gearshape"),
    };

    private readonly Dictionary<Item, NavSlot> _slots = new();
    private readonly NSView _brandTile;
    private readonly NSImageView _brandGlyph;
    private readonly NSView _rightHairline;
    private Item? _selected;

    public event EventHandler<Item>? Selected;

    public NavSidebar()
    {
        var root = new SidebarRootView(this)
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
            WantsLayer = true,
        };

        _brandTile = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };
        _brandTile.Layer!.CornerRadius = 8;
        _brandGlyph = new NSImageView
        {
            Image = NSImage.GetSystemSymbol("display", null),
            TranslatesAutoresizingMaskIntoConstraints = false,
            SymbolConfiguration = NSImageSymbolConfiguration.Create(13, NSFontWeight.Semibold),
        };
        _brandTile.AddSubview(_brandGlyph);
        _brandTile.ToolTip = "RemoteFlow " + AppVersion;
        root.AddSubview(_brandTile);

        var topStack = MakeStack();
        foreach (var (item, title, symbol) in TopRows)
        {
            var slot = new NavSlot(title, symbol, () => Select(item, fromUser: true));
            topStack.AddArrangedSubview(slot);
            _slots[item] = slot;
        }

        var bottomStack = MakeStack();
        foreach (var (item, title, symbol) in BottomRows)
        {
            var slot = new NavSlot(title, symbol, () => Select(item, fromUser: true));
            bottomStack.AddArrangedSubview(slot);
            _slots[item] = slot;
        }

        _rightHairline = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };

        root.AddSubview(topStack);
        root.AddSubview(bottomStack);
        root.AddSubview(_rightHairline);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _brandTile.CenterXAnchor.ConstraintEqualTo(root.CenterXAnchor),
            _brandTile.TopAnchor.ConstraintEqualTo(root.SafeAreaLayoutGuide.TopAnchor, 12),
            _brandTile.WidthAnchor.ConstraintEqualTo(30),
            _brandTile.HeightAnchor.ConstraintEqualTo(30),
            _brandGlyph.CenterXAnchor.ConstraintEqualTo(_brandTile.CenterXAnchor),
            _brandGlyph.CenterYAnchor.ConstraintEqualTo(_brandTile.CenterYAnchor),

            topStack.CenterXAnchor.ConstraintEqualTo(root.CenterXAnchor),
            topStack.TopAnchor.ConstraintEqualTo(_brandTile.BottomAnchor, 16),

            bottomStack.CenterXAnchor.ConstraintEqualTo(root.CenterXAnchor),
            bottomStack.BottomAnchor.ConstraintEqualTo(root.BottomAnchor, -14),

            _rightHairline.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor),
            _rightHairline.TopAnchor.ConstraintEqualTo(root.TopAnchor),
            _rightHairline.BottomAnchor.ConstraintEqualTo(root.BottomAnchor),
            _rightHairline.WidthAnchor.ConstraintEqualTo(1),
        });

        View = root;
        RefreshTheme();
    }

    private static string AppVersion =>
        "v" + (NSBundle.MainBundle.InfoDictionary?["CFBundleShortVersionString"]?.ToString() ?? "?");

    private static NSStackView MakeStack() => new()
    {
        Orientation = NSUserInterfaceLayoutOrientation.Vertical,
        Alignment = NSLayoutAttribute.CenterX,
        Spacing = 4,
        TranslatesAutoresizingMaskIntoConstraints = false,
    };

    public void Select(Item item, bool fromUser = false)
    {
        if (_selected == item && !fromUser) return;
        _selected = item;
        RefreshTheme();
        Selected?.Invoke(this, item);
    }

    public void RefreshTheme()
    {
        Palette.With(View, () =>
        {
            _brandTile.Layer!.BackgroundColor = Palette.BrandDefault(View).CGColor;
            _brandGlyph.ContentTintColor = Palette.TextOnAccent(View);
            _rightHairline.Layer!.BackgroundColor = Palette.StrokeSubtle(View).CGColor;
        });

        foreach (var (item, slot) in _slots)
        {
            slot.SetSelected(item == _selected);
        }
    }

    private sealed class SidebarRootView(NavSidebar owner) : NSView
    {
        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            owner.RefreshTheme();
        }
    }

    private sealed class NavSlot : NSView
    {
        private readonly NSView _indicator;
        private readonly NSImageView _icon;
        private readonly Action _onClick;
        private bool _selected;
        private bool _hovering;
        private NSTrackingArea? _tracking;

        public NavSlot(string tooltip, string symbol, Action onClick)
        {
            _onClick = onClick;
            TranslatesAutoresizingMaskIntoConstraints = false;
            WantsLayer = true;
            Layer!.CornerRadius = 7;
            ToolTip = tooltip;

            _indicator = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };
            _indicator.Layer!.CornerRadius = 1.5f;

            _icon = new NSImageView
            {
                Image = NSImage.GetSystemSymbol(symbol, null),
                SymbolConfiguration = NSImageSymbolConfiguration.Create(16.5f, NSFontWeight.Regular),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };

            AddSubview(_indicator);
            AddSubview(_icon);

            NSLayoutConstraint.ActivateConstraints(new[]
            {
                WidthAnchor.ConstraintEqualTo(40),
                HeightAnchor.ConstraintEqualTo(36),
                _indicator.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 1),
                _indicator.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
                _indicator.WidthAnchor.ConstraintEqualTo(3),
                _indicator.HeightAnchor.ConstraintEqualTo(18),
                _icon.CenterXAnchor.ConstraintEqualTo(CenterXAnchor),
                _icon.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            });

            Refresh();
        }

        public void SetSelected(bool selected)
        {
            _selected = selected;
            Refresh();
        }

        public override void UpdateTrackingAreas()
        {
            base.UpdateTrackingAreas();
            if (_tracking is not null) RemoveTrackingArea(_tracking);
            _tracking = new NSTrackingArea(
                Bounds,
                NSTrackingAreaOptions.MouseEnteredAndExited | NSTrackingAreaOptions.ActiveInKeyWindow,
                this,
                null);
            AddTrackingArea(_tracking);
        }

        public override void MouseEntered(NSEvent theEvent) { _hovering = true; Refresh(); }
        public override void MouseExited(NSEvent theEvent) { _hovering = false; Refresh(); }
        public override void MouseUp(NSEvent theEvent) => _onClick();

        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            Refresh();
        }

        private void Refresh() => Palette.With(this, () =>
        {
            _indicator.Hidden = !_selected;
            _indicator.Layer!.BackgroundColor = Palette.BrandDefault(this).CGColor;
            Layer!.BackgroundColor = _selected
                ? Palette.BgSelected(this).CGColor
                : _hovering ? Palette.BgHover(this).CGColor : NSColor.Clear.CGColor;
            _icon.ContentTintColor = _selected ? Palette.BrandDefault(this) : Palette.TextSecondary(this);
        });
    }
}
