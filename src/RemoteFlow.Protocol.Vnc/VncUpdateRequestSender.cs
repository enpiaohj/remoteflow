using MarcusW.VncClient;
using MarcusW.VncClient.Protocol;
using MarcusW.VncClient.Protocol.Implementation;
using MarcusW.VncClient.Protocol.Implementation.MessageTypes.Incoming;
using MarcusW.VncClient.Protocol.Implementation.Services.Communication;
using MarcusW.VncClient.Protocol.MessageTypes;
using MarcusW.VncClient.Protocol.Services;

namespace RemoteFlow.Protocol.Vnc;

internal sealed class VncUpdateRequestSender(RfbConnectionContext context) : RfbMessageSender(context), IRfbMessageSender
{
    private const int LargeRectanglePixels = 512 * 512;

    private readonly ProtocolState _state = context.GetState<ProtocolState>();
    private int _receiveThread;
    private Rectangle? _requestedRectangle;
    private CancellationToken _receiveCancellationToken;
    private long _earlyRequests;

    public long EarlyRequests => Interlocked.Read(ref _earlyRequests);

    public void BeginUpdate(CancellationToken cancellationToken)
    {
        _receiveCancellationToken = cancellationToken;
        Volatile.Write(ref _receiveThread, Environment.CurrentManagedThreadId);
    }

    public void EndUpdate()
    {
        Volatile.Write(ref _receiveThread, 0);
        _requestedRectangle = null;
        _receiveCancellationToken = default;
    }

    public void RequestBeforeDecoding(in Rectangle rectangle, in Size framebufferSize)
    {
        if (_requestedRectangle is not null || _state.ServerSupportsContinuousUpdates
            || _state.ContinuousUpdatesEnabled || (long)rectangle.Size.Width * rectangle.Size.Height < LargeRectanglePixels)
        {
            return;
        }

        // 收到上一个请求的矩形后，预发一条增量请求。与当前矩形的接收解码重叠。
        var wholeScreen = new Rectangle(Position.Origin, framebufferSize);
        base.EnqueueFramebufferUpdateRequest(wholeScreen, incremental: true, _receiveCancellationToken);
        _requestedRectangle = wholeScreen;
        Interlocked.Increment(ref _earlyRequests);
    }

    void IRfbMessageSender.EnqueueFramebufferUpdateRequest(Rectangle rectangle, bool incremental,
        CancellationToken cancellationToken)
    {
        // 协议库仍处理更新结束、分辨率变化及连续更新协商。只跳过本次已预发的同范围增量请求。
        if (incremental && Volatile.Read(ref _receiveThread) == Environment.CurrentManagedThreadId
            && _requestedRectangle == rectangle)
        {
            return;
        }

        base.EnqueueFramebufferUpdateRequest(rectangle, incremental, cancellationToken);
    }
}

internal sealed class VncFramebufferUpdateMessageType : FramebufferUpdateMessageType, IIncomingMessageType
{
    private readonly RfbConnectionContext _context;

    public VncFramebufferUpdateMessageType(RfbConnectionContext context) : base(context)
    {
        _context = context;
    }

    void IIncomingMessageType.ReadMessage(ITransport transport, CancellationToken cancellationToken)
    {
        if (_context.MessageSender is not VncUpdateRequestSender sender)
        {
            base.ReadMessage(transport, cancellationToken);
            return;
        }

        sender.BeginUpdate(cancellationToken);
        try
        {
            base.ReadMessage(transport, cancellationToken);
        }
        finally
        {
            sender.EndUpdate();
        }
    }
}
