using System.Collections.Immutable;
using System.Net.Sockets;
using MarcusW.VncClient;
using MarcusW.VncClient.Protocol;
using MarcusW.VncClient.Protocol.EncodingTypes;
using MarcusW.VncClient.Protocol.Implementation;
using MarcusW.VncClient.Protocol.Implementation.EncodingTypes.Pseudo;
using MarcusW.VncClient.Protocol.Implementation.MessageTypes.Incoming;
using MarcusW.VncClient.Protocol.Implementation.MessageTypes.Outgoing;
using MarcusW.VncClient.Protocol.MessageTypes;
using MarcusW.VncClient.Protocol.Services;
using MarcusW.VncClient.Rendering;
using Microsoft.Extensions.Logging;

namespace RemoteFlow.Protocol.Vnc;

internal sealed class LowLatencyVncImplementation(ICursorHandler cursorHandler, bool requestUpdatesEarly, bool viaSshTunnel) : DefaultImplementation
{
    private VncBufferedTcpTransport? _tcpTransport;
    private VncUpdateRequestSender? _updateRequestSender;

    public long ReceivedBytes => _tcpTransport?.ReceivedBytes ?? 0;
    public long EarlyRequests => _updateRequestSender?.EarlyRequests ?? 0;
    public bool EarlyUpdatesEnabled => _updateRequestSender is not null;

    public override IImmutableSet<IMessageType> CreateMessageTypesCollection(RfbConnectionContext context)
    {
        // 第一帧就可能包含光标形状，发送 SetEncodings 之前安装本地处理器。
        context.Connection.CursorHandler = cursorHandler;
        var messages = base.CreateMessageTypesCollection(context);
        messages = messages.Remove(messages.OfType<SetEncodingsMessageType>().Single())
            .Add(new SetEncodingsWithDisplayOptions(context));

        if (requestUpdatesEarly)
        {
            messages = messages.Remove(messages.OfType<FramebufferUpdateMessageType>().Single())
                .Add(new VncFramebufferUpdateMessageType(context));
        }

        return messages;
    }

    public override IImmutableSet<IEncodingType> CreateEncodingTypesCollection(RfbConnectionContext context)
        => base.CreateEncodingTypesCollection(context)
            .Select(encoding => encoding is IFrameEncodingType frame ? new TrackedFrameEncoding(frame, context) : encoding)
            .ToImmutableHashSet();

    public override IRfbMessageSender CreateMessageSender(RfbConnectionContext context)
    {
        _updateRequestSender = null;
        // SSH 隧道已由 SSH.NET 缓冲，双层预发无收益；Apple 屏幕共享有兼容性问题。
        if (!requestUpdatesEarly || viaSshTunnel)
        {
            return base.CreateMessageSender(context);
        }

        // 内置屏幕共享出现过预发后仍能传图、键鼠无响应的兼容性问题。
        if (_tcpTransport?.IsAppleScreenSharing == true)
        {
            context.Connection.LoggerFactory.CreateLogger<LowLatencyVncImplementation>()
                .LogInformation("检测到 Apple 屏幕共享（RFB 003.889），使用常规画面请求");
            return base.CreateMessageSender(context);
        }

        return _updateRequestSender = new VncUpdateRequestSender(context);
    }

    public override ITransportConnector CreateTransportConnector(RfbConnectionContext context)
        => new LowLatencyTcpConnector(this, base.CreateTransportConnector(context),
            context.Connection.LoggerFactory.CreateLogger<LowLatencyVncImplementation>(),
            viaSshTunnel);

    private sealed class SetEncodingsWithDisplayOptions(RfbConnectionContext context) : SetEncodingsMessageType, IOutgoingMessageType
    {
        void IOutgoingMessageType.WriteToTransport(
            IOutgoingMessage<IOutgoingMessageType> message, ITransport transport, CancellationToken cancellationToken)
        {
            // 2.0.7 的初始列表遗漏了压缩等级。沿用库原有编码顺序和序列化，在同一条消息补上该项。
            if (message is SetEncodingsMessage encodings && context.SupportedEncodingTypes is { } available)
            {
                var advertised = encodings.SupportedEncodingTypes;
                if (context.Connection.Parameters.PreferredCompressionLevel >= 0
                    && available.OfType<CompressionLevelEncodingType>().FirstOrDefault() is { } compression)
                {
                    advertised = advertised.Add(compression);
                }

                if (available.OfType<CursorEncodingType>().FirstOrDefault() is { } cursor)
                {
                    advertised = advertised.Add(cursor);
                }

                message = new SetEncodingsMessage(advertised);
            }

            base.WriteToTransport(message, transport, cancellationToken);
        }
    }

    /// <summary>沿用协议库的解码器，只在成功写入后登记原有 RFB 矩形。</summary>
    private sealed class TrackedFrameEncoding(IFrameEncodingType encoding, RfbConnectionContext context) : IFrameEncodingType
    {
        public int Id => encoding.Id;
        public string Name => encoding.Name;
        public int Priority => encoding.Priority;
        public bool GetsConfirmed => encoding.GetsConfirmed;
        public Color VisualizationColor => encoding.VisualizationColor;

        public void ReadFrameEncoding(Stream transportStream, IFramebufferReference? targetFramebuffer,
            in Rectangle rectangle, in Size remoteFramebufferSize, in PixelFormat remoteFramebufferFormat)
        {
            var tracked = targetFramebuffer as VncRenderTarget.FramebufferReference;
            try
            {
                if (encoding.Id != (int)WellKnownEncodingType.CopyRect
                    && context.MessageSender is VncUpdateRequestSender sender)
                {
                    sender.RequestBeforeDecoding(rectangle, remoteFramebufferSize);
                }

                encoding.ReadFrameEncoding(transportStream, targetFramebuffer, rectangle, remoteFramebufferSize, remoteFramebufferFormat);
                tracked?.RecordRegion(rectangle);
            }
            catch
            {
                tracked?.Abort();
                throw;
            }
        }
    }

    private sealed class LowLatencyTcpConnector(LowLatencyVncImplementation owner, ITransportConnector connector, ILogger logger, bool viaSshTunnel) : ITransportConnector
    {
        public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
        {
            // 沿用库的连接超时、取消和 TCP keep-alive。小按键包无需等待 TCP 合并后再发。
            var transport = await connector.ConnectAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (transport.Stream is not NetworkStream stream)
                {
                    return transport;
                }

                try
                {
                    stream.Socket.NoDelay = true;
                }
                catch (SocketException ex)
                {
                    logger.LogDebug(ex, "VNC 无法启用 TCP_NODELAY");
                }

                // SSH 隧道已由 SSH.NET 做了分段缓冲，双层包装只增加开销。
                if (viaSshTunnel)
                {
                    return transport;
                }

                var bufferedTransport = new VncBufferedTcpTransport(transport, stream);
                owner._tcpTransport = bufferedTransport;
                return bufferedTransport;
            }
            catch
            {
                transport.Dispose();
                throw;
            }
        }
    }
}
