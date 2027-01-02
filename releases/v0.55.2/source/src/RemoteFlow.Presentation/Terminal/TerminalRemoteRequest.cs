using System.Text;

namespace RemoteFlow.Presentation.Terminal;

/// <summary>
/// 校验终端页面转来的、内容由远端决定的请求（打开链接、写剪贴板、提醒文字）。
/// 远端服务器不可信：宿主只执行通过这里检查的部分。
/// </summary>
public static class TerminalRemoteRequest
{
    private const int MaxLinkLength = 4096;

    /// <summary>远端写剪贴板的上限（UTF-8 字节）。</summary>
    public const int MaxClipboardBytes = 1024 * 1024;

    private const int MaxNotificationLength = 200;

    /// <summary>
    /// 只放行绝对的 http / https 链接。其他协议（file、自定义协议等）经系统外壳打开时可能执行本机程序。
    /// </summary>
    public static bool TryGetOpenableLink(string? text, out Uri link)
    {
        link = null!;
        if (string.IsNullOrEmpty(text) || text.Length > MaxLinkLength || text.Any(char.IsControl)
            || !Uri.TryCreate(text, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || parsed.Host.Length == 0)
        {
            return false;
        }

        link = parsed;
        return true;
    }

    /// <summary>解出 OSC 52 的剪贴板内容（Base64 编码的 UTF-8）。空内容、超限或格式错误返回 false。</summary>
    public static bool TryDecodeClipboard(string? base64, out string text)
    {
        text = string.Empty;
        if (string.IsNullOrEmpty(base64) || base64.Length > MaxClipboardBytes / 3 * 4 + 4)
        {
            return false;
        }

        try
        {
            var bytes = Convert.FromBase64String(base64);
            if (bytes.Length == 0 || bytes.Length > MaxClipboardBytes)
            {
                return false;
            }

            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            return false;
        }

        // 含 NUL 的文本写进系统剪贴板会被截断，所见与所贴不一致。
        return !text.Contains('\0');
    }

    /// <summary>远端发来的提醒文字：去掉控制字符与首尾空白，截断到通知能显示的长度。</summary>
    public static string SanitizeNotification(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var clean = new string(text.Select(c => char.IsControl(c) ? ' ' : c)
            .Where(c => char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)
            .ToArray()).Trim();
        if (clean.Length <= MaxNotificationLength)
        {
            return clean;
        }

        var cut = char.IsHighSurrogate(clean[MaxNotificationLength - 1]) ? MaxNotificationLength - 1 : MaxNotificationLength;
        return clean[..cut] + "…";
    }
}
