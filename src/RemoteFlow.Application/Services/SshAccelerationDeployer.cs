using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Acceleration;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.Tunnels;

namespace RemoteFlow.Application.Services;

/// <summary>
/// 通过现有 SSH 控制面（含 TOFU 主机密钥校验）对远端 Linux 服务器执行：
/// 只读环境与 BBR 检测、开源 Hysteria2（sing-box）systemd 一键部署、独立 BBR sysctl 调优与卸载回滚。
/// </summary>
public sealed class SshAccelerationDeployer(
    IRemoteShellFactory shellFactory,
    ISshHostKeyPolicy? hostKeyPolicy,
    ISshInteractiveAuthPrompt? authPrompt,
    ILogger<SshAccelerationDeployer> logger) : IAccelerationDeployer
{
    public const string SingBoxVersion = "1.14.9";
    private const string CertBegin = "===RF_CERT_BEGIN===";
    private const string CertEnd = "===RF_CERT_END===";
    private const string StatusBegin = "===RF_STATUS_BEGIN===";
    private const string StatusEnd = "===RF_STATUS_END===";
    private const string FirewallPrefix = "RF_FIREWALL=";

    public async Task<RemoteBbrStatus> ProbeAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, ct)
            .ConfigureAwait(false);
        var result = await shell.RunAsync("sh -s", ToUnixLf(BuildProbeScript()), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(DescribeRemoteFailure("远程环境检查失败", result.ExitCode, result.Error));

        return ParseStatus(result.Output);
    }

    public async Task<AccelerationDeployResult> DeployAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        AccelerationDeployOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(options);
        if (options.ListenPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(options), "监听 UDP 端口必须在 1–65535 之间。");

        var host = sshProfile.Host.Trim();
        var sni = IPAddress.TryParse(host, out _) ? "remoteflow.internal" : SanitizeHost(host);
        var san = IPAddress.TryParse(host, out var ip) ? $"IP:{ip}" : $"DNS:{sni}";
        var password = GenerateSecret();
        var obfsPassword = options.UseSalamanderObfs ? GenerateSecret() : null;
        var serverConfigJson = BuildServerConfigJson(options, password, obfsPassword);
        var script = ToUnixLf(BuildDeployScript(options, sni, san, serverConfigJson));

        logger.LogInformation("开始通过 SSH 控制面部署 Hysteria2 服务端（端口 UDP {Port}，BBR 调优={Bbr}）",
            options.ListenPort, options.EnableBbr);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, ct)
            .ConfigureAwait(false);
        var result = await shell.RunAsync("sh -s", script, ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(DescribeRemoteFailure("远程部署失败", result.ExitCode, result.Error));

        var certPem = ExtractBlock(result.Output, CertBegin, CertEnd)
            ?? throw new InvalidOperationException("部署完成但未收到服务端 TLS 公钥证书。");
        var fingerprint = ComputeCertFingerprintSha256(certPem);
        var status = ParseStatus(result.Output);
        var firewallHint = ExtractLineValue(result.Output, FirewallPrefix);
        if (string.IsNullOrWhiteSpace(firewallHint))
            firewallHint = $"如使用云服务器（如 Azure、阿里云、腾讯云或 AWS），请在网络安全组 (NSG) 或防火墙中允许入站 UDP {options.ListenPort}。";

        var node = new AccelerationNode
        {
            Id = Guid.NewGuid(),
            Name = string.IsNullOrWhiteSpace(options.NodeName)
                ? $"{sshProfile.Name} · Hy2"
                : options.NodeName.Trim(),
            ServerHost = host,
            ServerPort = options.ListenPort,
            Sni = sni,
            CertificatePem = certPem.Trim(),
            TlsFingerprintSha256 = fingerprint,
            UseSalamanderObfs = options.UseSalamanderObfs,
            UpMbps = Math.Max(0, options.UpMbps),
            DownMbps = Math.Max(0, options.DownMbps),
            LinkedSshProfileId = sshProfile.Id,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };

        return new AccelerationDeployResult(
            node,
            new AccelerationSecret(password, obfsPassword),
            status,
            string.IsNullOrWhiteSpace(firewallHint) ? null : firewallHint);
    }

    public async Task UninstallAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        bool removeBbrSysctl,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, ct)
            .ConfigureAwait(false);
        var result = await shell.RunAsync("sh -s", ToUnixLf(BuildUninstallScript(removeBbrSysctl)), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(DescribeRemoteFailure("远程卸载失败", result.ExitCode, result.Error));
    }

    internal static string BuildServerConfigJson(AccelerationDeployOptions options, string password, string? obfsPassword)
    {
        var inbound = new Dictionary<string, object?>
        {
            ["type"] = "hysteria2",
            ["tag"] = "hy2-in",
            ["listen"] = "::",
            ["listen_port"] = options.ListenPort,
            ["users"] = new[] { new { password } },
            ["tls"] = new
            {
                enabled = true,
                certificate_path = "/etc/remoteflow-hy2/cert.pem",
                key_path = "/etc/remoteflow-hy2/key.pem",
                alpn = new[] { "h3" },
            },
        };
        if (options.UseSalamanderObfs && !string.IsNullOrEmpty(obfsPassword))
            inbound["obfs"] = new { type = "salamander", password = obfsPassword };
        if (options.UpMbps > 0 && options.DownMbps > 0)
        {
            inbound["up_mbps"] = options.UpMbps;
            inbound["down_mbps"] = options.DownMbps;
        }

        return JsonSerializer.Serialize(new
        {
            log = new { level = "warn" },
            inbounds = new[] { inbound },
            outbounds = new[] { new { type = "direct", tag = "direct" } },
        });
    }

    internal static string ToUnixLf(string script) => script.Replace("\r\n", "\n").Replace('\r', '\n');

    internal static string BuildProbeScript() => ToUnixLf("""
        set -eu
        echo "===RF_STATUS_BEGIN==="
        os_name="unknown"
        if [ -r /etc/os-release ]; then
          os_name=$(set +u; . /etc/os-release 2>/dev/null && printf '%s' "${PRETTY_NAME:-unknown}" || printf 'unknown')
        fi
        printf 'os=%s\n' "$os_name"
        printf 'arch=%s\n' "$(uname -m)"
        printf 'kernel=%s\n' "$(uname -r)"
        printf 'cc=%s\n' "$(sysctl -n net.ipv4.tcp_congestion_control 2>/dev/null || echo unknown)"
        printf 'qdisc=%s\n' "$(sysctl -n net.core.default_qdisc 2>/dev/null || echo unknown)"
        printf 'ssai=%s\n' "$(sysctl -n net.ipv4.tcp_slow_start_after_idle 2>/dev/null || echo '')"
        printf 'mtu=%s\n' "$(sysctl -n net.ipv4.tcp_mtu_probing 2>/dev/null || echo '')"
        printf 'rmem=%s\n' "$(sysctl -n net.core.rmem_max 2>/dev/null || echo '')"
        printf 'wmem=%s\n' "$(sysctl -n net.core.wmem_max 2>/dev/null || echo '')"
        if [ -f /etc/systemd/system/remoteflow-hy2.service ]; then
          printf 'installed=1\n'
        else
          printf 'installed=0\n'
        fi
        if command -v systemctl >/dev/null 2>&1 && systemctl is-active --quiet remoteflow-hy2.service; then
          printf 'active=1\n'
        else
          printf 'active=0\n'
        fi
        port=""
        if [ -r /etc/remoteflow-hy2/port ]; then
          port=$(cat /etc/remoteflow-hy2/port 2>/dev/null || echo '')
        elif [ "$(id -u)" -ne 0 ] && command -v sudo >/dev/null 2>&1; then
          port=$(sudo -n cat /etc/remoteflow-hy2/port 2>/dev/null || echo '')
        fi
        printf 'port=%s\n' "$port"
        udp443=""
        if command -v ss >/dev/null 2>&1; then
          if ss -lun 2>/dev/null | awk '{print $4}' | grep -Eq '(:|\])443$'; then
            udp443="0"
          else
            udp443="1"
          fi
        fi
        printf 'udp443=%s\n' "$udp443"
        echo "===RF_STATUS_END==="
        """);

    internal static string BuildDeployScript(
        AccelerationDeployOptions options,
        string sni,
        string san,
        string serverConfigJson)
    {
        var bbrBlock = options.EnableBbr
            ? """
              cat > /etc/sysctl.d/99-remoteflow-bbr.conf <<'EOF_BBR'
              net.core.default_qdisc = fq
              net.ipv4.tcp_congestion_control = bbr
              net.ipv4.tcp_slow_start_after_idle = 0
              net.ipv4.tcp_mtu_probing = 1
              net.core.rmem_max = 16777216
              net.core.wmem_max = 16777216
              net.core.rmem_default = 262144
              net.core.wmem_default = 262144
              EOF_BBR
              $SUDO chmod 0644 /etc/sysctl.d/99-remoteflow-bbr.conf
              $SUDO modprobe tcp_bbr 2>/dev/null || true
              $SUDO sysctl -p /etc/sysctl.d/99-remoteflow-bbr.conf >/dev/null 2>&1 || true
              """
            : "";

        var sb = new StringBuilder();
        sb.AppendLine("set -eu");
        sb.AppendLine("umask 077");
        sb.AppendLine("""
            if [ "$(id -u)" -eq 0 ]; then
              SUDO=""
            elif command -v sudo >/dev/null 2>&1; then
              if ! sudo -n true 2>/dev/null; then
                echo "当前 SSH 账号不是 root，且 sudo 需要输入密码；请改用 root 或免密 sudo 账号后重试。" >&2
                exit 10
              fi
              SUDO="sudo -n"
            else
              echo "需要 root 或免密 sudo 权限以安装系统服务与 BBR 参数。" >&2
              exit 10
            fi
            command -v openssl >/dev/null 2>&1 || { echo "缺少 openssl，请先安装。" >&2; exit 11; }
            command -v systemctl >/dev/null 2>&1 || { echo "当前系统无 systemd，暂不支持一键常驻部署。" >&2; exit 12; }
            ARCH=$(uname -m)
            case "$ARCH" in
              x86_64|amd64) SB_ARCH="amd64" ;;
              aarch64|arm64) SB_ARCH="arm64" ;;
              *) echo "暂不支持的 CPU 架构: $ARCH" >&2; exit 13 ;;
            esac
            """);
        sb.AppendLine($"VER=\"{SingBoxVersion}\"");
        sb.AppendLine($"PORT=\"{options.ListenPort.ToString(CultureInfo.InvariantCulture)}\"");
        sb.AppendLine("""
            INSTALL_DIR="/usr/local/lib/remoteflow-hy2"
            CONF_DIR="/etc/remoteflow-hy2"
            BIN="$INSTALL_DIR/sing-box"
            $SUDO mkdir -p "$INSTALL_DIR" "$CONF_DIR"
            $SUDO chmod 0755 "$INSTALL_DIR"
            $SUDO chmod 0700 "$CONF_DIR"
            NEED_DL=1
            if [ -x "$BIN" ] && "$BIN" version 2>/dev/null | grep -q "$VER"; then
              NEED_DL=0
            fi
            if [ "$NEED_DL" -eq 1 ]; then
              TMP=$(mktemp -d)
              trap 'rm -rf "$TMP"' EXIT
              URL="https://github.com/SagerNet/sing-box/releases/download/v${VER}/sing-box-${VER}-linux-${SB_ARCH}.tar.gz"
              if command -v curl >/dev/null 2>&1; then
                curl -fsSL --retry 2 --connect-timeout 10 --max-time 45 "$URL" -o "$TMP/sb.tar.gz"
              elif command -v wget >/dev/null 2>&1; then
                wget -q --timeout=15 --tries=2 -O "$TMP/sb.tar.gz" "$URL"
              else
                echo "缺少 curl 或 wget，无法下载 sing-box 服务端。" >&2
                exit 14
              fi
              tar -xzf "$TMP/sb.tar.gz" -C "$TMP"
              FOUND=$(find "$TMP" -type f -name sing-box | head -n 1)
              [ -n "$FOUND" ] || { echo "压缩包中未找到 sing-box 可执行文件。" >&2; exit 15; }
              $SUDO install -m 0755 "$FOUND" "$BIN"
            fi
            if ! $SUDO test -s "$CONF_DIR/cert.pem" || ! $SUDO test -s "$CONF_DIR/key.pem"; then
              TMP_CERT=$(mktemp -d)
              openssl ecparam -name prime256v1 -genkey -noout -out "$TMP_CERT/key.pem"
            """);
        sb.AppendLine($"  openssl req -new -x509 -days 3650 -key \"$TMP_CERT/key.pem\" -out \"$TMP_CERT/cert.pem\" -subj \"/CN={sni}\" -addext \"subjectAltName={san}\" 2>/dev/null || openssl req -new -x509 -days 3650 -key \"$TMP_CERT/key.pem\" -out \"$TMP_CERT/cert.pem\" -subj \"/CN={sni}\" 2>/dev/null");
        sb.AppendLine("""
              $SUDO install -m 0644 "$TMP_CERT/cert.pem" "$CONF_DIR/cert.pem"
              $SUDO install -m 0600 "$TMP_CERT/key.pem" "$CONF_DIR/key.pem"
              rm -rf "$TMP_CERT"
            fi
            TMP_CFG=$(mktemp)
            cat > "$TMP_CFG" <<'EOF_RF_CFG'
            """);
        sb.AppendLine(serverConfigJson);
        sb.AppendLine("""
            EOF_RF_CFG
            $SUDO install -m 0600 "$TMP_CFG" "$CONF_DIR/config.json"
            rm -f "$TMP_CFG"
            printf '%s\n' "$PORT" | $SUDO tee "$CONF_DIR/port" >/dev/null
            $SUDO chmod 0644 "$CONF_DIR/port"
            $SUDO "$BIN" check -c "$CONF_DIR/config.json"
            TMP_UNIT=$(mktemp)
            cat > "$TMP_UNIT" <<'EOF_RF_UNIT'
            [Unit]
            Description=RemoteFlow Hysteria2 Acceleration Server (sing-box)
            After=network-online.target
            Wants=network-online.target

            [Service]
            Type=simple
            ExecStart=/usr/local/lib/remoteflow-hy2/sing-box run -c /etc/remoteflow-hy2/config.json
            Restart=on-failure
            RestartSec=3
            LimitNOFILE=1048576
            NoNewPrivileges=yes
            ProtectSystem=strict
            PrivateTmp=yes
            ReadOnlyPaths=/etc/remoteflow-hy2

            [Install]
            WantedBy=multi-user.target
            EOF_RF_UNIT
            $SUDO install -m 0644 "$TMP_UNIT" /etc/systemd/system/remoteflow-hy2.service
            rm -f "$TMP_UNIT"
            $SUDO systemctl daemon-reload
            $SUDO systemctl enable --now remoteflow-hy2.service
            $SUDO systemctl restart remoteflow-hy2.service
            """);
        if (!string.IsNullOrEmpty(bbrBlock))
            sb.AppendLine(bbrBlock.Replace("cat > /etc/sysctl.d/99-remoteflow-bbr.conf", "$SUDO tee /etc/sysctl.d/99-remoteflow-bbr.conf >/dev/null", StringComparison.Ordinal));
        sb.AppendLine("""
            FW=""
            if command -v ufw >/dev/null 2>&1 && $SUDO ufw status 2>/dev/null | grep -qi "Status: active"; then
              FW="检测到 ufw 已启用，请放行 UDP ${PORT}：sudo ufw allow ${PORT}/udp"
            elif command -v firewall-cmd >/dev/null 2>&1 && $SUDO firewall-cmd --state 2>/dev/null | grep -qi "running"; then
              FW="检测到 firewalld 已启用，请放行 UDP ${PORT}：sudo firewall-cmd --permanent --add-port=${PORT}/udp && sudo firewall-cmd --reload"
            fi
            printf 'RF_FIREWALL=%s\n' "$FW"
            echo "===RF_CERT_BEGIN==="
            $SUDO cat "$CONF_DIR/cert.pem"
            echo "===RF_CERT_END==="
            """);
        sb.AppendLine(BuildProbeScript());
        return ToUnixLf(sb.ToString());
    }

    internal static string BuildUninstallScript(bool removeBbrSysctl) => ToUnixLf($$"""
        set -eu
        if [ "$(id -u)" -eq 0 ]; then
          SUDO=""
        elif command -v sudo >/dev/null 2>&1; then
          SUDO="sudo -n"
        else
          echo "需要 root 或免密 sudo 权限以卸载服务。" >&2
          exit 10
        fi
        if command -v systemctl >/dev/null 2>&1; then
          $SUDO systemctl disable --now remoteflow-hy2.service 2>/dev/null || true
        fi
        $SUDO rm -f /etc/systemd/system/remoteflow-hy2.service
        $SUDO rm -rf /usr/local/lib/remoteflow-hy2 /etc/remoteflow-hy2
        {{(removeBbrSysctl ? "$SUDO rm -f /etc/sysctl.d/99-remoteflow-bbr.conf && $SUDO sysctl --system >/dev/null 2>&1 || true" : "")}}
        if command -v systemctl >/dev/null 2>&1; then
          $SUDO systemctl daemon-reload
        fi
        """);

    internal static RemoteBbrStatus ParseStatus(string output)
    {
        var block = ExtractBlock(output, StatusBegin, StatusEnd) ?? output;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in block.Split('\n'))
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=');
            if (eq > 0) map[line[..eq]] = line[(eq + 1)..].Trim();
        }
        static int? ParseInt(Dictionary<string, string> m, string k) =>
            m.TryGetValue(k, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
        static long? ParseLong(Dictionary<string, string> m, string k) =>
            m.TryGetValue(k, out var v) && long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

        return new RemoteBbrStatus(
            OsPrettyName: map.GetValueOrDefault("os", "unknown"),
            Architecture: map.GetValueOrDefault("arch", "unknown"),
            KernelVersion: map.GetValueOrDefault("kernel", "unknown"),
            CongestionControl: map.GetValueOrDefault("cc", "unknown"),
            DefaultQdisc: map.GetValueOrDefault("qdisc", "unknown"),
            SlowStartAfterIdle: ParseInt(map, "ssai"),
            MtuProbing: ParseInt(map, "mtu"),
            RmemMax: ParseLong(map, "rmem"),
            WmemMax: ParseLong(map, "wmem"),
            ServiceInstalled: map.GetValueOrDefault("installed") == "1",
            ServiceActive: map.GetValueOrDefault("active") == "1",
            ServicePort: ParseInt(map, "port"),
            Udp443Free: map.GetValueOrDefault("udp443") switch
            {
                "1" => true,
                "0" => false,
                _ => null,
            });
    }

    internal static string ComputeCertFingerprintSha256(string certPem)
    {
        using var cert = X509Certificate2.CreateFromPem(certPem);
        return Convert.ToHexString(SHA256.HashData(cert.RawData));
    }

    private static string? ExtractBlock(string text, string begin, string end)
    {
        var i = text.IndexOf(begin, StringComparison.Ordinal);
        if (i < 0) return null;
        i += begin.Length;
        var j = text.IndexOf(end, i, StringComparison.Ordinal);
        return j < 0 ? null : text[i..j].Trim();
    }

    private static string? ExtractLineValue(string text, string prefix)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith(prefix, StringComparison.Ordinal))
                return line[prefix.Length..].Trim();
        }
        return null;
    }

    private static string GenerateSecret()
    {
        Span<byte> bytes = stackalloc byte[24];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string SanitizeHost(string host)
    {
        var ok = host.Length is > 0 and <= 253 &&
                 host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-');
        return ok ? host.ToLowerInvariant() : "remoteflow.internal";
    }

    internal static string DescribeRemoteFailure(string action, int exitCode, string stderr)
    {
        if (stderr.Contains("'sh' is not recognized", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("不是内部或外部命令", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("operable program or batch file", StringComparison.OrdinalIgnoreCase))
        {
            return $"{action}：检测到目标 SSH 主机是 Windows（默认 shell 为 cmd.exe），一键部署 Hysteria2 与 Linux BBR 当前仅支持带 systemd 的 Linux 服务器。请改选一台 Linux SSH 服务器重试。";
        }
        return $"{action}（退出码 {exitCode}）：{TrimError(stderr)}";
    }

    private static string TrimError(string stderr)
    {
        var text = stderr.Trim();
        return text.Length > 300 ? text[..300] + "…" : text;
    }
}
