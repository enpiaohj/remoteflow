using AppKit;
using CoreGraphics;
using Foundation;

namespace RemoteFlow.App.Mac;

/// <summary>「连接质量详情」实时遥测快照 —— 1:1 对齐 Windows 版质量详情卡片。</summary>
public sealed record FastStreamQualitySnapshot(
    string SessionTitle,
    string StateText,
    bool IsConnected,
    bool IsFailed,
    string QualityGrade,
    int QualityLevel, // 0=优秀(绿), 1=良好(蓝), 2=一般(橙), 3=较差(红)
    int RttMs,
    int JitterMs,
    double LossPercent,
    DateTime? ConnectedSinceUtc,
    int ReconnectCount,
    string ProtocolDisplay,
    string DeviceCodeLabel,
    string DeviceCodeValue,
    string RouteDisplay,
    string TransportMode,
    string CodecPipelineDisplay,
    string ResolutionFpsDisplay,
    string ScaleModeDisplay,
    string LatencyBreakdownDisplay,
    string BitrateDisplay,
    string DropFecDisplay,
    string AgentRowLabel,
    string AgentRowValue,
    string EncryptionSummary,
    string LastTelemetryTime);

/// <summary>
/// 顶栏「连接质量详情」原生 <see cref="NSPopover"/> —— 1:1 复刻 Windows 版视觉层次与完整遥测指标：
/// 顶部标题 + 状态摘要 + 两张圆角卡片（连接指标 / 高速编解码遥测）+ 端到端加密脚注 + 「重新检测」按钮，
/// 展开期间每秒自动刷新会话时长与最新遥测数据。
/// </summary>
internal sealed class SessionQualityPopover : NSObject, INSPopoverDelegate
{
    private readonly NSPopover _popover;
    private readonly ContentController _vc;
    private IFastStreamSessionController? _controller;
    private NSTimer? _timer;

    public SessionQualityPopover()
    {
        _vc = new ContentController(Close, Redetect);
        _popover = new NSPopover
        {
            ContentViewController = _vc,
            Behavior = NSPopoverBehavior.Transient,
            Animates = true,
            Delegate = this,
        };
    }

    public void Toggle(NSView anchor, IFastStreamSessionController controller)
    {
        if (_popover.Shown)
        {
            _popover.PerformClose(this);
            return;
        }
        _controller = controller;
        _popover.Appearance = anchor.Window?.EffectiveAppearance ?? anchor.EffectiveAppearance;
        RefreshNow();
        _popover.Show(anchor.Bounds, anchor, NSRectEdge.MinYEdge);
        StartTimer();
    }

    public void Close()
    {
        StopTimer();
        if (_popover.Shown) _popover.PerformClose(this);
    }

    public void RefreshIfShown()
    {
        if (_popover.Shown) RefreshNow();
    }

    private void Redetect()
    {
        _controller?.RefreshKeyFrame();
        RefreshNow();
    }

    private void RefreshNow()
    {
        if (_controller is null) return;
        _vc.Apply(_controller.GetQualitySnapshot());
    }

    private void StartTimer()
    {
        StopTimer();
        _timer = NSTimer.CreateRepeatingTimer(TimeSpan.FromSeconds(1), _ => RefreshNow());
        NSRunLoop.Main.AddTimer(_timer, NSRunLoopMode.Common);
    }

    private void StopTimer()
    {
        _timer?.Invalidate();
        _timer = null;
    }

    [Export("popoverDidClose:")]
    public void DidClose(NSNotification notification) => StopTimer();

    // ── Popover 内容视图控制器 ─────────────────────────────────────

    private sealed class ContentController : NSViewController
    {
        private readonly Action _onClose;
        private readonly Action _onRedetect;
        private readonly List<NSTextField> _keyLabels = new();
        private readonly List<NSTextField> _valLabels = new();

        private NSTextField _headerTitle = null!;
        private NSButton _closeBtn = null!;
        private NSImageView _statusIcon = null!;
        private NSTextField _stateLabel = null!;
        private NSTextField _sessionTitle = null!;

        // 卡片 1：连接指标
        private NSView _gradeDot = null!;
        private NSTextField _gradeVal = null!;
        private NSTextField _rttVal = null!;
        private NSTextField _jitterVal = null!;
        private NSTextField _lossVal = null!;
        private NSTextField _durationVal = null!;
        private NSTextField _reconnectVal = null!;
        private NSTextField _protocolVal = null!;
        private NSTextField _deviceCodeKey = null!;
        private NSTextField _deviceCodeVal = null!;
        private NSTextField _routeVal = null!;

        // 卡片 2：高速画面编解码遥测
        private NSTextField _channelVal = null!;
        private NSTextField _pipelineVal = null!;
        private NSTextField _resFpsVal = null!;
        private NSTextField _scaleVal = null!;
        private NSTextField _breakdownVal = null!;
        private NSTextField _bitrateVal = null!;
        private NSTextField _dropFecVal = null!;
        private NSTextField _agentKey = null!;
        private NSTextField _agentVal = null!;

        // 底部脚注
        private NSTextField _encFooter = null!;
        private NSTextField _timeFooter = null!;
        private NSView _card1 = null!;
        private NSView _card2 = null!;
        private NSView _root = null!;

        public ContentController(Action onClose, Action onRedetect)
        {
            _onClose = onClose;
            _onRedetect = onRedetect;
        }

        public override void LoadView()
        {
            _root = new ThemeAwareRoot(RefreshTheme)
            {
                TranslatesAutoresizingMaskIntoConstraints = false,
                WantsLayer = true,
            };

            // ── 顶部标题栏 ──
            _headerTitle = new NSTextField
            {
                StringValue = "连接质量详情",
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(14, NSFontWeight.Semibold),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _closeBtn = NSButton.CreateButton(string.Empty, _onClose);
            _closeBtn.Image = NSImage.GetSystemSymbol("xmark", null);
            _closeBtn.SymbolConfiguration = NSImageSymbolConfiguration.Create(11.5f, NSFontWeight.Medium);
            _closeBtn.Bordered = false;
            _closeBtn.ToolTip = "关闭";
            _closeBtn.TranslatesAutoresizingMaskIntoConstraints = false;
            _closeBtn.WidthAnchor.ConstraintEqualTo(24).Active = true;
            _closeBtn.HeightAnchor.ConstraintEqualTo(24).Active = true;

            var headerRow = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
                Alignment = NSLayoutAttribute.CenterY,
                Distribution = NSStackViewDistribution.Fill,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            var hSpacer = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
            hSpacer.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
            headerRow.AddArrangedSubview(_headerTitle);
            headerRow.AddArrangedSubview(hSpacer);
            headerRow.AddArrangedSubview(_closeBtn);

            // ── 状态摘要行 ──
            _statusIcon = new NSImageView
            {
                Image = NSImage.GetSystemSymbol("checkmark.circle.fill", null),
                SymbolConfiguration = NSImageSymbolConfiguration.Create(15, NSFontWeight.Medium),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _stateLabel = new NSTextField
            {
                StringValue = "已连接",
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(13, NSFontWeight.Semibold),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _sessionTitle = new NSTextField
            {
                StringValue = string.Empty,
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(12.5f),
                LineBreakMode = NSLineBreakMode.TruncatingTail,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            var statusRow = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
                Alignment = NSLayoutAttribute.CenterY,
                Spacing = 7,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            statusRow.AddArrangedSubview(_statusIcon);
            statusRow.AddArrangedSubview(_stateLabel);
            statusRow.AddArrangedSubview(_sessionTitle);

            // ── 卡片 1：连接指标 ──
            _gradeDot = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };
            _gradeDot.Layer!.CornerRadius = 3.5f;
            _gradeDot.WidthAnchor.ConstraintEqualTo(7).Active = true;
            _gradeDot.HeightAnchor.ConstraintEqualTo(7).Active = true;
            _gradeVal = MakeValueLabel("优秀", mono: false, bold: true);
            var gradeRight = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
                Alignment = NSLayoutAttribute.CenterY,
                Spacing = 5,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            gradeRight.AddArrangedSubview(_gradeDot);
            gradeRight.AddArrangedSubview(_gradeVal);

            _rttVal = MakeValueLabel("-- ms", mono: true);
            _jitterVal = MakeValueLabel("0 ms", mono: true);
            _lossVal = MakeValueLabel("0%", mono: true);
            _durationVal = MakeValueLabel("00:00:00", mono: true);
            _reconnectVal = MakeValueLabel("0 次", mono: true);
            _protocolVal = MakeValueLabel("点对点高速直连", mono: false);
            _deviceCodeKey = MakeKeyLabel("设备识别码");
            _deviceCodeVal = MakeValueLabel("--", mono: true);
            _routeVal = MakeValueLabel("--", mono: true);

            _card1 = MakeCard(
                MakeCustomRow(MakeKeyLabel("连接质量"), gradeRight),
                MakeRow("延迟", _rttVal),
                MakeRow("抖动", _jitterVal),
                MakeRow("丢包", _lossVal),
                MakeRow("会话时长", _durationVal),
                MakeRow("重连次数", _reconnectVal),
                MakeRow("协议", _protocolVal),
                MakeCustomRow(_deviceCodeKey, _deviceCodeVal),
                MakeRow("连接路径", _routeVal));

            // ── 卡片 2：高速画面编解码遥测 ──
            _channelVal = MakeValueLabel("P2P UDP", mono: true, bold: true);
            _pipelineVal = MakeValueLabel("--", mono: true);
            _resFpsVal = MakeValueLabel("--", mono: true);
            _scaleVal = MakeValueLabel("等比适应", mono: false);
            _breakdownVal = MakeValueLabel("--", mono: true);
            _bitrateVal = MakeValueLabel("--", mono: true);
            _dropFecVal = MakeValueLabel("--", mono: true);
            _agentKey = MakeKeyLabel("轻代理版本");
            _agentVal = MakeValueLabel("--", mono: true);

            _card2 = MakeCard(
                MakeRow("高速通道", _channelVal),
                MakeRow("编解码管线", _pipelineVal),
                MakeRow("画面与帧率", _resFpsVal),
                MakeRow("缩放模式", _scaleVal),
                MakeRow("分段延迟", _breakdownVal),
                MakeRow("实时码率", _bitrateVal),
                MakeRow("丢帧 / 容错", _dropFecVal),
                MakeCustomRow(_agentKey, _agentVal));

            // ── 底部脚注 + 重新检测按钮 ──
            _encFooter = new NSTextField
            {
                StringValue = string.Empty,
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(11.5f),
                LineBreakMode = NSLineBreakMode.TruncatingTail,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _timeFooter = new NSTextField
            {
                StringValue = string.Empty,
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.MonospacedSystemFont(11, NSFontWeight.Regular),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };

            var redetectBtn = new WinStyle.Button("重新检测", _onRedetect, WinStyle.ButtonKind.Secondary, "arrow.clockwise", compact: true);
            var footerBtnRow = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
                Alignment = NSLayoutAttribute.CenterY,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            var fSpacer = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
            fSpacer.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
            footerBtnRow.AddArrangedSubview(fSpacer);
            footerBtnRow.AddArrangedSubview(redetectBtn);

            var mainCol = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Vertical,
                Alignment = NSLayoutAttribute.Leading,
                Spacing = 10,
                EdgeInsets = new NSEdgeInsets(14, 16, 14, 16),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            mainCol.AddArrangedSubview(headerRow);
            mainCol.AddArrangedSubview(statusRow);
            mainCol.AddArrangedSubview(_card1);
            mainCol.AddArrangedSubview(_card2);
            mainCol.AddArrangedSubview(_encFooter);
            mainCol.AddArrangedSubview(_timeFooter);
            mainCol.AddArrangedSubview(footerBtnRow);

            _root.AddSubview(mainCol);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                _root.WidthAnchor.ConstraintEqualTo(364),
                mainCol.LeadingAnchor.ConstraintEqualTo(_root.LeadingAnchor),
                mainCol.TrailingAnchor.ConstraintEqualTo(_root.TrailingAnchor),
                mainCol.TopAnchor.ConstraintEqualTo(_root.TopAnchor),
                mainCol.BottomAnchor.ConstraintEqualTo(_root.BottomAnchor),

                headerRow.WidthAnchor.ConstraintEqualTo(mainCol.WidthAnchor, 1f, -32),
                statusRow.WidthAnchor.ConstraintEqualTo(mainCol.WidthAnchor, 1f, -32),
                _card1.WidthAnchor.ConstraintEqualTo(mainCol.WidthAnchor, 1f, -32),
                _card2.WidthAnchor.ConstraintEqualTo(mainCol.WidthAnchor, 1f, -32),
                _encFooter.WidthAnchor.ConstraintEqualTo(mainCol.WidthAnchor, 1f, -32),
                footerBtnRow.WidthAnchor.ConstraintEqualTo(mainCol.WidthAnchor, 1f, -32),
            });

            View = _root;
            RefreshTheme();
        }

        public void Apply(FastStreamQualitySnapshot s)
        {
            if (_root is null) return;
            _stateLabel.StringValue = s.StateText;
            _sessionTitle.StringValue = s.SessionTitle;

            _statusIcon.Image = NSImage.GetSystemSymbol(
                s.IsFailed ? "xmark.circle.fill" : (s.IsConnected ? "checkmark.circle.fill" : "clock.fill"), null);
            Palette.With(_root, () =>
            {
                _statusIcon.ContentTintColor = s.IsFailed
                    ? Palette.StatusDanger(_root)
                    : (s.IsConnected ? Palette.BrandDefault(_root) : Palette.StatusWarning(_root));

                var gradeColor = s.QualityLevel switch
                {
                    0 => Palette.StatusSuccess(_root),
                    1 => Palette.BrandDefault(_root),
                    2 => Palette.StatusWarning(_root),
                    _ => Palette.StatusDanger(_root),
                };
                _gradeDot.Layer!.BackgroundColor = gradeColor.CGColor;
                _gradeVal.TextColor = gradeColor;
                _channelVal.TextColor = s.IsFailed ? Palette.StatusDanger(_root) : Palette.StatusSuccess(_root);
            });

            _gradeVal.StringValue = s.QualityGrade;
            _rttVal.StringValue = s.RttMs >= 0 ? $"{s.RttMs} ms" : "--";
            _jitterVal.StringValue = $"{s.JitterMs} ms";
            _lossVal.StringValue = $"{s.LossPercent:0.#}%";
            if (s.ConnectedSinceUtc is { } since && s.IsConnected)
            {
                var d = DateTime.UtcNow - since;
                if (d < TimeSpan.Zero) d = TimeSpan.Zero;
                _durationVal.StringValue = $"{(int)d.TotalHours:00}:{d.Minutes:00}:{d.Seconds:00}";
            }
            else
            {
                _durationVal.StringValue = "--:--:--";
            }
            _reconnectVal.StringValue = $"{s.ReconnectCount} 次";
            _protocolVal.StringValue = s.ProtocolDisplay;
            _deviceCodeKey.StringValue = s.DeviceCodeLabel;
            _deviceCodeVal.StringValue = s.DeviceCodeValue;
            _routeVal.StringValue = s.RouteDisplay;

            _channelVal.StringValue = s.TransportMode;
            _pipelineVal.StringValue = s.CodecPipelineDisplay;
            _resFpsVal.StringValue = s.ResolutionFpsDisplay;
            _scaleVal.StringValue = s.ScaleModeDisplay;
            _breakdownVal.StringValue = s.LatencyBreakdownDisplay;
            _bitrateVal.StringValue = s.BitrateDisplay;
            _dropFecVal.StringValue = s.DropFecDisplay;
            _agentKey.StringValue = s.AgentRowLabel;
            _agentVal.StringValue = s.AgentRowValue;

            _encFooter.StringValue = s.EncryptionSummary;
            _timeFooter.StringValue = $"实时遥测 {s.LastTelemetryTime}";
        }

        private void RefreshTheme() => Palette.With(_root, () =>
        {
            var isDark = Palette.IsDark(_root);
            // 柔和低眩光底面（避免 NSPopover 透出深色远程画面导致外灰内白的高反差割裂感）
            _root.Layer!.BackgroundColor = isDark
                ? NSColor.FromSrgb(0x1C / 255f, 0x1F / 255f, 0x26 / 255f, 1f).CGColor
                : NSColor.FromSrgb(0xF5 / 255f, 0xF6 / 255f, 0xF8 / 255f, 1f).CGColor;

            var cardFill = isDark
                ? NSColor.White.ColorWithAlphaComponent(0.055f).CGColor
                : NSColor.FromSrgb(0x0F / 255f, 0x17 / 255f, 0x2A / 255f, 0.042f).CGColor;
            var cardBorder = isDark
                ? NSColor.White.ColorWithAlphaComponent(0.08f).CGColor
                : NSColor.FromSrgb(0x0F / 255f, 0x17 / 255f, 0x2A / 255f, 0.065f).CGColor;

            foreach (var card in new[] { _card1, _card2 })
            {
                card.Layer!.BackgroundColor = cardFill;
                card.Layer!.BorderWidth = 0.5f;
                card.Layer!.BorderColor = cardBorder;
            }

            var primary = Palette.TextPrimary(_root);
            var secondary = Palette.TextSecondary(_root);
            var tertiary = Palette.TextTertiary(_root);

            _headerTitle.TextColor = primary;
            _closeBtn.ContentTintColor = secondary;
            _stateLabel.TextColor = primary;
            _sessionTitle.TextColor = secondary;
            _encFooter.TextColor = secondary;
            _timeFooter.TextColor = tertiary;

            foreach (var k in _keyLabels) k.TextColor = secondary;
            foreach (var v in _valLabels)
            {
                if (!ReferenceEquals(v, _gradeVal) && !ReferenceEquals(v, _channelVal))
                    v.TextColor = primary;
            }
        });

        private static NSView MakeCard(params NSView[] rows)
        {
            var card = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };
            card.Layer!.CornerRadius = 10;
            var col = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Vertical,
                Alignment = NSLayoutAttribute.Leading,
                Spacing = 7.5f,
                EdgeInsets = new NSEdgeInsets(11, 14, 11, 14),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            card.AddSubview(col);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                col.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor),
                col.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor),
                col.TopAnchor.ConstraintEqualTo(card.TopAnchor),
                col.BottomAnchor.ConstraintEqualTo(card.BottomAnchor),
            });
            foreach (var r in rows)
            {
                col.AddArrangedSubview(r);
                r.WidthAnchor.ConstraintEqualTo(col.WidthAnchor, 1f, -28).Active = true;
            }
            return card;
        }

        private NSView MakeRow(string key, NSTextField valueLabel) => MakeCustomRow(MakeKeyLabel(key), valueLabel);

        private static NSView MakeCustomRow(NSTextField keyLabel, NSView valueView)
        {
            var row = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
                Alignment = NSLayoutAttribute.CenterY,
                Spacing = 8,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            keyLabel.SetContentCompressionResistancePriority(900, NSLayoutConstraintOrientation.Horizontal);
            keyLabel.SetContentHuggingPriorityForOrientation(900, NSLayoutConstraintOrientation.Horizontal);
            var spacer = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
            spacer.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
            spacer.SetContentCompressionResistancePriority(1, NSLayoutConstraintOrientation.Horizontal);
            row.AddArrangedSubview(keyLabel);
            row.AddArrangedSubview(spacer);
            row.AddArrangedSubview(valueView);
            return row;
        }

        private NSTextField MakeKeyLabel(string text)
        {
            var lbl = new NSTextField
            {
                StringValue = text,
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(12),
                TextColor = NSColor.SecondaryLabel,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _keyLabels.Add(lbl);
            return lbl;
        }

        private NSTextField MakeValueLabel(string text, bool mono, bool bold = false)
        {
            var lbl = new NSTextField
            {
                StringValue = text,
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Alignment = NSTextAlignment.Right,
                Font = mono
                    ? NSFont.MonospacedSystemFont(11.5f, bold ? NSFontWeight.Semibold : NSFontWeight.Regular)
                    : NSFont.SystemFontOfSize(12, bold ? NSFontWeight.Semibold : NSFontWeight.Regular),
                TextColor = NSColor.Label,
                LineBreakMode = NSLineBreakMode.TruncatingMiddle,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _valLabels.Add(lbl);
            return lbl;
        }
    }

    private sealed class ThemeAwareRoot : NSView
    {
        private readonly Action _onTheme;
        public ThemeAwareRoot(Action onTheme) => _onTheme = onTheme;
        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            _onTheme();
        }
    }
}
