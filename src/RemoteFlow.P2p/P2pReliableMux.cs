using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace RemoteFlow.P2p;

/// <summary>
/// 运行在已打通加密 UDP 链路（<see cref="P2pPunchedLink"/>）之上的用户态可靠流复用器：
/// • 零虚拟网卡、免管理员权限，供 <see cref="P2pSessionRoute"/> 透明承载 RDP / SSH / VNC / SFTP；
/// • 1180 B MTU 安全分片 + 滑动发送窗口 + 累积确认 + SACK + 超时快速重传 + 有界乱序重组；
/// • 15 秒 NAT 保活 + 60 秒对端失联自动清理 + 主动 <see cref="P2pPacketType.SessionClose"/> 通知；
/// • <see cref="OpenStreamAsync"/> 带重传握手的可靠开流，弱网/4G 丢包不卡死。
/// </summary>
public sealed class P2pReliableMux : IAsyncDisposable
{
    private const int MaxChunkBytes = 1180;
    private const int MaxInFlightPerStream = 192;
    private const int MaxReorderSegments = 512;
    private const int MaxReadyChunks = 1024;
    private const int MaxRetransmitsPerTick = 32;
    private const int MaxStreamsPerMux = 64;
    private const int MaxServiceNameBytes = 32;
    private const int BaseRtoMs = 75;
    private const int MaxRtoMs = 1000;
    private const int MaxConsecutiveRetries = 18;
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DeadPeerTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan OpenStreamTimeout = TimeSpan.FromMilliseconds(3600);
    private static readonly TimeSpan OpenStreamRetryInterval = TimeSpan.FromMilliseconds(120);

    private readonly P2pPunchedLink _link;
    private readonly Func<uint, string, P2pMuxStream, Task>? _onIncomingStream;
    private readonly Action? _onClosed;
    private readonly ILogger? _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<uint, P2pMuxStream> _streams = new();
    private readonly Task _recvLoop;
    private readonly Task _retransmitLoop;

    private int _nextStreamId;
    private long _lastPeerRecvTicks = Stopwatch.GetTimestamp();
    private long _lastSendTicks = Stopwatch.GetTimestamp();
    private int _closedNotified;
    private volatile bool _disposed;

    public P2pReliableMux(
        P2pPunchedLink link,
        bool isController,
        Func<uint, string, P2pMuxStream, Task>? onIncomingStream = null,
        ILogger? logger = null,
        Action? onClosed = null)
    {
        _link = link;
        _onIncomingStream = onIncomingStream;
        _logger = logger;
        _onClosed = onClosed;
        // 控制端分配奇数流 Id，被控端分配偶数流 Id，彻底避免双端并发开流 Id 冲突。
        _nextStreamId = isController ? -1 : 0;

        // 统一保持 4MB UDP 收发缓冲（与 P2pCandidateGatherer 对齐），防止 4K/60fps 超清原画关键帧突发溢出内核队列。
        try
        {
            link.Socket.ReceiveBufferSize = 4 * 1024 * 1024;
            link.Socket.SendBufferSize = 4 * 1024 * 1024;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "无法设置 UDP 收发缓冲区大小（4MB），可能影响高速画面稳定性");
        }

        _recvLoop = Task.Run(ReceiveLoopAsync);
        _retransmitLoop = Task.Run(RetransmitAndKeepAliveLoopAsync);
    }

    public P2pPunchedLink Link => _link;

    /// <summary>收到非可靠流直通数据报（<c>0x50–0x53</c>：视频分片、音频帧、二进制极速输入与媒体控制）时触发。</summary>
    public event Action<byte, ReadOnlyMemory<byte>>? RawDatagramReceived;

    /// <summary>经已打通的 AES-256-GCM 加密 UDP 链路直发原始数据报（绕过有序流队头阻塞，供高速画面与游戏鼠标使用）。</summary>
    public ValueTask SendRawDatagramAsync(ReadOnlyMemory<byte> plaintextPacket, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return SendEncryptedTrackedAsync(plaintextPacket, ct);
    }

    /// <summary>打开一条到对端指定白名单服务（如 "rdp" / "ssh" / "vnc"）的可靠字节流（带 StreamOpen 重传握手）。</summary>
    public async Task<P2pMuxStream> OpenStreamAsync(string serviceName, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_streams.Count >= MaxStreamsPerMux)
            throw new IOException("当前 P2P 隧道并发流数量已达上限。");

        var nameBytes = Encoding.UTF8.GetBytes((serviceName ?? string.Empty).Trim());
        if (nameBytes.Length == 0 || nameBytes.Length > MaxServiceNameBytes)
            throw new ArgumentException("无效的 P2P 服务名称。", nameof(serviceName));

        var streamId = (uint)Interlocked.Add(ref _nextStreamId, 2);
        var stream = new P2pMuxStream(this, streamId);
        _streams[streamId] = stream;

        var pkt = new byte[1 + 4 + nameBytes.Length];
        pkt[0] = (byte)P2pPacketType.StreamOpen;
        BinaryPrimitives.WriteUInt32BigEndian(pkt.AsSpan(1, 4), streamId);
        nameBytes.CopyTo(pkt.AsSpan(5));

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        linked.CancelAfter(OpenStreamTimeout);

        try
        {
            while (!stream.IsOpenAcked)
            {
                await SendEncryptedTrackedAsync(pkt, linked.Token).ConfigureAwait(false);
                var waitAck = stream.WaitOpenAckAsync();
                var completed = await Task.WhenAny(waitAck, Task.Delay(OpenStreamRetryInterval, linked.Token)).ConfigureAwait(false);
                if (completed == waitAck)
                {
                    await waitAck.ConfigureAwait(false);
                    break;
                }
            }
            return stream;
        }
        catch (Exception ex)
        {
            _streams.TryRemove(streamId, out _);
            stream.Abort();
            stream.Dispose();
            if (ex is OperationCanceledException && !ct.IsCancellationRequested)
                throw new IOException("P2P 打开远端服务流超时（对端未响应）。", ex);
            throw;
        }
    }

    internal async ValueTask SendDataFrameAsync(uint streamId, uint seq, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var total = 9 + payload.Length;
        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(total);
        try
        {
            rented[0] = (byte)P2pPacketType.StreamData;
            BinaryPrimitives.WriteUInt32BigEndian(rented.AsSpan(1, 4), streamId);
            BinaryPrimitives.WriteUInt32BigEndian(rented.AsSpan(5, 4), seq);
            payload.Span.CopyTo(rented.AsSpan(9));
            await SendEncryptedTrackedAsync(rented.AsMemory(0, total), ct).ConfigureAwait(false);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal async ValueTask SendAckFrameAsync(uint streamId, uint nextExpectedSeq, ulong sackMask)
    {
        if (_disposed) return;
        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(17);
        try
        {
            rented[0] = (byte)P2pPacketType.StreamAck;
            BinaryPrimitives.WriteUInt32BigEndian(rented.AsSpan(1, 4), streamId);
            BinaryPrimitives.WriteUInt32BigEndian(rented.AsSpan(5, 4), nextExpectedSeq);
            BinaryPrimitives.WriteUInt64BigEndian(rented.AsSpan(9, 8), sackMask);
            await SendEncryptedTrackedAsync(rented.AsMemory(0, 17), _cts.Token).ConfigureAwait(false);
        }
        catch { }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal async ValueTask SendCloseFrameAsync(uint streamId, uint finalSeq)
    {
        if (_disposed) return;
        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(9);
        try
        {
            rented[0] = (byte)P2pPacketType.StreamClose;
            BinaryPrimitives.WriteUInt32BigEndian(rented.AsSpan(1, 4), streamId);
            BinaryPrimitives.WriteUInt32BigEndian(rented.AsSpan(5, 4), finalSeq);
            await SendEncryptedTrackedAsync(rented.AsMemory(0, 9), _cts.Token).ConfigureAwait(false);
        }
        catch { }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal void RemoveStream(uint streamId) => _streams.TryRemove(streamId, out _);

    private ValueTask SendEncryptedTrackedAsync(ReadOnlyMemory<byte> plaintext, CancellationToken ct)
    {
        Volatile.Write(ref _lastSendTicks, Stopwatch.GetTimestamp());
        return _link.SendEncryptedAsync(plaintext, ct);
    }

    private void NotifyClosedOnce()
    {
        if (Interlocked.Exchange(ref _closedNotified, 1) == 0)
        {
            try { _onClosed?.Invoke(); } catch { }
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buf = new byte[4096];
        var plainBuf = new byte[4096];
        var any = _link.Socket.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);

        while (!_cts.IsCancellationRequested)
        {
            SocketReceiveFromResult res;
            try
            {
                res = await _link.Socket.ReceiveFromAsync(buf, SocketFlags.None, any, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            if (!_link.TryDecodeIncoming(buf.AsSpan(0, res.ReceivedBytes), plainBuf, out var plainLen) || plainLen == 0)
                continue;

            var plainSpan = plainBuf.AsSpan(0, plainLen);
            Volatile.Write(ref _lastPeerRecvTicks, Stopwatch.GetTimestamp());
            var type = (P2pPacketType)plainSpan[0];

            // 通过完整 AES-256-GCM 认证与防重放校验后，仅在收到正式会话/媒体报文（排除生日打洞阶段遗留在途的
            // PunchProbe/PunchAck 迟到探测包）时自动漫游回包地址，避免被已关闭的临时探测端口短暂拉偏。
            if (!_link.UsesRelay
                && type is not (P2pPacketType.PunchProbe or P2pPacketType.PunchAck)
                && res.RemoteEndPoint is IPEndPoint fromEp
                && _link.TryUpdateRemoteEndPoint(fromEp))
            {
                _logger?.LogInformation("P2P 对端地址已自动漫游至 {Endpoint}（经 AES-256-GCM 认证）", fromEp);
            }

            switch (type)
            {
                case P2pPacketType.KeepAlive:
                    break;

                case P2pPacketType.SessionClose:
                    _logger?.LogDebug("收到对端 P2P SessionClose，立即终止复用隧道");
                    AbortAllStreamsAndCancel();
                    return;

                case P2pPacketType.StreamOpen when plainLen >= 5 && plainLen <= 5 + MaxServiceNameBytes:
                {
                    var sid = BinaryPrimitives.ReadUInt32BigEndian(plainSpan.Slice(1, 4));
                    var service = plainLen > 5 ? Encoding.UTF8.GetString(plainSpan.Slice(5, plainLen - 5)) : string.Empty;
                    if (_streams.TryGetValue(sid, out _))
                    {
                        // 重复 StreamOpen（上一次 ACK 丢包）：幂等补发 ACK(1)，不重复创建流。
                        _ = SendAckFrameAsync(sid, 1, 0);
                        break;
                    }
                    if (_streams.Count >= MaxStreamsPerMux)
                    {
                        _logger?.LogWarning("拒绝入站 P2P 流 {StreamId}：已达单隧道并发上限 {Limit}", sid, MaxStreamsPerMux);
                        _ = SendCloseFrameAsync(sid, 0);
                        break;
                    }
                    var newStream = new P2pMuxStream(this, sid);
                    if (_streams.TryAdd(sid, newStream))
                    {
                        if (_onIncomingStream is not null)
                        {
                            _ = Task.Run(() => _onIncomingStream(sid, service, newStream));
                        }
                    }
                    _ = SendAckFrameAsync(sid, 1, 0);
                    break;
                }

                case P2pPacketType.StreamData when plainLen >= 9:
                {
                    var sid = BinaryPrimitives.ReadUInt32BigEndian(plainSpan.Slice(1, 4));
                    var seq = BinaryPrimitives.ReadUInt32BigEndian(plainSpan.Slice(5, 4));
                    if (_streams.TryGetValue(sid, out var stream))
                    {
                        var data = plainLen > 9 ? plainSpan[9..].ToArray() : [];
                        stream.OnIncomingData(seq, data);
                    }
                    break;
                }

                case P2pPacketType.StreamAck when plainLen >= 17:
                {
                    var sid = BinaryPrimitives.ReadUInt32BigEndian(plainSpan.Slice(1, 4));
                    var nextExpected = BinaryPrimitives.ReadUInt32BigEndian(plainSpan.Slice(5, 4));
                    var sack = BinaryPrimitives.ReadUInt64BigEndian(plainSpan.Slice(9, 8));
                    if (_streams.TryGetValue(sid, out var stream))
                    {
                        stream.OnIncomingAck(nextExpected, sack);
                    }
                    break;
                }

                case P2pPacketType.StreamClose when plainLen >= 9:
                {
                    var sid = BinaryPrimitives.ReadUInt32BigEndian(plainSpan.Slice(1, 4));
                    var finalSeq = BinaryPrimitives.ReadUInt32BigEndian(plainSpan.Slice(5, 4));
                    if (_streams.TryGetValue(sid, out var stream))
                    {
                        stream.OnIncomingClose(finalSeq);
                    }
                    break;
                }

                case P2pPacketType.MediaVideoChunk:
                case P2pPacketType.MediaAudioChunk:
                case P2pPacketType.InputFastControl:
                case P2pPacketType.MediaControl:
                case P2pPacketType.MediaMicAudioChunk:
                {
                    try { RawDatagramReceived?.Invoke(plainSpan[0], plainBuf.AsMemory(0, plainLen)); }
                    catch (Exception ex) { _logger?.LogDebug(ex, "P2P 原始媒体数据报回调异常"); }
                    break;
                }
            }
        }
    }

    private async Task RetransmitAndKeepAliveLoopAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                var now = Stopwatch.GetTimestamp();

                // 对端超过 60 秒未收到任何合法加密包：判定链路已死，主动释放避免僵尸隧道泄露。
                if (Stopwatch.GetElapsedTime(Volatile.Read(ref _lastPeerRecvTicks), now) >= DeadPeerTimeout)
                {
                    _logger?.LogInformation("P2P 隧道超过 {Sec} 秒未收到对端心跳，自动回收释放", DeadPeerTimeout.TotalSeconds);
                    AbortAllStreamsAndCancel();
                    break;
                }

                foreach (var stream in _streams.Values)
                {
                    await stream.PumpRetransmitsAsync(now, _cts.Token).ConfigureAwait(false);
                }

                // 15 秒无发送自动发 NAT 保活包，防止家用路由器回收 UDP 映射。
                if (Stopwatch.GetElapsedTime(Volatile.Read(ref _lastSendTicks), now) >= KeepAliveInterval)
                {
                    try { await SendEncryptedTrackedAsync(new byte[] { (byte)P2pPacketType.KeepAlive }, _cts.Token).ConfigureAwait(false); }
                    catch (Exception ex) { _logger?.LogDebug(ex, "P2P 保活发送失败"); }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void AbortAllStreamsAndCancel()
    {
        foreach (var s in _streams.Values)
            s.Abort();
        _streams.Clear();
        try { _cts.Cancel(); } catch { }
        NotifyClosedOnce();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        // 主动连发 3 次加密 SessionClose，确保对端无需等待 60 秒超时即可秒级释放资源。
        var closeFrame = new byte[] { (byte)P2pPacketType.SessionClose };
        for (int i = 0; i < 3; i++)
        {
            try { await _link.SendEncryptedAsync(closeFrame, CancellationToken.None).ConfigureAwait(false); }
            catch { break; }
        }

        AbortAllStreamsAndCancel();

        try { await Task.WhenAll(_recvLoop, _retransmitLoop).ConfigureAwait(false); } catch { }
        _link.Dispose();
        _cts.Dispose();
    }

    /// <summary>单条可靠复用字节流（标准 <see cref="Stream"/> 适配器）。</summary>
    public sealed class P2pMuxStream : Stream
    {
        private sealed class PendingSegment(uint seq, byte[] payload, long sentTicks)
        {
            public uint Seq { get; } = seq;
            public byte[] Payload { get; } = payload;
            public long LastSentTicks { get; set; } = sentTicks;
            public int Retries { get; set; }
        }

        private readonly P2pReliableMux _mux;
        private readonly uint _streamId;
        private readonly object _sendLock = new();
        private readonly Dictionary<uint, PendingSegment> _inFlight = new();
        private readonly SemaphoreSlim _windowSlots = new(MaxInFlightPerStream, MaxInFlightPerStream);
        private readonly CancellationTokenSource _abortCts = new();
        private readonly TaskCompletionSource<bool> _openAckTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private uint _nextSendSeq = 1;

        private readonly object _recvLock = new();
        private readonly SortedDictionary<uint, byte[]> _reorder = new();
        private uint _nextRecvSeq = 1;
        private uint? _remoteFinalSeq;
        private readonly Channel<byte[]> _readyChunks = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(MaxReadyChunks)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        private byte[]? _currentChunk;
        private int _currentOffset;
        private volatile bool _localClosed;
        private volatile bool _aborted;
        private volatile bool _disposed;

        internal P2pMuxStream(P2pReliableMux mux, uint streamId)
        {
            _mux = mux;
            _streamId = streamId;
        }

        public uint StreamId => _streamId;
        internal bool IsOpenAcked => _openAckTcs.Task.IsCompletedSuccessfully;
        internal Task WaitOpenAckAsync() => _openAckTcs.Task;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if (_localClosed || _aborted) throw new IOException("P2P 复用流已关闭。");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _abortCts.Token);
            var offset = 0;
            while (offset < buffer.Length)
            {
                try
                {
                    await _windowSlots.WaitAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_aborted || _localClosed)
                {
                    throw new IOException("P2P 复用流已中断。");
                }

                if (_localClosed || _aborted)
                {
                    _windowSlots.Release();
                    throw new IOException("P2P 复用流已关闭。");
                }

                var chunkLen = Math.Min(MaxChunkBytes, buffer.Length - offset);
                var payload = buffer.Slice(offset, chunkLen).ToArray();
                offset += chunkLen;

                uint seq;
                var now = Stopwatch.GetTimestamp();
                lock (_sendLock)
                {
                    seq = _nextSendSeq++;
                    _inFlight[seq] = new PendingSegment(seq, payload, now);
                }

                await _mux.SendDataFrameAsync(_streamId, seq, payload, linked.Token).ConfigureAwait(false);
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.Length == 0) return 0;

            while (_currentChunk is null || _currentOffset >= _currentChunk.Length)
            {
                if (!await _readyChunks.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                    return 0;
                if (_readyChunks.Reader.TryRead(out var next))
                {
                    _currentChunk = next;
                    _currentOffset = 0;
                }
            }

            var toCopy = Math.Min(buffer.Length, _currentChunk.Length - _currentOffset);
            _currentChunk.AsMemory(_currentOffset, toCopy).CopyTo(buffer);
            _currentOffset += toCopy;
            return toCopy;
        }

        internal void OnIncomingData(uint seq, byte[] data)
        {
            uint ackNext;
            ulong sack = 0;
            bool completeNow = false;

            lock (_recvLock)
            {
                // 超过乱序窗口上限的远未来序号直接丢弃，防止恶意或异常乱序包撑爆内存。
                if (seq >= _nextRecvSeq && seq - _nextRecvSeq < MaxReorderSegments && !_reorder.ContainsKey(seq))
                {
                    // 当读队列积压已满且当前并非紧缺头包时，暂不接收非连续包，靠滑动窗口反压发送端。
                    if (seq == _nextRecvSeq || _reorder.Count < MaxReorderSegments)
                    {
                        _reorder[seq] = data;
                    }
                }

                while (_reorder.TryGetValue(_nextRecvSeq, out var next))
                {
                    // 仅在有界通道可写入时推进 _nextRecvSeq，避免静默丢数据。
                    if (!_readyChunks.Writer.TryWrite(next))
                        break;
                    _reorder.Remove(_nextRecvSeq);
                    _nextRecvSeq++;
                }

                ackNext = _nextRecvSeq;
                foreach (var bufferedSeq in _reorder.Keys)
                {
                    var delta = bufferedSeq - ackNext;
                    if (delta is >= 1 and <= 64)
                        sack |= 1UL << (int)(delta - 1);
                }

                if (_remoteFinalSeq is { } fin && _nextRecvSeq > fin)
                    completeNow = true;
            }

            if (completeNow)
                _readyChunks.Writer.TryComplete();

            _ = _mux.SendAckFrameAsync(_streamId, ackNext, sack);
        }

        internal void OnIncomingAck(uint nextExpected, ulong sackMask)
        {
            if (nextExpected >= 1)
                _openAckTcs.TrySetResult(true);

            var released = 0;
            lock (_sendLock)
            {
                List<uint>? toRemove = null;
                foreach (var seq in _inFlight.Keys)
                {
                    var acked = seq < nextExpected;
                    if (!acked && seq > nextExpected)
                    {
                        var delta = seq - nextExpected;
                        if (delta is >= 1 and <= 64 && (sackMask & (1UL << (int)(delta - 1))) != 0)
                            acked = true;
                    }
                    if (acked)
                    {
                        toRemove ??= [];
                        toRemove.Add(seq);
                    }
                }
                if (toRemove is not null)
                {
                    foreach (var seq in toRemove)
                    {
                        if (_inFlight.Remove(seq)) released++;
                    }
                }
            }
            if (released > 0)
            {
                try { _windowSlots.Release(released); } catch (ObjectDisposedException) { }
            }
        }

        internal void OnIncomingClose(uint finalSeq)
        {
            bool completeNow;
            lock (_recvLock)
            {
                _remoteFinalSeq = finalSeq;
                completeNow = _nextRecvSeq > finalSeq;
            }
            if (completeNow)
                _readyChunks.Writer.TryComplete();
        }

        internal async ValueTask PumpRetransmitsAsync(long nowTicks, CancellationToken ct)
        {
            if (_aborted) return;

            List<PendingSegment>? due = null;
            var exceeded = false;
            lock (_sendLock)
            {
                if (_inFlight.Count == 0) return;
                foreach (var seg in _inFlight.Values.OrderBy(s => s.Seq))
                {
                    var rtoMs = Math.Min(MaxRtoMs, BaseRtoMs << Math.Min(seg.Retries, 4));
                    if (Stopwatch.GetElapsedTime(seg.LastSentTicks, nowTicks).TotalMilliseconds >= rtoMs)
                    {
                        if (seg.Retries >= MaxConsecutiveRetries)
                        {
                            exceeded = true;
                            break;
                        }
                        if (due is { Count: >= MaxRetransmitsPerTick })
                        {
                            break;
                        }
                        seg.LastSentTicks = nowTicks;
                        seg.Retries++;
                        due ??= [];
                        due.Add(seg);
                    }
                }
            }

            if (exceeded)
            {
                Abort();
                _mux.RemoveStream(_streamId);
                return;
            }

            if (due is not null)
            {
                foreach (var seg in due)
                {
                    try { await _mux.SendDataFrameAsync(_streamId, seg.Seq, seg.Payload, ct).ConfigureAwait(false); }
                    catch (Exception) { break; }
                }
            }
        }

        internal void Abort()
        {
            _aborted = true;
            _openAckTcs.TrySetCanceled();
            try { _abortCts.Cancel(); } catch { }
            _readyChunks.Writer.TryComplete();
        }

        public async ValueTask CloseGracefullyAsync()
        {
            if (_localClosed) return;
            _localClosed = true;
            uint finalSeq;
            lock (_sendLock) { finalSeq = _nextSendSeq - 1; }
            await _mux.SendCloseFrameAsync(_streamId, finalSeq).ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                if (!_localClosed)
                {
                    _localClosed = true;
                    uint finalSeq;
                    lock (_sendLock) { finalSeq = _nextSendSeq - 1; }
                    _ = _mux.SendCloseFrameAsync(_streamId, finalSeq);
                }
                _mux.RemoveStream(_streamId);
                try { _abortCts.Cancel(); } catch { }
                _readyChunks.Writer.TryComplete();
                _abortCts.Dispose();
                _windowSlots.Dispose();
            }
            base.Dispose(disposing);
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
