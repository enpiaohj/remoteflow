using RemoteFlow.Core.Models;

namespace RemoteFlow.Core.Import;

/// <summary>从外部配置解析出的一条待导入连接。任何来源的密码都不读取。</summary>
public sealed class ConnectionImportCandidate
{
    public required string Name { get; init; }

    public required string Host { get; init; }

    public required int Port { get; init; }

    public required ProtocolType Protocol { get; init; }

    /// <summary>来源里记录的账户名（可能带 <c>域\</c> 前缀）。</summary>
    public string? UserName { get; init; }

    /// <summary>跳转主机：另一条待导入或已有连接的名称。</summary>
    public string? JumpName { get; init; }

    /// <summary>RDP 专项设置；null 表示使用默认值。</summary>
    public RdpOptions? Rdp { get; init; }

    /// <summary>需要写进备注、供用户核对的事项。</summary>
    public List<string> Notes { get; init; } = [];
}

/// <summary>解析结果：待导入项与整体层面的提示。</summary>
public sealed record ImportSource(IReadOnlyList<ConnectionImportCandidate> Candidates, IReadOnlyList<string> Warnings);

/// <summary>系统自带远程桌面客户端的连接记录（仅 Windows 提供）。</summary>
public interface IRdpHistorySource
{
    ImportSource Read();
}
