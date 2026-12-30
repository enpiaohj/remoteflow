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
/// 通过 SSH 在用户自有 Linux 或 Windows 服务器上一键部署或卸载极简加密 UDP 盲转发中继（BYO Relay）。
/// <para>
/// • 零第三方下载：Linux 基于预装 Python 3 asyncio + systemd；Windows 基于系统自带 PowerShell + .NET Framework 编译原生
///   <c>RemoteFlowRelay.exe</c> + 计划任务 + 防火墙放行；
/// • 仅校验 <c>RFR1</c> + HMAC-SHA256 令牌并按 <c>sessionId</c> 盲转发两侧加密 UDP 报文，中继进程不持有会话密钥、零明文可见；
/// • 绝不经过 appscloud.cn，完全由用户掌控带宽与隐私。
/// </para>
/// </summary>
public sealed class SshP2pRelayDeployer(
    IRemoteShellFactory shellFactory,
    ISshHostKeyPolicy? hostKeyPolicy,
    ISshInteractiveAuthPrompt? authPrompt,
    ILogger<SshP2pRelayDeployer> logger) : IP2pRelayDeployer
{
    /// <summary>
    /// Shell 无关（兼容 Windows OpenSSH 默认 cmd.exe / powershell.exe / pwsh.exe）的 UTF-8 stdin 执行引导命令：
    /// 强制输入输出均为 UTF-8（彻底消除中文 Windows cmd.exe GBK 乱码），并从 stdin 读取任意长度脚本执行。
    /// </summary>
    private static readonly string WindowsUtf8StdinCommand =
        "powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " +
        Convert.ToBase64String(Encoding.Unicode.GetBytes(
            "$u=[Text.UTF8Encoding]::new($false);[Console]::InputEncoding=$u;[Console]::OutputEncoding=$u;" +
            "$ErrorActionPreference='Stop';try{iex([Console]::In.ReadToEnd())}catch{[Console]::Error.WriteLine($_.Exception.Message);exit 1}"));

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
        var linuxScript = ToUnixLf(BuildDeployScript(listenPort, secret));

        logger.LogInformation("开始通过 SSH 在 {Host} 部署 P2P 自有中继（UDP {Port}）", sshProfile.Host, listenPort);
        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, route, ct)
            .ConfigureAwait(false);

        var result = await shell.RunAsync("sh -s", linuxScript, ct).ConfigureAwait(false);
        if (result.ExitCode == 0)
            return (listenPort, secret);

        if (LooksLikeWindowsShellFailure(result))
        {
            logger.LogInformation("检测到目标 SSH 主机 {Host} 为 Windows 环境，自动切换为 Windows 原生中继部署方案（UDP {Port}）",
                sshProfile.Host, listenPort);
            var winScript = BuildWindowsDeployScript(listenPort, secret);
            var winRes = await shell.RunAsync(WindowsUtf8StdinCommand, winScript, ct).ConfigureAwait(false);
            if (winRes.ExitCode != 0)
            {
                var errMsg = !string.IsNullOrWhiteSpace(winRes.Error) ? winRes.Error : winRes.Output;
                throw new InvalidOperationException($"在 Windows 服务器上部署 P2P 自有中继失败（退出码 {winRes.ExitCode}）：{TrimErr(errMsg)}");
            }
            return (listenPort, secret);
        }

        throw new InvalidOperationException($"部署 P2P 自有中继失败（退出码 {result.ExitCode}）：{TrimErr(result.Error)}");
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
        if (result.ExitCode == 0)
            return;

        if (LooksLikeWindowsShellFailure(result))
        {
            logger.LogInformation("检测到目标 SSH 主机 {Host} 为 Windows 环境，执行 Windows 原生中继卸载", sshProfile.Host);
            var winRes = await shell.RunAsync(WindowsUtf8StdinCommand, BuildWindowsUninstallScript(), ct).ConfigureAwait(false);
            if (winRes.ExitCode != 0)
            {
                var errMsg = !string.IsNullOrWhiteSpace(winRes.Error) ? winRes.Error : winRes.Output;
                throw new InvalidOperationException($"在 Windows 服务器上卸载 P2P 自有中继失败（退出码 {winRes.ExitCode}）：{TrimErr(errMsg)}");
            }
            return;
        }

        throw new InvalidOperationException($"卸载 P2P 自有中继失败（退出码 {result.ExitCode}）：{TrimErr(result.Error)}");
    }

    internal static bool LooksLikeWindowsShellFailure(RemoteCommandResult result)
    {
        if (result.ExitCode == 0) return false;
        var err = (result.Error ?? string.Empty) + "\n" + (result.Output ?? string.Empty);
        // Windows OpenSSH 默认 cmd.exe 找不到 sh 时退出码为 1 / 9009，stderr 以 "'sh'" 开头（中文环境后续为 GBK 字节）；
        // 若 Windows 装了 Git Bash，uname -s 返回 MINGW/MSYS/CYGWIN 并以退出码 11 退出。
        if (err.Contains("'sh'", StringComparison.OrdinalIgnoreCase)
            || err.Contains("is not recognized", StringComparison.OrdinalIgnoreCase)
            || err.Contains("MINGW", StringComparison.OrdinalIgnoreCase)
            || err.Contains("MSYS", StringComparison.OrdinalIgnoreCase)
            || err.Contains("CYGWIN", StringComparison.OrdinalIgnoreCase)
            || err.Contains("Windows_NT", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return result.ExitCode == 9009;
    }

    internal static string BuildWindowsDeployScript(int listenPort, string sharedSecret)
    {
        var cfgJson = JsonSerializer.Serialize(new { listenPort, sharedSecret });
        // 使用 C# 5.0 经典语法确保 100% 兼容 Windows 预装的 .NET Framework 4.x（PowerShell 5.1 Add-Type），零额外依赖。
        var sb = new StringBuilder();
        sb.AppendLine($"$listenPort = {listenPort}");
        sb.AppendLine("$cfgJson = @'");
        sb.AppendLine(cfgJson);
        sb.AppendLine("'@");
        sb.AppendLine("""
            $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
            $baseDir = if ($isAdmin) { Join-Path $env:ProgramData 'RemoteFlowRelay' } else { Join-Path $env:LOCALAPPDATA 'RemoteFlowRelay' }
            New-Item -ItemType Directory -Path $baseDir -Force | Out-Null
            $exePath = Join-Path $baseDir 'RemoteFlowRelay.exe'
            $cfgPath = Join-Path $baseDir 'config.json'
            $taskName = 'RemoteFlowP2pRelay'

            try { Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue } catch {}
            Get-Process -Name 'RemoteFlowRelay' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            Start-Sleep -Milliseconds 300

            [System.IO.File]::WriteAllText($cfgPath, $cfgJson, [System.Text.UTF8Encoding]::new($false))

            $csCode = @'
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Net;
            using System.Net.Sockets;
            using System.Security.Cryptography;
            using System.Text;
            using System.Text.RegularExpressions;

            public static class Program
            {
                private static readonly byte[] Magic = new byte[] { 0x52, 0x46, 0x52, 0x31 }; // RFR1
                private const double TtlSeconds = 45.0;
                private const int MaxSessions = 1024;
                private const int MaxPacketBytes = 2048;

                private sealed class SessionEntry
                {
                    public Dictionary<IPEndPoint, DateTime> Peers = new Dictionary<IPEndPoint, DateTime>();
                    public byte[] Mac16;
                    public DateTime LastSeen;
                }

                public static int Main(string[] args)
                {
                    string cfgPath = args.Length > 0 ? args[0] : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
                    string text = File.ReadAllText(cfgPath, Encoding.UTF8);
                    Match pm = Regex.Match(text, "\"listenPort\"\\s*:\\s*(\\d+)");
                    Match sm = Regex.Match(text, "\"sharedSecret\"\\s*:\\s*\"([^\"]+)\"");
                    if (!pm.Success || !sm.Success) return 2;

                    int port = int.Parse(pm.Groups[1].Value);
                    byte[] secret = Encoding.UTF8.GetBytes(sm.Groups[1].Value);

                    UdpClient udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
                    udp.Client.ReceiveBufferSize = 8 * 1024 * 1024;
                    udp.Client.SendBufferSize = 8 * 1024 * 1024;
                    try { udp.Client.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); } catch { }

                    Dictionary<uint, SessionEntry> sessions = new Dictionary<uint, SessionEntry>();
                    DateTime lastPrune = DateTime.UtcNow;
                    HMACSHA256 hmac = new HMACSHA256(secret);
                    byte[] macInput = new byte[8];
                    Buffer.BlockCopy(Magic, 0, macInput, 0, 4);

                    while (true)
                    {
                        IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                        byte[] data;
                        try { data = udp.Receive(ref remote); }
                        catch (SocketException) { continue; }
                        catch (ObjectDisposedException) { break; }

                        if (data == null || data.Length < 40 || data.Length > MaxPacketBytes) continue;
                        if (data[0] != Magic[0] || data[1] != Magic[1] || data[2] != Magic[2] || data[3] != Magic[3]) continue;

                        uint sid = ((uint)data[4] << 24) | ((uint)data[5] << 16) | ((uint)data[6] << 8) | (uint)data[7];
                        DateTime now = DateTime.UtcNow;

                        SessionEntry entry;
                        if (sessions.TryGetValue(sid, out entry))
                        {
                            int diff = 0;
                            for (int i = 0; i < 16; i++) diff |= (data[8 + i] ^ entry.Mac16[i]);
                            if (diff != 0) continue;
                        }
                        else
                        {
                            Buffer.BlockCopy(data, 4, macInput, 4, 4);
                            byte[] expected = hmac.ComputeHash(macInput);
                            int diff = 0;
                            for (int i = 0; i < 16; i++) diff |= (data[8 + i] ^ expected[i]);
                            if (diff != 0) continue;

                            if ((now - lastPrune).TotalSeconds >= 15.0)
                            {
                                lastPrune = now;
                                Prune(sessions, now);
                            }
                            if (sessions.Count >= MaxSessions)
                            {
                                Prune(sessions, now);
                                if (sessions.Count >= MaxSessions) continue;
                            }
                            byte[] cachedMac = new byte[16];
                            Buffer.BlockCopy(expected, 0, cachedMac, 0, 16);
                            entry = new SessionEntry { Mac16 = cachedMac, LastSeen = now };
                            entry.Peers[remote] = now;
                            sessions[sid] = entry;
                            continue;
                        }

                        if ((now - lastPrune).TotalSeconds >= 15.0)
                        {
                            lastPrune = now;
                            Prune(sessions, now);
                        }

                        if (!entry.Peers.ContainsKey(remote) && entry.Peers.Count >= 2)
                        {
                            IPEndPoint oldest = null;
                            DateTime oldestTs = DateTime.MaxValue;
                            foreach (KeyValuePair<IPEndPoint, DateTime> kv in entry.Peers)
                            {
                                if (kv.Value < oldestTs) { oldestTs = kv.Value; oldest = kv.Key; }
                            }
                            if (oldest != null) entry.Peers.Remove(oldest);
                        }

                        entry.Peers[remote] = now;
                        entry.LastSeen = now;
                        foreach (IPEndPoint peer in entry.Peers.Keys)
                        {
                            if (!peer.Equals(remote))
                            {
                                try { udp.Send(data, data.Length, peer); } catch { }
                            }
                        }
                    }
                    return 0;
                }

                private static void Prune(Dictionary<uint, SessionEntry> sessions, DateTime now)
                {
                    List<uint> stale = new List<uint>();
                    foreach (KeyValuePair<uint, SessionEntry> kv in sessions)
                    {
                        if ((now - kv.Value.LastSeen).TotalSeconds > TtlSeconds) stale.Add(kv.Key);
                    }
                    for (int i = 0; i < stale.Count; i++) sessions.Remove(stale[i]);
                }
            }
            '@

            if (Test-Path $exePath) { Remove-Item $exePath -Force }
            Add-Type -TypeDefinition $csCode -OutputAssembly $exePath -OutputType ConsoleApplication -ReferencedAssemblies @('System.dll')

            if ($isAdmin) {
              try {
                & netsh advfirewall firewall delete rule name="RemoteFlow P2P Relay" | Out-Null
              } catch {}
              & netsh advfirewall firewall add rule name="RemoteFlow P2P Relay" dir=in action=allow protocol=UDP localport=$listenPort | Out-Null

              $action = New-ScheduledTaskAction -Execute $exePath -Argument "`"$cfgPath`""
              $trigger = New-ScheduledTaskTrigger -AtStartup
              $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
              $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -ExecutionTimeLimit ([TimeSpan]::Zero)
              Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
              Start-ScheduledTask -TaskName $taskName
            } else {
              Start-Process -FilePath $exePath -ArgumentList "`"$cfgPath`"" -WindowStyle Hidden
            }

            Start-Sleep -Milliseconds 800
            $proc = Get-Process -Name 'RemoteFlowRelay' -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($null -eq $proc) {
              throw "Windows 中继进程 RemoteFlowRelay 未能正常启动，请检查 UDP $listenPort 是否已被占用。"
            }
            Write-Output "OK_WIN_RELAY_PID=$($proc.Id) PORT=$listenPort ADMIN=$isAdmin"
            """);
        return sb.ToString();
    }

    internal static string BuildWindowsUninstallScript() => """
        $taskName = 'RemoteFlowP2pRelay'
        try { Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue } catch {}
        try { Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue } catch {}
        Get-Process -Name 'RemoteFlowRelay' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 300
        try { & netsh advfirewall firewall delete rule name="RemoteFlow P2P Relay" | Out-Null } catch {}
        foreach ($dir in @((Join-Path $env:ProgramData 'RemoteFlowRelay'), (Join-Path $env:LOCALAPPDATA 'RemoteFlowRelay'))) {
          if (Test-Path $dir) { Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue }
        }
        Write-Output "OK_WIN_RELAY_UNINSTALLED"
        """;

    internal static string BuildDeployScript(int listenPort, string sharedSecret)
    {
        var sb = new StringBuilder();
        sb.AppendLine("set -eu");
        sb.AppendLine("umask 077");
        sb.AppendLine("""
            OS_NAME="$(uname -s 2>/dev/null || echo unknown)"
            if [ "$OS_NAME" != "Linux" ]; then
              echo "P2P 自有中继 Linux 脚本检测到目标系统为 $OS_NAME。" >&2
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
            $SUDO tee /etc/sysctl.d/99-remoteflow-relay.conf >/dev/null <<'EOF_RF_RELAY_SYSCTL'
            net.core.rmem_max = 16777216
            net.core.wmem_max = 16777216
            net.core.rmem_default = 4194304
            net.core.wmem_default = 4194304
            EOF_RF_RELAY_SYSCTL
            $SUDO sysctl -p /etc/sysctl.d/99-remoteflow-relay.conf >/dev/null 2>&1 || true

            $SUDO tee /opt/remoteflow-relay/relay.py >/dev/null <<'EOF_RF_RELAY_PY'
            #!/usr/bin/env python3
            import hashlib, hmac, json, socket, time

            MAGIC = b"RFR1"
            TTL_SECONDS = 45.0
            MAX_SESSIONS = 1024
            MAX_PACKET_BYTES = 2048
            SOCK_BUF_BYTES = 8 * 1024 * 1024

            def prune(sessions, now):
                stale = [k for k, (_, _, ts) in sessions.items() if now - ts > TTL_SECONDS]
                for k in stale:
                    sessions.pop(k, None)

            def main():
                with open("/etc/remoteflow-relay/config.json", "r", encoding="utf-8") as f:
                    cfg = json.load(f)
                port = int(cfg["listenPort"])
                secret = cfg["sharedSecret"].encode("utf-8")

                sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                try:
                    sock.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, SOCK_BUF_BYTES)
                    sock.setsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF, SOCK_BUF_BYTES)
                except OSError:
                    pass
                sock.bind(("0.0.0.0", port))
                sock.settimeout(15.0)

                sessions = {}  # sid_bytes -> (mac16, {addr: last_seen}, session_last_seen)
                last_prune = time.monotonic()
                compare = hmac.compare_digest
                recvfrom = sock.recvfrom
                sendto = sock.sendto
                monotonic = time.monotonic

                while True:
                    try:
                        data, addr = recvfrom(MAX_PACKET_BYTES + 64)
                    except socket.timeout:
                        now = monotonic()
                        prune(sessions, now)
                        last_prune = now
                        continue
                    except OSError:
                        continue

                    n = len(data)
                    if n < 40 or n > MAX_PACKET_BYTES or data[:4] != MAGIC:
                        continue

                    sid_bytes = data[4:8]
                    entry = sessions.get(sid_bytes)
                    now = monotonic()
                    if entry is not None:
                        cached_mac, peers, _ = entry
                        if not compare(data[8:24], cached_mac):
                            continue
                    else:
                        expected_mac = hmac.new(secret, MAGIC + sid_bytes, hashlib.sha256).digest()[:16]
                        if not compare(data[8:24], expected_mac):
                            continue
                        if len(sessions) >= MAX_SESSIONS:
                            prune(sessions, now)
                            last_prune = now
                            if len(sessions) >= MAX_SESSIONS:
                                continue
                        sessions[sid_bytes] = (expected_mac, {addr: now}, now)
                        continue

                    if now - last_prune >= 15.0:
                        prune(sessions, now)
                        last_prune = now

                    if addr not in peers and len(peers) >= 2:
                        oldest = min(peers.items(), key=lambda kv: kv[1])[0]
                        peers.pop(oldest, None)
                    peers[addr] = now
                    sessions[sid_bytes] = (cached_mac, peers, now)
                    for peer in peers:
                        if peer != addr:
                            try:
                                sendto(data, peer)
                            except OSError:
                                pass

            if __name__ == "__main__":
                main()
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
        $SUDO rm -f /etc/systemd/system/remoteflow-p2p-relay.service /etc/sysctl.d/99-remoteflow-relay.conf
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
