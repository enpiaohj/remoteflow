using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using RemoteFlow.Core.P2p;

namespace RemoteFlow.P2p;

/// <summary>
/// 用户自有中继（BYO Relay）端到端 UDP 连通性与密钥自检器：
/// 在本机开启两个临时 UDP 套接字向目标中继发送同一随机 <c>sessionId</c> 的 <c>RFR1</c> HMAC 封包，
/// 验证云安全组 / 防火墙 UDP 入站放行、中继服务存活与共享密钥一致性，零服务端改动且适用于任意 NAT。
/// </summary>
public static class P2pRelayProbe
{
    private static readonly byte[] ProbePrefixA = "RFPROBE_A:"u8.ToArray();
    private static readonly byte[] ProbePrefixB = "RFPROBE_B:"u8.ToArray();

    public static async Task<P2pRelayProbeResult> ProbeAsync(
        string host,
        int port,
        string sharedSecret,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var trimmedHost = (host ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedHost) || port is < 1 or > 65535)
            return new P2pRelayProbeResult(false, null, 0, "请先填写有效的中继主机地址和 UDP 端口（1–65535）。");

        if (string.IsNullOrWhiteSpace(sharedSecret))
            return new P2pRelayProbeResult(false, null, 0, "尚未配置共享密钥，请填写密钥或使用一键部署。");

        IPAddress? resolved;
        if (IPAddress.TryParse(trimmedHost, out var parsed))
        {
            resolved = parsed;
        }
        else
        {
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(trimmedHost, ct).ConfigureAwait(false);
                resolved = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs.FirstOrDefault();
            }
            catch
            {
                resolved = null;
            }
        }

        if (resolved is null)
            return new P2pRelayProbeResult(false, null, 0, $"无法解析中继主机地址“{trimmedHost}”，请检查域名或 IP 是否正确。");

        var resolvedText = resolved.IsIPv4MappedToIPv6 ? resolved.MapToIPv4().ToString() : resolved.ToString();
        var budget = timeout ?? TimeSpan.FromMilliseconds(2600);
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(budget);

        using var sockA = P2pCandidateGatherer.CreateDualStackUdpSocket();
        using var sockB = P2pCandidateGatherer.CreateDualStackUdpSocket();
        var targetEp = P2pHolePuncher.NormalizeForSocket(sockA, resolved, port);

        Span<byte> sidBytes = stackalloc byte[4];
        RandomNumberGenerator.Fill(sidBytes);
        var sid = BinaryPrimitives.ReadUInt32BigEndian(sidBytes);
        if (sid == 0) sid = 0x52465031u;

        var nonceA = new byte[24];
        var nonceB = new byte[24];
        ProbePrefixA.CopyTo(nonceA, 0);
        ProbePrefixB.CopyTo(nonceB, 0);
        RandomNumberGenerator.Fill(nonceA.AsSpan(ProbePrefixA.Length));
        RandomNumberGenerator.Fill(nonceB.AsSpan(ProbePrefixB.Length));

        var secretBytes = Encoding.UTF8.GetBytes(sharedSecret.Trim());
        var pktA = P2pPacketCipher.WrapRelayPacket(sid, secretBytes, nonceA);
        var pktB = P2pPacketCipher.WrapRelayPacket(sid, secretBytes, nonceB);

        var recvTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sw = Stopwatch.StartNew();
        long firstSendBMs = -1;

        var recvTask = Task.Run(async () =>
        {
            var buf = new byte[512];
            EndPoint any = new IPEndPoint(IPAddress.IPv6Any, 0);
            while (!probeCts.IsCancellationRequested)
            {
                try
                {
                    var res = await sockA.ReceiveFromAsync(buf, SocketFlags.None, any, probeCts.Token).ConfigureAwait(false);
                    var span = buf.AsSpan(0, res.ReceivedBytes);
                    if (span.Length >= 24 + nonceB.Length
                        && span[0] == (byte)'R' && span[1] == (byte)'F' && span[2] == (byte)'R' && span[3] == (byte)'1'
                        && BinaryPrimitives.ReadUInt32BigEndian(span.Slice(4, 4)) == sid
                        && span.Slice(24, nonceB.Length).SequenceEqual(nonceB))
                    {
                        var sentAt = Volatile.Read(ref firstSendBMs);
                        var rtt = sentAt >= 0 ? (int)Math.Clamp(sw.ElapsedMilliseconds - sentAt, 1, 9999) : (int)sw.ElapsedMilliseconds;
                        recvTcs.TrySetResult(rtt);
                        break;
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { continue; }
            }
        }, CancellationToken.None);

        var sendTask = Task.Run(async () =>
        {
            try
            {
                // 先注册 sockA，再由 sockB 发包触发中继回传给 sockA，重复多次防公网丢包。
                for (int i = 0; i < 14 && !probeCts.IsCancellationRequested && !recvTcs.Task.IsCompleted; i++)
                {
                    await sockA.SendToAsync(pktA, SocketFlags.None, targetEp, probeCts.Token).ConfigureAwait(false);
                    if (i == 0)
                    {
                        await Task.Delay(45, probeCts.Token).ConfigureAwait(false);
                        Volatile.Write(ref firstSendBMs, sw.ElapsedMilliseconds);
                    }
                    await sockB.SendToAsync(pktB, SocketFlags.None, targetEp, probeCts.Token).ConfigureAwait(false);
                    await Task.Delay(160, probeCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }, CancellationToken.None);

        try
        {
            await Task.WhenAny(recvTcs.Task, Task.Delay(budget, ct)).ConfigureAwait(false);
        }
        finally
        {
            probeCts.Cancel();
            try { await Task.WhenAll(recvTask, sendTask).ConfigureAwait(false); } catch { }
            CryptographicOperations.ZeroMemory(secretBytes);
        }

        if (recvTcs.Task.IsCompletedSuccessfully)
        {
            var rttMs = recvTcs.Task.Result;
            return new P2pRelayProbeResult(
                Reachable: true,
                ResolvedIp: resolvedText,
                RttMs: rttMs,
                Message: $"自有中继实测连通（{resolvedText}:{port}，UDP 往返 {rttMs} ms，密钥校验通过）。");
        }

        return new P2pRelayProbeResult(
            Reachable: false,
            ResolvedIp: resolvedText,
            RttMs: 0,
            Message: $"向自有中继 {trimmedHost}（{resolvedText}）发送 UDP {port} 探测无回包。\n" +
                     $"请排查：\n" +
                     $"1. 云服务器控制台「安全组 / 防火墙」是否已放行入站 UDP {port}（Ubuntu 的 ufw 放行不等于云安全组放行）；\n" +
                     $"2. 服务器上 remoteflow-p2p-relay 服务是否正常运行（systemctl status remoteflow-p2p-relay）；\n" +
                     $"3. 共享密钥是否与服务端一致。");
    }
}
