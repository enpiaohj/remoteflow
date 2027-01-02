using System.Security.Cryptography;
using System.Text;
using RemoteFlow.Protocol.Ssh;
using Xunit;

namespace RemoteFlow.IntegrationTests;

/// <summary>凭据详情里的私钥指纹：与 ssh-keygen -lf 同格式。密钥在测试运行时现生成，仓库里不放任何私钥。</summary>
public sealed class SshKeyFingerprintTests
{
    [Fact]
    public void RSA私钥的指纹与按公钥blob算出的一致()
    {
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportRSAPrivateKeyPem();

        var fingerprint = SshKeyFingerprint.TryCompute(pem, passphrase: null);

        Assert.Equal(ExpectedRsaFingerprint(rsa.ExportParameters(false)), fingerprint);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("不是私钥")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nAAAA\n-----END RSA PRIVATE KEY-----")]
    public void 认不出的内容返回null(string? text)
        => Assert.Null(SshKeyFingerprint.TryCompute(text, passphrase: null));

    /// <summary>ssh-rsa 公钥 blob：string "ssh-rsa" + mpint e + mpint n（RFC 4253 §6.6），再取 SHA-256。</summary>
    private static string ExpectedRsaFingerprint(RSAParameters p)
    {
        using var ms = new MemoryStream();
        WriteString(ms, Encoding.ASCII.GetBytes("ssh-rsa"));
        WriteMpint(ms, p.Exponent!);
        WriteMpint(ms, p.Modulus!);
        return "SHA256:" + Convert.ToBase64String(SHA256.HashData(ms.ToArray())).TrimEnd('=');
    }

    private static void WriteMpint(Stream s, byte[] unsignedBigEndian)
    {
        var trimmed = unsignedBigEndian.SkipWhile(b => b == 0).ToArray();
        WriteString(s, trimmed.Length > 0 && (trimmed[0] & 0x80) != 0 ? [0, .. trimmed] : trimmed);
    }

    private static void WriteString(Stream s, byte[] data)
    {
        var len = BitConverter.GetBytes(data.Length);
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(len);
        }

        s.Write(len);
        s.Write(data);
    }
}
