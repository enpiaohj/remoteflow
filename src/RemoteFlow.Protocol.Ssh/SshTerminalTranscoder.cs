using System.Text;

namespace RemoteFlow.Protocol.Ssh;

/// <summary>
/// 远端使用 GBK / Big5 等非 UTF-8 编码时的转换：终端渲染层始终收发 UTF-8。
/// UTF-8 连接不创建本对象，字节原样透传。
/// </summary>
internal sealed class SshTerminalTranscoder
{
    private readonly Encoding _remote;

    /// <summary>带状态的解码器：一个汉字被 TCP 分包切成两半时，前半留到下一包拼接。</summary>
    private readonly Decoder _decoder;

    private SshTerminalTranscoder(Encoding remote)
    {
        _remote = remote;
        _decoder = remote.GetDecoder();
    }

    public static SshTerminalTranscoder? Create(Encoding remote)
        => remote.CodePage == Encoding.UTF8.CodePage ? null : new SshTerminalTranscoder(remote);

    /// <summary>远端输出 → 终端。只由读取循环调用。只收到半个字符时返回空数组。</summary>
    public byte[] ToTerminal(byte[] data)
    {
        var chars = new char[_remote.GetMaxCharCount(data.Length)];
        var count = _decoder.GetChars(data, 0, data.Length, chars, 0, flush: false);
        return Encoding.UTF8.GetBytes(chars, 0, count);
    }

    /// <summary>终端输入 → 远端。终端每条输入消息都是完整的 UTF-8 文本。</summary>
    public byte[] ToRemote(byte[] utf8) => _remote.GetBytes(Encoding.UTF8.GetString(utf8));
}
