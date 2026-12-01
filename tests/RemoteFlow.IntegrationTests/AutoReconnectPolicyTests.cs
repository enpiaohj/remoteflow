using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Presentation.Services;
using Xunit;

namespace RemoteFlow.IntegrationTests;

public sealed class AutoReconnectPolicyTests
{
    private static int Next(
        ConnectionErrorCode error, int previous, TimeSpan? connectedFor,
        ProtocolType protocol = ProtocolType.Ssh, SessionKind kind = SessionKind.Default,
        ConnectionState state = ConnectionState.Failed)
        => AutoReconnectPolicy.NextAttempt(protocol, kind, state, error, previous, connectedFor);

    [Fact]
    public void 连上后意外中断开始第一次重连()
        => Assert.Equal(1, Next(ConnectionErrorCode.RemoteClosed, 0, TimeSpan.FromSeconds(5)));

    [Fact]
    public void 首次连接失败不自动重试()
        => Assert.Equal(0, Next(ConnectionErrorCode.NetworkUnreachable, 0, null));

    [Theory]
    [InlineData(ConnectionErrorCode.NetworkUnreachable, 2)]
    [InlineData(ConnectionErrorCode.Timeout, 2)]
    [InlineData(ConnectionErrorCode.AuthenticationFailed, 0)]
    [InlineData(ConnectionErrorCode.HostKeyMismatch, 0)]
    [InlineData(ConnectionErrorCode.CredentialMissing, 0)]
    [InlineData(ConnectionErrorCode.Cancelled, 0)]
    public void 重试序列中只有网络类失败才继续(ConnectionErrorCode error, int expected)
        => Assert.Equal(expected, Next(error, 1, null));

    [Fact]
    public void 最多五次()
    {
        Assert.Equal(5, Next(ConnectionErrorCode.Timeout, 4, null));
        Assert.Equal(0, Next(ConnectionErrorCode.Timeout, 5, null));
    }

    [Fact]
    public void 连上即掉沿用计数_稳定一段时间后重新计数()
    {
        Assert.Equal(4, Next(ConnectionErrorCode.RemoteClosed, 3, TimeSpan.FromSeconds(3)));
        Assert.Equal(1, Next(ConnectionErrorCode.RemoteClosed, 3, AutoReconnectPolicy.StableConnection));
    }

    [Theory]
    [InlineData(ProtocolType.Rdp, SessionKind.Default, ConnectionState.Failed)]
    [InlineData(ProtocolType.Rdp, SessionKind.PowerShell, ConnectionState.Failed)]
    [InlineData(ProtocolType.Ssh, SessionKind.Default, ConnectionState.Disconnected)]
    public void RDP与PowerShell以及正常断开不处理(ProtocolType protocol, SessionKind kind, ConnectionState state)
        => Assert.Equal(0, Next(ConnectionErrorCode.RemoteClosed, 0, TimeSpan.FromMinutes(5), protocol, kind, state));

    [Fact]
    public void 间隔逐次拉长()
    {
        var delays = Enumerable.Range(1, AutoReconnectPolicy.MaxAttempts).Select(AutoReconnectPolicy.DelayFor).ToList();
        Assert.Equal(delays.OrderBy(d => d), delays);
        Assert.Equal(TimeSpan.FromSeconds(2), delays[0]);
    }
}
