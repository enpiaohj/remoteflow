using Microsoft.Extensions.DependencyInjection;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Acceleration;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Infrastructure.P2p;
using RemoteFlow.Infrastructure.Security;
using RemoteFlow.Infrastructure.Settings;
using RemoteFlow.Infrastructure.Sync;
using RemoteFlow.Infrastructure.Sync.Sources;

namespace RemoteFlow.Infrastructure;

/// <summary>
/// 云同步整套服务的注册。两端组合根各调一次；`HttpClient` 由调用方按需配置代理 / 超时。
/// </summary>
public static class CloudSyncRegistration
{
    public static IServiceCollection AddCloudSync(this IServiceCollection services)
    {
        services.AddSingleton<CloudEndpoint>();
        services.AddSingleton<CloudSyncGate>();

        services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(30),
        });

        services.AddSingleton<ICloudTokenStore, CredentialVaultTokenStore>();
        services.AddSingleton<IVaultKeyStore, CredentialVaultKeyStore>();
        services.AddSingleton<AppsCloudClient>();
        services.AddSingleton<ICloudClient>(sp => sp.GetRequiredService<AppsCloudClient>());
        services.AddSingleton<IP2pSignalingClient, AppsCloudP2pSignalingClient>();
        services.AddSingleton<IP2pRelaySecretStore, VaultP2pRelaySecretStore>();

        services.AddSingleton<RecoveryKeyService>();
        services.AddSingleton<VaultMasterKeyService>();
        services.AddSingleton<Core.Diagnostics.ISystemInfoCollector, Diagnostics.SystemInfoCollector>();

        services.AddSingleton<SqliteSyncStore>();
        services.AddSingleton<ISyncEntitySource, ConnectionSyncSource>();
        services.AddSingleton<ISyncEntitySource, CredentialSyncSource>();
        services.AddSingleton<ISyncEntitySource, CredentialSecretSyncSource>();
        services.AddSingleton<ISyncEntitySource, GroupSyncSource>();
        services.AddSingleton<ISyncEntitySource, TagSyncSource>();
        services.AddSingleton<ProxyNodeChangeBus>();
        services.AddSingleton<ISyncEntitySource>(sp => new ProxyNodeSyncSource(
            sp.GetService<AppSettings>(),
            sp.GetService<JsonSettingsStore>(),
            sp.GetService<IAccelerationSecretStore>(),
            sp.GetService<ProxyNodeChangeBus>()));
        services.AddSingleton<ISyncEntitySource>(sp => new MacStreamSecretSyncSource(
            sp.GetRequiredService<IConnectionRepository>(),
            sp.GetService<IMacStreamSecretStore>()));
        services.AddSingleton<ISyncEntitySource>(sp => new P2pRelaySyncSource(
            sp.GetService<AppSettings>(),
            sp.GetService<JsonSettingsStore>(),
            sp.GetService<IP2pRelaySecretStore>()));

        services.AddSingleton<SyncEntityLabeler>();
        services.AddSingleton<ICloudFirstJoinAdopter, CloudFirstJoinAdopter>();
        services.AddSingleton<VaultSwitchDetector>();
        services.AddSingleton<ConflictService>();
        services.AddSingleton<SyncCoordinator>();

        services.AddSingleton<ISyncChangeTracker, OutboxSyncChangeTracker>();
        services.AddSingleton<CloudSyncService>();
        services.AddSingleton<ICloudSyncService>(sp => sp.GetRequiredService<CloudSyncService>());
        services.AddSingleton<IP2pVaultContextProvider>(sp => sp.GetRequiredService<CloudSyncService>());
        services.AddSingleton<CloudSyncAutoRunner>();

        return services;
    }
}
