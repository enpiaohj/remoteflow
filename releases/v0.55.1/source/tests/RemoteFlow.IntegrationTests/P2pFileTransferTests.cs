using System.IO.Pipelines;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.Application.FileTransfer;
using RemoteFlow.Core.FileTransfer;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.P2p;
using Xunit;

namespace RemoteFlow.IntegrationTests;

public sealed class P2pFileTransferTests
{
    private static (Stream ClientSide, Stream HostSide) CreateDuplexPair()
    {
        var c2h = new Pipe();
        var h2c = new Pipe();
        return (
            new DuplexPipeStream(h2c.Reader.AsStream(), c2h.Writer.AsStream()),
            new DuplexPipeStream(c2h.Reader.AsStream(), h2c.Writer.AsStream())
        );
    }

    private sealed class DuplexPipeStream(Stream reader, Stream writer) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => writer.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => writer.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => reader.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => reader.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => writer.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => writer.WriteAsync(buffer, cancellationToken);
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { writer.Dispose(); } catch { }
                try { reader.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }

    private static async Task<P2pFileSystem> ConnectLoopbackAsync(string hostRoot, CancellationToken ct = default)
    {
        var host = new P2pFileHostHandler(NullLogger.Instance, sandboxRoot: hostRoot, useWindowsDriveModel: false);
        return await P2pFileSystem.ConnectAsync(
            openStreamAsync: token =>
            {
                var (clientStream, hostStream) = CreateDuplexPair();
                _ = Task.Run(() => host.HandleStreamAsync(hostStream, CancellationToken.None));
                return Task.FromResult(clientStream);
            },
            ownedRoute: null,
            logger: NullLogger.Instance,
            ct: ct);
    }

    [Fact]
    public async Task P2pFileSystem_roundtrips_crud_and_binary_upload_download()
    {
        var root = Path.Combine(Path.GetTempPath(), "rf-p2p-file-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var fs = await ConnectLoopbackAsync(root);
            Assert.Equal(FileTransferChannel.P2pFile, fs.Channel);
            Assert.Equal("/", fs.InitialPath);

            await fs.CreateDirectoryAsync("/docs", CancellationToken.None);
            var payload = new byte[300 * 1024 + 519];
            new Random(123).NextBytes(payload);

            using (var upStream = new MemoryStream(payload, writable: false))
            {
                long lastProg = 0;
                await fs.UploadAsync(upStream, "/docs/test.bin", new Progress<long>(v => lastProg = v), CancellationToken.None);
                Assert.True(lastProg >= 0);
            }

            var stat = await fs.StatAsync("/docs/test.bin", CancellationToken.None);
            Assert.NotNull(stat);
            Assert.False(stat!.IsDirectory);
            Assert.Equal(payload.Length, stat.Size);

            var list = await fs.ListAsync("/docs", CancellationToken.None);
            Assert.Contains(list, e => e.Name == "test.bin" && e.Size == payload.Length);

            await fs.RenameAsync("/docs/test.bin", "/docs/renamed.bin", overwrite: false, CancellationToken.None);
            Assert.Null(await fs.StatAsync("/docs/test.bin", CancellationToken.None));
            Assert.NotNull(await fs.StatAsync("/docs/renamed.bin", CancellationToken.None));

            using var downStream = new MemoryStream();
            await fs.DownloadAsync("/docs/renamed.bin", downStream, progress: null, CancellationToken.None);
            Assert.Equal(payload, downStream.ToArray());

            await fs.DeleteAsync("/docs/renamed.bin", isDirectory: false, CancellationToken.None);
            await fs.DeleteAsync("/docs", isDirectory: true, CancellationToken.None);
            Assert.Empty(await fs.ListAsync("/", CancellationToken.None));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task FileTransferService_resumes_upload_and_download_from_offset_and_rejects_tampered_partial()
    {
        var work = Path.Combine(Path.GetTempPath(), "rf-p2p-resume-" + Guid.NewGuid().ToString("N"));
        var remoteRoot = Path.Combine(work, "remote");
        var localDir = Path.Combine(work, "local");
        Directory.CreateDirectory(remoteRoot);
        Directory.CreateDirectory(localDir);

        try
        {
            var payload = new byte[320 * 1024];
            new Random(77).NextBytes(payload);
            var localSrc = Path.Combine(localDir, "big.bin");
            await File.WriteAllBytesAsync(localSrc, payload);

            // 1. 预置远端前 128 KB 合法断点文件，验证上传断点续传直接从 128 KB 起步并完整合并
            const int partialLen = 128 * 1024;
            var remoteResumePath = Path.Combine(remoteRoot, ".big.bin.rfresume");
            await File.WriteAllBytesAsync(remoteResumePath, payload[..partialLen]);

            await using var fs = await ConnectLoopbackAsync(remoteRoot);
            await using var svc = new FileTransferService(fs, NullLogger.Instance, maxConcurrency: 2, resumableThresholdBytes: 64 * 1024);

            ConflictResolver autoOverwrite = (_, _) => Task.FromResult(new ConflictDecision(ConflictAction.Overwrite));
            var upJob = svc.EnqueueUploads([localSrc], "/", autoOverwrite).Single();
            await WaitFinishedAsync(upJob);

            Assert.Equal(TransferStatus.Completed, upJob.Status);
            Assert.Equal(partialLen, upJob.ResumedFromBytes);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(remoteRoot, "big.bin")));
            Assert.False(File.Exists(remoteResumePath));

            // 2. 预置篡改末尾字节的断点文件，验证哈希校验拦截并从 0 安全重传
            var tampered = (byte[])payload[..partialLen].Clone();
            tampered[^1] ^= 0xFF;
            await File.WriteAllBytesAsync(Path.Combine(remoteRoot, ".big2.bin.rfresume"), tampered);
            var localSrc2 = Path.Combine(localDir, "big2.bin");
            await File.WriteAllBytesAsync(localSrc2, payload);
            var upJob2 = svc.EnqueueUploads([localSrc2], "/", autoOverwrite).Single();
            await WaitFinishedAsync(upJob2);

            Assert.Equal(TransferStatus.Completed, upJob2.Status);
            Assert.Equal(0, upJob2.ResumedFromBytes);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(remoteRoot, "big2.bin")));

            // 3. 预置本地前 128 KB 下载断点 + 匹配元信息，验证下载断点续传并自动清理 .rfmeta
            var remoteEntry = await fs.StatAsync("/big.bin", CancellationToken.None);
            Assert.NotNull(remoteEntry);
            var dlDir = Path.Combine(work, "download");
            Directory.CreateDirectory(dlDir);
            var localResume = Path.Combine(dlDir, ".big.bin.rfresume");
            var localMeta = localResume + ".rfmeta";
            await File.WriteAllBytesAsync(localResume, payload[..partialLen]);
            await File.WriteAllTextAsync(localMeta, $"{remoteEntry!.Size}|{remoteEntry.Modified?.ToUnixTimeMilliseconds() ?? 0}");

            var dlJob = svc.EnqueueDownloads([remoteEntry], dlDir, autoOverwrite).Single();
            await WaitFinishedAsync(dlJob);

            Assert.Equal(TransferStatus.Completed, dlJob.Status);
            Assert.Equal(partialLen, dlJob.ResumedFromBytes);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dlDir, "big.bin")));
            Assert.False(File.Exists(localMeta));
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    [Fact]
    public void P2p_hosted_profiles_resolve_to_p2p_file_channel_and_mac_agent_supports_p2p_file()
    {
        var macProfile = new ConnectionProfile
        {
            Name = "Mac Mini",
            Protocol = ProtocolType.Vnc,
            Host = "127.0.0.1",
            Network = new NetworkOptions { P2pTargetDeviceId = Guid.NewGuid() },
        };
        Assert.Equal(FileTransferChannel.P2pFile, macProfile.FileTransfer.ResolveChannel(macProfile));

        var winProfile = new ConnectionProfile
        {
            Name = "Win Desktop",
            Protocol = ProtocolType.Rdp,
            Host = "127.0.0.1",
            Network = new NetworkOptions { P2pTargetDeviceId = Guid.NewGuid() },
        };
        Assert.Equal(FileTransferChannel.P2pFile, winProfile.FileTransfer.ResolveChannel(winProfile));

        // UI ViewModel 层入口可见性：Windows/Mac P2P 直连及临时托管设备必须支持独立文件传输，仅本机展示行与纯 VNC 不可用
        var winVm = new RemoteFlow.Presentation.ViewModels.ConnectionItemViewModel(winProfile);
        Assert.True(winVm.IsWindowsDirectConnection);
        Assert.True(winVm.SupportsFileTransfer);
        Assert.True(winVm.ShowStandaloneFileTransferAction);
        Assert.Contains("P2P", winVm.FileTransferHint, StringComparison.Ordinal);

        var macVm = new RemoteFlow.Presentation.ViewModels.ConnectionItemViewModel(macProfile) { IsTransientP2pPeer = true };
        Assert.True(macVm.SupportsFileTransfer);

        var selfVm = new RemoteFlow.Presentation.ViewModels.ConnectionItemViewModel(winProfile) { IsLocalSelfDevice = true };
        Assert.False(selfVm.SupportsFileTransfer);
        Assert.False(selfVm.ShowStandaloneFileTransferAction);

        var classicVnc = new ConnectionProfile { Name = "Classic VNC", Protocol = ProtocolType.Vnc, Host = "127.0.0.1" };
        Assert.Null(classicVnc.FileTransfer.ResolveChannel(classicVnc));
        Assert.False(new RemoteFlow.Presentation.ViewModels.ConnectionItemViewModel(classicVnc).SupportsFileTransfer);

        var p2pSettings = new P2pSettings();
        Assert.Contains(P2pServiceWhitelist.P2pFile, p2pSettings.GetAllowedServices(isMacOs: false));
        Assert.Contains(P2pServiceWhitelist.P2pFile, p2pSettings.GetAllowedServices(isMacOs: true));

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RemoteFlow.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var swiftHost = File.ReadAllText(Path.Combine(dir!.FullName, "native", "mac-stream", "RemoteFlowMacP2pHost.swift"));
        Assert.Contains("class MacP2pFileStreamHandler", swiftHost, StringComparison.Ordinal);
        Assert.Contains("\"p2p-file\"", swiftHost, StringComparison.Ordinal);
        Assert.Contains("case \"probe_partial\":", swiftHost, StringComparison.Ordinal);
    }

    [Fact]
    public void LocalFileBrowserViewModel_navigates_filters_and_sorts_real_directory()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "rf-local-browser-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "AlphaFolder"));
        File.WriteAllBytes(Path.Combine(tempRoot, "small.txt"), new byte[10]);
        File.WriteAllBytes(Path.Combine(tempRoot, "large.bin"), new byte[4096]);
        try
        {
            var local = new RemoteFlow.Presentation.ViewModels.LocalFileBrowserViewModel(initialDirectory: tempRoot);
            Assert.False(local.IsAtComputerRoot);
            Assert.Equal(3, local.Entries.Count);
            Assert.True(local.Entries[0].IsDirectory); // 文件夹始终置顶
            Assert.Equal("AlphaFolder", local.Entries[0].Name);

            // 按大小降序：文件夹仍在首位，文件按大小降序
            local.SortByCommand.Execute("Size");
            Assert.True(local.SortDescending);
            Assert.Equal("AlphaFolder", local.Entries[0].Name);
            Assert.Equal("large.bin", local.Entries[1].Name);
            Assert.Equal("small.txt", local.Entries[2].Name);

            // 即时搜索过滤
            local.SearchText = "large";
            Assert.Single(local.Entries);
            Assert.Equal("large.bin", local.Entries[0].Name);

            // 清空搜索恢复全部
            local.SearchText = string.Empty;
            Assert.Equal(3, local.Entries.Count);

            // 选中并返回本地路径列表
            local.Entries[1].IsSelected = true;
            var paths = local.SelectedPaths();
            Assert.Single(paths);
            Assert.EndsWith("large.bin", paths[0], StringComparison.OrdinalIgnoreCase);

            // 切到“此电脑”根目录
            local.NavigateToCommand.Execute(RemoteFlow.Presentation.ViewModels.LocalFileBrowserViewModel.ComputerRootPath);
            Assert.True(local.IsAtComputerRoot);
            Assert.NotEmpty(local.Entries);
            Assert.All(local.Entries, e => Assert.True(e.IsDrive));

            // 记忆本地目录与导航回调
            var recorded = new List<string>();
            var subDir = Path.Combine(tempRoot, "AlphaFolder");
            var tracked = new RemoteFlow.Presentation.ViewModels.LocalFileBrowserViewModel(
                initialDirectory: tempRoot,
                onDirectoryChanged: dir => recorded.Add(dir));
            Assert.Equal(Path.GetFullPath(tempRoot), tracked.CurrentPath);
            Assert.Contains(Path.GetFullPath(tempRoot), recorded);
            Assert.True(tracked.Navigate(subDir));
            Assert.Equal(Path.GetFullPath(subDir), recorded[^1]);

            // AppSettings Clone 保留文件传输最后位置字典
            var settings = new AppSettings { LastFileTransferLocalDirectory = subDir };
            settings.FileTransferLastLocalDirectories["p2p:abc"] = subDir;
            settings.FileTransferLastRemoteDirectories["p2p:abc"] = "/Users/demo/Downloads";
            var cloned = settings.Clone();
            Assert.Equal(subDir, cloned.LastFileTransferLocalDirectory);
            Assert.Equal(subDir, cloned.FileTransferLastLocalDirectories["p2p:abc"]);
            Assert.Equal("/Users/demo/Downloads", cloned.FileTransferLastRemoteDirectories["p2p:abc"]);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task WaitFinishedAsync(TransferJob job, int timeoutMs = 10_000)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? s, EventArgs e)
        {
            if (job.IsFinished) tcs.TrySetResult();
        }
        job.Changed += OnChanged;
        try
        {
            if (job.IsFinished) return;
            await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
        }
        finally
        {
            job.Changed -= OnChanged;
        }
    }
}
