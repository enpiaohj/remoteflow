using Microsoft.Extensions.Logging;
using Renci.SshNet;
using Renci.SshNet.Common;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.Protocol.Ssh;

/// <summary>
/// 键盘交互认证（keyboard-interactive）。只开放这种方式的服务器与网络设备、以及「密码 / 私钥 + 验证码」
/// 的二次验证都走这里。
/// <para>
/// 已保存的密码只用来回答<b>明确在问密码</b>的提示，且每次连接只自动回答一次；其余提示交给
/// <see cref="ISshInteractiveAuthPrompt"/> 问用户，没有提供者时留空（认证失败），绝不猜测着把密码发出去。
/// </para>
/// </summary>
internal sealed class SshInteractiveAuth
{
    /// <summary>等待用户输入时的认证超时，与 OpenSSH 默认的 LoginGraceTime 一致。</summary>
    internal static readonly TimeSpan UserInputTimeout = TimeSpan.FromMinutes(2);

    private readonly string _host;
    private readonly int _port;
    private readonly string _username;
    private readonly string? _password;
    private readonly ISshInteractiveAuthPrompt? _prompt;
    private readonly ILogger _logger;
    private bool _passwordAnswered;
    private CancellationToken _cancellationToken;

    /// <param name="password">登录密码。私钥凭据传 null——它的 Password 字段是私钥口令，不能发给服务器。</param>
    public SshInteractiveAuth(
        string host, int port, string username, string? password,
        ISshInteractiveAuthPrompt? prompt, ILogger logger)
    {
        _host = host;
        _port = port;
        _username = username;
        _password = string.IsNullOrEmpty(password) ? null : password;
        _prompt = prompt;
        _logger = logger;

        Method = new KeyboardInteractiveAuthenticationMethod(username);
        Method.AuthenticationPrompt += OnAuthenticationPrompt;
    }

    public KeyboardInteractiveAuthenticationMethod Method { get; }

    /// <summary>本次连接中用户关掉了验证输入框。</summary>
    public bool UserCancelled { get; private set; }

    /// <summary>
    /// 每次连接前调用，返回值在连接结束后释放。
    /// <para>
    /// SSH.NET 的认证等待在开始时就取定了超时值，在提示回调里再放宽已经来不及（实测）。因此在主机密钥
    /// 校验通过时（早于认证）放宽：连不上的主机仍按连接超时快速报错，进入认证阶段才给用户留出输入时间。
    /// </para>
    /// </summary>
    public IDisposable Prepare(BaseClient client, ConnectionInfo info, CancellationToken cancellationToken)
    {
        _passwordAnswered = false;
        UserCancelled = false;
        _cancellationToken = cancellationToken;
        IDisposable? extended = null;

        void ExtendTimeout(object? sender, HostKeyEventArgs e)
        {
            if (_prompt is not null && e.CanTrust)
            {
                extended ??= SshOperationTimeout.Extend(info, UserInputTimeout);
            }
        }

        // 必须晚于主机密钥闸门订阅：这里读的是闸门给出的 CanTrust。
        client.HostKeyReceived += ExtendTimeout;
        return new Restore(() =>
        {
            client.HostKeyReceived -= ExtendTimeout;
            extended?.Dispose();
        });
    }

    private void OnAuthenticationPrompt(object? sender, AuthenticationPromptEventArgs e)
    {
        foreach (var prompt in e.Prompts)
        {
            prompt.Response = Answer(e.Instruction, prompt.Request);
        }
    }

    /// <summary>回答服务器的一条提示。在 SSH.NET 的认证线程上调用，可以阻塞等待用户。</summary>
    internal string Answer(string? instruction, string request)
    {
        if (_password is not null && !_passwordAnswered && IsPasswordPrompt(request))
        {
            _passwordAnswered = true;
            return _password;
        }

        if (_prompt is null || UserCancelled)
        {
            return string.Empty;
        }

        try
        {
            var response = _prompt.PromptAsync(
                    new SshAuthChallenge(_host, _port, _username, instruction ?? string.Empty, request),
                    _cancellationToken)
                .GetAwaiter().GetResult();

            if (response is null)
            {
                UserCancelled = true;
            }

            return response ?? string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("SSH 交互认证提示未完成：{ErrorType}", ex.GetType().Name);
            UserCancelled = true;
            return string.Empty;
        }
    }

    /// <summary>是否明确在问当前登录密码。一次性密码、验证码、以及要求设置新密码的提示都不算。</summary>
    internal static bool IsPasswordPrompt(string request)
    {
        bool Has(string word) => request.Contains(word, StringComparison.OrdinalIgnoreCase);

        if (Has("one-time") || Has("one time") || Has("otp") || Has("verification") || Has("code") || Has("token")
            || Has("new ") || Has("retype") || Has("again")
            || Has("验证码") || Has("动态") || Has("一次性") || Has("新"))
        {
            return false;
        }

        return Has("password") || Has("passwd") || Has("密码") || Has("口令");
    }

    private sealed class Restore(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
