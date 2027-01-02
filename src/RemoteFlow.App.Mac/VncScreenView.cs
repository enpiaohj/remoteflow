using AppKit;
using CoreAnimation;
using Foundation;
using MarcusW.VncClient;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Protocol.Vnc;
using ConnectionState = RemoteFlow.Core.Models.ConnectionState;
using VncPosition = MarcusW.VncClient.Position;

namespace RemoteFlow.App.Mac;

/// <summary>
/// VNC 会话视图：把 <see cref="VncRenderTarget"/>（IFrameSource，BGRA32 缓冲）按显示帧率
/// 取帧、经 <see cref="CGImage"/> 贴到图层；键鼠事件经
/// <see cref="VncSession.SendPointerEvent"/> / <see cref="VncSession.SendKeyEvent"/> 发回远端。
/// </summary>
public sealed class VncScreenView : NSView
{
    private readonly VncSession _session;
    private readonly IFrameSource _frames;
    private readonly CALayer _screen = new() { ContentsGravity = CALayer.GravityResizeAspect };
    private readonly LayerFramePump _pump;
    private readonly NSTextField _overlay;
    private readonly NSButton _reconnect;
    private readonly List<NSObject> _winObservers = new();

    /// <summary>会话断开后用户点「重新连接」。</summary>
    public event EventHandler? ReconnectRequested;

    public RemoteFlow.Core.Models.ConnectionProfile Profile => _session.Profile;

    private uint _prevFlags;
    private volatile bool _detached;
    private readonly Dictionary<ushort, KeySymbol> _pressedKeys = new();
    private readonly HashSet<KeySymbol> _pressedModifiers = new();

    public VncScreenView(VncSession session)
    {
        _session = session;
        _frames = session.RenderTarget;

        TranslatesAutoresizingMaskIntoConstraints = false;
        WantsLayer = true;
        RefreshMatte();
        Layer.AddSublayer(_screen);

        _overlay = new NSTextField
        {
            StringValue = "正在连接…",
            Bordered = false,
            Editable = false,
            Selectable = false,
            DrawsBackground = false,
            Alignment = NSTextAlignment.Center,
            TextColor = NSColor.SecondaryLabel,
            Font = NSFont.SystemFontOfSize(14),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        _reconnect = NSButton.CreateButton("重新连接", () => ReconnectRequested?.Invoke(this, EventArgs.Empty));
        _reconnect.BezelStyle = NSBezelStyle.Rounded;
        _reconnect.Hidden = true;
        _reconnect.TranslatesAutoresizingMaskIntoConstraints = false;

        AddSubview(_overlay);
        AddSubview(_reconnect);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _overlay.CenterXAnchor.ConstraintEqualTo(CenterXAnchor),
            _overlay.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            _reconnect.CenterXAnchor.ConstraintEqualTo(CenterXAnchor),
            _reconnect.TopAnchor.ConstraintEqualTo(_overlay.BottomAnchor, 12),
        });

        _session.StateChanged += OnStateChanged;
        _session.ClipboardTextReceived += OnClipboardTextReceived;
        _session.CursorChanged += OnCursorChanged;

        _pump = new LayerFramePump(_frames, _screen, () => _overlay.Hidden = true);
        _pump.Start();
    }

    // ── 本地光标（NSCursor 构造见 CursorImage）──────────────────
    private NSCursor? _remoteCursor;

    private void OnCursorChanged(VncCursorShape? shape)
        => NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_detached)
            {
                return;
            }

            var old = _remoteCursor;
            _remoteCursor = shape is null
                ? CursorImage.Hidden
                : CursorImage.FromRgba(shape.Rgba, shape.Width, shape.Height, shape.HotX, shape.HotY);
            Window?.InvalidateCursorRectsForView(this);
            if (old is not null && !ReferenceEquals(old, CursorImage.Hidden) && !ReferenceEquals(old, _remoteCursor))
            {
                old.Dispose();
            }
        });

    public override void ResetCursorRects()
        => AddCursorRect(Bounds, _remoteCursor ?? NSCursor.ArrowCursor);

    /// <summary>
    /// 画面四周的衬底。远程桌面分辨率与视图比例对不上时必然留边，
    /// 关键是这条边要看着像「有意的留白」而不是「渲染坏了」：
    ///   窗口 / 三栏模式 → 用页面底衬色，画面像一张嵌在页面里的图；
    ///   全屏（窗口内全屏 / 完全全屏）→ 纯黑，避免亮边干扰，也是通行做法。
    /// </summary>
    public void SetCinematicMatte(bool cinematic)
    {
        _cinematicMatte = cinematic;
        RefreshMatte();
    }

    private bool _cinematicMatte;

    private void RefreshMatte() => Palette.With(this, () =>
        Layer!.BackgroundColor = (_cinematicMatte ? NSColor.Black : Palette.PageGround(this)).CGColor);

    public override void ViewDidChangeEffectiveAppearance()
    {
        base.ViewDidChangeEffectiveAppearance();
        RefreshMatte();
    }

    public void Detach()
    {
        if (_detached) return;
        ReleaseAllPressedInputs();
        _detached = true;
        _pump.Dispose();
        foreach (var t in _winObservers)
        {
            NSNotificationCenter.DefaultCenter.RemoveObserver(t);
        }

        _winObservers.Clear();
        _session.StateChanged -= OnStateChanged;
        _session.ClipboardTextReceived -= OnClipboardTextReceived;
        _session.CursorChanged -= OnCursorChanged;
        if (_remoteCursor is { } cur && !ReferenceEquals(cur, CursorImage.Hidden))
        {
            cur.Dispose();
        }
        _remoteCursor = null;
    }

    // 远端复制 → 本机剪贴板（连接级开关 Profile.Vnc.ClipboardToLocal 已在会话层把关）。
    private const string PasteboardTextType = "public.utf8-plain-text";

    private void OnClipboardTextReceived(object? sender, string text)
        => NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_detached || _session.IsClosing)
            {
                return;
            }

            var pb = NSPasteboard.GeneralPasteboard;
            pb.ClearContents();
            pb.SetStringForType(text, PasteboardTextType);
        });

    // AppKit 的编辑菜单会先消费 Command+C/V。让菜单将操作交给当前 VNC 视图。
    [Export("copy:")]
    public void CopyFromRemote(NSObject? sender) => SendCommandShortcut((KeySymbol)'c');

    [Export("paste:")]
    public void PasteToRemote(NSObject? sender)
    {
        SyncLocalClipboard();
        SendCommandShortcut((KeySymbol)'v');
    }

    private void SendCommandShortcut(KeySymbol key)
    {
        // 菜单鼠标点击需要补发 Command，快捷键触发时 FlagsChanged 已经发过。
        var commandHeld = (_prevFlags & (uint)NSEventModifierMask.CommandKeyMask) != 0;
        if (!commandHeld)
        {
            _session.SendKeyEvent(KeySymbol.Super_L, true);
        }

        _session.SendKeyStroke(key);

        if (!commandHeld)
        {
            _session.SendKeyEvent(KeySymbol.Super_L, false);
        }
    }

    private void SyncLocalClipboard()
    {
        if (Profile.Vnc.ClipboardFromLocal && !Profile.Vnc.ViewOnly
            && NSPasteboard.GeneralPasteboard.GetStringForType(PasteboardTextType) is { Length: > 0 } text)
        {
            _session.SendLocalClipboard(text);
        }
    }

    public override bool AcceptsFirstResponder() => true;

    public override bool ResignFirstResponder()
    {
        ReleaseAllPressedInputs();
        return base.ResignFirstResponder();
    }

    public override void ViewDidMoveToWindow()
    {
        base.ViewDidMoveToWindow();
        if (Window is null)
        {
            ReleaseAllPressedInputs();
        }
        HookWindowNotifications();
        SyncPumpPaused();
        if (Window is not null)
        {
            Window.MakeFirstResponder(this);
        }
    }

    public override void Layout()
    {
        base.Layout();
        CATransaction.Begin();
        CATransaction.DisableActions = true;
        _screen.Frame = Bounds;
        _screen.ContentsScale = Window?.BackingScaleFactor ?? 1;
        CATransaction.Commit();
    }

    /// <summary>视图从舞台移走（切 Tab）、窗口最小化、被完全遮挡时暂停取帧。</summary>
    private void SyncPumpPaused()
        => _pump.Paused = _detached
            || Window is null
            || Window.IsMiniaturized;

    private void HookWindowNotifications()
    {
        foreach (var t in _winObservers)
        {
            NSNotificationCenter.DefaultCenter.RemoveObserver(t);
        }

        _winObservers.Clear();
        if (Window is not { } win)
        {
            return;
        }

        void Watch(NSString name) => _winObservers.Add(
            NSNotificationCenter.DefaultCenter.AddObserver(name, _ => SyncPumpPaused(), win));

        Watch(NSWindow.DidMiniaturizeNotification);
        Watch(NSWindow.DidDeminiaturizeNotification);
        _winObservers.Add(NSNotificationCenter.DefaultCenter.AddObserver(
            NSWindow.DidResignKeyNotification, _ => ReleaseAllPressedInputs(), win));

        // 窗口在 Retina / 非 Retina 显示器之间拖动时同步图层缩放。
        _winObservers.Add(NSNotificationCenter.DefaultCenter.AddObserver(
            NSWindow.DidChangeBackingPropertiesNotification, _ =>
            {
                CATransaction.Begin();
                CATransaction.DisableActions = true;
                _screen.ContentsScale = Window?.BackingScaleFactor ?? 1;
                CATransaction.Commit();
            }, win));
    }

    private void OnStateChanged(object? sender, SessionStateChangedEventArgs e)
    {
        if (_detached) return;
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_detached) return;
            if (e.NewState is ConnectionState.Failed or ConnectionState.Disconnected or ConnectionState.Closed)
            {
                var what = e.NewState == ConnectionState.Failed ? "连接失败" : "会话已断开";
                var reason = _session.ErrorMessage
                    ?? (_session.ErrorCode == RemoteFlow.Core.Models.ConnectionErrorCode.None
                        ? null
                        : RemoteFlow.Presentation.ConnectionErrorText.Title(_session.ErrorCode));
                _overlay.StringValue = reason is null ? what : $"{what}：{reason}";
                _overlay.Hidden = false;
                _reconnect.Hidden = false;
            }
        });
    }

    // ── 指针 ────────────────────────────────────────────────────
    public override void MouseDown(NSEvent e) => Pointer(e, clamp: false);
    public override void MouseUp(NSEvent e) => Pointer(e, clamp: true);
    public override void MouseDragged(NSEvent e) => PointerMove(e, clamp: true);
    public override void RightMouseDown(NSEvent e) => Pointer(e, clamp: false);
    public override void RightMouseUp(NSEvent e) => Pointer(e, clamp: true);
    public override void RightMouseDragged(NSEvent e) => PointerMove(e, clamp: true);
    public override void OtherMouseDown(NSEvent e) => Pointer(e, clamp: false);
    public override void OtherMouseUp(NSEvent e) => Pointer(e, clamp: true);
    public override void OtherMouseDragged(NSEvent e) => PointerMove(e, clamp: true);
    public override void MouseMoved(NSEvent e) => PointerMove(e, clamp: false);

    public override void ScrollWheel(NSEvent e)
    {
        if (e.ScrollingDeltaY == 0 || ToRemote(e, clamp: false) is not { } pos)
        {
            return;
        }

        var held = ButtonsOf(e);
        var wheel = e.ScrollingDeltaY > 0 ? MouseButtons.WheelUp : MouseButtons.WheelDown;
        _session.SendPointerEvent(pos, held | wheel);
        _session.SendPointerEvent(pos, held);
    }

    private void Pointer(NSEvent e, bool clamp)
    {
        if (ToRemote(e, clamp) is not { } pos)
        {
            return;
        }

        _session.SendPointerEvent(pos, ButtonsOf(e));
    }

    private void PointerMove(NSEvent e, bool clamp)
    {
        if (ToRemote(e, clamp) is { } pos)
        {
            _session.SendPointerMove(pos, ButtonsOf(e));
        }
    }

    private static MouseButtons ButtonsOf(NSEvent e)
    {
        var mask = (int)NSEvent.CurrentPressedMouseButtons;
        var b = MouseButtons.None;
        if ((mask & 1) != 0) b |= MouseButtons.Left;
        if ((mask & 2) != 0) b |= MouseButtons.Right;
        if ((mask & 4) != 0) b |= MouseButtons.Middle;
        return b;
    }

    /// <summary>视图坐标 → 远端画面坐标（按 aspect-fit 缩放与居中，视图为非翻转）。clamp=true 用于拖拽与抬起防按键卡死。</summary>
    private VncPosition? ToRemote(NSEvent e, bool clamp)
    {
        int fw = _pump.Width, fh = _pump.Height;
        if (fw == 0 || fh == 0)
        {
            return null;
        }

        var p = ConvertPointFromView(e.LocationInWindow, null);
        var avail = Bounds.Size;
        var scale = Math.Min(avail.Width / fw, avail.Height / fh);
        if (scale <= 0)
        {
            return null;
        }

        var offX = (avail.Width - fw * scale) / 2;
        var offY = (avail.Height - fh * scale) / 2;

        // AppKit 视图坐标原点在左下；远端画面原点在左上 → Y 翻转。
        var x = (int)Math.Round((p.X - offX) / scale);
        var y = (int)Math.Round((avail.Height - p.Y - offY) / scale);

        if (clamp)
        {
            x = Math.Clamp(x, 0, fw - 1);
            y = Math.Clamp(y, 0, fh - 1);
            return new VncPosition(x, y);
        }

        if (x < 0 || y < 0 || x >= fw || y >= fh)
        {
            return null;
        }

        return new VncPosition(x, y);
    }

    // ── 键盘 ────────────────────────────────────────────────────
    public override void KeyDown(NSEvent e)
    {
        if (AppKitVncKeyMapper.Map(e) is { } sym)
        {
            const NSEventModifierMask pasteModifiers = NSEventModifierMask.ControlKeyMask | NSEventModifierMask.AlternateKeyMask;
            if (sym is (KeySymbol)'v' or (KeySymbol)'V'
                && (e.ModifierFlags & pasteModifiers) == NSEventModifierMask.ControlKeyMask)
            {
                SyncLocalClipboard();
            }

            _pressedKeys[e.KeyCode] = sym;
            _session.SendKeyEvent(sym, true);
        }
    }

    public override void KeyUp(NSEvent e)
    {
        if (_pressedKeys.Remove(e.KeyCode, out var held))
        {
            _session.SendKeyEvent(held, false);
            return;
        }

        if (AppKitVncKeyMapper.Map(e) is { } sym)
        {
            _session.SendKeyEvent(sym, false);
        }
    }

    public override void FlagsChanged(NSEvent e)
    {
        if (!AppKitVncKeyMapper.IsModifier(e.KeyCode)
            || AppKitVncKeyMapper.MapModifier(e.KeyCode) is not { } sym)
        {
            _prevFlags = (uint)e.ModifierFlags;
            return;
        }

        if (e.KeyCode == 0x39)
        {
            _session.SendKeyStroke(sym);
            _prevFlags = (uint)e.ModifierFlags;
            return;
        }

        // 该修饰位从无到有 = 按下，从有到无 = 抬起。
        var bit = MaskFor(e.KeyCode);
        var nowDown = ((uint)e.ModifierFlags & bit) != 0;
        if (nowDown) _pressedModifiers.Add(sym);
        else _pressedModifiers.Remove(sym);
        _session.SendKeyEvent(sym, nowDown);
        _prevFlags = (uint)e.ModifierFlags;
    }

    private void ReleaseAllPressedInputs()
    {
        if (_detached) return;
        foreach (var (_, sym) in _pressedKeys)
        {
            try { _session.SendKeyEvent(sym, false); }
            catch { }
        }
        _pressedKeys.Clear();

        foreach (var sym in _pressedModifiers)
        {
            try { _session.SendKeyEvent(sym, false); }
            catch { }
        }
        _pressedModifiers.Clear();
    }

    private static uint MaskFor(ushort keyCode) => keyCode switch
    {
        0x38 or 0x3C => (uint)NSEventModifierMask.ShiftKeyMask,
        0x3B or 0x3E => (uint)NSEventModifierMask.ControlKeyMask,
        0x3A or 0x3D => (uint)NSEventModifierMask.AlternateKeyMask,
        0x37 or 0x36 => (uint)NSEventModifierMask.CommandKeyMask,
        _ => 0,
    };
}
