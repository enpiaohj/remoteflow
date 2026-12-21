using System.IO.Compression;
using System.Security.Cryptography;
using RemoteFlow.Infrastructure.Acceleration;
using RemoteFlow.IntegrationTests;
using Xunit;

namespace RemoteFlow.IntegrationTests.Windows;

// 验证随程序集交付的纯 MIT Hysteria2 引擎字节与完整性校验。
public sealed class Hy2EngineInstallationTests
{
    [Fact]
    public void EmbeddedImageMatchesExpectedExecutable()
    {
        using var payload = Hy2EngineInstallation.OpenPayload();
        using var workspace = new TempWorkspace();
        var target = new FileInfo(Path.Combine(workspace.Root, "image.bin"));
        Hy2EngineInstallation.ExtractNewImage(payload, target);
        using var image = target.OpenRead();
        Assert.Equal(Hy2EngineInstallation.ExeLength, image.Length);
        Assert.Equal(Hy2EngineInstallation.ExeHash, Convert.ToHexString(SHA256.HashData(image)));
    }

    [Fact]
    public void FailedExtractionRemovesOnlyAnImageItCreated()
    {
        using var workspace = new TempWorkspace();
        var target = new FileInfo(Path.Combine(workspace.Root, "image.bin"));
        using var payload = new MemoryStream("not gzip"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => Hy2EngineInstallation.ExtractNewImage(payload, target));
        Assert.False(File.Exists(target.FullName));
        File.WriteAllText(target.FullName, "preserve");
        Assert.Throws<IOException>(() => Hy2EngineInstallation.ExtractNewImage(payload, target));
        Assert.Equal("preserve", File.ReadAllText(target.FullName));
    }

    [Theory]
    [InlineData(10, "长度")]
    [InlineData(Hy2EngineInstallation.ExeLength, "SHA-256")]
    [InlineData(Hy2EngineInstallation.ExeLength + 1, "超过")]
    public void RejectsShortWrongOrOversizedImage(int size, string reason)
    {
        using var payload = new MemoryStream();
        byte[] zeros = new byte[65536];
        using (var gzip = new GZipStream(payload, CompressionLevel.Fastest, leaveOpen: true))
            for (int left = size; left > 0; left -= zeros.Length) gzip.Write(zeros, 0, Math.Min(zeros.Length, left));
        payload.Position = 0;
        using var workspace = new TempWorkspace();
        using var image = new FileStream(Path.Combine(workspace.Root, "image.bin"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var error = Assert.Throws<InvalidDataException>(() => Hy2EngineInstallation.ExtractVerified(payload, image));
        Assert.Contains(reason, error.Message);
        Assert.InRange(image.Length, 0L, Hy2EngineInstallation.ExeLength);
    }
}
