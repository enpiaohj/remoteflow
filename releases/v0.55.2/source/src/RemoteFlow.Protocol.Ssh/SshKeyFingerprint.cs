using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;

namespace RemoteFlow.Protocol.Ssh;

/// <summary>
/// SSH 私钥的公钥指纹，格式与 <c>ssh-keygen -lf</c> 一致：<c>SHA256:</c> + 公钥 blob 的 SHA-256（Base64，去掉末尾 =）。
/// 只用于在凭据详情里辨认是哪把钥匙；指纹不是秘密，私钥本身不会被保留。
/// </summary>
public static class SshKeyFingerprint
{
    /// <summary>算不出来（格式不认识、口令不对、内容为空）时返回 null。</summary>
    public static string? TryCompute(string? privateKey, string? passphrase)
    {
        if (string.IsNullOrWhiteSpace(privateKey))
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(privateKey));
            using var key = string.IsNullOrEmpty(passphrase)
                ? new PrivateKeyFile(stream)
                : new PrivateKeyFile(stream, passphrase);
            var blob = key.HostKeyAlgorithms.FirstOrDefault()?.Data;
            if (blob is null || blob.Length == 0)
            {
                return null;
            }

            return "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');
        }
        // 内容来自用户粘贴的私钥：格式错误（ASN.1、Base64）、口令不对等抛出的异常类型很多，一律视为「认不出」。
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            return null;
        }
    }
}
