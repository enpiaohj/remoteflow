using AppKit;
using CoreGraphics;
using Foundation;

namespace RemoteFlow.App.Mac;

/// <summary>
/// macOS 会话统一状态遮罩（连接中 / 等待首帧 / 已断开 / 连接失败），对齐 Windows <c>SessionHostView</c> 与 Apple HIG：
/// 全幅自适应页面底色（随深浅色切换，无生硬黑框与裁边）、居中柔和图标徽章、设备标题与地址、原生旋转进度指示器与规范操作按钮。
/// </summary>
internal sealed class SessionStatusOverlay : NSView
{
    private readonly NSView _iconBadge;
    private readonly NSImageView _iconView;
    private readonly NSTextField _titleLabel;
    private readonly NSTextField _subtitleLabel;
    private readonly NSProgressIndicator _spinner;
    private readonly NSTextField _messageLabel;
    private readonly NSStackView _actionsRow;
    private readonly WinStyle.Button _reconnectBtn;
    private readonly WinStyle.Button? _fallbackBtn;

    private string _defaultSymbol;
    private bool _isError;

    public SessionStatusOverlay(
        string title,
        string subtitle,
        string symbolName,
        Action onReconnect,
        string? fallbackLabel = null,
        Action? onFallback = null)
    {
        _defaultSymbol = symbolName;
        TranslatesAutoresizingMaskIntoConstraints = false;
        WantsLayer = true;

        _iconBadge = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };
        _iconBadge.Layer!.CornerRadius = 12;
        _iconBadge.Layer.BorderWidth = 0.5f;
        _iconBadge.WidthAnchor.ConstraintEqualTo(44).Active = true;
        _iconBadge.HeightAnchor.ConstraintEqualTo(44).Active = true;

        _iconView = new NSImageView
        {
            Image = NSImage.GetSystemSymbol(symbolName, null),
            SymbolConfiguration = NSImageSymbolConfiguration.Create(18, NSFontWeight.Medium),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        _iconBadge.AddSubview(_iconView);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _iconView.CenterXAnchor.ConstraintEqualTo(_iconBadge.CenterXAnchor),
            _iconView.CenterYAnchor.ConstraintEqualTo(_iconBadge.CenterYAnchor),
        });

        _titleLabel = new NSTextField
        {
            StringValue = title,
            Bordered = false,
            Editable = false,
            Selectable = false,
            DrawsBackground = false,
            Alignment = NSTextAlignment.Center,
            Font = NSFont.SystemFontOfSize(15.5f, NSFontWeight.Semibold),
            TextColor = NSColor.Label,
            LineBreakMode = NSLineBreakMode.TruncatingTail,
            MaximumNumberOfLines = 1,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        _subtitleLabel = new NSTextField
        {
            StringValue = subtitle,
            Bordered = false,
            Editable = false,
            Selectable = false,
            DrawsBackground = false,
            Alignment = NSTextAlignment.Center,
            Font = NSFont.MonospacedSystemFont(11.5f, NSFontWeight.Regular),
            TextColor = NSColor.SecondaryLabel,
            LineBreakMode = NSLineBreakMode.TruncatingTail,
            MaximumNumberOfLines = 1,
            Hidden = string.IsNullOrWhiteSpace(subtitle),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        _spinner = new NSProgressIndicator
        {
            Style = NSProgressIndicatorStyle.Spinning,
            ControlSize = NSControlSize.Small,
            Indeterminate = true,
            IsDisplayedWhenStopped = false,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        _spinner.SizeToFit();

        _messageLabel = new NSTextField
        {
            StringValue = "正在连接…",
            Bordered = false,
            Editable = false,
            Selectable = false,
            DrawsBackground = false,
            Alignment = NSTextAlignment.Center,
            Font = NSFont.SystemFontOfSize(12.5f, NSFontWeight.Regular),
            TextColor = NSColor.SecondaryLabel,
            LineBreakMode = NSLineBreakMode.ByWordWrapping,
            MaximumNumberOfLines = 4,
            PreferredMaxLayoutWidth = 380,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        _reconnectBtn = new WinStyle.Button("重新连接", onReconnect, WinStyle.ButtonKind.Primary, "arrow.clockwise", compact: false);
        _actionsRow = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 10,
            DetachesHiddenViews = true,
            Hidden = true,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        _actionsRow.AddArrangedSubview(_reconnectBtn);

        if (!string.IsNullOrWhiteSpace(fallbackLabel) && onFallback is not null)
        {
            _fallbackBtn = new WinStyle.Button(fallbackLabel, onFallback, WinStyle.ButtonKind.Secondary, "rectangle.on.rectangle", compact: false);
            _actionsRow.AddArrangedSubview(_fallbackBtn);
        }

        var stack = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.CenterX,
            Spacing = 8,
            DetachesHiddenViews = true,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        stack.AddArrangedSubview(_iconBadge);
        stack.SetCustomSpacing(14, _iconBadge);
        stack.AddArrangedSubview(_titleLabel);
        stack.SetCustomSpacing(4, _titleLabel);
        stack.AddArrangedSubview(_subtitleLabel);
        stack.SetCustomSpacing(16, _subtitleLabel);
        stack.AddArrangedSubview(_spinner);
        stack.SetCustomSpacing(10, _spinner);
        stack.AddArrangedSubview(_messageLabel);
        stack.SetCustomSpacing(18, _messageLabel);
        stack.AddArrangedSubview(_actionsRow);

        AddSubview(stack);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            stack.CenterXAnchor.ConstraintEqualTo(CenterXAnchor),
            stack.CenterYAnchor.ConstraintEqualTo(CenterYAnchor, -8),
            stack.LeadingAnchor.ConstraintGreaterThanOrEqualTo(LeadingAnchor, 32),
            stack.TrailingAnchor.ConstraintLessThanOrEqualTo(TrailingAnchor, -32),
            stack.WidthAnchor.ConstraintLessThanOrEqualTo(440),
        });

        ShowConnecting("正在连接…");
        RefreshTheme();
    }

    public void ShowConnecting(string message)
    {
        _isError = false;
        Hidden = false;
        _iconView.Image = NSImage.GetSystemSymbol(_defaultSymbol, null);
        _messageLabel.StringValue = string.IsNullOrWhiteSpace(message) ? "正在连接…" : message;
        _spinner.Hidden = false;
        _spinner.StartAnimation(this);
        _actionsRow.Hidden = true;
        RefreshTheme();
    }

    public void ShowError(string message, bool showFallback = true)
    {
        _isError = true;
        Hidden = false;
        _iconView.Image = NSImage.GetSystemSymbol("exclamationmark.triangle", null);
        _messageLabel.StringValue = string.IsNullOrWhiteSpace(message) ? "会话已断开" : message;
        _spinner.StopAnimation(this);
        _spinner.Hidden = true;
        if (_fallbackBtn is not null)
            _fallbackBtn.Hidden = !showFallback;
        _actionsRow.Hidden = false;
        RefreshTheme();
    }

    public void HideOverlay()
    {
        _spinner.StopAnimation(this);
        Hidden = true;
    }

    public override void ViewWillMoveToWindow(NSWindow? newWindow)
    {
        if (newWindow is null)
            _spinner.StopAnimation(this);
        else if (!Hidden && !_isError)
            _spinner.StartAnimation(this);
        base.ViewWillMoveToWindow(newWindow);
    }

    // 遮罩可见时截断指针/滚轮事件，避免点击状态页透传到下方会话视图触发远端输入。
    public override void MouseDown(NSEvent theEvent) { if (Hidden) base.MouseDown(theEvent); }
    public override void RightMouseDown(NSEvent theEvent) { if (Hidden) base.RightMouseDown(theEvent); }
    public override void OtherMouseDown(NSEvent theEvent) { if (Hidden) base.OtherMouseDown(theEvent); }
    public override void ScrollWheel(NSEvent theEvent) { if (Hidden) base.ScrollWheel(theEvent); }

    public override void ViewDidChangeEffectiveAppearance()
    {
        base.ViewDidChangeEffectiveAppearance();
        RefreshTheme();
    }

    public void RefreshTheme() => Palette.With(this, () =>
    {
        Layer!.BackgroundColor = Palette.PageGround(this).CGColor;
        _titleLabel.TextColor = Palette.TextPrimary(this);
        _subtitleLabel.TextColor = Palette.TextSecondary(this);
        _messageLabel.TextColor = Palette.TextSecondary(this);
        var accent = _isError ? Palette.StatusDanger(this) : Palette.BrandDefault(this);
        _iconBadge.Layer!.BackgroundColor = accent.ColorWithAlphaComponent(0.12f).CGColor;
        _iconBadge.Layer.BorderColor = accent.ColorWithAlphaComponent(0.24f).CGColor;
        _iconView.ContentTintColor = accent;
    });
}
