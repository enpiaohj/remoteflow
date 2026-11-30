using System.Text;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.Presentation.Services;

/// <summary>
/// 用口令输入框回答 SSH 键盘交互认证（验证码、动态口令等）。回答只交给协议层，不记录、不保存。
/// </summary>
public sealed class InteractiveSshAuthPrompt(IDialogService dialogs) : ISshInteractiveAuthPrompt
{
    private const int MaxServerTextLength = 200;

    /// <summary>多个会话同时要求验证时逐个弹窗。</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<string?> PromptAsync(SshAuthChallenge challenge, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await dialogs.PromptPasswordAsync("SSH 身份验证", BuildMessage(challenge), confirm: false)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>提示语来自服务器：写明是哪台服务器在问，并去掉控制字符、限制长度。</summary>
    public static string BuildMessage(SshAuthChallenge challenge)
    {
        var message = new StringBuilder($"服务器 {challenge.Username}@{challenge.Host}:{challenge.Port} 要求输入：");
        foreach (var text in new[] { challenge.Instruction, challenge.Prompt })
        {
            var clean = Clean(text);
            if (clean.Length > 0)
            {
                message.Append('\n').Append(clean);
            }
        }

        return message.ToString();
    }

    private static string Clean(string text)
    {
        var clean = new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return clean.Length > MaxServerTextLength ? clean[..MaxServerTextLength] + "…" : clean;
    }
}
