namespace RemoteFlow.Core.FileTransfer;

/// <summary>远端（或本机）未完成临时文件的断点探测结果（用于续传前完整性校验）。</summary>
public sealed record PartialFileProbe(long Length, string? TailSha256);

/// <summary>
/// 支持真断点续传（Offset Resume）的远端文件系统扩展接口。
/// <c>FileTransferService</c> 检测到实现此接口时，在下载/上传失败或暂停后保留 <c>.rfpart</c> 临时文件，
/// 重试时先校验末尾 4 KB 哈希一致再从断点偏移继续，避免 GB 级大文件从零重传。
/// </summary>
public interface IResumableRemoteFileSystem : IRemoteFileSystem
{
    /// <summary>探测远端未完成临时文件的已落盘长度及末尾 4 KB SHA-256；不存在返回 null。</summary>
    Task<PartialFileProbe?> ProbePartialAsync(string remotePath, CancellationToken cancellationToken);

    /// <summary>从 <paramref name="offset"/> 字节处继续下载远端文件并追加写入 <paramref name="destination"/>。</summary>
    Task DownloadFromOffsetAsync(
        string remotePath,
        long offset,
        Stream destination,
        IProgress<long>? progress,
        CancellationToken cancellationToken);

    /// <summary>从 <paramref name="offset"/> 字节处继续把 <paramref name="source"/> 写入远端 <paramref name="remotePath"/>。</summary>
    Task UploadFromOffsetAsync(
        Stream source,
        string remotePath,
        long offset,
        IProgress<long>? progress,
        CancellationToken cancellationToken);
}
