namespace RemoteFlow.Core.Cloud;

/// <summary>同步实体类型标识。与 AppsCloud 的 <c>SyncEntity.EntityType</c> 对应，服务端不解析。</summary>
public static class SyncEntityTypes
{
    public const string Connection = "connection";
    public const string Credential = "credential";

    /// <summary>凭据 Secret 本体（Password / Private Key）。EntityId 与 <see cref="Credential"/> 相同。</summary>
    public const string CredentialSecret = "credential-secret";
    public const string Group = "group";
    public const string Tag = "tag";

    /// <summary>网络代理节点及其加密密钥（经 Vault E2EE 端到端加密同步，服务端不可见明文）。</summary>
    public const string ProxyNode = "proxy-node";

    /// <summary>Mac 高速画面轻代理认证令牌（EntityId 与 VNC <see cref="Connection"/> 相同，经 Vault E2EE 加密同步，落地仅进平台安全存储）。</summary>
    public const string MacStreamSecret = "macstream-secret";

    /// <summary>用户自有 P2P 中继配置与共享密钥（单实体 "default"，经 Vault E2EE 加密同步，密钥落地仅进平台安全存储）。</summary>
    public const string P2pRelay = "p2p-relay";
}
