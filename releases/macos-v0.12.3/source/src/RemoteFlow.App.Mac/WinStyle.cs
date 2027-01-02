using AppKit;
using CoreGraphics;

namespace RemoteFlow.App.Mac;

/// <summary>
/// 对齐 Windows 版 <c>Controls.Base.xaml</c> 的现代圆角卡片、品牌主按钮、描边次按钮与页面标题栏组件，
/// 自动响应深浅色与窗口材质切换。
/// </summary>
internal static class WinStyle
{
    public enum ButtonKind { Primary, Secondary, Danger, Subtle }

    /// <summary>现代圆角卡片容器（10pt 圆角 + Bg.Layer 表面 + 1px Stroke.Subtle 描边）。</summary>
    public sealed class Card : NSView
    {
        public Card()
        {
            TranslatesAutoresizingMaskIntoConstraints = false;
            WantsLayer = true;
            Layer!.CornerRadius = 10;
            Layer.BorderWidth = 1;
            Refresh();
        }

        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            Refresh();
        }

        public void Refresh() => Palette.With(this, () =>
        {
            Layer!.BackgroundColor = Palette.BgLayer(this).CGColor;
            Layer.BorderColor = Palette.StrokeSubtle(this).CGColor;
        });
    }

    /// <summary>Windows Fluent 风格按钮（Primary 靛蓝实心 / Secondary 精致描边 / Danger 警示 / Subtle 透明）。</summary>
    public sealed class Button : NSView
    {
        private readonly ButtonKind _kind;
        private readonly Action _onClick;
        private readonly NSTextField _label;
        private readonly NSImageView? _icon;
        private readonly NSColor? _iconTintOverride;
        private bool _hovering;
        private bool _enabled = true;
        private NSTrackingArea? _tracking;

        public string Title
        {
            get => _label.StringValue;
            set => _label.StringValue = value;
        }

        public bool Enabled
        {
            get => _enabled;
            set
            {
                _enabled = value;
                AlphaValue = value ? 1f : 0.45f;
            }
        }

        public Button(string title, Action onClick, ButtonKind kind = ButtonKind.Secondary, string? sfSymbol = null,
            bool compact = false, bool centered = false, NSColor? iconTint = null)
        {
            _kind = kind;
            _onClick = onClick;
            _iconTintOverride = iconTint;
            TranslatesAutoresizingMaskIntoConstraints = false;
            WantsLayer = true;
            Layer!.CornerRadius = 6;
            Layer.BorderWidth = kind == ButtonKind.Secondary ? 1 : 0;

            var row = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
                Alignment = NSLayoutAttribute.CenterY,
                Spacing = compact ? 5 : 6,
                EdgeInsets = compact ? new NSEdgeInsets(4, 9, 4, 9) : new NSEdgeInsets(6, 12, 6, 12),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            row.SetHuggingPriority(999, NSLayoutConstraintOrientation.Horizontal);

            if (!string.IsNullOrEmpty(sfSymbol))
            {
                _icon = new NSImageView
                {
                    Image = NSImage.GetSystemSymbol(sfSymbol, null),
                    SymbolConfiguration = NSImageSymbolConfiguration.Create(compact ? 11.5f : 12.5f, NSFontWeight.Medium),
                    TranslatesAutoresizingMaskIntoConstraints = false,
                };
                _icon.SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
                _icon.SetContentCompressionResistancePriority(999, NSLayoutConstraintOrientation.Horizontal);
                row.AddArrangedSubview(_icon);
            }

            _label = new NSTextField
            {
                StringValue = title,
                Bordered = false,
                Editable = false,
                Selectable = false,
                DrawsBackground = false,
                MaximumNumberOfLines = 1,
                LineBreakMode = NSLineBreakMode.Clipping,
                Font = NSFont.SystemFontOfSize(compact ? 12f : 12.5f, kind == ButtonKind.Primary ? NSFontWeight.Semibold : NSFontWeight.Medium),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _label.SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
            _label.SetContentCompressionResistancePriority(999, NSLayoutConstraintOrientation.Horizontal);
            row.AddArrangedSubview(_label);

            if (!centered)
            {
                SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
            }
            SetContentCompressionResistancePriority(999, NSLayoutConstraintOrientation.Horizontal);

            AddSubview(row);
            if (centered)
            {
                NSLayoutConstraint.ActivateConstraints(new[]
                {
                    HeightAnchor.ConstraintGreaterThanOrEqualTo(compact ? 28 : 32),
                    row.CenterXAnchor.ConstraintEqualTo(CenterXAnchor),
                    row.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
                    row.LeadingAnchor.ConstraintGreaterThanOrEqualTo(LeadingAnchor),
                    row.TrailingAnchor.ConstraintLessThanOrEqualTo(TrailingAnchor),
                });
            }
            else
            {
                NSLayoutConstraint.ActivateConstraints(new[]
                {
                    HeightAnchor.ConstraintGreaterThanOrEqualTo(compact ? 27 : 30),
                    row.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
                    row.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
                    row.TopAnchor.ConstraintEqualTo(TopAnchor),
                    row.BottomAnchor.ConstraintEqualTo(BottomAnchor),
                });
            }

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

        public override void MouseEntered(NSEvent theEvent)
        {
            _hovering = true;
            Refresh();
        }

        public override void MouseExited(NSEvent theEvent)
        {
            _hovering = false;
            Refresh();
        }

        public override void MouseUp(NSEvent theEvent)
        {
            if (!_enabled) return;
            var pt = ConvertPointFromView(theEvent.LocationInWindow, null);
            if (Bounds.Contains(pt))
            {
                _onClick();
            }
        }

        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            Refresh();
        }

        private void Refresh() => Palette.With(this, () =>
        {
            switch (_kind)
            {
                case ButtonKind.Primary:
                    Layer!.BackgroundColor = (_hovering ? Palette.BrandHover(this) : Palette.BrandDefault(this)).CGColor;
                    _label.TextColor = Palette.TextOnAccent(this);
                    if (_icon is not null) _icon.ContentTintColor = Palette.TextOnAccent(this);
                    break;
                case ButtonKind.Danger:
                    Layer!.BackgroundColor = (_hovering
                        ? Palette.StatusDanger(this).ColorWithAlphaComponent(0.22f)
                        : Palette.StatusDanger(this).ColorWithAlphaComponent(0.12f)).CGColor;
                    Layer.BorderWidth = 1;
                    Layer.BorderColor = Palette.StatusDanger(this).ColorWithAlphaComponent(0.35f).CGColor;
                    _label.TextColor = Palette.StatusDanger(this);
                    if (_icon is not null) _icon.ContentTintColor = Palette.StatusDanger(this);
                    break;
                case ButtonKind.Subtle:
                    Layer!.BackgroundColor = (_hovering ? Palette.BgHover(this) : NSColor.Clear).CGColor;
                    _label.TextColor = Palette.TextPrimary(this);
                    if (_icon is not null) _icon.ContentTintColor = _iconTintOverride ?? Palette.TextSecondary(this);
                    break;
                default:
                    Layer!.BackgroundColor = (_hovering ? Palette.BgHover(this) : Palette.BgLayer(this)).CGColor;
                    Layer.BorderColor = Palette.StrokeDefault(this).CGColor;
                    _label.TextColor = Palette.TextPrimary(this);
                    if (_icon is not null) _icon.ContentTintColor = _iconTintOverride ?? Palette.TextSecondary(this);
                    break;
            }
        });
    }

    /// <summary>统一页面头部（大标题 + 副标题）。</summary>
    public static NSView PageHeader(string title, string subtitle)
    {
        var t = new NSTextField
        {
            StringValue = title,
            Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
            Font = NSFont.SystemFontOfSize(22, NSFontWeight.Bold),
            TextColor = NSColor.Label,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var s = new NSTextField
        {
            StringValue = subtitle,
            Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
            Font = NSFont.SystemFontOfSize(12.5f, NSFontWeight.Regular),
            TextColor = NSColor.SecondaryLabel,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var stack = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 3,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        stack.AddArrangedSubview(t);
        if (!string.IsNullOrEmpty(subtitle)) stack.AddArrangedSubview(s);
        return stack;
    }

    public static NSTextField Label(string text, nfloat size, nfloat weight, NSColor color) => new()
    {
        StringValue = text,
        Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
        Font = NSFont.SystemFontOfSize(size, weight),
        TextColor = color,
        TranslatesAutoresizingMaskIntoConstraints = false,
    };

    public static NSStackView HStack(nfloat spacing, params NSView[] views)
    {
        var s = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = spacing,
            DetachesHiddenViews = true,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        s.SetHuggingPriority(900, NSLayoutConstraintOrientation.Horizontal);
        foreach (var v in views) s.AddArrangedSubview(v);
        return s;
    }

    public static NSStackView VStack(nfloat spacing, params NSView[] views)
    {
        var s = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = spacing,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        foreach (var v in views) s.AddArrangedSubview(v);
        return s;
    }

    /// <summary>
    /// 统一柔和 Cobalt 选中行视图：替代 macOS 默认刺眼亮蓝选中块，
    /// 保持正文文字颜色不变（<see cref="NSBackgroundStyle.Normal"/>），可选行底 1px 细分割线。
    /// </summary>
    public sealed class SoftTableRowView : NSTableRowView
    {
        private readonly nfloat _insetX;
        private readonly nfloat _insetY;
        private readonly nfloat _cornerRadius;
        private readonly bool _drawBottomSeparator;
        private readonly bool _useRowSelected;

        public SoftTableRowView(double insetX = 0, double insetY = 1, double cornerRadius = 6,
            bool drawBottomSeparator = false, bool useRowSelected = false)
        {
            _insetX = (nfloat)insetX;
            _insetY = (nfloat)insetY;
            _cornerRadius = (nfloat)cornerRadius;
            _drawBottomSeparator = drawBottomSeparator;
            _useRowSelected = useRowSelected;
        }

        public override NSBackgroundStyle InteriorBackgroundStyle => NSBackgroundStyle.Normal;

        public override void DrawSelection(CGRect dirtyRect)
        {
            if (SelectionHighlightStyle == NSTableViewSelectionHighlightStyle.None)
            {
                return;
            }

            Palette.With(this, () =>
            {
                var rect = Bounds.Inset(_insetX, _insetY);
                if (rect.Width <= 0 || rect.Height <= 0) return;
                (_useRowSelected ? Palette.BgRowSelected(this) : Palette.BgSelected(this)).SetFill();
                NSBezierPath.FromRoundedRect(rect, _cornerRadius, _cornerRadius).Fill();
            });
        }

        public override void DrawBackground(CGRect dirtyRect)
        {
            base.DrawBackground(dirtyRect);
            if (!_drawBottomSeparator || Selected) return;

            Palette.With(this, () =>
            {
                Palette.StrokeSubtle(this).SetFill();
                var y = IsFlipped ? Bounds.Height - 1 : 0;
                NSGraphics.RectFill(new CGRect(12, y, Math.Max(0, Bounds.Width - 24), 1));
            });
        }
    }

    /// <summary>
    /// 统一原生菜单项构造：配 13pt SF Symbol 图标、可选勾选态、危险项标红（对齐 Windows 右键菜单）。
    /// </summary>
    public static NSMenuItem MenuItem(
        string title,
        Action action,
        string? sfSymbol = null,
        bool danger = false,
        bool checkedState = false,
        bool enabled = true)
    {
        var item = new NSMenuItem(title) { Enabled = enabled };
        if (checkedState)
        {
            item.State = NSCellStateValue.On;
        }
        if (!string.IsNullOrEmpty(sfSymbol))
        {
            var img = NSImage.GetSystemSymbol(sfSymbol, null);
            if (img is not null)
            {
                img = img.GetImage(NSImageSymbolConfiguration.Create(13, NSFontWeight.Regular)) ?? img;
                if (danger)
                {
                    img = img.GetImage(NSImageSymbolConfiguration.Create(NSColor.SystemRed)) ?? img;
                }
                item.Image = img;
            }
        }
        if (danger)
        {
            item.AttributedTitle = new Foundation.NSAttributedString(
                title,
                font: NSFont.MenuFontOfSize(0),
                foregroundColor: NSColor.SystemRed);
        }
        item.Activated += (_, _) => action();
        return item;
    }

    /// <summary>带 SF Symbol 图标的子菜单项。</summary>
    public static NSMenuItem SubmenuItem(string title, NSMenu submenu, string? sfSymbol = null, bool enabled = true)
    {
        var item = new NSMenuItem(title) { Submenu = submenu, Enabled = enabled };
        if (!string.IsNullOrEmpty(sfSymbol))
        {
            var img = NSImage.GetSystemSymbol(sfSymbol, null);
            if (img is not null)
            {
                item.Image = img.GetImage(NSImageSymbolConfiguration.Create(13, NSFontWeight.Regular)) ?? img;
            }
        }
        return item;
    }
}
