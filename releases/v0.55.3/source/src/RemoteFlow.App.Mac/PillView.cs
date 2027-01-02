using AppKit;

namespace RemoteFlow.App.Mac;

/// <summary>
/// 列表行里的彩色胶囊标签，对齐 Windows 版的协议徽章 / 标签 chip / 在线状态药丸——
/// 三处长得一样：淡色圆角底 + 同色前景（可选一个前导小图标或圆点）+ 文字。
///
/// 和 <see cref="ProtocolStyle.Badge"/> 的区别：那个是一次性构造好就不再变的（详情卡用），
/// 这个可以反复 <see cref="Apply"/> 换内容，才能配合 NSTableView 的 cell 复用。
/// </summary>
internal sealed class PillView : NSView
{
    private readonly NSImageView _icon;
    private readonly NSView _dot;
    private readonly NSTextField _label;
    private readonly NSLayoutConstraint _labelLeadingToIcon;
    private readonly NSLayoutConstraint _labelLeadingToDot;
    private readonly NSLayoutConstraint _labelLeadingToEdge;
    private readonly NSLayoutConstraint _iconWidth;
    private readonly NSLayoutConstraint _iconHeight;
    private Action? _reapply;

    // nfloat 不能做默认参数值（CS1750），用重载代替。
    public PillView() : this(10f)
    {
    }

    public PillView(nfloat fontSize)
    {
        TranslatesAutoresizingMaskIntoConstraints = false;
        WantsLayer = true;
        Layer!.CornerRadius = 6;

        _icon = new NSImageView
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
            ImageScaling = NSImageScale.ProportionallyUpOrDown,
            SymbolConfiguration = NSImageSymbolConfiguration.Create(fontSize, NSFontWeight.Medium),
            Hidden = true,
        };
        _dot = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true, Hidden = true };
        _dot.Layer!.CornerRadius = 3.5f;
        _label = new NSTextField
        {
            Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
            Font = NSFont.SystemFontOfSize(fontSize, NSFontWeight.Semibold),
            LineBreakMode = NSLineBreakMode.TruncatingTail,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        AddSubview(_icon);
        AddSubview(_dot);
        AddSubview(_label);

        _labelLeadingToIcon = _label.LeadingAnchor.ConstraintEqualTo(_icon.TrailingAnchor, 4);
        _labelLeadingToDot = _label.LeadingAnchor.ConstraintEqualTo(_dot.TrailingAnchor, 5);
        _labelLeadingToEdge = _label.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 7);
        _iconWidth = _icon.WidthAnchor.ConstraintEqualTo(fontSize + 2);
        _iconHeight = _icon.HeightAnchor.ConstraintEqualTo(fontSize + 2);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _icon.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 5),
            _icon.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            _iconWidth,
            _iconHeight,

            _dot.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 6),
            _dot.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            _dot.WidthAnchor.ConstraintEqualTo(7),
            _dot.HeightAnchor.ConstraintEqualTo(7),

            _label.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -7),
            _label.TopAnchor.ConstraintEqualTo(TopAnchor, 2.5f),
            _label.BottomAnchor.ConstraintEqualTo(BottomAnchor, -2.5f),
        });
        _labelLeadingToEdge.Active = true;
    }

    public override void ViewDidChangeEffectiveAppearance()
    {
        base.ViewDidChangeEffectiveAppearance();
        _reapply?.Invoke();
    }

    /// <summary>Windows 原版协议徽章（ProtocolBadge.Template）：淡协议色底 + 1px 细描边 + 原版彩色协议图标 + 协议缩写。</summary>
    public void ApplyProtocol(string text, Func<NSView, NSColor> tintProvider, NSImage? colorIcon, NSImage? fallbackSymbol)
    {
        _reapply = () => ApplyProtocolCore(text, tintProvider, colorIcon, fallbackSymbol);
        ApplyProtocolCore(text, tintProvider, colorIcon, fallbackSymbol);
    }

    public void ApplyProtocol(string text, NSColor tint, NSImage? colorIcon, NSImage? fallbackSymbol)
        => ApplyProtocol(text, _ => tint, colorIcon, fallbackSymbol);

    private void ApplyProtocolCore(string text, Func<NSView, NSColor> tintProvider, NSImage? colorIcon, NSImage? fallbackSymbol)
    {
        Layer!.CornerRadius = 6;
        Layer.BorderWidth = 1;
        NSColor tint = NSColor.Label;
        Palette.With(this, () =>
        {
            tint = tintProvider(this);
            Layer.BackgroundColor = tint.ColorWithAlphaComponent(0.11f).CGColor;
            Layer.BorderColor = Palette.StrokeSubtle(this).CGColor;
        });

        _label.StringValue = text;
        _label.TextColor = tint;
        _label.Font = NSFont.SystemFontOfSize(10.5f, NSFontWeight.Semibold);

        if (colorIcon is not null)
        {
            _icon.Image = colorIcon;
            _icon.ContentTintColor = null;
            _iconWidth.Constant = 15;
            _iconHeight.Constant = 15;
        }
        else
        {
            _icon.Image = fallbackSymbol;
            _icon.ContentTintColor = tint;
            _iconWidth.Constant = 12;
            _iconHeight.Constant = 12;
        }

        _icon.Hidden = _icon.Image is null;
        _dot.Hidden = true;
        SetLeading(_icon.Hidden ? 0 : 1);
    }

    /// <summary>Windows 原版标签胶囊（ConnectionsPage.xaml）：中性浅灰底（Bg.Subtle）+ 彩色标签图标 + 中性次级文字。</summary>
    public void ApplyTag(string text, NSColor iconColor, NSImage? icon)
    {
        _reapply = () => ApplyTagCore(text, iconColor, icon);
        ApplyTagCore(text, iconColor, icon);
    }

    private void ApplyTagCore(string text, NSColor iconColor, NSImage? icon)
    {
        Layer!.CornerRadius = 5;
        Layer.BorderWidth = 0;
        Palette.With(this, () =>
        {
            Layer.BackgroundColor = Palette.BgSubtle(this).CGColor;
            _label.TextColor = Palette.TextSecondary(this);
        });

        _label.StringValue = text;
        _label.Font = NSFont.SystemFontOfSize(11f, NSFontWeight.Regular);

        _icon.Hidden = icon is null;
        _icon.Image = icon;
        _icon.ContentTintColor = iconColor;
        _iconWidth.Constant = 11;
        _iconHeight.Constant = 11;
        _dot.Hidden = true;
        SetLeading(icon is not null ? 1 : 0);
    }

    /// <summary>Windows 原版连接状态指示（ConnectionStatus.Template）：
    /// 仅会话状态（已连接/连接中/异常）带淡色胶囊底；在线/离线仅显示圆点+文字，清爽易扫读。</summary>
    public void ApplyStatus(string text, Func<NSView, NSColor> colorProvider, bool emphasized)
    {
        _reapply = () => ApplyStatusCore(text, colorProvider, emphasized);
        ApplyStatusCore(text, colorProvider, emphasized);
    }

    public void ApplyStatus(string text, NSColor color, bool emphasized)
        => ApplyStatus(text, _ => color, emphasized);

    private void ApplyStatusCore(string text, Func<NSView, NSColor> colorProvider, bool emphasized)
    {
        Layer!.CornerRadius = 10;
        Layer.BorderWidth = 0;
        NSColor color = NSColor.SecondaryLabel;
        Palette.With(this, () =>
        {
            color = colorProvider(this);
            Layer.BackgroundColor = emphasized
                ? color.ColorWithAlphaComponent(0.11f).CGColor
                : NSColor.Clear.CGColor;
            _dot.Layer!.BackgroundColor = color.CGColor;
        });

        _label.StringValue = text;
        _label.TextColor = color;
        _label.Font = NSFont.SystemFontOfSize(10.5f, NSFontWeight.Semibold);

        _icon.Hidden = true;
        _dot.Hidden = false;
        SetLeading(2);
    }

    /// <summary>通用胶囊（向后兼容）。</summary>
    public void Apply(string text, NSColor tint, NSImage? icon = null, bool showDot = false)
    {
        Layer!.CornerRadius = 5;
        Layer.BorderWidth = 0;
        _label.StringValue = text;
        _label.TextColor = tint;
        Layer!.BackgroundColor = tint.ColorWithAlphaComponent(0.14f).CGColor;

        _icon.Hidden = icon is null;
        _icon.Image = icon;
        _icon.ContentTintColor = tint;
        _iconWidth.Constant = 12;
        _iconHeight.Constant = 12;
        _dot.Hidden = !showDot;
        _dot.Layer!.BackgroundColor = tint.CGColor;
        SetLeading(icon is not null ? 1 : showDot ? 2 : 0);
    }

    private void SetLeading(int mode)
    {
        _labelLeadingToIcon.Active = mode == 1;
        _labelLeadingToDot.Active = mode == 2;
        _labelLeadingToEdge.Active = mode == 0;
    }
}
