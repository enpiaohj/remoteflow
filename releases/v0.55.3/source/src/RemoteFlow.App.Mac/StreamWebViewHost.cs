using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AppKit;
using CoreGraphics;
using Foundation;
using WebKit;

namespace RemoteFlow.App.Mac;

/// <summary>
/// 高速画面会话视图（<see cref="WinStreamSessionView"/> / <see cref="MacStreamSessionView"/>）向顶栏暴露的轻量控制接口 ——
/// 对齐 Windows 版 <c>MainWindow.xaml</c> 的「会话工具内嵌标题栏右侧、内容区零额外占行」设计。
/// </summary>
public interface IFastStreamSessionController
{
    bool IsConnected { get; }
    bool IsFailed { get; }
    /// <summary>顶栏状态条短文本（如「内网 UDP 1ms」「P2P UDP 27ms」）。</summary>
    string LinkBadgeText { get; }
    string FullTelemetryText { get; }
    int QualityIndex { get; }
    string[] QualityLabels { get; }
    /// <summary>顶栏画质短标签（如「超清 · 60Hz」「均衡 · 60Hz」）。</summary>
    string CurrentQualityBadgeLabel { get; }
    bool IsFitMode { get; }
    bool IsAdaptResolution { get; }
    string ResolutionPreset { get; }
    int DisplayScalePercent { get; }
    int ResolvedAutoDisplayScalePercent { get; }
    bool HasMultipleDisplays { get; }
    bool SupportsCtrlAltDel { get; }
    string FallbackStandardLabel { get; }

    event Action? SessionChromeUpdated;

    FastStreamQualitySnapshot GetQualitySnapshot();
    void SelectQuality(int index);
    void SetFitMode(bool fit);
    void ToggleScaleMode();
    void ToggleAdaptResolution();
    void SetResolutionMode(bool adaptResolution, string preset);
    void SetDisplayScalePercent(int percent);
    void RefreshKeyFrame();
    void CycleDisplay();
    void SendCtrlAltDel();
    void RequestFallbackStandard();
    void RequestReconnect();
    void RequestFullScreen();
}

/// <summary>
/// 高速画面（WinStream / MacStream）共用的 <see cref="WKWebView"/> 宿主：
/// <list type="bullet">
///   <item>通过本机回环安全上下文 <c>http://127.0.0.1:&lt;port&gt;/&lt;token&gt;/index.html</c> 加载打包在 <c>Resources/MacStream/</c>
///         的 WebCodecs + WebGL2 播放器（Apple WebKit 要求 <c>isSecureContext === true</c> 才暴露 <c>VideoDecoder</c>，
///         自定义协议 <c>rfstream://</c> 会导致 <c>VideoDecoder === undefined</c> 而无法解码）；</item>
///   <item>注入轻量 <c>window.chrome.webview</c> 桥接脚本，零修改复用 Windows 版 <c>player.js</c> 与 <c>decoder-worker.js</c>；</item>
///   <item>转发前端错误与诊断日志，确保任何解码或连接异常都可观测。</item>
/// </list>
/// </summary>
internal sealed class StreamWebViewHost : NSView
{
    private readonly FileDropWKWebView _webView;
    private readonly MessageBridge _bridge;
    private volatile bool _tornDown;

    public event Action<JsonElement>? MessageReceived;
    public event Action<IReadOnlyList<string>>? FilesDropped;

    public StreamWebViewHost()
    {
        TranslatesAutoresizingMaskIntoConstraints = false;
        WantsLayer = true;
        Layer!.BackgroundColor = NSColor.FromRgb(12 / 255f, 13 / 255f, 16 / 255f).CGColor;

        var config = new WKWebViewConfiguration();
        _bridge = new MessageBridge(this);
        config.UserContentController.AddScriptMessageHandler(_bridge, "rfstream");

        // 将 Windows WebView2 的 window.chrome.webview API 透明映射到 WKWebView，并捕获未处理错误便于诊断。
        const string shimJs = """
            (function() {
              const listeners = [];
              window.__rfDeliver = function(payload) {
                let data = payload;
                if (typeof payload === 'string') {
                  try { data = JSON.parse(payload); } catch (_) {}
                }
                const ev = { data: data };
                for (const fn of listeners) {
                  try { fn(ev); } catch (e) { console.error(e); }
                }
              };
              window.chrome = window.chrome || {};
              window.chrome.webview = {
                postMessage: function(msg) {
                  const payload = typeof msg === 'string' ? msg : JSON.stringify(msg);
                  window.webkit.messageHandlers.rfstream.postMessage(payload);
                },
                addEventListener: function(type, fn) {
                  if (type === 'message' && typeof fn === 'function') listeners.push(fn);
                }
              };
              window.addEventListener('error', function(e) {
                try {
                  window.webkit.messageHandlers.rfstream.postMessage(JSON.stringify({
                    type: 'consoleError',
                    message: (e && e.message) ? (e.message + ' @ ' + (e.filename || '') + ':' + (e.lineno || 0)) : 'window error'
                  }));
                } catch (_) {}
              });
              window.addEventListener('unhandledrejection', function(e) {
                try {
                  window.webkit.messageHandlers.rfstream.postMessage(JSON.stringify({
                    type: 'consoleError',
                    message: 'unhandledrejection: ' + String(e && e.reason)
                  }));
                } catch (_) {}
              });
            })();
            """;
        config.UserContentController.AddUserScript(
            new WKUserScript(new NSString(shimJs), WKUserScriptInjectionTime.AtDocumentStart, isForMainFrameOnly: true));

        _webView = new FileDropWKWebView(new CGRect(0, 0, 800, 500), config, paths => FilesDropped?.Invoke(paths))
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        _webView.SetValueForKey(NSNumber.FromBoolean(false), new NSString("drawsBackground"));

        AddSubview(_webView);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _webView.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
            _webView.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
            _webView.TopAnchor.ConstraintEqualTo(TopAnchor),
            _webView.BottomAnchor.ConstraintEqualTo(BottomAnchor),
        });

        var indexUrl = LoopbackStreamAssetServer.Instance.IndexUrl;
        _webView.LoadRequest(new NSUrlRequest(new NSUrl(indexUrl)));
    }

    public void PostJson(object payload)
    {
        if (_tornDown) return;
        var json = JsonSerializer.Serialize(payload);
        PostRawJson(json);
    }

    public void PostRawJson(string json)
    {
        if (_tornDown || string.IsNullOrEmpty(json)) return;
        // 合法 JSON 对象/数组直接作为 JS 字面量入参，省去 C# 二次 JSON 字符串转义与 JS 端二次 JSON.parse。
        var arg = (json[0] == '{' || json[0] == '[') ? json : JsonSerializer.Serialize(json);
        var script = $"window.__rfDeliver && window.__rfDeliver({arg});";
        if (NSThread.IsMain)
        {
            if (!_tornDown)
                _webView.EvaluateJavaScript(script, (_, _) => { });
        }
        else
        {
            NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            {
                if (_tornDown) return;
                _webView.EvaluateJavaScript(script, (_, _) => { });
            });
        }
    }

    public void FocusWeb() => Window?.MakeFirstResponder(_webView);

    public void Teardown()
    {
        if (_tornDown) return;
        _tornDown = true;
        try
        {
            _webView.EvaluateJavaScript("window.__rfDeliver && window.__rfDeliver({\"type\":\"stop\"});", (_, _) => { });
            _webView.Configuration.UserContentController.RemoveScriptMessageHandler("rfstream");
            _webView.Configuration.UserContentController.RemoveAllUserScripts();
            _webView.StopLoading();
            _webView.LoadHtmlString(string.Empty, null);
        }
        catch { }
    }

    private sealed class FileDropWKWebView : WKWebView
    {
        private readonly Action<IReadOnlyList<string>> _onFilesDropped;
        private bool _dragHasFiles;

        public FileDropWKWebView(CGRect frame, WKWebViewConfiguration config, Action<IReadOnlyList<string>> onFilesDropped)
            : base(frame, config)
        {
            _onFilesDropped = onFilesDropped;
            RegisterForDraggedTypes([StreamClipboardSyncTracker.PasteboardTypeFileUrl, "NSFilenamesPboardType"]);
        }

        public override NSDragOperation DraggingEntered(INSDraggingInfo sender)
        {
            _dragHasFiles = StreamClipboardSyncTracker.ExtractFilePaths(sender.DraggingPasteboard).Count > 0;
            return _dragHasFiles ? NSDragOperation.Copy : base.DraggingEntered(sender);
        }

        public override NSDragOperation DraggingUpdated(INSDraggingInfo sender)
            => _dragHasFiles ? NSDragOperation.Copy : base.DraggingUpdated(sender);

        public override void DraggingExited(INSDraggingInfo? sender)
        {
            _dragHasFiles = false;
            base.DraggingExited(sender);
        }

        public override bool PerformDragOperation(INSDraggingInfo sender)
        {
            _dragHasFiles = false;
            var paths = StreamClipboardSyncTracker.ExtractFilePaths(sender.DraggingPasteboard);
            var files = paths.Where(p => !Directory.Exists(p) && File.Exists(p)).ToList();
            if (files.Count > 0)
            {
                _onFilesDropped(files);
                return true;
            }
            return base.PerformDragOperation(sender);
        }
    }

    private sealed class MessageBridge(StreamWebViewHost owner) : NSObject, IWKScriptMessageHandler
    {
        public void DidReceiveScriptMessage(WKUserContentController userContentController, WKScriptMessage message)
        {
            if (owner._tornDown) return;
            var raw = message.Body?.ToString();
            if (string.IsNullOrWhiteSpace(raw)) return;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                owner.MessageReceived?.Invoke(doc.RootElement);
            }
            catch { }
        }
    }

    /// <summary>
    /// 进程级单例回环静态资源服务器（仅监听 <c>127.0.0.1:0</c> + 128 位随机路径令牌），
    /// 为 <see cref="WKWebView"/> 提供符合 W3C Secure Contexts 规范的 <c>http://127.0.0.1</c> 来源，
    /// 使 Apple VideoToolbox WebCodecs (<c>VideoDecoder</c>) 与 <c>OffscreenCanvas</c> WebGL2 完整生效。
    /// </summary>
    private sealed class LoopbackStreamAssetServer
    {
        public static LoopbackStreamAssetServer Instance { get; } = new();

        private static readonly HashSet<string> AllowedFiles = new(StringComparer.OrdinalIgnoreCase)
        {
            "index.html",
            "player.js",
            "decoder-worker.js",
        };

        private readonly TcpListener _listener;
        private readonly string _token;
        private readonly string _assetDir;

        public string IndexUrl { get; }

        private LoopbackStreamAssetServer()
        {
            _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var resRoot = NSBundle.MainBundle.ResourcePath ?? AppContext.BaseDirectory;
            var candidate = Path.Combine(resRoot, "MacStream");
            _assetDir = Directory.Exists(candidate)
                ? candidate
                : Path.Combine(AppContext.BaseDirectory, "MacStream");

            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start(backlog: 16);
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            IndexUrl = $"http://127.0.0.1:{port}/{_token}/index.html";

            _ = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (true)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    _ = Task.Run(() => HandleClientAsync(client));
                }
                catch
                {
                    await Task.Delay(100).ConfigureAwait(false);
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var ioCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var ct = ioCts.Token;
                    using var stream = client.GetStream();
                    var buf = new byte[4096];
                    var read = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                    if (read <= 0) return;

                    var reqLine = Encoding.ASCII.GetString(buf, 0, read).Split('\n')[0].Trim();
                    var parts = reqLine.Split(' ');
                    if (parts.Length < 2 || !string.Equals(parts[0], "GET", StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteErrorAsync(stream, 405, "Method Not Allowed", ct).ConfigureAwait(false);
                        return;
                    }

                    var rawPath = parts[1].Split('?')[0];
                    var prefix = $"/{_token}/";
                    if (!rawPath.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        await WriteErrorAsync(stream, 403, "Forbidden", ct).ConfigureAwait(false);
                        return;
                    }

                    var fileName = rawPath[prefix.Length..];
                    if (string.IsNullOrEmpty(fileName)) fileName = "index.html";
                    if (!AllowedFiles.Contains(fileName))
                    {
                        await WriteErrorAsync(stream, 404, "Not Found", ct).ConfigureAwait(false);
                        return;
                    }

                    var fullPath = Path.Combine(_assetDir, fileName);
                    if (!File.Exists(fullPath))
                    {
                        await WriteErrorAsync(stream, 404, "Not Found", ct).ConfigureAwait(false);
                        return;
                    }

                    var body = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
                    var mime = Path.GetExtension(fileName).ToLowerInvariant() switch
                    {
                        ".html" => "text/html; charset=utf-8",
                        ".js" => "application/javascript; charset=utf-8",
                        ".css" => "text/css; charset=utf-8",
                        _ => "application/octet-stream",
                    };

                    var header =
                        $"HTTP/1.1 200 OK\r\n" +
                        $"Content-Type: {mime}\r\n" +
                        $"Content-Length: {body.Length}\r\n" +
                        $"Cache-Control: no-store\r\n" +
                        $"Connection: close\r\n\r\n";
                    var headerBytes = Encoding.ASCII.GetBytes(header);
                    await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
                    await stream.WriteAsync(body, ct).ConfigureAwait(false);
                }
                catch { }
            }
        }

        private static async Task WriteErrorAsync(NetworkStream stream, int code, string reason, CancellationToken ct)
        {
            var resp = $"HTTP/1.1 {code} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(resp), ct).ConfigureAwait(false);
        }
    }
}
