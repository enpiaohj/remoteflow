using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.Tunnels;

namespace RemoteFlow.Application.Services;

/// <summary>
/// 通过 SSH 控制面在远程 Mac 上检测、编译部署与卸载纯 Swift 硬件 H.264 轻代理（ScreenCaptureKit + VideoToolbox）。
/// 无需 sudo / root，运行在当前登录用户的 Aqua 图形会话 LaunchAgent 中；支持直连与经 SSH 跳转主机部署。
/// </summary>
public sealed class SshMacStreamDeployer(
    IRemoteShellFactory shellFactory,
    ISshHostKeyPolicy? hostKeyPolicy,
    ISshInteractiveAuthPrompt? authPrompt,
    ILogger<SshMacStreamDeployer> logger) : IMacStreamDeployer
{
    public const string AgentVersion = MacStreamProtocol.AgentVersion;
    public const string AgentBuild = MacStreamProtocol.CurrentAgentBuild;

    private const string StatusBegin = "===RF_MAC_STATUS_BEGIN===";
    private const string StatusEnd = "===RF_MAC_STATUS_END===";
    private const string CertBegin = "===RF_MAC_CERT_BEGIN===";
    private const string CertEnd = "===RF_MAC_CERT_END===";
    private const string ConfigBegin = "===RF_MAC_CFG_BEGIN===";
    private const string ConfigEnd = "===RF_MAC_CFG_END===";
    private const string IdentityBegin = "===RF_MAC_ID_BEGIN===";
    private const string IdentityEnd = "===RF_MAC_ID_END===";
    private const string EmbeddedSwiftResource = "RemoteFlow.MacStream.RemoteFlowMacAgent.swift";
    private const string EmbeddedP2pSwiftResource = "RemoteFlow.MacStream.RemoteFlowMacP2pHost.swift";
    private const string EmbeddedIconResource = "RemoteFlow.MacStream.AgentIcon.png";

    public async Task<MacStreamProbeStatus> ProbeAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        ISessionRoute? route = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, route, ct)
            .ConfigureAwait(false);
        var result = await shell.RunAsync("sh -s", ToUnixLf(BuildProbeScript()), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(DescribeFailure("检测 Mac 环境失败", result.ExitCode, result.Error, sshProfile));
        return ParseStatus(result.Output);
    }

    public async Task<MacStreamDeployResult> DeployAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        int listenPort,
        ISessionRoute? route = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);
        if (listenPort is < 1024 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(listenPort), "监听端口必须在 1024–65535 之间。");

        var host = sshProfile.Host.Trim();
        var sni = IPAddress.TryParse(host, out _) ? "remoteflow-mac.internal" : SanitizeHost(host);
        var san = IPAddress.TryParse(host, out var ip) ? $"IP:{ip}" : $"DNS:{sni}";
        var authToken = GenerateSecret(32);
        var p12Password = GenerateSecret(24);
        var swiftSource = LoadEmbeddedSwiftSource();
        var p2pSwiftSource = LoadEmbeddedP2pSwiftSource();
        var iconPngBase64 = LoadEmbeddedIconBase64();
        var script = ToUnixLf(BuildDeployScript(listenPort, authToken, p12Password, sni, san, swiftSource, iconPngBase64, p2pSwiftSource));

        logger.LogInformation("开始通过 SSH 在远程 Mac 上部署 H.264 轻代理（端口 TCP {Port}，经跳转={ViaRoute}）",
            listenPort, route is not null);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, route, ct)
            .ConfigureAwait(false);
        var result = await shell.RunAsync("sh -s", script, ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(DescribeFailure("部署 Mac 高速画面轻代理失败", result.ExitCode, result.Error, sshProfile));

        var certPem = ExtractBlock(result.Output, CertBegin, CertEnd)
            ?? throw new InvalidOperationException("部署完成但未收到 Mac 轻代理的 TLS 公钥证书。");
        var fingerprint = ComputeCertFingerprintSha256(certPem);
        var (effectivePort, effectiveToken) = ParseConfigBlock(result.Output, listenPort, authToken);
        var status = ParseStatus(result.Output);

        return new MacStreamDeployResult(
            ListenPort: effectivePort,
            CertificatePem: certPem.Trim(),
            TlsFingerprintSha256: fingerprint,
            AgentVersion: string.IsNullOrWhiteSpace(status.AgentBuild) ? AgentBuild : status.AgentBuild,
            Secret: new MacStreamSecret(effectiveToken),
            Status: status);
    }

    public async Task<MacStreamDeployResult> AdoptAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        ISessionRoute? route = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);

        logger.LogInformation("开始通过 SSH 无损接入远端 Mac 已安装的轻代理（经跳转={ViaRoute}）", route is not null);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, route, ct)
            .ConfigureAwait(false);
        var result = await shell.RunAsync("sh -s", ToUnixLf(BuildAdoptScript()), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(DescribeFailure("接入现有 Mac 轻代理失败", result.ExitCode, result.Error, sshProfile));

        var certPem = ExtractBlock(result.Output, CertBegin, CertEnd)
            ?? throw new InvalidOperationException("未读取到远端 Mac 轻代理的 TLS 公钥证书。");
        var (port, token) = ParseConfigBlock(result.Output, fallbackPort: 0, fallbackToken: string.Empty);
        if (port is < 1 or > 65535 || string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("远端 Mac 轻代理配置文件缺少有效端口或认证令牌，请尝试重新部署。");

        var fingerprint = ComputeCertFingerprintSha256(certPem);
        var status = ParseStatus(result.Output);

        return new MacStreamDeployResult(
            ListenPort: port,
            CertificatePem: certPem.Trim(),
            TlsFingerprintSha256: fingerprint,
            AgentVersion: string.IsNullOrWhiteSpace(status.AgentBuild) ? AgentBuild : status.AgentBuild,
            Secret: new MacStreamSecret(token),
            Status: status);
    }

    public async Task<MacStreamProbeStatus> RestartAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        ISessionRoute? route = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, route, ct)
            .ConfigureAwait(false);
        var result = await shell.RunAsync("sh -s", ToUnixLf(BuildRestartScript()), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(DescribeFailure("重启 Mac 轻代理失败", result.ExitCode, result.Error, sshProfile));
        return ParseStatus(result.Output);
    }

    public async Task UninstallAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        ISessionRoute? route = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, route, ct)
            .ConfigureAwait(false);
        var result = await shell.RunAsync("sh -s", ToUnixLf(BuildUninstallScript()), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(DescribeFailure("卸载 Mac 轻代理失败", result.ExitCode, result.Error, sshProfile));
    }

    public async Task<MacStreamDeviceIdentity> ReadDeviceIdentityAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        ISessionRoute? route = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, route, ct)
            .ConfigureAwait(false);
        var result = await shell.RunAsync("sh -s", ToUnixLf(BuildReadIdentityScript()), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(DescribeFailure("读取 Mac 硬件设备标识失败", result.ExitCode, result.Error, sshProfile));

        return ParseDeviceIdentity(result.Output, sshProfile.Name);
    }

    public async Task ConfigureP2pAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        MacStreamP2pDeployConfig? config,
        ISessionRoute? route = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);

        var script = config is not null
            ? BuildConfigureP2pScript(config)
            : BuildDisableP2pScript();

        logger.LogInformation("{Action} 远端 Mac 轻代理 P2P 跨网直连（经跳转={ViaRoute}）",
            config is not null ? "配置并启用" : "关闭并清理", route is not null);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, route, ct)
            .ConfigureAwait(false);
        var result = await shell.RunAsync("sh -s", ToUnixLf(script), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(DescribeFailure(
                config is not null ? "配置 Mac P2P 跨网直连失败" : "关闭 Mac P2P 跨网直连失败",
                result.ExitCode, result.Error, sshProfile));
    }

    internal static string LoadEmbeddedSwiftSource()
    {
        using var stream = typeof(SshMacStreamDeployer).Assembly.GetManifestResourceStream(EmbeddedSwiftResource)
            ?? throw new InvalidOperationException($"未找到内嵌的 Mac 轻代理源码资源：{EmbeddedSwiftResource}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    internal static string LoadEmbeddedP2pSwiftSource()
    {
        using var stream = typeof(SshMacStreamDeployer).Assembly.GetManifestResourceStream(EmbeddedP2pSwiftResource)
            ?? throw new InvalidOperationException($"未找到内嵌的 Mac P2P 源码资源：{EmbeddedP2pSwiftResource}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    internal static string LoadEmbeddedIconBase64()
    {
        using var stream = typeof(SshMacStreamDeployer).Assembly.GetManifestResourceStream(EmbeddedIconResource);
        if (stream is null) return string.Empty;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return Convert.ToBase64String(ms.ToArray());
    }

    internal static string BuildProbeScript() => ToUnixLf("""
        set -eu
        OS_NAME="$(uname -s 2>/dev/null || echo unknown)"
        if [ "$OS_NAME" != "Darwin" ]; then
          echo "目标主机系统为 $OS_NAME，Mac 高速画面轻代理仅支持 macOS 13 及以上系统。" >&2
          exit 11
        fi
        if [ -d "/Applications/RemoteFlowAgent.app" ]; then
          APP_DIR="/Applications/RemoteFlowAgent.app"
        elif [ -d "$HOME/Applications/RemoteFlowAgent.app" ]; then
          APP_DIR="$HOME/Applications/RemoteFlowAgent.app"
        else
          APP_DIR="$HOME/Library/Application Support/RemoteFlow/RemoteFlowAgent.app"
        fi
        BIN="$APP_DIR/Contents/MacOS/RemoteFlowAgent"
        CFG="$HOME/Library/Application Support/RemoteFlow/mac-stream.json"
        UID_NUM="$(id -u)"
        echo "===RF_MAC_STATUS_BEGIN==="
        printf 'os=macOS %s\n' "$(sw_vers -productVersion 2>/dev/null || echo unknown)"
        printf 'arch=%s\n' "$(uname -m 2>/dev/null || echo unknown)"
        if command -v swiftc >/dev/null 2>&1; then
          printf 'swiftc=1\n'
        else
          printf 'swiftc=0\n'
        fi
        if [ -x "$BIN" ]; then
          printf 'installed=1\n'
        else
          printf 'installed=0\n'
        fi
        if pgrep -x RemoteFlowAgent >/dev/null 2>&1; then
          printf 'running=1\n'
        else
          printf 'running=0\n'
        fi
        if [ -d "$APP_DIR" ] && codesign -d -r- "$APP_DIR" 2>&1 | grep -q "certificate leaf"; then
          printf 'signMode=persistent\n'
        else
          printf 'signMode=adhoc\n'
        fi
        PORT=""
        if [ -r "$CFG" ]; then
          PORT=$(sed -n 's/.*"listenPort"[[:space:]]*:[[:space:]]*\([0-9]*\).*/\1/p' "$CFG" | head -n 1)
        fi
        printf 'port=%s\n' "$PORT"
        SCREEN=""
        ACCESS=""
        AGENT_BUILD=""
        if [ -x "$BIN" ]; then
          ST=$("$BIN" --status 2>/dev/null || true)
          SCREEN=$(printf '%s\n' "$ST" | sed -n 's/^screen=//p' | head -n 1)
          ACCESS=$(printf '%s\n' "$ST" | sed -n 's/^access=//p' | head -n 1)
          AGENT_BUILD=$(printf '%s\n' "$ST" | sed -n 's/^agentBuild=//p' | head -n 1)
        fi
        if [ -z "$AGENT_BUILD" ] && [ -r "$APP_DIR/Contents/Info.plist" ]; then
          AGENT_BUILD=$(/usr/libexec/PlistBuddy -c "Print :CFBundleVersion" "$APP_DIR/Contents/Info.plist" 2>/dev/null || true)
        fi
        printf 'screen=%s\n' "$SCREEN"
        printf 'access=%s\n' "$ACCESS"
        printf 'agentBuild=%s\n' "$AGENT_BUILD"
        echo "===RF_MAC_STATUS_END==="
        """);

    internal static string BuildDeployScript(
        int listenPort,
        string authToken,
        string p12Password,
        string sni,
        string san,
        string swiftSource,
        string iconPngBase64 = "",
        string? p2pSwiftSource = null)
    {
        var effectiveP2pSource = p2pSwiftSource ?? LoadEmbeddedP2pSwiftSource();
        var configJson = JsonSerializer.Serialize(new
        {
            listenPort,
            authToken,
            pkcs12Path = "__P12_PATH__",
            pkcs12Password = p12Password,
        });

        var sb = new StringBuilder();
        sb.AppendLine("set -eu");
        sb.AppendLine("umask 077");
        sb.AppendLine("""
            OS_NAME="$(uname -s 2>/dev/null || echo unknown)"
            if [ "$OS_NAME" != "Darwin" ]; then
              echo "目标主机系统为 $OS_NAME，Mac 高速画面轻代理仅支持 macOS 13 及以上系统。" >&2
              exit 11
            fi
            if ! command -v swiftc >/dev/null 2>&1; then
              echo "未检测到 Swift 编译器（swiftc）。请在 Mac 终端执行 xcode-select --install 完成安装后重试。" >&2
              exit 12
            fi
            if ! command -v openssl >/dev/null 2>&1; then
              echo "未检测到 openssl 命令。" >&2
              exit 13
            fi

            BASE_DIR="$HOME/Library/Application Support/RemoteFlow"
            if [ -w "/Applications" ]; then
              APP_DIR="/Applications/RemoteFlowAgent.app"
              rm -rf "$HOME/Applications/RemoteFlowAgent.app" "$BASE_DIR/RemoteFlowAgent.app"
            else
              mkdir -p "$HOME/Applications"
              APP_DIR="$HOME/Applications/RemoteFlowAgent.app"
              rm -rf "$BASE_DIR/RemoteFlowAgent.app"
            fi
            MACOS_DIR="$APP_DIR/Contents/MacOS"
            RES_DIR="$APP_DIR/Contents/Resources"
            PLIST_DIR="$HOME/Library/LaunchAgents"
            PLIST_PATH="$PLIST_DIR/cn.remoteflow.mac-agent.plist"
            SRC_FILE="$BASE_DIR/main.swift"
            P2P_SRC_FILE="$BASE_DIR/RemoteFlowMacP2pHost.swift"
            BIN_PATH="$MACOS_DIR/RemoteFlowAgent"
            ICON_PATH="$RES_DIR/AppIcon.icns"
            CERT_PATH="$BASE_DIR/mac-stream-cert.pem"
            KEY_PATH="$BASE_DIR/mac-stream-key.pem"
            P12_PATH="$BASE_DIR/mac-stream-identity.p12"
            CFG_PATH="$BASE_DIR/mac-stream.json"
            LOG_PATH="$BASE_DIR/mac-stream.log"

            mkdir -p "$BASE_DIR" "$MACOS_DIR" "$RES_DIR" "$PLIST_DIR"

            cat > "$APP_DIR/Contents/Info.plist" <<'EOF_RF_INFO'
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>CFBundleDevelopmentRegion</key><string>zh_CN</string>
              <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
              <key>CFBundleIdentifier</key><string>cn.remoteflow.mac-agent</string>
              <key>CFBundleName</key><string>RemoteFlowAgent</string>
              <key>CFBundleDisplayName</key><string>RemoteFlowAgent</string>
              <key>CFBundleExecutable</key><string>RemoteFlowAgent</string>
              <key>CFBundleIconFile</key><string>AppIcon.icns</string>
              <key>CFBundleVersion</key><string>0.2.11</string>
              <key>CFBundleShortVersionString</key><string>0.2.11</string>
              <key>CFBundlePackageType</key><string>APPL</string>
              <key>LSMinimumSystemVersion</key><string>13.0</string>
              <key>LSUIElement</key><true/>
              <key>NSHighResolutionCapable</key><true/>
              <key>NSScreenCaptureUsageDescription</key><string>RemoteFlowAgent 需要屏幕录制权限以提供低延迟 H.264 远程桌面画面。</string>
              <key>NSAccessibilityUsageDescription</key><string>RemoteFlowAgent 需要辅助功能权限以转发远程鼠标和键盘输入。</string>
            </dict>
            </plist>
            EOF_RF_INFO

            cat > "$SRC_FILE" <<'EOF_RF_SWIFT'
            """);
        sb.AppendLine(ToUnixLf(swiftSource));
        sb.AppendLine("EOF_RF_SWIFT");
        sb.AppendLine("cat > \"$P2P_SRC_FILE\" <<'EOF_RF_P2P_SWIFT'");
        sb.AppendLine(ToUnixLf(effectiveP2pSource));
        sb.AppendLine("EOF_RF_P2P_SWIFT");
        sb.AppendLine("""
            HASH_FILE="$BASE_DIR/mac-stream-build.sha256"
            ICON_B64="$BASE_DIR/AgentIcon.png.b64"
            cat > "$ICON_B64" <<'EOF_RF_ICON'
            """);
        if (!string.IsNullOrWhiteSpace(iconPngBase64))
        {
            for (var i = 0; i < iconPngBase64.Length; i += 76)
                sb.AppendLine(iconPngBase64.Substring(i, Math.Min(76, iconPngBase64.Length - i)));
        }
        sb.AppendLine("""
            EOF_RF_ICON
            NEW_HASH="$(cat "$SRC_FILE" "$P2P_SRC_FILE" "$APP_DIR/Contents/Info.plist" "$ICON_B64" | shasum -a 256 | awk '{print $1}')"
            OLD_HASH="$(cat "$HASH_FILE" 2>/dev/null || true)"
            if [ ! -x "$BIN_PATH" ] || [ ! -s "$ICON_PATH" ] || [ "$NEW_HASH" != "$OLD_HASH" ]; then
              TMP_BIN="$BASE_DIR/RemoteFlowAgent.tmp"
              swiftc -O "$SRC_FILE" "$P2P_SRC_FILE" -o "$TMP_BIN" \
                -framework Foundation -framework Accelerate -framework AppKit -framework ApplicationServices -framework CoreGraphics \
                -framework CoreMedia -framework CoreAudio -framework AudioToolbox -framework VideoToolbox -framework ScreenCaptureKit \
                -framework ImageIO -framework UniformTypeIdentifiers \
                -framework Network -framework Security -framework IOKit
              mv -f "$TMP_BIN" "$BIN_PATH"
              # 生成独立专属的 Mac 轻代理图标 AppIcon.icns（512px RGBA 源图 + 强制 PNG 格式，完整 iconset 避免 macOS 图标异常）
              if [ -s "$ICON_B64" ] && command -v base64 >/dev/null 2>&1; then
                TMP_PNG="$BASE_DIR/AgentIcon.png"
                TMP_ICONSET="$BASE_DIR/AppIcon.iconset"
                rm -rf "$TMP_ICONSET" "$TMP_PNG" "$ICON_PATH"
                if (base64 -D -i "$ICON_B64" -o "$TMP_PNG" 2>/dev/null || base64 --decode "$ICON_B64" > "$TMP_PNG" 2>/dev/null) && [ -s "$TMP_PNG" ]; then
                  if command -v sips >/dev/null 2>&1 && command -v iconutil >/dev/null 2>&1; then
                    mkdir -p "$TMP_ICONSET"
                    sips -s format png -z 16 16     "$TMP_PNG" --out "$TMP_ICONSET/icon_16x16.png"      >/dev/null 2>&1 || true
                    sips -s format png -z 32 32     "$TMP_PNG" --out "$TMP_ICONSET/icon_16x16@2x.png"   >/dev/null 2>&1 || true
                    sips -s format png -z 32 32     "$TMP_PNG" --out "$TMP_ICONSET/icon_32x32.png"      >/dev/null 2>&1 || true
                    sips -s format png -z 64 64     "$TMP_PNG" --out "$TMP_ICONSET/icon_32x32@2x.png"   >/dev/null 2>&1 || true
                    sips -s format png -z 128 128   "$TMP_PNG" --out "$TMP_ICONSET/icon_128x128.png"    >/dev/null 2>&1 || true
                    sips -s format png -z 256 256   "$TMP_PNG" --out "$TMP_ICONSET/icon_128x128@2x.png" >/dev/null 2>&1 || true
                    sips -s format png -z 256 256   "$TMP_PNG" --out "$TMP_ICONSET/icon_256x256.png"    >/dev/null 2>&1 || true
                    sips -s format png -z 512 512   "$TMP_PNG" --out "$TMP_ICONSET/icon_256x256@2x.png" >/dev/null 2>&1 || true
                    sips -s format png -z 512 512   "$TMP_PNG" --out "$TMP_ICONSET/icon_512x512.png"    >/dev/null 2>&1 || true
                    sips -s format png -z 1024 1024 "$TMP_PNG" --out "$TMP_ICONSET/icon_512x512@2x.png" >/dev/null 2>&1 || true
                    iconutil -c icns "$TMP_ICONSET" -o "$ICON_PATH" >/dev/null 2>&1 || true
                  fi
                fi
                rm -rf "$TMP_ICONSET" "$TMP_PNG"
              fi
              # 脚本开头设了 umask 077 保护密钥，这里必须恢复 .app 标准权限（目录 755、文件 644、可执行文件 755），
              # 否则 macOS 15 LaunchServices / Finder 无法读取 Info.plist 会把应用图标标成“禁止/不可用”。
              xattr -cr "$APP_DIR" 2>/dev/null || true
              chmod 0755 "$APP_DIR" "$APP_DIR/Contents" "$MACOS_DIR" "$RES_DIR" "$BIN_PATH"
              chmod 0644 "$APP_DIR/Contents/Info.plist"
              if [ -f "$ICON_PATH" ]; then chmod 0644 "$ICON_PATH"; fi

              # 本机持久化自签代码签名证书（存放在专属私有钥匙串 codesign.keychain-db，免 login 钥匙串密码、免弹窗、免 Apple 付费开发者账号）：
              # 显式锁定 Designated Requirement 为 identifier + 证书叶节点 SHA-1 指纹，替代每次编译都会变化的 ad-hoc cdhash；
              # 首次迁移授权一次后，后续所有轻代理更新均完整保留“屏幕录制”与“辅助功能”权限，无需重复授权！
              CS_KEYCHAIN="$BASE_DIR/codesign.keychain-db"
              CS_PASS_FILE="$BASE_DIR/codesign.pass"
              CS_SHA1_FILE="$BASE_DIR/codesign.sha1"
              CS_MIGRATED_FILE="$BASE_DIR/codesign.migrated"
              SIGNED_PERSISTENT=0

              create_rf_codesign_keychain() {
                CS_PASS="$(openssl rand -hex 24 2>/dev/null || echo 'rf_local_cs_keychain_v1')"
                CS_CNF="$BASE_DIR/codesign.cnf"
                CS_KEY="$BASE_DIR/codesign.key"
                CS_CRT="$BASE_DIR/codesign.crt"
                CS_P12="$BASE_DIR/codesign.p12"
                rm -f "$CS_KEYCHAIN" "$CS_CNF" "$CS_KEY" "$CS_CRT" "$CS_P12" "$CS_PASS_FILE" "$CS_SHA1_FILE"
                cat > "$CS_CNF" <<'EOF_RF_CS_CNF'
            [req]
            distinguished_name = dn
            x509_extensions = v3_cs
            prompt = no
            [dn]
            CN = RemoteFlow Local CodeSign
            O = RemoteFlow
            [v3_cs]
            basicConstraints = critical,CA:FALSE
            subjectKeyIdentifier = hash
            authorityKeyIdentifier = keyid:always
            keyUsage = critical,digitalSignature
            extendedKeyUsage = critical,codeSigning
            EOF_RF_CS_CNF
                if openssl req -x509 -newkey rsa:2048 -nodes -days 3650 -config "$CS_CNF" -extensions v3_cs -keyout "$CS_KEY" -out "$CS_CRT" >/dev/null 2>&1; then
                  CS_SHA1="$(openssl x509 -in "$CS_CRT" -noout -fingerprint -sha1 2>/dev/null | sed 's/.*=//;s/://g' | tr '[:lower:]' '[:upper:]' || true)"
                  if [ -n "$CS_SHA1" ] && (openssl pkcs12 -export -legacy -in "$CS_CRT" -inkey "$CS_KEY" -out "$CS_P12" -passout "pass:$CS_PASS" >/dev/null 2>&1 || openssl pkcs12 -export -in "$CS_CRT" -inkey "$CS_KEY" -out "$CS_P12" -passout "pass:$CS_PASS" >/dev/null 2>&1); then
                    if security create-keychain -p "$CS_PASS" "$CS_KEYCHAIN" >/dev/null 2>&1 \
                       && security set-keychain-settings "$CS_KEYCHAIN" >/dev/null 2>&1 \
                       && security unlock-keychain -p "$CS_PASS" "$CS_KEYCHAIN" >/dev/null 2>&1 \
                       && security import "$CS_P12" -k "$CS_KEYCHAIN" -f pkcs12 -P "$CS_PASS" -A -T /usr/bin/codesign -T /usr/bin/security >/dev/null 2>&1; then
                      security set-key-partition-list -S apple-tool:,apple:,codesign: -s -k "$CS_PASS" "$CS_KEYCHAIN" >/dev/null 2>&1 || true
                      printf '%s\n' "$CS_PASS" > "$CS_PASS_FILE"
                      printf '%s\n' "$CS_SHA1" > "$CS_SHA1_FILE"
                      chmod 0600 "$CS_KEYCHAIN" "$CS_PASS_FILE" "$CS_SHA1_FILE"
                    fi
                  fi
                fi
                rm -f "$CS_CNF" "$CS_KEY" "$CS_CRT" "$CS_P12"
              }

              try_rf_persistent_codesign() {
                SIGNED_PERSISTENT=0
                if [ ! -s "$CS_KEYCHAIN" ] || [ ! -s "$CS_PASS_FILE" ] || [ ! -s "$CS_SHA1_FILE" ]; then
                  return 1
                fi
                CS_PASS="$(cat "$CS_PASS_FILE" 2>/dev/null || true)"
                CS_SHA1="$(cat "$CS_SHA1_FILE" 2>/dev/null || true)"
                if [ -z "$CS_PASS" ] || [ -z "$CS_SHA1" ]; then
                  return 1
                fi
                security unlock-keychain -p "$CS_PASS" "$CS_KEYCHAIN" >/dev/null 2>&1 || true
                security set-key-partition-list -S apple-tool:,apple:,codesign: -s -k "$CS_PASS" "$CS_KEYCHAIN" >/dev/null 2>&1 || true
                # 部分 Intel macOS 上 codesign --keychain 仍查用户搜索列表：用换行符切分（安全保留含空格路径），签完立即还原。
                ORIG_KCS="$(security list-keychains -d user 2>/dev/null | sed 's/^[[:space:]]*"//;s/"[[:space:]]*$//' || true)"
                OLD_IFS="$IFS"
                IFS='
            '
                set -- $ORIG_KCS
                IFS="$OLD_IFS"
                if [ "$#" -gt 0 ]; then
                  security list-keychains -d user -s "$CS_KEYCHAIN" "$@" >/dev/null 2>&1 || true
                else
                  security list-keychains -d user -s "$CS_KEYCHAIN" >/dev/null 2>&1 || true
                fi
                CS_REQ="designated => identifier \"cn.remoteflow.mac-agent\" and certificate leaf = H\"$CS_SHA1\""
                if (umask 022 && codesign --force --deep --timestamp=none --keychain "$CS_KEYCHAIN" --sign "$CS_SHA1" --requirements "=$CS_REQ" "$APP_DIR") >/dev/null 2>&1 \
                   || (umask 022 && codesign --force --deep --timestamp=none --keychain "$CS_KEYCHAIN" --sign "RemoteFlow Local CodeSign" --requirements "=$CS_REQ" "$APP_DIR") >/dev/null 2>&1; then
                  if codesign -d -r- "$APP_DIR" 2>&1 | grep -q "certificate leaf"; then
                    SIGNED_PERSISTENT=1
                  fi
                fi
                if [ "$#" -gt 0 ]; then
                  security list-keychains -d user -s "$@" >/dev/null 2>&1 || true
                fi
                [ "$SIGNED_PERSISTENT" = "1" ]
              }

              if [ ! -s "$CS_KEYCHAIN" ] || [ ! -s "$CS_PASS_FILE" ] || [ ! -s "$CS_SHA1_FILE" ]; then
                create_rf_codesign_keychain
              fi
              if ! try_rf_persistent_codesign; then
                # 若旧版生成的私有钥匙串缺权限/扩展导致签名失败，自动重建一次并重试。
                create_rf_codesign_keychain
                try_rf_persistent_codesign || true
              fi

              if [ "$SIGNED_PERSISTENT" = "1" ]; then
                OLD_MIGRATED="$(cat "$CS_MIGRATED_FILE" 2>/dev/null || true)"
                if [ "$OLD_MIGRATED" != "$CS_SHA1" ]; then
                  # 仅在首次从 ad-hoc 切换到持久化证书时清理一次旧 cdhash 条目，后续更新不再重置 TCC。
                  tccutil reset ScreenCapture cn.remoteflow.mac-agent >/dev/null 2>&1 || true
                  tccutil reset Accessibility cn.remoteflow.mac-agent >/dev/null 2>&1 || true
                  printf '%s\n' "$CS_SHA1" > "$CS_MIGRATED_FILE"
                  chmod 0600 "$CS_MIGRATED_FILE"
                fi
              else
                (umask 022 && codesign --force --deep --sign - --identifier cn.remoteflow.mac-agent "$APP_DIR") >/dev/null 2>&1 || true
                tccutil reset ScreenCapture cn.remoteflow.mac-agent >/dev/null 2>&1 || true
                tccutil reset Accessibility cn.remoteflow.mac-agent >/dev/null 2>&1 || true
              fi

              touch "$APP_DIR" "$APP_DIR/Contents/Info.plist" 2>/dev/null || true
              /System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister -f "$APP_DIR" >/dev/null 2>&1 || true
              printf '%s\n' "$NEW_HASH" > "$HASH_FILE"
            fi
            rm -f "$ICON_B64"

            """);
        sb.AppendLine($"SNI=\"{sni}\"");
        sb.AppendLine($"SAN=\"{san}\"");
        sb.AppendLine($"P12_PASS=\"{p12Password}\"");
        sb.AppendLine($"TARGET_PORT=\"{listenPort}\"");
        sb.AppendLine("""
            UID_NUM="$(id -u)"
            # 先彻底停止旧 LaunchAgent 以及任何手动双击启动的旧进程（防止旧进程占着 15900 端口导致新进程 exit(5)），
            # 并等待 launchd 异步卸载完成（避免紧接 bootstrap 报 Error 5: Input/output error 导致安装后不启动）。
            launchctl bootout "gui/$UID_NUM/cn.remoteflow.mac-agent" 2>/dev/null || true
            pkill -x RemoteFlowAgent 2>/dev/null || true
            for _ in 1 2 3 4 5 6 7 8 9 10; do
              if ! launchctl print "gui/$UID_NUM/cn.remoteflow.mac-agent" >/dev/null 2>&1 \
                 && ! pgrep -x RemoteFlowAgent >/dev/null 2>&1; then
                break
              fi
              sleep 0.25
            done
            : > "$LOG_PATH" 2>/dev/null || true

            # 多设备共享保护：若 Mac 上已存在有效的证书、P12 与配置文件（含 authToken），
            # 更新/重装轻代理时保留原有证书与令牌（仅按需更新端口），避免踢掉其他已接入的电脑。
            if [ -s "$CERT_PATH" ] && [ -s "$P12_PATH" ] && [ -s "$CFG_PATH" ] && grep -q '"authToken"' "$CFG_PATH" 2>/dev/null; then
              sed -i '' "s/\"listenPort\"[[:space:]]*:[[:space:]]*[0-9]*/\"listenPort\":$TARGET_PORT/" "$CFG_PATH"
              chmod 0600 "$CFG_PATH"
            else
              if ! openssl ecparam -name prime256v1 -genkey -noout -out "$KEY_PATH" 2>/dev/null; then
                openssl genrsa -out "$KEY_PATH" 2048 2>/dev/null
              fi
              if ! openssl req -x509 -new -key "$KEY_PATH" -out "$CERT_PATH" -days 3650 -subj "/CN=$SNI" -addext "subjectAltName=$SAN" 2>/dev/null; then
                openssl req -x509 -new -key "$KEY_PATH" -out "$CERT_PATH" -days 3650 -subj "/CN=$SNI" 2>/dev/null
              fi
              if ! openssl pkcs12 -export -legacy -out "$P12_PATH" -inkey "$KEY_PATH" -in "$CERT_PATH" -passout "pass:$P12_PASS" 2>/dev/null; then
                openssl pkcs12 -export -out "$P12_PATH" -inkey "$KEY_PATH" -in "$CERT_PATH" -passout "pass:$P12_PASS"
              fi
              chmod 0600 "$KEY_PATH" "$P12_PATH"
              chmod 0644 "$CERT_PATH"
            """);
        sb.AppendLine("cat > \"$CFG_PATH\" <<'EOF_RF_MAC_CFG'");
        sb.AppendLine(configJson);
        sb.AppendLine("EOF_RF_MAC_CFG");
        sb.AppendLine("""
            ESCAPED_P12=$(printf '%s' "$P12_PATH" | sed 's/[&/\]/\\&/g')
            sed -i '' "s/__P12_PATH__/$ESCAPED_P12/g" "$CFG_PATH"
            chmod 0600 "$CFG_PATH"
            fi

            cat > "$PLIST_PATH" <<EOF_RF_PLIST
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>Label</key><string>cn.remoteflow.mac-agent</string>
              <key>ProgramArguments</key>
              <array>
                <string>$BIN_PATH</string>
                <string>--config</string>
                <string>$CFG_PATH</string>
              </array>
              <key>LimitLoadToSessionType</key><string>Aqua</string>
              <key>RunAtLoad</key><true/>
              <key>KeepAlive</key><true/>
              <key>AbandonProcessGroup</key><true/>
              <key>StandardOutPath</key><string>$LOG_PATH</string>
              <key>StandardErrorPath</key><string>$LOG_PATH</string>
            </dict>
            </plist>
            EOF_RF_PLIST

            chmod 0644 "$PLIST_PATH"
            # 显式重新启用服务（若之前手动停止或在登录项中被禁用，bootstrap 会静默跳过启动），重试 3 次避免 bootout 异步残留竞争。
            launchctl enable "gui/$UID_NUM/cn.remoteflow.mac-agent" 2>/dev/null || true
            for _ in 1 2 3; do
              if launchctl bootstrap "gui/$UID_NUM" "$PLIST_PATH" 2>/dev/null \
                 || launchctl print "gui/$UID_NUM/cn.remoteflow.mac-agent" >/dev/null 2>&1 \
                 || launchctl load -w "$PLIST_PATH" 2>/dev/null; then
                break
              fi
              sleep 0.5
            done
            launchctl kickstart -k "gui/$UID_NUM/cn.remoteflow.mac-agent" 2>/dev/null || true
            # 等待进程真实存活；若 macOS 登录项权限阻止 LaunchAgent 自动拉起，则立即兜底通过 LaunchServices 启动 .app！
            AGENT_ALIVE=0
            for _ in 1 2 3 4 5 6; do
              if pgrep -x RemoteFlowAgent >/dev/null 2>&1; then
                AGENT_ALIVE=1
                break
              fi
              sleep 0.5
            done
            if [ "$AGENT_ALIVE" = "0" ]; then
              /usr/bin/open -n -g "$APP_DIR" >/dev/null 2>&1 || true
              for _ in 1 2 3 4; do
                if pgrep -x RemoteFlowAgent >/dev/null 2>&1; then
                  break
                fi
                sleep 0.5
              done
            fi

            echo "===RF_MAC_CERT_BEGIN==="
            cat "$CERT_PATH"
            echo ""
            echo "===RF_MAC_CERT_END==="
            echo "===RF_MAC_CFG_BEGIN==="
            cat "$CFG_PATH"
            echo ""
            echo "===RF_MAC_CFG_END==="
            """);
        sb.AppendLine(BuildProbeScript());
        return ToUnixLf(sb.ToString());
    }

    /// <summary>
    /// 导出可直接在 macOS 上双击运行的自包含轻代理安装 / 原地更新脚本（.command，Unix LF）。
    /// 适用于不同网络无法 SSH 连接的 MacBook / Mac Mini，也适用于尚未公开发布的 RC 候选版同步升级：
    /// 自动保留现有端口、证书、固定代码签名身份（免重复授权 TCC）与 mac-p2p.json 设备绑定；
    /// 首次全新安装时在目标 Mac 本地动态生成随机认证令牌，导出文件本身不含任何静态密钥。
    /// </summary>
    public static string BuildStandaloneInstallerCommandScript(int defaultListenPort = 15900)
    {
        var port = defaultListenPort is >= 1024 and <= 65535 ? defaultListenPort : 15900;
        const string authPlaceholder = "__RF_RUNTIME_AUTH_TOKEN__";
        const string p12Placeholder = "__RF_RUNTIME_P12_PASS__";

        var inner = BuildDeployScript(
            listenPort: port,
            authToken: authPlaceholder,
            p12Password: p12Placeholder,
            sni: "remoteflow-mac.local",
            san: "DNS:remoteflow-mac.local",
            swiftSource: LoadEmbeddedSwiftSource(),
            iconPngBase64: LoadEmbeddedIconBase64(),
            p2pSwiftSource: LoadEmbeddedP2pSwiftSource());

        inner = inner
            .Replace(
                $"P12_PASS=\"{p12Placeholder}\"",
                "P12_PASS=\"$(openssl rand -hex 18 2>/dev/null || echo 'rf_p12_local_fallback')\"\nAUTH_TOKEN=\"$(openssl rand -hex 24 2>/dev/null || echo 'rf_auth_local_fallback')\"")
            .Replace(
                $"TARGET_PORT=\"{port}\"",
                $"EXISTING_PORT=\"$(sed -n 's/.*\"listenPort\"[[:space:]]*:[[:space:]]*\\([0-9][0-9]*\\).*/\\1/p' \"$CFG_PATH\" 2>/dev/null | head -n 1 || true)\"\nif [ -n \"$EXISTING_PORT\" ]; then\n  TARGET_PORT=\"$EXISTING_PORT\"\nelse\n  TARGET_PORT=\"{port}\"\nfi")
            .Replace(
                "sed -i '' \"s/__P12_PATH__/$ESCAPED_P12/g\" \"$CFG_PATH\"",
                "sed -i '' \"s/__P12_PATH__/$ESCAPED_P12/g; s/" + authPlaceholder + "/$AUTH_TOKEN/g; s/" + p12Placeholder + "/$P12_PASS/g\" \"$CFG_PATH\"");

        var sb = new StringBuilder();
        sb.AppendLine("#!/bin/sh");
        sb.AppendLine("# RemoteFlow Mac 高速画面轻代理 — 离线安装 / 原地升级脚本");
        sb.AppendLine($"# 内置轻代理版本: v{MacStreamProtocol.CurrentAgentBuild}");
        sb.AppendLine("# 用法: 拷贝到 Mac 后双击运行，或在终端执行: sh RemoteFlow-MacAgent-v" + MacStreamProtocol.CurrentAgentBuild + ".command");
        sb.AppendLine("# 静默更新用法（供轻代理在线自更新调用）: sh <脚本> --non-interactive");
        sb.AppendLine("set -eu");
        sb.AppendLine("NON_INTERACTIVE=0");
        sb.AppendLine("for arg in \"$@\"; do");
        sb.AppendLine("  if [ \"$arg\" = \"--non-interactive\" ]; then NON_INTERACTIVE=1; fi");
        sb.AppendLine("done");
        sb.AppendLine("""
            pause_if_interactive() {
              if [ "$NON_INTERACTIVE" = "0" ] && [ -t 0 ]; then
                printf '\n按回车键关闭窗口...'
                read -r _ || true
              fi
            }

            echo "============================================================"
            echo "  RemoteFlow Mac 轻代理安装与升级程序"
            """);
        sb.AppendLine($"echo \"  版本：v{MacStreamProtocol.CurrentAgentBuild}\"");
        sb.AppendLine("""
            echo "============================================================"
            echo ""
            echo "正在编译并更新 RemoteFlowAgent.app（Apple Silicon 约 10–15 秒，Intel Mac 约 30–60 秒）…"
            echo "• 就地升级将自动保留监听端口、代码签名身份及对等直连 (P2P) 配置"
            echo ""

            umask 077
            OUT_TMP="$(mktemp /tmp/rf-mac-agent-install.XXXXXX)"
            trap 'rm -f "$OUT_TMP"' EXIT

            run_rf_deploy() {
            """);
        sb.AppendLine(inner);
        sb.AppendLine("}");
        sb.AppendLine("""
            if ! run_rf_deploy > "$OUT_TMP"; then
              echo "" >&2
              echo "× 安装或更新未能完成，请查看上方报错信息。" >&2
              pause_if_interactive
              exit 1
            fi

            STATUS_BLOCK="$(awk '/===RF_MAC_STATUS_BEGIN===/{f=1;next}/===RF_MAC_STATUS_END===/{f=0}f' "$OUT_TMP" 2>/dev/null || true)"
            get_field() {
              printf '%s\n' "$STATUS_BLOCK" | awk -F= -v k="$1" '$1==k {print substr($0, length(k)+2); exit}'
            }
            ST_BUILD="$(get_field agentBuild)"
            ST_RUNNING="$(get_field running)"
            ST_SIGN="$(get_field signMode)"
            ST_PORT="$(get_field port)"
            ST_SCREEN="$(get_field screen)"
            ST_ACCESS="$(get_field access)"
            P2P_CFG="$HOME/Library/Application Support/RemoteFlow/mac-p2p.json"

            echo "已完成安装并启动 RemoteFlow Mac 轻代理。"
            echo "  • 版本：v${ST_BUILD:-unknown}"
            echo "  • 服务状态：$([ "$ST_RUNNING" = "1" ] && echo "正在运行" || echo "未检测到运行进程（请从“应用程序”打开 RemoteFlowAgent）")"
            echo "  • 代码签名：$([ "$ST_SIGN" = "persistent" ] && echo "持久化固定身份（后续升级免重新授权）" || echo "临时签名（请检查钥匙串权限）")"
            echo "  • 监听端口：TCP ${ST_PORT:-15900}"
            echo "  • 屏幕录制权限：$([ "$ST_SCREEN" = "1" ] && echo "已授权" || echo "待授权（系统设置 → 隐私与安全性 → 录屏与系统录音）")"
            echo "  • 辅助功能权限：$([ "$ST_ACCESS" = "1" ] && echo "已授权" || echo "待授权（系统设置 → 隐私与安全性 → 辅助功能）")"
            if [ -s "$P2P_CFG" ]; then
              echo "  • 对等直连 (P2P)：已保留现有配置，正在自动连接协调服务。"
            else
              echo "  • 对等直连 (P2P)：未配置。请单击顶部菜单栏 RemoteFlow 图标，然后选择“登录 AppsCloud…”。"
            fi

            # 检测虚拟麦克风驱动（BlackHole 2ch 等）；交互式安装时自动引导提权安装，静默自更新跳过。
            HAS_VMIC=0
            for d in /Library/Audio/Plug-Ins/HAL/*; do
              case "$(basename "$d" 2>/dev/null | tr '[:upper:]' '[:lower:]')" in
                *blackhole*|*vb-cable*|*vbcable*|*loopback*|*soundflower*) HAS_VMIC=1; break ;;
              esac
            done
            if [ "$HAS_VMIC" = "1" ]; then
              echo "  • 虚拟音频驱动：已安装（支持远程麦克风重定向）"
            elif [ "$NON_INTERACTIVE" = "0" ]; then
              echo ""
              echo "正在准备虚拟音频驱动程序（BlackHole 2ch），以支持远程麦克风重定向…"
              BH_PKG="/tmp/rf-BlackHole2ch-0.7.1.pkg"
              BH_SHA="57b540f27a3e29c37e310e01bee0fdfab76733087e47f997ef9dccf851400dcf"
              rm -f "$BH_PKG"
              if curl -fsSL --connect-timeout 15 --max-time 60 "https://existential.audio/downloads/BlackHole2ch-0.7.1.pkg" -o "$BH_PKG" 2>/dev/null \
                 && [ "$(shasum -a 256 "$BH_PKG" 2>/dev/null | awk '{print $1}')" = "$BH_SHA" ]; then
                echo "请在弹出的系统窗口中完成管理员身份验证（如暂不需要远程麦克风，可单击“取消”跳过）…"
                if osascript -e 'do shell script "/usr/sbin/installer -pkg '\''/tmp/rf-BlackHole2ch-0.7.1.pkg'\'' -target / && (/usr/bin/killall coreaudiod 2>/dev/null || /usr/bin/killall -9 coreaudiod 2>/dev/null || true)" with administrator privileges with prompt "RemoteFlow 需要安装虚拟音频驱动程序（BlackHole 2ch），以支持远程麦克风重定向。"' >/dev/null 2>&1; then
                  echo "  • 虚拟音频驱动：已安装 BlackHole 2ch"
                else
                  echo "  • 虚拟音频驱动：已跳过（可随时单击顶部菜单栏 RemoteFlow 图标 →“安装虚拟音频驱动（BlackHole 2ch）…”进行安装）"
                fi
              else
                echo "  • 虚拟音频驱动：未能完成下载，已跳过（可随时单击顶部菜单栏 RemoteFlow 图标 →“安装虚拟音频驱动（BlackHole 2ch）…”重试）"
              fi
              rm -f "$BH_PKG"
            else
              echo "  • 虚拟音频驱动：未安装（可单击顶部菜单栏 RemoteFlow 图标 →“安装虚拟音频驱动（BlackHole 2ch）…”进行安装）"
            fi
            echo ""
            echo "后续更新可在 Mac 顶部菜单栏选择 RemoteFlow 图标 →“检查更新…”。"
            pause_if_interactive
            """);
        return ToUnixLf(sb.ToString());
    }

    internal static string BuildAdoptScript()
    {
        var sb = new StringBuilder();
        sb.AppendLine("""
            set -eu
            OS_NAME="$(uname -s 2>/dev/null || echo unknown)"
            if [ "$OS_NAME" != "Darwin" ]; then
              echo "目标主机系统为 $OS_NAME，Mac 高速画面轻代理仅支持 macOS 13 及以上系统。" >&2
              exit 11
            fi
            BASE_DIR="$HOME/Library/Application Support/RemoteFlow"
            if [ -d "/Applications/RemoteFlowAgent.app" ]; then
              APP_DIR="/Applications/RemoteFlowAgent.app"
            elif [ -d "$HOME/Applications/RemoteFlowAgent.app" ]; then
              APP_DIR="$HOME/Applications/RemoteFlowAgent.app"
            else
              APP_DIR="$BASE_DIR/RemoteFlowAgent.app"
            fi
            BIN_PATH="$APP_DIR/Contents/MacOS/RemoteFlowAgent"
            CERT_PATH="$BASE_DIR/mac-stream-cert.pem"
            CFG_PATH="$BASE_DIR/mac-stream.json"
            PLIST_PATH="$HOME/Library/LaunchAgents/cn.remoteflow.mac-agent.plist"
            if [ ! -x "$BIN_PATH" ] || [ ! -s "$CERT_PATH" ] || [ ! -s "$CFG_PATH" ]; then
              echo "远端 Mac 上尚未部署 RemoteFlow 轻代理，请先执行“一键部署轻代理”。" >&2
              exit 20
            fi
            UID_NUM="$(id -u)"
            # 若轻代理已安装但未运行，尝试拉起（不动任何配置、证书与令牌，不影响其他设备）。
            if ! launchctl print "gui/$UID_NUM/cn.remoteflow.mac-agent" >/dev/null 2>&1 && ! pgrep -f "RemoteFlowAgent.app/Contents/MacOS/RemoteFlowAgent" >/dev/null 2>&1; then
              if [ -f "$PLIST_PATH" ]; then
                launchctl bootstrap "gui/$UID_NUM" "$PLIST_PATH" 2>/dev/null || launchctl load -w "$PLIST_PATH" 2>/dev/null || true
                sleep 1
              fi
            fi
            echo "===RF_MAC_CERT_BEGIN==="
            cat "$CERT_PATH"
            echo ""
            echo "===RF_MAC_CERT_END==="
            echo "===RF_MAC_CFG_BEGIN==="
            cat "$CFG_PATH"
            echo ""
            echo "===RF_MAC_CFG_END==="
            """);
        sb.AppendLine(BuildProbeScript());
        return ToUnixLf(sb.ToString());
    }

    internal static string BuildRestartScript()
    {
        var sb = new StringBuilder();
        sb.AppendLine("""
            set -eu
            OS_NAME="$(uname -s 2>/dev/null || echo unknown)"
            if [ "$OS_NAME" != "Darwin" ]; then
              echo "目标主机系统为 $OS_NAME，非 macOS。" >&2
              exit 11
            fi
            UID_NUM="$(id -u)"
            PLIST_PATH="$HOME/Library/LaunchAgents/cn.remoteflow.mac-agent.plist"
            if [ ! -f "$PLIST_PATH" ]; then
              echo "未找到 RemoteFlow 轻代理配置（$PLIST_PATH），请先部署轻代理。" >&2
              exit 14
            fi
            launchctl kickstart -k "gui/$UID_NUM/cn.remoteflow.mac-agent" 2>/dev/null \
              || (launchctl bootout "gui/$UID_NUM/cn.remoteflow.mac-agent" 2>/dev/null || true; launchctl bootstrap "gui/$UID_NUM" "$PLIST_PATH")
            sleep 1
            """);
        sb.AppendLine(BuildProbeScript());
        return ToUnixLf(sb.ToString());
    }

    internal static string BuildUninstallScript() => ToUnixLf("""
        set -eu
        UID_NUM="$(id -u)"
        PLIST_PATH="$HOME/Library/LaunchAgents/cn.remoteflow.mac-agent.plist"
        BASE_DIR="$HOME/Library/Application Support/RemoteFlow"
        launchctl bootout "gui/$UID_NUM/cn.remoteflow.mac-agent" 2>/dev/null || launchctl unload "$PLIST_PATH" 2>/dev/null || true
        rm -f "$PLIST_PATH"
        tccutil reset ScreenCapture cn.remoteflow.mac-agent >/dev/null 2>&1 || true
        tccutil reset Accessibility cn.remoteflow.mac-agent >/dev/null 2>&1 || true
        rm -rf "/Applications/RemoteFlowAgent.app" \
               "$HOME/Applications/RemoteFlowAgent.app" \
               "$BASE_DIR/RemoteFlowAgent.app" \
               "$BASE_DIR/RemoteFlowMacAgent.swift" \
               "$BASE_DIR/main.swift" \
               "$BASE_DIR/RemoteFlowMacP2pHost.swift" \
               "$BASE_DIR/mac-stream-build.sha256" \
               "$BASE_DIR/mac-stream.json" \
               "$BASE_DIR/mac-p2p.json" \
               "$BASE_DIR/mac-stream-cert.pem" \
               "$BASE_DIR/mac-stream-key.pem" \
               "$BASE_DIR/mac-stream-identity.p12" \
               "$BASE_DIR/codesign.keychain-db" \
               "$BASE_DIR/codesign.pass" \
               "$BASE_DIR/codesign.sha1" \
               "$BASE_DIR/codesign.migrated" \
               "$BASE_DIR/mac-stream.log"
        """);

    internal static string BuildReadIdentityScript() => ToUnixLf("""
        set -eu
        OS_NAME="$(uname -s 2>/dev/null || echo unknown)"
        if [ "$OS_NAME" != "Darwin" ]; then
          echo "目标主机系统为 $OS_NAME，非 macOS。" >&2
          exit 11
        fi
        RAW_UUID="$(/usr/sbin/ioreg -rd1 -c IOPlatformExpertDevice 2>/dev/null | sed -n 's/.*"IOPlatformUUID"[[:space:]]*=[[:space:]]*"\([^"]*\)".*/\1/p' | head -n 1)"
        HOST_NAME="$(scutil --get ComputerName 2>/dev/null || hostname -s 2>/dev/null || echo Mac)"
        echo "===RF_MAC_ID_BEGIN==="
        printf 'rawUuid=%s\n' "$RAW_UUID"
        printf 'hostName=%s\n' "$HOST_NAME"
        echo "===RF_MAC_ID_END==="
        """);

    internal static MacStreamDeviceIdentity ParseDeviceIdentity(string output, string fallbackHostName)
    {
        var block = ExtractBlock(output, IdentityBegin, IdentityEnd) ?? output;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in block.Split('\n'))
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=');
            if (eq > 0) map[line[..eq]] = line[(eq + 1)..].Trim();
        }
        var rawUuid = map.GetValueOrDefault("rawUuid", string.Empty);
        if (string.IsNullOrWhiteSpace(rawUuid))
            throw new InvalidOperationException("未能从目标 Mac 读取到 IOPlatformUUID 硬件标识。");
        var clientDeviceId = HardwareDeviceIdentity.DeriveStableUuid("macos", rawUuid);
        var code = HardwareDeviceIdentity.FormatDeviceCode(clientDeviceId);
        var hostName = map.GetValueOrDefault("hostName", string.Empty);
        if (string.IsNullOrWhiteSpace(hostName)) hostName = fallbackHostName;
        return new MacStreamDeviceIdentity(clientDeviceId, code, hostName);
    }

    internal static string BuildConfigureP2pScript(MacStreamP2pDeployConfig cfg)
    {
        var json = JsonSerializer.Serialize(new
        {
            enabled = true,
            baseUrl = cfg.BaseUrl,
            userId = cfg.UserId.ToString("D"),
            appId = cfg.AppId,
            keyVersion = cfg.KeyVersion,
            clientDeviceId = cfg.ClientDeviceId,
            refreshToken = cfg.RefreshToken,
            vmkBase64 = cfg.VmkBase64,
            allowMacStream = cfg.AllowMacStream,
            allowVnc = cfg.AllowVnc,
            allowSsh = cfg.AllowSsh,
            customStunServers = cfg.CustomStunServers,
        });

        var sb = new StringBuilder();
        sb.AppendLine("set -eu");
        sb.AppendLine("umask 077");
        sb.AppendLine("""
            BASE_DIR="$HOME/Library/Application Support/RemoteFlow"
            P2P_CFG="$BASE_DIR/mac-p2p.json"
            PLIST_PATH="$HOME/Library/LaunchAgents/cn.remoteflow.mac-agent.plist"
            UID_NUM="$(id -u)"
            mkdir -p "$BASE_DIR"
            cat > "$P2P_CFG.tmp" <<'EOF_RF_MAC_P2P_CFG'
            """);
        sb.AppendLine(json);
        sb.AppendLine("EOF_RF_MAC_P2P_CFG");
        sb.AppendLine("""
            chmod 0600 "$P2P_CFG.tmp"
            mv -f "$P2P_CFG.tmp" "$P2P_CFG"
            if [ -f "$PLIST_PATH" ]; then
              launchctl bootout "gui/$UID_NUM/cn.remoteflow.mac-agent" 2>/dev/null || true
              sleep 0.5
              launchctl bootstrap "gui/$UID_NUM" "$PLIST_PATH" 2>/dev/null || launchctl load -w "$PLIST_PATH" 2>/dev/null || true
              launchctl kickstart -k "gui/$UID_NUM/cn.remoteflow.mac-agent" 2>/dev/null || true
            fi
            sleep 2
            """);
        return ToUnixLf(sb.ToString());
    }

    internal static string BuildDisableP2pScript() => ToUnixLf("""
        set -eu
        BASE_DIR="$HOME/Library/Application Support/RemoteFlow"
        P2P_CFG="$BASE_DIR/mac-p2p.json"
        PLIST_PATH="$HOME/Library/LaunchAgents/cn.remoteflow.mac-agent.plist"
        UID_NUM="$(id -u)"
        rm -f "$P2P_CFG" "$P2P_CFG.tmp"
        if [ -f "$PLIST_PATH" ]; then
          launchctl kickstart -k "gui/$UID_NUM/cn.remoteflow.mac-agent" 2>/dev/null \
            || (launchctl bootout "gui/$UID_NUM/cn.remoteflow.mac-agent" 2>/dev/null || true; launchctl bootstrap "gui/$UID_NUM" "$PLIST_PATH" 2>/dev/null || launchctl load -w "$PLIST_PATH" 2>/dev/null || true)
        fi
        """);

    internal static MacStreamProbeStatus ParseStatus(string output)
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
        static bool? ParseTriBool(Dictionary<string, string> m, string k) =>
            m.GetValueOrDefault(k) switch { "1" => true, "0" => false, _ => null };

        var agentBuild = map.GetValueOrDefault("agentBuild", string.Empty);
        return new MacStreamProbeStatus(
            OsVersion: map.GetValueOrDefault("os", "macOS"),
            Architecture: map.GetValueOrDefault("arch", "unknown"),
            HasSwiftCompiler: map.GetValueOrDefault("swiftc") == "1",
            AgentInstalled: map.GetValueOrDefault("installed") == "1",
            AgentRunning: map.GetValueOrDefault("running") == "1",
            ListenPort: ParseInt(map, "port"),
            ScreenRecordingGranted: ParseTriBool(map, "screen"),
            AccessibilityGranted: ParseTriBool(map, "access"),
            AgentBuild: string.IsNullOrWhiteSpace(agentBuild) ? null : agentBuild);
    }

    internal static (int ListenPort, string AuthToken) ParseConfigBlock(
        string output, int fallbackPort, string fallbackToken)
    {
        var block = ExtractBlock(output, ConfigBegin, ConfigEnd);
        if (string.IsNullOrWhiteSpace(block)) return (fallbackPort, fallbackToken);
        try
        {
            using var doc = JsonDocument.Parse(block);
            var root = doc.RootElement;
            var port = root.TryGetProperty("listenPort", out var pEl) && pEl.TryGetInt32(out var p) && p is >= 1 and <= 65535
                ? p : fallbackPort;
            var token = root.TryGetProperty("authToken", out var tEl) && !string.IsNullOrWhiteSpace(tEl.GetString())
                ? tEl.GetString()! : fallbackToken;
            return (port, token);
        }
        catch (JsonException)
        {
            return (fallbackPort, fallbackToken);
        }
    }

    internal static string ComputeCertFingerprintSha256(string certPem)
    {
        using var cert = X509Certificate2.CreateFromPem(certPem);
        return Convert.ToHexString(SHA256.HashData(cert.RawData));
    }

    internal static string ToUnixLf(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string? ExtractBlock(string text, string begin, string end)
    {
        var i = text.IndexOf(begin, StringComparison.Ordinal);
        if (i < 0) return null;
        i += begin.Length;
        var j = text.IndexOf(end, i, StringComparison.Ordinal);
        return j < 0 ? null : text[i..j].Trim();
    }

    private static string GenerateSecret(int byteLen)
    {
        Span<byte> bytes = stackalloc byte[byteLen];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string SanitizeHost(string host)
    {
        var ok = host.Length is > 0 and <= 253 &&
                 host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-');
        return ok ? host.ToLowerInvariant() : "remoteflow-mac.internal";
    }

    internal static string DescribeFailure(string action, int exitCode, string stderr, ConnectionProfile? sshProfile = null)
    {
        var trimmed = (stderr ?? string.Empty).Trim();
        var looksLikeWindowsCmd = exitCode == 1 && (
            trimmed.StartsWith("'sh'", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("'sh' is not recognized", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("不是内部或外部命令", StringComparison.Ordinal));
        if (looksLikeWindowsCmd)
        {
            var hostDesc = sshProfile is not null ? $"“{sshProfile.Name}（{sshProfile.Host}）”" : "当前所选 SSH 连接";
            return $"{action}：所选 SSH 连接{hostDesc}指向的是 Windows 主机（不支持 macOS Shell），而非目标 Mac。\n\n" +
                   "请右键该 Mac →「Mac 高速画面 → 关联 SSH」选择目标 Mac 自身的 SSH 连接（若需经 Windows 跳板机中转，请在 Mac 的 SSH 连接里设置“SSH 跳转主机”）；或选择「导出脱机安装脚本…」在 Mac 本地双击更新。";
        }
        if (trimmed.Length > 400) trimmed = trimmed[..400] + "…";
        return $"{action}（退出码 {exitCode}）：{trimmed}";
    }
}
