namespace RemoteFlow.Protocol.Ssh;

/// <summary>连接建立后自动发送的「初始命令」。</summary>
internal static class SshInitialCommand
{
    /// <summary>
    /// 换行统一成回车（<c>\r</c>），并以回车结尾——与在终端里按 Enter 发出的字节一致。
    /// 以 <c>\n</c> 结尾时，Windows 目标（OpenSSH + cmd / PowerShell）上命令只填入、不执行。
    /// </summary>
    public static string ToTerminalInput(string command)
        => command.ReplaceLineEndings("\r").TrimEnd('\r') + "\r";
}
