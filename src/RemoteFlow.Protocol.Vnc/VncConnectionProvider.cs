using Microsoft.Extensions.Logging;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.Vmware;

namespace RemoteFlow.Protocol.Vnc;

/// <summary>
/// VNC / macOS Screen Sharing 协议 Provider。
/// 当连接启用了已部署的 Mac 高速画面（H.264 轻代理）且未强制走标准 VNC 时，自动创建 <see cref="MacStreamSession"/>；
/// 否则使用纯托管的 RFB 实现（<see cref="VncSession"/>）。
/// </summary>
public sealed class VncConnectionProvider(
    ILoggerFactory loggerFactory,
    IVmwareConnector? vmware = null,
    IMacStreamSecretStore? macStreamSecrets = null) : IConnectionProvider
{
    public ProtocolType Protocol => ProtocolType.Vnc;

    public int DefaultPort => 5900;

    public bool IsAvailable(out string? unavailableReason)
    {
        unavailableReason = null;
        return true;
    }

    public IRemoteSession CreateSession(SessionRequest request)
    {
        var isP2pMacStream = request.Profile.Network.P2pTargetDeviceId is not null
            && request.Profile.Vnc.MacStream.Enabled;
        var isClassicMacStream = request.Profile.Vnc.MacStream is { Enabled: true, IsDeployed: true }
            && macStreamSecrets is not null;

        if (request.Kind != SessionKind.StandardVnc
            && !request.Profile.Vmware.Enabled
            && (isP2pMacStream || isClassicMacStream))
        {
            return new MacStreamSession(request, macStreamSecrets, loggerFactory);
        }
        return new VncSession(request, loggerFactory, vmware);
    }
}
