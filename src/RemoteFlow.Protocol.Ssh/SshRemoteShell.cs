using System.Buffers.Binary;
using System.Text;
using Microsoft.Extensions.Logging;
using Renci.SshNet;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.Tunnels;

namespace RemoteFlow.Protocol.Ssh;

/// <summary>建立用于执行命令的 SSH 连接（反向隧道的安装与状态查询）。</summary>
public sealed class SshRemoteShellFactory(ILoggerFactory loggerFactory) : IRemoteShellFactory
{
    public Task<IRemoteShell> ConnectAsync(
        ConnectionProfile profile, ResolvedCredential credential,
        ISshHostKeyPolicy? hostKeyPolicy, ISshInteractiveAuthPrompt? authPrompt,
        CancellationToken cancellationToken)
        => ConnectAsync(profile, credential, hostKeyPolicy, authPrompt, route: null, cancellationToken);

    public async Task<IRemoteShell> ConnectAsync(
        ConnectionProfile profile, ResolvedCredential credential,
        ISshHostKeyPolicy? hostKeyPolicy, ISshInteractiveAuthPrompt? authPrompt,
        ISessionRoute? route, CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger<SshRemoteShellFactory>();
        var targetHost = profile.Host.Trim();
        var endpoint = route is not null
            ? await route.OpenAsync(targetHost, profile.Port, cancellationToken).ConfigureAwait(false)
            : new RouteEndpoint(targetHost, profile.Port);
        var trustHost = route is not null ? route.TrustHost(targetHost) : targetHost;
        var id = Guid.NewGuid();
        var gate = new SshHostKeyGate(hostKeyPolicy, trustHost, profile.Port, logger, id);
        // 最多两轮：首轮若因主机密钥未信任被我方中止（凭据尚未发送），确认后再来一轮。
        for (var attempt = 0; attempt < 2; attempt++)
        {
            gate.Reset();
            string? hostKey = null;
            SshClient? client = null;
            try
            {
                var interactive = SshConnectionInfoFactory.CreateInteractiveAuth(
                    trustHost, profile.Port, credential, authPrompt, logger);
                var info = SshConnectionInfoFactory.Build(
                    endpoint.Host, endpoint.Port, credential, profile.Ssh.ConnectTimeoutSeconds, "utf-8", interactive);
                client = new SshClient(info);
                client.HostKeyReceived += gate.OnHostKeyReceived;
                // 闸门放行之后记下这把公钥：隧道服务只认它。
                client.HostKeyReceived += (_, e) => hostKey = e.CanTrust ? FormatHostKey(e.HostKey) : null;
                using (interactive?.Prepare(client, info, cancellationToken))
                {
                    var connecting = client;
                    await Task.Run(() => connecting.ConnectAsync(cancellationToken), cancellationToken)
                        .ConfigureAwait(false);
                }

                return new SshRemoteShell(
                    client, hostKey ?? throw new InvalidOperationException("未取得服务器主机密钥。"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                client?.Dispose();
                if (attempt == 0 && gate.PendingHostKey is { } pending && hostKeyPolicy is not null)
                {
                    var accepted = await hostKeyPolicy.ConfirmAndRememberAsync(pending, cancellationToken)
                        .ConfigureAwait(false);
                    gate.ClearPending();
                    if (accepted)
                    {
                        continue;
                    }

                    throw ConnectionException.FromCode(
                        pending.IsMismatch ? ConnectionErrorCode.HostKeyMismatch : ConnectionErrorCode.HostKeyRejected,
                        ex);
                }

                logger.LogError(ex, "远程执行连接 {Id} 登录 {Host}:{Port} 失败", id, targetHost, profile.Port);
                var code = SshErrorMapper.Map(ex, gate.Failure);
                throw new ConnectionException(
                    code, $"无法登录“{profile.Name}”：{ConnectionException.Describe(code)}", ex);
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                throw;
            }
        }

        throw ConnectionException.FromCode(ConnectionErrorCode.HostKeyRejected);
    }

    /// <summary>
    /// 主机公钥在 known_hosts 里的“类型 Base64”。类型取自公钥数据本身（开头是长度前缀的类型名），
    /// 而不是协商出的签名算法名：RSA 公钥协商时叫 <c>rsa-sha2-512</c>，写进 known_hosts 必须是 <c>ssh-rsa</c>。
    /// </summary>
    internal static string FormatHostKey(byte[] blob)
    {
        var length = BinaryPrimitives.ReadInt32BigEndian(blob);
        if (length is <= 0 or > 64 || length > blob.Length - 4)
        {
            throw new InvalidOperationException("服务器主机密钥格式无法识别。");
        }

        return $"{Encoding.ASCII.GetString(blob, 4, length)} {Convert.ToBase64String(blob)}";
    }

    private sealed class SshRemoteShell(SshClient client, string hostKey) : IRemoteShell
    {
        private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(120);

        public string HostKey => hostKey;

        public async Task<RemoteCommandResult> RunAsync(
            string command, string? standardInput, CancellationToken cancellationToken)
        {
            using var running = client.CreateCommand(command);
            running.CommandTimeout = CommandTimeout;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CommandTimeout);
            try
            {
                var execution = running.ExecuteAsync(timeout.Token);
                if (standardInput is not null)
                {
                    // 关闭输入流后远端才会收到结束标记，"sh -s" 之类的命令据此执行完毕。
                    using var input = running.CreateInputStream();
                    var bytes = new UTF8Encoding(false).GetBytes(standardInput);
                    await input.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
                }

                await execution.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException("远程命令超过 60 秒没有结束。");
            }

            return new RemoteCommandResult(running.ExitStatus ?? -1, running.Result, running.Error);
        }

        public ValueTask DisposeAsync()
        {
            client.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
