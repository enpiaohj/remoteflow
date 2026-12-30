namespace RemoteFlow.Core.WinStream;

/// <summary>
/// Windows 高速画面会话对外控制接口（供 Presentation 层与 WPF 视图调用，平台无关）。
/// </summary>
public interface IWinStreamSessionControl
{
    WinStreamQuality CurrentQuality { get; }
    WinStreamMouseMode MouseMode { get; }
    string TransportMode { get; }
    string ActiveCodec { get; }
    string EncoderName { get; }
    bool IsHardwareEncode { get; }
    int RemoteWidth { get; }
    int RemoteHeight { get; }
    int DisplayCount { get; }
    int ActiveDisplay { get; }
    long UdpFecRecovered { get; }
    long UdpLostFrames { get; }

    event Action<WinStreamStats>? StatsUpdated;
    event Action<WinStreamMouseMode>? MouseModeChanged;
    event Action<bool>? RemoteCursorHiddenHintChanged;
    event Action<string>? NoticeRaised;
    /// <summary>被控端编码分辨率变化（hello_ack / stats 纠正）时触发，供视图即时下发 expectedSize 给播放器。</summary>
    event Action<int, int>? VideoSizeChanged;

    Task SetQualityAsync(WinStreamQuality quality, CancellationToken ct = default);
    void SetMouseMode(WinStreamMouseMode mode);
    Task RequestKeyFrameAsync(CancellationToken ct = default);
    Task SwitchDisplayAsync(int displayIndex, CancellationToken ct = default);
    /// <summary>把客户端视口上限（物理像素）转发给被控端，编码尺寸实时跟随窗口缩放（0 = 不限制）。</summary>
    Task SetViewportLimitAsync(int maxWidth, int maxHeight, CancellationToken ct = default);
    void SendRelativeMouseDelta(short dx, short dy, byte buttonMask = 0, byte buttonEdge = 0, short wheelDelta = 0);
    void SendAbsoluteMouse(double normX, double normY, byte buttonMask, byte buttonEdge, short wheelDelta = 0);
    void SendKeyboardEvent(ushort scanCode, bool isExtended, bool isKeyUp);
    void ReleaseAllInputs();
    bool IsAudioMuted => false;
    Task SetAudioMutedAsync(bool muted, CancellationToken ct = default) => Task.CompletedTask;
    int TargetFps => 0;
    bool SingleLayerHighRefresh => false;
    bool AdaptResolution => true;
    Task SetRefreshRateAsync(int targetFps, CancellationToken ct = default) => Task.CompletedTask;
    Task SetSingleLayerHighRefreshAsync(bool enabled, CancellationToken ct = default) => Task.CompletedTask;
    Task SetAdaptResolutionAsync(bool enabled, int targetWidth = 0, int targetHeight = 0, double scaleFactor = 1.0, CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>
/// 被控端 Windows 高速画面宿主引擎抽象（实现在 <c>RemoteFlow.Infrastructure.Windows</c>）：
/// 直接挂接已打通的加密 P2P UDP 链路，无需中间回环 TCP。
/// </summary>
public interface IWinStreamHostSessionFactory
{
    bool IsSupported { get; }

    /// <summary>
    /// 启动一条面向单次入站 P2P 隧道的高速画面采集编码与输入注入会话。
    /// 返回的 <see cref="IAsyncDisposable"/> 由调用方在隧道结束时释放。
    /// </summary>
    /// <param name="subscribeControlStreams">
    /// 订阅控制端打开的控制流（可靠、有序、双向的 <see cref="Stream"/>，承载 hello / 输入 / 配置 / 统计等消息）。
    /// 未接上控制流前，会话仍可从原始 UDP 数据报通道接收控制消息并回发。
    /// </param>
    IAsyncDisposable AttachHostSession(
        Guid sessionId,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> sendRawDatagramAsync,
        Action<Action<byte, ReadOnlyMemory<byte>>> subscribeRawDatagrams,
        Action<string>? onHostNotice = null,
        Action<Action<Stream>>? subscribeControlStreams = null,
        Action<Action<Stream>>? subscribeFileStreams = null);
}
