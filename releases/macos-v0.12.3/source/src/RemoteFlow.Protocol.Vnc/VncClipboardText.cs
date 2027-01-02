using System.Text;
using MarcusW.VncClient;

namespace RemoteFlow.Protocol.Vnc;

/// <summary>本机剪贴板内容发往 VNC 远端时的两种处理：走剪贴板消息，或逐字符作为键盘输入。</summary>
public static class VncClipboardText
{
    /// <summary>经剪贴板消息发送的字符上限。</summary>
    public const int MaxClipboardLength = 256 * 1024;

    /// <summary>作为键盘输入发送的字符上限：逐字发送，过长既慢也难以中途停下。</summary>
    public const int MaxTypedLength = 4000;

    /// <summary>
    /// 整理成可经 RFB 剪贴板消息发送的文本（换行统一为 LF）。
    /// 该消息按协议只能承载 Latin-1，协议库把其他字符编码成问号——宁可不发，也不让远端得到一串乱码。
    /// </summary>
    public static VncClipboardResult TryPrepare(string text, out string prepared)
    {
        prepared = text.ReplaceLineEndings("\n");
        if (prepared.Length == 0)
        {
            return VncClipboardResult.Empty;
        }

        if (prepared.Length > MaxClipboardLength)
        {
            return VncClipboardResult.TooLarge;
        }

        return prepared.Any(c => c > 'ÿ' || c == '\0')
            ? VncClipboardResult.UnsupportedCharacters
            : VncClipboardResult.Sent;
    }

    /// <summary>
    /// 把文本换成按键序列：换行为 Return，制表符为 Tab，Latin-1 可见字符直接取码点，
    /// 其他字符用 X11 的 Unicode 键值（0x01000000 + 码点，是否识别取决于远端服务器）。其他控制字符忽略。
    /// </summary>
    public static IReadOnlyList<KeySymbol> ToKeySymbols(string text)
    {
        var keys = new List<KeySymbol>(text.Length);
        foreach (var rune in text.ReplaceLineEndings("\n").EnumerateRunes())
        {
            var code = rune.Value;
            if (code == '\n')
            {
                keys.Add(KeySymbol.Return);
            }
            else if (code == '\t')
            {
                keys.Add(KeySymbol.Tab);
            }
            else if (code is >= 0x20 and <= 0x7E or >= 0xA0 and <= 0xFF)
            {
                keys.Add((KeySymbol)code);
            }
            else if (code > 0xFF && !Rune.IsControl(rune))
            {
                keys.Add((KeySymbol)(0x01000000 + code));
            }
        }

        return keys;
    }
}

/// <summary>把本机剪贴板内容发给远端的结果。</summary>
public enum VncClipboardResult
{
    Sent,
    Empty,
    TooLarge,
    UnsupportedCharacters,

    /// <summary>开关关闭、只读模式、未连接，或内容与上次同步的相同。</summary>
    Skipped,
}
