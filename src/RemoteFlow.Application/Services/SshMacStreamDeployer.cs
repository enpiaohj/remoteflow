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
            throw new InvalidOperationException(DescribeFailure("检测 Mac 环境失败", result.ExitCode, result.Error));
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
            throw new InvalidOperationException(DescribeFailure("部署 Mac 高速画面轻代理失败", result.ExitCode, result.Error));

        var certPem = ExtractBlock(result.Output, CertBegin, CertEnd)
            ?? throw new InvalidOperationException("部署完成但未收到 Mac 轻代理的 TLS 公钥证书。");
        var fingerprint = ComputeCertFingerprintSha256(certPem);
        var (effectivePort, effectiveToken) = ParseConfigBlock(result.Output, listenPort, authToken);
        var status = ParseStatus(result.Output);

        return new MacStreamDeployResult(
            ListenPort: effectivePort,
            CertificatePem: certPem.Trim(),
            TlsFingerprintSha256: fingerprint,
            AgentVersion: AgentVersion,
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
            throw new InvalidOperationException(DescribeFailure("接入现有 Mac 轻代理失败", result.ExitCode, result.Error));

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
            AgentVersion: AgentVersion,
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
            throw new InvalidOperationException(DescribeFailure("重启 Mac 轻代理失败", result.ExitCode, result.Error));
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
            throw new InvalidOperationException(DescribeFailure("卸载 Mac 轻代理失败", result.ExitCode, result.Error));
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
            throw new InvalidOperationException(DescribeFailure("读取 Mac 硬件设备标识失败", result.ExitCode, result.Error));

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
                result.ExitCode, result.Error));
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
        if launchctl print "gui/$UID_NUM/cn.remoteflow.mac-agent" >/dev/null 2>&1 || pgrep -f "RemoteFlowAgent.app/Contents/MacOS/RemoteFlowAgent" >/dev/null 2>&1; then
          printf 'running=1\n'
        else
          printf 'running=0\n'
        fi
        PORT=""
        if [ -r "$CFG" ]; then
          PORT=$(sed -n 's/.*"listenPort"[[:space:]]*:[[:space:]]*\([0-9]*\).*/\1/p' "$CFG" | head -n 1)
        fi
        printf 'port=%s\n' "$PORT"
        SCREEN=""
        ACCESS=""
        if [ -x "$BIN" ]; then
          ST=$("$BIN" --status 2>/dev/null || true)
          SCREEN=$(printf '%s\n' "$ST" | sed -n 's/^screen=//p' | head -n 1)
          ACCESS=$(printf '%s\n' "$ST" | sed -n 's/^access=//p' | head -n 1)
        fi
        printf 'screen=%s\n' "$SCREEN"
        printf 'access=%s\n' "$ACCESS"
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
              <key>CFBundleVersion</key><string>0.2.0-r15</string>
              <key>CFBundleShortVersionString</key><string>0.2.0</string>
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
                -framework CoreMedia -framework CoreAudio -framework VideoToolbox -framework ScreenCaptureKit \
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
              (umask 022 && codesign --force --deep --sign - --identifier cn.remoteflow.mac-agent "$APP_DIR") >/dev/null 2>&1 || true
              touch "$APP_DIR" "$APP_DIR/Contents/Info.plist" 2>/dev/null || true
              /System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister -f "$APP_DIR" >/dev/null 2>&1 || true
              # 重新编译改变了 ad-hoc CDHash，清理旧的 TCC 残留条目避免系统设置里出现“看似已勾选实则签名不匹配”的假象。
              tccutil reset ScreenCapture cn.remoteflow.mac-agent >/dev/null 2>&1 || true
              tccutil reset Accessibility cn.remoteflow.mac-agent >/dev/null 2>&1 || true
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
            # 先停止旧 LaunchAgent 再更新配置，避免切换窗口期旧进程刷出 PKCS12 误报日志。
            launchctl bootout "gui/$UID_NUM/cn.remoteflow.mac-agent" 2>/dev/null || true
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
              <key>StandardOutPath</key><string>$LOG_PATH</string>
              <key>StandardErrorPath</key><string>$LOG_PATH</string>
            </dict>
            </plist>
            EOF_RF_PLIST

            launchctl bootstrap "gui/$UID_NUM" "$PLIST_PATH" 2>/dev/null || launchctl load -w "$PLIST_PATH" 2>/dev/null || true
            launchctl kickstart -k "gui/$UID_NUM/cn.remoteflow.mac-agent" 2>/dev/null || true
            sleep 1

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

        return new MacStreamProbeStatus(
            OsVersion: map.GetValueOrDefault("os", "macOS"),
            Architecture: map.GetValueOrDefault("arch", "unknown"),
            HasSwiftCompiler: map.GetValueOrDefault("swiftc") == "1",
            AgentInstalled: map.GetValueOrDefault("installed") == "1",
            AgentRunning: map.GetValueOrDefault("running") == "1",
            ListenPort: ParseInt(map, "port"),
            ScreenRecordingGranted: ParseTriBool(map, "screen"),
            AccessibilityGranted: ParseTriBool(map, "access"));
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

    private static string DescribeFailure(string action, int exitCode, string stderr)
    {
        var trimmed = (stderr ?? string.Empty).Trim();
        if (trimmed.Length > 400) trimmed = trimmed[..400] + "…";
        return $"{action}（退出码 {exitCode}）：{trimmed}";
    }
}
