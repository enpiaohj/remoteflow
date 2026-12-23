using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.Tunnels;

namespace RemoteFlow.Application.Services;

/// <summary>
/// 通过 SSH 在用户自有 Linux 服务器上一键部署或卸载极简加密 UDP 盲转发中继（BYO Relay）。
/// <para>
/// • 零第三方下载、零编译：基于 Linux 预装 Python 3 asyncio，仅校验 <c>RFR1</c> + HMAC-SHA256 令牌并按
///   <c>sessionId</c> 盲转发两侧加密 UDP 报文，中继进程不持有会话密钥、零明文可见；
/// • 绝不经过 appscloud.cn，完全由用户掌控带宽与隐私。
/// </para>
/// </summary>
public sealed class SshP2pRelayDeployer(
    IRemoteShellFactory shellFactory,
    ISshHostKeyPolicy? hostKeyPolicy,
    ISshInteractiveAuthPrompt? authPrompt,
    ILogger<SshP2pRelayDeployer> logger) : IP2pRelayDeployer
{
    public async Task<(int ListenPort, string SharedSecret)> DeployAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        int listenPort,
        ISessionRoute? route = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);
        if (listenPort is < 1024 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(listenPort), "中继 UDP 端口必须在 1024–65535 之间。");

        var secret = GenerateSecret(32);
        var script = ToUnixLf(BuildDeployScript(listenPort, secret));

        logger.LogInformation("开始通过 SSH 在 {Host} 部署 P2P 自有中继（UDP {Port}）", sshProfile.Host, listenPort);
        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, route, ct)
            .ConfigureAwait(false);
        var result = await shell.RunAsync("sh -s", script, ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"部署 P2P 自有中继失败（退出码 {result.ExitCode}）：{TrimErr(result.Error)}");

        return (listenPort, secret);
    }

    public async Task UninstallAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        ISessionRoute? route = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);

        logger.LogInformation("开始通过 SSH 卸载 {Host} 上的 P2P 自有中继", sshProfile.Host);
        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, route, ct)
            .ConfigureAwait(false);
        var result = await shell.RunAsync("sh -s", ToUnixLf(BuildUninstallScript()), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"卸载 P2P 自有中继失败（退出码 {result.ExitCode}）：{TrimErr(result.Error)}");
    }

    internal static string BuildDeployScript(int listenPort, string sharedSecret)
    {
        var sb = new StringBuilder();
        sb.AppendLine("set -eu");
        sb.AppendLine("umask 077");
        sb.AppendLine("""
            if [ "$(uname -s 2>/dev/null || echo unknown)" != "Linux" ]; then
              echo "P2P 自有中继一键部署目前仅支持 Linux 服务器。" >&2
              exit 11
            fi
            if ! command -v python3 >/dev/null 2>&1; then
              echo "目标服务器未安装 python3，请先安装 python3 后重试。" >&2
              exit 12
            fi
            if [ "$(id -u)" -eq 0 ]; then
              SUDO=""
            elif command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null; then
              SUDO="sudo"
            else
              echo "需要 root 或免密 sudo 权限以安装 systemd 中继服务。" >&2
              exit 13
            fi

            $SUDO mkdir -p /opt/remoteflow-relay /etc/remoteflow-relay
            $SUDO tee /opt/remoteflow-relay/relay.py >/dev/null <<'EOF_RF_RELAY_PY'
            #!/usr/bin/env python3
            import asyncio, hashlib, hmac, json, os, struct, time

            MAGIC = b"RFR1"
            TTL_SECONDS = 45.0
            MAX_SESSIONS = 1024
            MAX_PACKET_BYTES = 2048

            class RelayProtocol(asyncio.DatagramProtocol):
                def __init__(self, secret: bytes):
                    self.secret = secret
                    self.transport = None
                    self.sessions = {}  # sid -> ({addr: last_seen}, session_last_seen)

                def connection_made(self, transport):
                    self.transport = transport

                def datagram_received(self, data, addr):
                    if len(data) < 40 or len(data) > MAX_PACKET_BYTES or data[:4] != MAGIC:
                        return
                    sid_bytes = data[4:8]
                    expected_mac = hmac.new(self.secret, MAGIC + sid_bytes, hashlib.sha256).digest()[:16]
                    if not hmac.compare_digest(data[8:24], expected_mac):
                        return
                    sid = struct.unpack("!I", sid_bytes)[0]
                    now = time.monotonic()
                    entry = self.sessions.get(sid)
                    if entry is None:
                        if len(self.sessions) >= MAX_SESSIONS:
                            self.prune()
                            if len(self.sessions) >= MAX_SESSIONS:
                                return
                        self.sessions[sid] = ({addr: now}, now)
                        return
                    peers, _ = entry
                    if addr not in peers and len(peers) >= 2:
                        oldest = min(peers.items(), key=lambda kv: kv[1])[0]
                        peers.pop(oldest, None)
                    peers[addr] = now
                    self.sessions[sid] = (peers, now)
                    for peer in list(peers.keys()):
                        if peer != addr:
                            self.transport.sendto(data, peer)

                def prune(self):
                    now = time.monotonic()
                    stale = [k for k, (_, ts) in self.sessions.items() if now - ts > TTL_SECONDS]
                    for k in stale:
                        self.sessions.pop(k, None)

            async def main():
                with open("/etc/remoteflow-relay/config.json", "r", encoding="utf-8") as f:
                    cfg = json.load(f)
                port = int(cfg["listenPort"])
                secret = cfg["sharedSecret"].encode("utf-8")
                loop = asyncio.get_running_loop()
                transport, proto = await loop.create_datagram_endpoint(
                    lambda: RelayProtocol(secret), local_addr=("0.0.0.0", port)
                )
                try:
                    while True:
                        await asyncio.sleep(15)
                        proto.prune()
                finally:
                    transport.close()

            if __name__ == "__main__":
                asyncio.run(main())
            EOF_RF_RELAY_PY
            $SUDO chmod 0755 /opt/remoteflow-relay/relay.py
            """);

        var cfgJson = JsonSerializer.Serialize(new { listenPort, sharedSecret });
        sb.AppendLine("$SUDO tee /etc/remoteflow-relay/config.json >/dev/null <<'EOF_RF_RELAY_CFG'");
        sb.AppendLine(cfgJson);
        sb.AppendLine("EOF_RF_RELAY_CFG");
        sb.AppendLine("""
            $SUDO chmod 0600 /etc/remoteflow-relay/config.json

            $SUDO tee /etc/systemd/system/remoteflow-p2p-relay.service >/dev/null <<'EOF_RF_RELAY_UNIT'
            [Unit]
            Description=RemoteFlow P2P Blind UDP Relay (BYO Relay)
            After=network-online.target
            Wants=network-online.target

            [Service]
            Type=simple
            ExecStart=/usr/bin/python3 /opt/remoteflow-relay/relay.py
            Restart=always
            RestartSec=2
            NoNewPrivileges=true
            PrivateTmp=true
            ProtectSystem=strict
            ReadOnlyPaths=/etc/remoteflow-relay

            [Install]
            WantedBy=multi-user.target
            EOF_RF_RELAY_UNIT

            $SUDO systemctl daemon-reload
            $SUDO systemctl enable --now remoteflow-p2p-relay.service
            $SUDO systemctl restart remoteflow-p2p-relay.service
            sleep 1
            $SUDO systemctl is-active --quiet remoteflow-p2p-relay.service
            """);
        sb.AppendLine($"if command -v ufw >/dev/null 2>&1 && $SUDO ufw status 2>/dev/null | grep -qi 'Status: active'; then $SUDO ufw allow {listenPort}/udp >/dev/null 2>&1 || true; fi");
        sb.AppendLine($"if command -v firewall-cmd >/dev/null 2>&1 && $SUDO firewall-cmd --state >/dev/null 2>&1; then $SUDO firewall-cmd --permanent --add-port={listenPort}/udp >/dev/null 2>&1 && $SUDO firewall-cmd --reload >/dev/null 2>&1 || true; fi");
        return ToUnixLf(sb.ToString());
    }

    internal static string BuildUninstallScript() => ToUnixLf("""
        set -eu
        if [ "$(id -u)" -eq 0 ]; then
          SUDO=""
        elif command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null; then
          SUDO="sudo"
        else
          echo "需要 root 或免密 sudo 权限以卸载中继服务。" >&2
          exit 13
        fi
        $SUDO systemctl disable --now remoteflow-p2p-relay.service 2>/dev/null || true
        $SUDO rm -f /etc/systemd/system/remoteflow-p2p-relay.service
        $SUDO rm -rf /opt/remoteflow-relay /etc/remoteflow-relay
        $SUDO systemctl daemon-reload 2>/dev/null || true
        """);

    private static string GenerateSecret(int byteLen)
    {
        Span<byte> bytes = stackalloc byte[byteLen];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string ToUnixLf(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string TrimErr(string? err)
    {
        var t = (err ?? string.Empty).Trim();
        return t.Length > 300 ? t[..300] + "…" : t;
    }
}
