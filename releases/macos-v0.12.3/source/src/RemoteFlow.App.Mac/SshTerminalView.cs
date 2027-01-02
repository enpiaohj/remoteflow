using System.Text.Json;
using System.Threading.Channels;
using AppKit;
using CoreGraphics;
using Foundation;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Presentation.Terminal;
using RemoteFlow.Protocol.Ssh;
using WebKit;

namespace RemoteFlow.App.Mac;

/// <summary>
/// SSH 会话视图：<see cref="WKWebView"/> 承载 xterm.js 终端（复用 Presentation 的
/// <c>terminal.html</c> 前端）。
/// <para>
/// 数据流：远端字节（<see cref="SshSession.DataReceived"/>，协议线程）→ 主线程按帧合批 →
/// <c>window.rfTerminal.write(base64)</c>；页面 <c>post({type:'input'|'resize'|…})</c>
/// 经 <c>window.webkit.messageHandlers.remoteflow</c> 回到 <see cref="Bridge"/> →
/// 后台串行泵 <see cref="SshSession.SendInput"/>（不占 UI 线程，避免按键掉字 / 卡顿）。
/// </para>
/// </summary>
public sealed class SshTerminalView : NSView
{
    private readonly SshSession _session;
    private readonly WKWebView _web;
    private readonly NSTextField _status;
    private readonly NSButton _reconnect;
    private readonly Bridge _bridge; // 强引用：防止 ObjC 侧回调时托管桥被 GC。

    /// <summary>会话断开后用户点「重新连接」。宿主据此对同一 Profile 重开会话。</summary>
    public event EventHandler? ReconnectRequested;

    public RemoteFlow.Core.Models.ConnectionProfile Profile => _session.Profile;

    // 入向：协议线程写入、主线程按需合批取走（空闲时零定时器唤醒，不阻碍 App Nap）。
    private readonly object _rxLock = new();
    private readonly List<byte> _rx = new();
    private int _rxFlushPending;
    private NSTimer? _rxCoalesceTimer;
    private long _lastFlushTicks;

    // 出向：主线程投递、后台单线程串行发送，保证顺序且不阻塞 UI。
    private readonly Channel<byte[]> _outbound =
        Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });

    private bool _webReady;
    private volatile bool _detached;
    private readonly bool _verify = Environment.GetEnvironmentVariable("RF_VERIFY") == "1";

    public SshTerminalView(SshSession session)
    {
        _session = session;
        TranslatesAutoresizingMaskIntoConstraints = false;
        WantsLayer = true;
        // 对齐 Windows Bg.Session (#12131A)，且在 xterm.js 就绪前隐藏 WKWebView 避免白屏闪烁。
        Layer!.BackgroundColor = NSColor.FromSrgb(0x12 / 255f, 0x13 / 255f, 0x1A / 255f, 1f).CGColor;

        var config = new WKWebViewConfiguration();
        _bridge = new Bridge(this);
        config.UserContentController.AddScriptMessageHandler(_bridge, "remoteflow");

        _web = new WKWebView(new CGRect(0, 0, 640, 400), config)
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
            Hidden = true,
        };
        _web.SetValueForKey(NSNumber.FromBoolean(false), new NSString("drawsBackground"));

        _status = new NSTextField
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

        AddSubview(_web);
        AddSubview(_status);
        AddSubview(_reconnect);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _web.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
            _web.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
            _web.TopAnchor.ConstraintEqualTo(TopAnchor),
            _web.BottomAnchor.ConstraintEqualTo(BottomAnchor),
            _status.CenterXAnchor.ConstraintEqualTo(CenterXAnchor),
            _status.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            _reconnect.CenterXAnchor.ConstraintEqualTo(CenterXAnchor),
            _reconnect.TopAnchor.ConstraintEqualTo(_status.BottomAnchor, 12),
        });

        _session.DataReceived += OnDataReceived;
        _session.StateChanged += OnStateChanged;

        _ = PumpOutboundAsync();

        var dir = TerminalAssetStore.EnsureAvailable();
        var html = Path.Combine(dir, "terminal.html");
        _web.LoadFileUrl(NSUrl.FromFilename(html), NSUrl.FromFilename(dir));
    }

    public override bool AcceptsFirstResponder() => true;

    public override bool BecomeFirstResponder() => Window?.MakeFirstResponder(_web) ?? false;

    public override void ViewDidMoveToWindow()
    {
        base.ViewDidMoveToWindow();
        // 让 WKWebView 成为窗口第一响应者，键盘事件直达终端，避免首击需先点一下。
        FocusWeb();
    }

    private void FocusWeb()
    {
        Window?.MakeFirstResponder(_web);
        if (_webReady)
        {
            _web.EvaluateJavaScript("window.rfTerminal && window.rfTerminal.focus()", (_, _) => { });
        }
    }

    /// <summary>由宿主在视图移出详情区时调用，解开会话回调、WKUserContentController 强引用环与后台泵。</summary>
    public void Detach()
    {
        if (_detached) return;
        _detached = true;
        _session.DataReceived -= OnDataReceived;
        _session.StateChanged -= OnStateChanged;
        _outbound.Writer.TryComplete();
        _rxCoalesceTimer?.Invalidate();
        _rxCoalesceTimer = null;
        try
        {
            _web.Configuration.UserContentController.RemoveScriptMessageHandler("remoteflow");
            _web.StopLoading();
            _web.LoadHtmlString(string.Empty, null);
        }
        catch { }
    }

    // ── 远端 → 终端（按需合批）────────────────────────────────────
    private void OnDataReceived(object? sender, byte[] data)
    {
        if (_detached) return;
        lock (_rxLock)
        {
            // 上限保护：极端刷屏时丢最旧的，优先保证响应而非完整回放。
            if (_rx.Count + data.Length > 1_048_576)
            {
                _rx.Clear();
            }

            _rx.AddRange(data);
        }

        if (Interlocked.CompareExchange(ref _rxFlushPending, 1, 0) == 0)
        {
            NSApplication.SharedApplication.BeginInvokeOnMainThread(ScheduleOrFlushInbound);
        }
    }

    private void ScheduleOrFlushInbound()
    {
        if (_detached || !_webReady)
        {
            Volatile.Write(ref _rxFlushPending, 0);
            return;
        }

        var elapsed = Environment.TickCount64 - _lastFlushTicks;
        if (elapsed >= 16)
        {
            Volatile.Write(ref _rxFlushPending, 0);
            FlushInbound();
            return;
        }

        if (_rxCoalesceTimer is null)
        {
            var delayMs = Math.Max(1, 16 - elapsed);
            _rxCoalesceTimer = NSTimer.CreateTimer(TimeSpan.FromMilliseconds(delayMs), _ =>
            {
                _rxCoalesceTimer = null;
                Volatile.Write(ref _rxFlushPending, 0);
                FlushInbound();
            });
            NSRunLoop.Main.AddTimer(_rxCoalesceTimer, NSRunLoopMode.Common);
        }
    }

    private void FlushInbound()
    {
        if (_detached || !_webReady)
        {
            return;
        }

        byte[] chunk;
        lock (_rxLock)
        {
            if (_rx.Count == 0)
            {
                return;
            }

            chunk = _rx.ToArray();
            _rx.Clear();
            if (_rx.Capacity > 65_536)
            {
                _rx.Capacity = 16_384;
            }
        }

        _lastFlushTicks = Environment.TickCount64;

        if (_verify)
        {
            var preview = System.Text.Encoding.UTF8.GetString(chunk);
            if (preview.Length > 120)
            {
                preview = preview[..120] + "…";
            }

            Console.WriteLine(
                $"[RF][rx] {chunk.Length}B \"{preview.Replace("\n", "\\n").Replace("\r", "\\r").Replace("\x1b", "\\e")}\"");
        }

        var payload = Convert.ToBase64String(chunk);
        Eval($"window.rfTerminal && window.rfTerminal.write('{payload}')");
    }

    private void OnStateChanged(object? sender, SessionStateChangedEventArgs e)
    {
        if (_detached) return;
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_detached) return;
            if (e.NewState is ConnectionState.Failed or ConnectionState.Disconnected or ConnectionState.Closed)
            {
                var what = e.NewState switch
                {
                    ConnectionState.Failed => "连接失败",
                    ConnectionState.Disconnected => "会话已断开",
                    _ => "会话已结束",
                };
                var reason = _session.ErrorMessage
                    ?? (_session.ErrorCode == ConnectionErrorCode.None
                        ? null
                        : RemoteFlow.Presentation.ConnectionErrorText.Title(_session.ErrorCode));
                _status.StringValue = reason is null ? what : $"{what}：{reason}";
                _status.Hidden = false;
                _reconnect.Hidden = false;
            }
        });
    }

    private void Eval(string js)
    {
        if (_detached || !_webReady)
        {
            return;
        }

        _web.EvaluateJavaScript(js, (_, _) => { });
    }

    // ── 出向：后台串行发送 ─────────────────────────────────────────
    private async Task PumpOutboundAsync()
    {
        var reader = _outbound.Reader;
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                if (!reader.TryRead(out var first))
                {
                    continue;
                }

                byte[] payload;
                if (!reader.TryRead(out var second))
                {
                    payload = first;
                }
                else
                {
                    using var ms = new MemoryStream(first.Length + second.Length);
                    ms.Write(first, 0, first.Length);
                    ms.Write(second, 0, second.Length);
                    while (reader.TryRead(out var more))
                    {
                        ms.Write(more, 0, more.Length);
                    }
                    payload = ms.ToArray();
                }

                if (payload.Length == 0)
                {
                    continue;
                }

                try
                {
                    _session.SendInput(payload);
                }
                catch
                {
                    // 单批发送失败不影响后续输入。
                }
            }
        }
        catch
        {
            // 通道关闭 / 视图销毁，正常结束。
        }
    }

    // ── 页面 → 宿主 ────────────────────────────────────────────
    private void HandleMessage(string body)
    {
        if (_detached || string.IsNullOrWhiteSpace(body))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var tp) ? tp.GetString() : null;
            switch (type)
            {
                case "ready":
                    _webReady = true;
                    _web.Hidden = false;
                    _status.Hidden = true;
                    FocusWeb();
                    FlushInbound();
                    break;

                case "input":
                {
                    var b64 = root.TryGetProperty("data", out var dp) ? dp.GetString() : null;
                    if (!string.IsNullOrEmpty(b64))
                    {
                        try
                        {
                            var bytes = Convert.FromBase64String(b64);
                            if (_verify)
                            {
                                var seq = root.TryGetProperty("seq", out var sp) ? sp.ToString() : "";
                                Console.WriteLine(
                                    $"[RF][in] seq={seq} {bytes.Length}B \"{System.Text.Encoding.UTF8.GetString(bytes).Replace("\n", "\\n").Replace("\r", "\\r")}\"");
                            }

                            _outbound.Writer.TryWrite(bytes);
                        }
                        catch (FormatException)
                        {
                            // 非法负载丢弃。
                        }
                    }
                    break;
                }

                case "paste-intercepted":
                {
                    var text = root.TryGetProperty("text", out var txt) ? txt.GetString() : null;
                    if (!string.IsNullOrEmpty(text))
                    {
                        _outbound.Writer.TryWrite(System.Text.Encoding.UTF8.GetBytes(text));
                    }
                    break;
                }

                case "resize":
                {
                    var cols = root.TryGetProperty("cols", out var cp) && cp.TryGetInt32(out var cv) ? cv : 0;
                    var rows = root.TryGetProperty("rows", out var rp) && rp.TryGetInt32(out var rv) ? rv : 0;
                    var w = root.TryGetProperty("width", out var wp) && wp.TryGetInt32(out var wv) ? wv : 0;
                    var h = root.TryGetProperty("height", out var hp) && hp.TryGetInt32(out var hv) ? hv : 0;
                    if (cols > 0 && rows > 0)
                    {
                        _session.Resize(cols, rows, w, h);
                    }
                    break;
                }
            }
        }
        catch (JsonException)
        {
            // 非法 JSON 负载安全忽略。
        }
    }

    private sealed class Bridge : NSObject, IWKScriptMessageHandler
    {
        private readonly SshTerminalView _owner;
        public Bridge(SshTerminalView owner) => _owner = owner;

        public void DidReceiveScriptMessage(WKUserContentController userContentController, WKScriptMessage message)
        {
            if (message.Body is NSString s)
            {
                _owner.HandleMessage(s.ToString());
            }
        }
    }
}
