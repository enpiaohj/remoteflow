using System.Diagnostics;
using MarcusW.VncClient;
using MarcusW.VncClient.Protocol.Implementation.MessageTypes.Outgoing;
using Microsoft.Extensions.Logging;
using ConnectionState = RemoteFlow.Core.Models.ConnectionState;

namespace RemoteFlow.Protocol.Vnc;

public sealed partial class VncSession
{
    private static readonly TimeSpan PointerMoveInterval = TimeSpan.FromMilliseconds(16);

    private readonly Lock _pointerSync = new();
    private Timer? _pointerMoveTimer;
    private bool _pointerMoveScheduled;
    private long? _lastPointerMove;
    private (Position Position, MouseButtons Buttons)? _pendingPointerMove;

    private bool CanSendInput => !_closing && State == ConnectionState.Connected && !Profile.Vnc.ViewOnly;

    /// <summary>高频移动只保留最近的位置，包括同一按键状态下的拖动。</summary>
    public void SendPointerMove(Position position, MouseButtons buttons)
    {
        lock (_pointerSync)
        {
            if (!CanSendInput)
            {
                return;
            }

            _pendingPointerMove = (position, buttons);
            SendPointerMoveWhenDue();
        }
    }

    /// <summary>立即发送点击、释放或滚轮事件，并保留之前的最后一次移动。</summary>
    public void SendPointerEvent(Position position, MouseButtons buttons)
    {
        lock (_pointerSync)
        {
            if (!CanSendInput)
            {
                return;
            }

            FlushPointerMove();
            EnqueuePointerEvent(position, buttons);
        }
    }

    private void SendPointerMoveWhenDue()
    {
        if (_pendingPointerMove is null || !CanSendInput)
        {
            return;
        }

        var remaining = _lastPointerMove is { } last
            ? PointerMoveInterval - Stopwatch.GetElapsedTime(last)
            : TimeSpan.Zero;
        if (remaining <= TimeSpan.Zero)
        {
            FlushPointerMove();
        }
        else if (!_pointerMoveScheduled)
        {
            _pointerMoveTimer ??= new Timer(OnPointerMoveTimer);
            _pointerMoveScheduled = true;
            _pointerMoveTimer.Change(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)),
                Timeout.InfiniteTimeSpan);
        }
    }

    private void OnPointerMoveTimer(object? state)
    {
        lock (_pointerSync)
        {
            _pointerMoveScheduled = false;
            SendPointerMoveWhenDue();
        }
    }

    private void FlushPointerMove()
    {
        if (_pendingPointerMove is { } pending)
        {
            _pendingPointerMove = null;
            _lastPointerMove = Stopwatch.GetTimestamp();
            EnqueuePointerEvent(pending.Position, pending.Buttons);
        }
    }

    private void EnqueuePointerEvent(Position position, MouseButtons buttons)
    {
        var observeWrite = buttons != MouseButtons.None && _logger.IsEnabled(LogLevel.Debug)
            && Interlocked.Exchange(ref _observedPointerWrite, 1) == 0;
        var ok = TryEnqueue(new PointerEventMessage(position, buttons), observeWrite);
        _logger.LogTrace(
            "[VNC INPUT] PointerEvent mask=0x{mask:x2} pos={position} -> {result}",
            (int)buttons, position, ok ? "SEND OK" : "SEND FAILED");
    }

    private void StopPointerMoves()
    {
        lock (_pointerSync)
        {
            _pendingPointerMove = null;
            _pointerMoveTimer?.Dispose();
            _pointerMoveTimer = null;
            _pointerMoveScheduled = false;
        }
    }
}
