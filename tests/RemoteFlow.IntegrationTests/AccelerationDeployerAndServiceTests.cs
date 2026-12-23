using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Acceleration;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Tunnels;
using RemoteFlow.Infrastructure.Settings;
using RemoteFlow.Infrastructure.Sync.Sources;
using RemoteFlow.Presentation.Services;
using RemoteFlow.Presentation.ViewModels;
using Xunit;

namespace RemoteFlow.IntegrationTests;

public sealed class AccelerationDeployerAndServiceTests
{
    [Fact]
    public void ParseStatus_detects_optimized_linux_bbr_and_active_service()
    {
        const string output = """
            ===RF_STATUS_BEGIN===
            os=Ubuntu 24.04.1 LTS
            arch=x86_64
            kernel=6.8.0-45-generic
            cc=bbr
            qdisc=fq
            ssai=0
            mtu=1
            rmem=16777216
            wmem=16777216
            installed=1
            active=1
            port=8443
            udp443=1
            ===RF_STATUS_END===
            """;

        var status = SshAccelerationDeployer.ParseStatus(output);

        Assert.Equal("Ubuntu 24.04.1 LTS", status.OsPrettyName);
        Assert.Equal("x86_64", status.Architecture);
        Assert.True(status.IsBbrActive);
        Assert.True(status.IsFqActive);
        Assert.True(status.IsOptimized);
        Assert.True(status.ServiceInstalled);
        Assert.True(status.ServiceActive);
        Assert.Equal(8443, status.ServicePort);
        Assert.True(status.Udp443Free);
        Assert.Contains("UDP 443 空闲", status.Summary);
    }

    [Fact]
    public void BuildDeployScript_writes_isolated_bbr_sysctl_and_0600_config()
    {
        var opts = new AccelerationDeployOptions(ListenPort: 9443, EnableBbr: true, UseSalamanderObfs: true, UpMbps: 50, DownMbps: 200);
        var json = SshAccelerationDeployer.BuildServerConfigJson(opts, "secret-pass", "obfs-pass");
        var script = SshAccelerationDeployer.BuildDeployScript(opts, "vpn.example.com", "DNS:vpn.example.com", json);

        Assert.Contains("PORT=\"9443\"", script);
        Assert.Contains("/etc/sysctl.d/99-remoteflow-bbr.conf", script);
        Assert.Contains("net.core.default_qdisc = fq", script);
        Assert.Contains("net.ipv4.tcp_congestion_control = bbr", script);
        Assert.Contains("net.ipv4.tcp_slow_start_after_idle = 0", script);
        Assert.Contains("net.core.rmem_max = 16777216", script);
        Assert.Contains("net.core.wmem_max = 16777216", script);
        Assert.Contains("install -m 0600 \"$TMP_CFG\" \"$CONF_DIR/config.json\"", script);
        Assert.Contains("$SUDO \"$BIN\" check -c \"$CONF_DIR/config.json\"", script);
        Assert.Contains("$SUDO cat \"$CONF_DIR/cert.pem\"", script);
        Assert.Contains("salamander", json);
        Assert.Contains("\"up_mbps\":50", json);
        Assert.Contains("\"down_mbps\":200", json);
        Assert.Contains("\"auth_user\"", json);
        Assert.Contains(SshAccelerationDeployer.LoopbackClashController, json);
        Assert.DoesNotContain('\r', SshAccelerationDeployer.BuildProbeScript());
        Assert.DoesNotContain('\r', script);
        Assert.DoesNotContain('\r', SshAccelerationDeployer.BuildUninstallScript(removeBbrSysctl: true));
    }

    [Fact]
    public void DescribeRemoteFailure_identifies_windows_openssh_host_clearly()
    {
        var msg = SshAccelerationDeployer.DescribeRemoteFailure(
            "远端部署失败",
            1,
            "'sh' is not recognized as an internal or external command,\r\noperable program or batch file.");

        Assert.Contains("Windows", msg);
        Assert.Contains("Linux", msg);
    }

    [Fact]
    public void BuildUninstallScript_removes_bbr_file_only_when_requested()
    {
        Assert.DoesNotContain("99-remoteflow-bbr.conf", SshAccelerationDeployer.BuildUninstallScript(removeBbrSysctl: false));
        Assert.Contains("99-remoteflow-bbr.conf", SshAccelerationDeployer.BuildUninstallScript(removeBbrSysctl: true));
    }

    [Fact]
    public void Hysteria2Uri_round_trips_and_rejects_unpinned_insecure_links()
    {
        var certPem = CreateSelfSignedPem();
        var fp = SshAccelerationDeployer.ComputeCertFingerprintSha256(certPem);
        var uri = Hysteria2Uri.BuildShareUri(
            "203.0.113.10", 8443, "pass/with+special=chars", "vpn.example.com", fp,
            useSalamanderObfs: true, obfsPassword: "obfs-secret", upMbps: 50, downMbps: 200, displayName: "香港节点 (alice)");

        Assert.StartsWith("hysteria2://", uri, StringComparison.Ordinal);
        Assert.True(Hysteria2Uri.TryParse(uri, out var node, out var secret, out var error), error);
        Assert.NotNull(node);
        Assert.NotNull(secret);
        Assert.Equal("香港节点 (alice)", node!.Name);
        Assert.Equal("203.0.113.10", node.ServerHost);
        Assert.Equal(8443, node.ServerPort);
        Assert.Equal("vpn.example.com", node.Sni);
        Assert.Equal(fp, node.TlsFingerprintSha256);
        Assert.Equal("pass/with+special=chars", secret!.Password);
        Assert.True(node.UseSalamanderObfs);
        Assert.Equal("obfs-secret", secret.ObfsPassword);
        Assert.Equal(50, node.UpMbps);
        Assert.Equal(200, node.DownMbps);
        Assert.Null(node.LinkedSshProfileId);

        // 拒绝 insecure=1 但未固定 pinSHA256 的链接。
        Assert.False(Hysteria2Uri.TryParse("hysteria2://secret@203.0.113.10:8443/?insecure=1#unsafe", out _, out _, out var unsafeErr));
        Assert.Contains("pinSHA256", unsafeErr);

        // 拒绝格式错误的 pinSHA256。
        Assert.False(Hysteria2Uri.TryParse("hysteria2://secret@203.0.113.10:8443/?pinSHA256=not-hex&insecure=1", out _, out _, out _));

        // 支持 IPv6 与 hy2:// 前缀。
        var v6Uri = Hysteria2Uri.BuildShareUri("2001:db8::1", 443, "v6pass", "v6.example", fp, false, null, 0, 0, "v6")
            .Replace("hysteria2://", "hy2://", StringComparison.Ordinal);
        Assert.True(Hysteria2Uri.TryParse(v6Uri, out var v6Node, out _, out var v6Err), v6Err);
        Assert.Equal("2001:db8::1", v6Node!.ServerHost);
        Assert.Equal(443, v6Node.ServerPort);
    }

    [Fact]
    public void ParseServerSnapshot_and_RewriteConfigUsers_preserve_existing_users_and_fields()
    {
        var certPem = CreateSelfSignedPem();
        // 兼容旧版未带 name 字段的单用户配置。
        var legacyJson = """
            {
              "log": { "level": "warn" },
              "inbounds": [
                {
                  "type": "hysteria2",
                  "tag": "hy2-in",
                  "listen": "::",
                  "listen_port": 8443,
                  "users": [ { "password": "legacy-secret-password" } ],
                  "obfs": { "type": "salamander", "password": "obfs-key" },
                  "up_mbps": 40,
                  "down_mbps": 160,
                  "tls": { "enabled": true, "certificate_path": "/etc/remoteflow-hy2/cert.pem", "key_path": "/etc/remoteflow-hy2/key.pem" }
                }
              ],
              "outbounds": [ { "type": "direct", "tag": "direct" } ]
            }
            """;

        var snap = SshAccelerationDeployer.ParseServerSnapshot("203.0.113.10", legacyJson, certPem);
        Assert.Equal(8443, snap.ListenPort);
        Assert.Single(snap.Users);
        Assert.Equal("default", snap.Users[0].Name);
        Assert.Equal("legacy-secret-password", snap.Users[0].Password);
        Assert.True(snap.UseSalamanderObfs);
        Assert.Equal("obfs-key", snap.ObfsPassword);
        Assert.Equal(40, snap.UpMbps);
        Assert.Equal(160, snap.DownMbps);

        var updatedUsers = snap.Users.Append(new RemoteProxyUser("alice", "alice-secret-key")).ToList();
        var rewritten = SshAccelerationDeployer.RewriteConfigUsers(legacyJson, updatedUsers);
        var snap2 = SshAccelerationDeployer.ParseServerSnapshot("203.0.113.10", rewritten, certPem);
        Assert.Equal(2, snap2.Users.Count);
        Assert.Equal("legacy-secret-password", snap2.Users[0].Password);
        Assert.Equal("alice", snap2.Users[1].Name);
        Assert.Equal("alice-secret-key", snap2.Users[1].Password);
        Assert.True(snap2.UseSalamanderObfs);
        Assert.Equal(8443, snap2.ListenPort);

        Assert.DoesNotContain('\r', SshAccelerationDeployer.BuildReadExistingScript());
        var updateScript = SshAccelerationDeployer.BuildUpdateConfigScript(rewritten);
        Assert.DoesNotContain('\r', updateScript);
        Assert.Contains("$SUDO \"$BIN\" check -c \"$TMP_CFG\"", updateScript);
    }

    [Fact]
    public async Task AccelerationService_adopt_export_and_import_share_uri_round_trip()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rf-acc-share-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settingsPath = Path.Combine(tempDir, "settings.json");
            var settings = new AppSettings();
            var store = new JsonSettingsStore(settingsPath, NullLogger<JsonSettingsStore>.Instance);
            var secretStore = new FakeSecretStore();
            var sshProfile = new ConnectionProfile { Name = "Tokyo-VPS", Host = "203.0.113.20", Port = 22, Protocol = ProtocolType.Ssh };
            var deployer = new FakeDeployer(sshProfile, CreateSelfSignedPem());
            var creds = new CredentialService(new FakeCredentialRepo(), new FakeVault(), NullLogger<CredentialService>.Instance);

            await using var service = new AccelerationService(
                new FakeConfigBuilder(), new FakeEngine(), new FakeSystemProxy(), secretStore, deployer, creds, settings, store,
                NullLogger<AccelerationService>.Instance,
                (_, _, _) => Task.FromResult(new AccelerationProbeResult(true, 30, "ok")));

            var sshCred = new ResolvedCredential { Type = CredentialType.SshPassword, Username = "root", Password = "p" };
            var adopted = await service.AdoptRemoteAsync(sshProfile, enteredCredential: sshCred);
            Assert.Equal("LAPTOP-SECOND", adopted.Node.AccountName);
            Assert.Equal("existing-shared-secret", (await secretStore.LoadAsync(adopted.Node.Id))?.Password);

            var shareUri = await service.ExportShareUriAsync(adopted.Node.Id);
            Assert.StartsWith("hysteria2://", shareUri, StringComparison.Ordinal);

            var imported = await service.ImportShareUriAsync(shareUri);
            Assert.Null(imported.LinkedSshProfileId);
            Assert.Equal(adopted.Node.ServerPort, imported.ServerPort);
            Assert.Equal(adopted.Node.TlsFingerprintSha256, imported.TlsFingerprintSha256);
            Assert.Equal("existing-shared-secret", (await secretStore.LoadAsync(imported.Id))?.Password);

            // 密钥不得以明文出现在 settings.json。
            var rawSettings = await File.ReadAllTextAsync(settingsPath);
            Assert.DoesNotContain("existing-shared-secret", rawSettings);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ProxyNodeSyncSource_syncs_node_and_secret_between_two_devices_without_leaking_to_settings_json()
    {
        var dirA = Path.Combine(Path.GetTempPath(), "rf-sync-a-" + Guid.NewGuid().ToString("N"));
        var dirB = Path.Combine(Path.GetTempPath(), "rf-sync-b-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        try
        {
            var settingsA = new AppSettings();
            var storeA = new JsonSettingsStore(Path.Combine(dirA, "settings.json"), NullLogger<JsonSettingsStore>.Instance);
            var secretsA = new FakeSecretStore();
            var trackerA = new RecordingSyncTracker();
            var sshProfile = new ConnectionProfile { Name = "Azure-SG", Host = "203.0.113.50", Port = 22, Protocol = ProtocolType.Ssh };
            var deployerA = new FakeDeployer(sshProfile, CreateSelfSignedPem());
            var credsA = new CredentialService(new FakeCredentialRepo(), new FakeVault(), NullLogger<CredentialService>.Instance);

            await using var serviceA = new AccelerationService(
                new FakeConfigBuilder(), new FakeEngine(), new FakeSystemProxy(), secretsA, deployerA, credsA, settingsA, storeA,
                NullLogger<AccelerationService>.Instance,
                (_, _, _) => Task.FromResult(new AccelerationProbeResult(true, 25, "ok")),
                trackerA);

            var deployed = await serviceA.DeployRemoteAsync(
                sshProfile,
                new AccelerationDeployOptions(ListenPort: 8443),
                new ResolvedCredential { Type = CredentialType.SshPassword, Username = "root", Password = "p" });

            Assert.Contains((SyncEntityTypes.ProxyNode, deployed.Node.Id.ToString(), false), trackerA.Events);

            // 设备 A 序列化待加密明文 → 设备 B 应用同步落地。
            var sourceA = new ProxyNodeSyncSource(settingsA, storeA, secretsA);
            var ids = await sourceA.ListEntityIdsAsync(SyncEntityTypes.ProxyNode);
            Assert.Single(ids, deployed.Node.Id.ToString());
            var plaintext = await sourceA.GetPlaintextAsync(SyncEntityTypes.ProxyNode, deployed.Node.Id.ToString());
            Assert.NotNull(plaintext);

            var settingsPathB = Path.Combine(dirB, "settings.json");
            var settingsB = new AppSettings();
            var storeB = new JsonSettingsStore(settingsPathB, NullLogger<JsonSettingsStore>.Instance);
            var secretsB = new FakeSecretStore();
            var busB = new ProxyNodeChangeBus();
            bool notified = false;
            busB.NodesChanged += (_, _) => notified = true;
            var sourceB = new ProxyNodeSyncSource(settingsB, storeB, secretsB, busB);

            await sourceB.ApplyAsync(SyncEntityTypes.ProxyNode, deployed.Node.Id.ToString(), plaintext, deleted: false, schemaVersion: 1);

            Assert.True(notified);
            Assert.Single(settingsB.Acceleration.Nodes);
            Assert.Equal(sshProfile.Id, settingsB.Acceleration.Nodes[0].LinkedSshProfileId);
            Assert.Equal(8443, settingsB.Acceleration.Nodes[0].ServerPort);
            Assert.Equal(deployed.Secret.Password, (await secretsB.LoadAsync(deployed.Node.Id))?.Password);
            Assert.DoesNotContain(deployed.Secret.Password, await File.ReadAllTextAsync(settingsPathB));

            // 删除同步：设备 B 应同步移除节点与本地安全密钥。
            await sourceB.ApplyAsync(SyncEntityTypes.ProxyNode, deployed.Node.Id.ToString(), plaintext: null, deleted: true, schemaVersion: 1);
            Assert.Empty(settingsB.Acceleration.Nodes);
            Assert.Null(await secretsB.LoadAsync(deployed.Node.Id));
        }
        finally
        {
            Directory.Delete(dirA, recursive: true);
            Directory.Delete(dirB, recursive: true);
        }
    }

    [Fact]
    public void AllocateUniqueDeviceUserName_handles_collisions_cleanly()
    {
        var existing = new[]
        {
            new RemoteProxyUser("DESKTOP-A", "p1"),
            new RemoteProxyUser("desktop-a-2", "p2"),
        };

        Assert.Equal("LAPTOP-B", SshAccelerationDeployer.AllocateUniqueDeviceUserName(existing, "LAPTOP-B"));
        Assert.Equal("DESKTOP-A-3", SshAccelerationDeployer.AllocateUniqueDeviceUserName(existing, "DESKTOP-A"));
    }

    [Fact]
    public async Task ProxyUsersDialogViewModel_enforces_super_admin_and_self_only_permissions()
    {
        var profile = new ConnectionProfile { Name = "Azure-SG", Host = "203.0.113.10", Port = 22, Protocol = ProtocolType.Ssh };
        var certPem = CreateSelfSignedPem();
        var fp = SshAccelerationDeployer.ComputeCertFingerprintSha256(certPem);
        var users = new List<RemoteProxyUser>
        {
            new("DESKTOP-ADMIN", "admin-pass"),
            new("LAPTOP-USER1", "user1-pass"),
            new("alice", "alice-pass"),
        };
        RemoteServerUsersSnapshot Snapshot() => new(profile.Host, 8443, "remoteflow.internal", certPem, fp, false, null, 0, 0, users.ToList());
        var dialogs = new StubDialogService();

        // 1) 管理员（含 v0.47.0 升级后 AccountName 为空但密码匹配 users[0] 的场景）：可添加、可复制所有、可移除非管理员，但不可移除自己。
        using (var adminVm = new ProxyUsersDialogViewModel(
            profile,
            _ => Task.FromResult(Snapshot()),
            (name, _) => { users.Add(new RemoteProxyUser(name, "new-pass")); return Task.FromResult(Snapshot()); },
            (name, _) => { users.RemoveAll(u => u.Name == name); return Task.FromResult(Snapshot()); },
            dialogs,
            currentAccountName: null,
            matchesLocalPasswordAsync: (pwd, _) => Task.FromResult(pwd == "admin-pass")))
        {
            await adminVm.LoadAsync();
            Assert.True(adminVm.IsCurrentUserAdmin);
            Assert.False(adminVm.ShowRoleNotice);
            Assert.Equal(3, adminVm.Users.Count);

            var adminRow = adminVm.Users[0];
            var user1Row = adminVm.Users[1];
            Assert.True(adminRow.IsAdmin);
            Assert.True(adminRow.IsCurrentDevice);
            Assert.True(adminRow.CanCopyLink);
            Assert.False(adminRow.CanRemove); // 管理员不可移除

            Assert.False(user1Row.IsAdmin);
            Assert.True(user1Row.CanCopyLink);
            Assert.True(user1Row.CanRemove);
            Assert.Equal("移除", user1Row.RemoveLabel);
        }

        // 2) 第 2 台接入设备（users[1]）：不可添加、不可复制/移除管理员或其他人，仅可复制自己或移除本设备。
        bool selfRemoved = false;
        using (var memberVm = new ProxyUsersDialogViewModel(
            profile,
            _ => Task.FromResult(Snapshot()),
            (_, _) => throw new InvalidOperationException("非管理员不应调用添加"),
            (name, _) => { users.RemoveAll(u => u.Name == name); return Task.FromResult(Snapshot()); },
            dialogs,
            currentAccountName: "LAPTOP-USER1",
            onSelfRemovedAsync: () => { selfRemoved = true; return Task.CompletedTask; }))
        {
            await memberVm.LoadAsync();
            Assert.False(memberVm.IsCurrentUserAdmin);
            Assert.True(memberVm.ShowRoleNotice);
            memberVm.NewUserName = "bob";
            Assert.False(memberVm.CanAddUser);

            Assert.False(memberVm.Users[0].CanCopyLink);
            Assert.False(memberVm.Users[0].CanRemove);

            Assert.True(memberVm.Users[1].IsCurrentDevice);
            Assert.True(memberVm.Users[1].CanCopyLink);
            Assert.True(memberVm.Users[1].CanRemove);
            Assert.Equal("移除本设备", memberVm.Users[1].RemoveLabel);

            Assert.False(memberVm.Users[2].CanCopyLink);
            Assert.False(memberVm.Users[2].CanRemove);

            await memberVm.RemoveUserCommand.ExecuteAsync(memberVm.Users[1]);
            Assert.True(selfRemoved);
            Assert.DoesNotContain(users, u => u.Name == "LAPTOP-USER1");
        }

        // 3) 未接入本机的设备：只读视图，任何操作均禁用。
        using (var guestVm = new ProxyUsersDialogViewModel(
            profile,
            _ => Task.FromResult(Snapshot()),
            (_, _) => Task.FromResult(Snapshot()),
            (_, _) => Task.FromResult(Snapshot()),
            dialogs,
            currentAccountName: null))
        {
            await guestVm.LoadAsync();
            Assert.False(guestVm.IsCurrentUserAdmin);
            Assert.True(guestVm.ShowRoleNotice);
            Assert.All(guestVm.Users, r => { Assert.False(r.CanCopyLink); Assert.False(r.CanRemove); });
        }
    }

    [Fact]
    public void ParseOnlineActivities_and_ensureClashApi_aggregate_per_user_stats()
    {
        var certPem = CreateSelfSignedPem();
        var legacyJson = """
            {
              "log": { "level": "warn" },
              "inbounds": [
                {
                  "type": "hysteria2",
                  "listen": "::",
                  "listen_port": 8443,
                  "users": [
                    { "name": "DESKTOP-ADMIN", "password": "p1" },
                    { "name": "LAPTOP-B", "password": "p2" }
                  ],
                  "tls": { "enabled": true, "certificate_path": "/etc/remoteflow-hy2/cert.pem", "key_path": "/etc/remoteflow-hy2/key.pem" }
                }
              ],
              "outbounds": [ { "type": "direct", "tag": "direct" } ]
            }
            """;

        var snapLegacy = SshAccelerationDeployer.ParseServerSnapshot("203.0.113.10", legacyJson, certPem);
        Assert.False(snapLegacy.OnlineMonitoringEnabled);

        // 仅含 clash_api 但缺少 auth_user 路由规则（rc.4 旧配置）时，也应标记为未启用精准在线监控以引导一键升级。
        var rc4OnlyClashJson = legacyJson.Replace(
            "\"outbounds\":",
            "\"experimental\": { \"clash_api\": { \"external_controller\": \"127.0.0.1:19090\", \"secret\": \"s\" } }, \"outbounds\":",
            StringComparison.Ordinal);
        Assert.False(SshAccelerationDeployer.ParseServerSnapshot("203.0.113.10", rc4OnlyClashJson, certPem).OnlineMonitoringEnabled);

        var upgradedJson = SshAccelerationDeployer.RewriteConfigUsers(legacyJson, snapLegacy.Users, ensureClashApi: true);
        Assert.Contains(SshAccelerationDeployer.LoopbackClashController, upgradedJson);
        Assert.Contains("\"auth_user\"", upgradedJson);

        // 真实 sing-box v1.14.9 Clash API /connections 输出：metadata 中不含 user/inboundUser，用户通过顶层 rule 归属。
        const string connJson = """
            {
              "connections": [
                { "metadata": { "sourceIP": "1.2.3.4", "host": "private.example" }, "rule": "auth_user=DESKTOP-ADMIN => route(direct)", "upload": 1000, "download": 4000 },
                { "metadata": { "sourceIP": "1.2.3.4" }, "rule": "auth_user=DESKTOP-ADMIN => route(direct)", "upload": 500, "download": 1500 },
                { "metadata": { "sourceIP": "5.6.7.8" }, "rule": "auth_user=LAPTOP-B => route(direct)", "upload": 2048, "download": 8192 },
                { "metadata": { "sourceIP": "9.9.9.9" }, "rule": "final => route(direct)", "upload": 9999, "download": 9999 }
              ]
            }
            """;
        var snapLive = SshAccelerationDeployer.ParseServerSnapshot("203.0.113.10", upgradedJson, certPem, connJson);
        Assert.True(snapLive.OnlineMonitoringEnabled);
        Assert.NotNull(snapLive.Activities);
        var adminAct = snapLive.Activities!.Single(a => a.Name == "DESKTOP-ADMIN");
        Assert.True(adminAct.IsOnline);
        Assert.Equal(2, adminAct.ActiveConnections);
        Assert.Equal(1500, adminAct.UploadBytes);
        Assert.Equal(5500, adminAct.DownloadBytes);
        Assert.Equal(1, adminAct.ClientIpCount);

        var bAct = snapLive.Activities!.Single(a => a.Name == "LAPTOP-B");
        Assert.True(bAct.IsOnline);
        Assert.Equal(1, bAct.ActiveConnections);
        Assert.Equal(10240, bAct.UploadBytes + bAct.DownloadBytes);
    }

    [Fact]
    public async Task RefreshAdminOnlineSummariesAsync_probes_only_admin_hosts_and_isolates_non_admin_hosts()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rf-acc-multihost-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new AppSettings();
            var store = new JsonSettingsStore(Path.Combine(tempDir, "settings.json"), NullLogger<JsonSettingsStore>.Instance);
            var secretStore = new FakeSecretStore();
            var certPem = CreateSelfSignedPem();
            var fp = SshAccelerationDeployer.ComputeCertFingerprintSha256(certPem);

            var credId = Guid.NewGuid();
            var credRepo = new InMemoryCredentialRepo([new Credential { Id = credId, Name = "ssh", Type = CredentialType.SshPassword, Username = "root" }]);
            var creds = new CredentialService(credRepo, new FakeVault(), NullLogger<CredentialService>.Instance);

            var hostA = new ConnectionProfile { Name = "Host-A-Admin", Host = "203.0.113.11", Port = 22, Protocol = ProtocolType.Ssh, CredentialId = credId };
            var hostB = new ConnectionProfile { Name = "Host-B-Member", Host = "203.0.113.12", Port = 22, Protocol = ProtocolType.Ssh, CredentialId = credId };
            var hostC = new ConnectionProfile { Name = "Host-C-Admin", Host = "203.0.113.13", Port = 22, Protocol = ProtocolType.Ssh, CredentialId = credId };

            settings.Acceleration.Nodes.Add(new AccelerationNode
            {
                Id = Guid.NewGuid(), Name = "Host-A · Hy2", ServerHost = hostA.Host, ServerPort = 8443,
                CertificatePem = certPem, TlsFingerprintSha256 = fp, LinkedSshProfileId = hostA.Id,
                AccountName = "ADMIN-PC", IsAdmin = true,
            });
            settings.Acceleration.Nodes.Add(new AccelerationNode
            {
                Id = Guid.NewGuid(), Name = "Host-B · Hy2", ServerHost = hostB.Host, ServerPort = 8443,
                CertificatePem = certPem, TlsFingerprintSha256 = fp, LinkedSshProfileId = hostB.Id,
                AccountName = "MEMBER-PC", IsAdmin = false,
            });
            settings.Acceleration.Nodes.Add(new AccelerationNode
            {
                Id = Guid.NewGuid(), Name = "Host-C · Hy2", ServerHost = hostC.Host, ServerPort = 443,
                CertificatePem = certPem, TlsFingerprintSha256 = fp, LinkedSshProfileId = hostC.Id,
                AccountName = "ADMIN-PC", IsAdmin = true,
            });

            var deployer = new MultiHostFakeDeployer(new Dictionary<Guid, RemoteServerUsersSnapshot>
            {
                [hostA.Id] = new(hostA.Host, 8443, "remoteflow.internal", certPem, fp, false, null, 0, 0,
                    [new("ADMIN-PC", "pA1"), new("LAPTOP-B", "pA2")],
                    [new("ADMIN-PC", 0, 0, 0, 0), new("LAPTOP-B", 3, 1024, 4096, 1)],
                    OnlineMonitoringEnabled: true),
                [hostB.Id] = new(hostB.Host, 8443, "remoteflow.internal", certPem, fp, false, null, 0, 0,
                    [new("OTHER-ADMIN", "pB1"), new("MEMBER-PC", "pB2")],
                    [new("OTHER-ADMIN", 9, 9999, 9999, 1), new("MEMBER-PC", 0, 0, 0, 0)],
                    OnlineMonitoringEnabled: true),
                [hostC.Id] = new(hostC.Host, 443, "remoteflow.internal", certPem, fp, false, null, 0, 0,
                    [new("ADMIN-PC", "pC1"), new("alice", "pC2")],
                    [new("ADMIN-PC", 2, 500, 1500, 1), new("alice", 3, 2000, 8000, 1)],
                    OnlineMonitoringEnabled: true),
            });

            await using var service = new AccelerationService(
                new FakeConfigBuilder(), new FakeEngine(), new FakeSystemProxy(), secretStore, deployer, creds, settings, store,
                NullLogger<AccelerationService>.Instance);

            int changedEvents = 0;
            service.OnlineSummariesChanged += (_, _) => changedEvents++;

            await service.RefreshAdminOnlineSummariesAsync([hostA, hostB, hostC]);

            Assert.Contains(hostA.Id, deployer.ListUsersCalledFor);
            Assert.Contains(hostC.Id, deployer.ListUsersCalledFor);
            Assert.DoesNotContain(hostB.Id, deployer.ListUsersCalledFor);

            var sumA = service.GetRemoteOnlineSummary(hostA.Id);
            Assert.NotNull(sumA);
            Assert.True(sumA!.HasOnlineUsers);
            Assert.Equal(1, sumA.OnlineUserCount);
            Assert.Equal(2, sumA.AuthorizedUserCount);
            Assert.Single(sumA.OnlineUsers);
            Assert.Equal("LAPTOP-B", sumA.OnlineUsers[0].Name);

            Assert.Null(service.GetRemoteOnlineSummary(hostB.Id));

            var sumC = service.GetRemoteOnlineSummary(hostC.Id);
            Assert.NotNull(sumC);
            Assert.Equal(2, sumC!.OnlineUserCount);
            Assert.Equal(5, sumC.TotalActiveConnections);
            Assert.Equal(2, service.GetAllRemoteOnlineSummaries().Count);
            Assert.True(changedEvents >= 1);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RemoveSelfDeviceAsync_cleans_local_node_even_when_remote_service_already_uninstalled()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rf-acc-rmself-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new AppSettings();
            var store = new JsonSettingsStore(Path.Combine(tempDir, "settings.json"), NullLogger<JsonSettingsStore>.Instance);
            var secretStore = new FakeSecretStore();
            var certPem = CreateSelfSignedPem();
            var fp = SshAccelerationDeployer.ComputeCertFingerprintSha256(certPem);
            var sshProfile = new ConnectionProfile { Name = "Host-B", Host = "203.0.113.22", Port = 22, Protocol = ProtocolType.Ssh };
            var nodeId = Guid.NewGuid();
            settings.Acceleration.Nodes.Add(new AccelerationNode
            {
                Id = nodeId, Name = "Host-B · Hy2", ServerHost = sshProfile.Host, ServerPort = 8443,
                CertificatePem = certPem, TlsFingerprintSha256 = fp, LinkedSshProfileId = sshProfile.Id,
                AccountName = "LAPTOP-B", IsAdmin = false,
            });
            await secretStore.SaveAsync(nodeId, new AccelerationSecret("member-secret"));

            var deployer = new UninstalledRemoteDeployer();
            var creds = new CredentialService(new FakeCredentialRepo(), new FakeVault(), NullLogger<CredentialService>.Instance);
            await using var service = new AccelerationService(
                new FakeConfigBuilder(), new FakeEngine(), new FakeSystemProxy(), secretStore, deployer, creds, settings, store,
                NullLogger<AccelerationService>.Instance);

            int stateEvents = 0;
            service.StateChanged += (_, _) => stateEvents++;

            var cred = new ResolvedCredential { Type = CredentialType.SshPassword, Username = "root", Password = "p" };
            var removedRemotely = await service.RemoveSelfDeviceAsync(sshProfile, cred);

            Assert.False(removedRemotely);
            Assert.Empty(settings.Acceleration.Nodes);
            Assert.Null(await secretStore.LoadAsync(nodeId));
            Assert.True(stateEvents >= 1);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RefreshRemoteStatesAsync_removes_stale_admin_and_non_admin_nodes_when_uninstalled()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rf-acc-reconcile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new AppSettings();
            var store = new JsonSettingsStore(Path.Combine(tempDir, "settings.json"), NullLogger<JsonSettingsStore>.Instance);
            var secretStore = new FakeSecretStore();
            var certPem = CreateSelfSignedPem();
            var fp = SshAccelerationDeployer.ComputeCertFingerprintSha256(certPem);
            var credId = Guid.NewGuid();
            var credRepo = new InMemoryCredentialRepo([new Credential { Id = credId, Name = "ssh", Type = CredentialType.SshPassword, Username = "root" }]);
            var creds = new CredentialService(credRepo, new FakeVault(), NullLogger<CredentialService>.Instance);

            var hostA = new ConnectionProfile { Name = "Host-A-Admin", Host = "203.0.113.31", Port = 22, Protocol = ProtocolType.Ssh, CredentialId = credId };
            var hostB = new ConnectionProfile { Name = "Host-B-Member", Host = "203.0.113.32", Port = 22, Protocol = ProtocolType.Ssh, CredentialId = credId };

            var nodeA = new AccelerationNode
            {
                Id = Guid.NewGuid(), Name = "Host-A · Hy2", ServerHost = hostA.Host, ServerPort = 8443,
                CertificatePem = certPem, TlsFingerprintSha256 = fp, LinkedSshProfileId = hostA.Id,
                AccountName = "ADMIN-PC", IsAdmin = true,
            };
            var nodeB = new AccelerationNode
            {
                Id = Guid.NewGuid(), Name = "Host-B · Hy2", ServerHost = hostB.Host, ServerPort = 8443,
                CertificatePem = certPem, TlsFingerprintSha256 = fp, LinkedSshProfileId = hostB.Id,
                AccountName = "MEMBER-PC", IsAdmin = false,
            };
            settings.Acceleration.Nodes.Add(nodeA);
            settings.Acceleration.Nodes.Add(nodeB);
            await secretStore.SaveAsync(nodeA.Id, new AccelerationSecret("secA"));
            await secretStore.SaveAsync(nodeB.Id, new AccelerationSecret("secB"));

            var deployer = new UninstalledRemoteDeployer();
            await using var service = new AccelerationService(
                new FakeConfigBuilder(), new FakeEngine(), new FakeSystemProxy(), secretStore, deployer, creds, settings, store,
                NullLogger<AccelerationService>.Instance);

            await service.RefreshRemoteStatesAsync([hostA, hostB], includeNonAdminPresenceCheck: true);

            Assert.Contains(hostA.Id, deployer.ListUsersCalledFor);
            Assert.DoesNotContain(hostB.Id, deployer.ListUsersCalledFor);
            Assert.Contains(hostB.Id, deployer.ProbeCalledFor);
            Assert.Empty(settings.Acceleration.Nodes);
            Assert.Null(await secretStore.LoadAsync(nodeA.Id));
            Assert.Null(await secretStore.LoadAsync(nodeB.Id));
            Assert.Empty(service.GetAllRemoteOnlineSummaries());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ClaimRemoteAdminAsync_promotes_renamed_device_to_admin_without_resetting_keys()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rf-acc-claim-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new AppSettings();
            var store = new JsonSettingsStore(Path.Combine(tempDir, "settings.json"), NullLogger<JsonSettingsStore>.Instance);
            var secretStore = new FakeSecretStore();
            var certPem = CreateSelfSignedPem();
            var fp = SshAccelerationDeployer.ComputeCertFingerprintSha256(certPem);
            var sshProfile = new ConnectionProfile { Name = "Azure-US", Host = "203.0.113.44", Port = 22, Protocol = ProtocolType.Ssh };
            var nodeId = Guid.NewGuid();
            settings.Acceleration.Nodes.Add(new AccelerationNode
            {
                Id = nodeId, Name = "Azure-US · Hy2", ServerHost = sshProfile.Host, ServerPort = 8443,
                CertificatePem = certPem, TlsFingerprintSha256 = fp, LinkedSshProfileId = sshProfile.Id,
                AccountName = "HPC", IsAdmin = false,
            });
            await secretStore.SaveAsync(nodeId, new AccelerationSecret("hpc-secret"));

            var deployer = new FakeDeployer(sshProfile, certPem);
            var creds = new CredentialService(new FakeCredentialRepo(), new FakeVault(), NullLogger<CredentialService>.Instance);
            await using var service = new AccelerationService(
                new FakeConfigBuilder(), new FakeEngine(), new FakeSystemProxy(), secretStore, deployer, creds, settings, store,
                NullLogger<AccelerationService>.Instance);

            var cred = new ResolvedCredential { Type = CredentialType.SshPassword, Username = "root", Password = "p" };
            var snap = await service.ClaimRemoteAdminAsync(sshProfile, cred);

            Assert.Equal("HPC", snap.Users[0].Name);
            Assert.Equal("default", snap.Users[1].Name);
            Assert.Single(settings.Acceleration.Nodes);
            var updatedNode = settings.Acceleration.Nodes[0];
            Assert.Equal(nodeId, updatedNode.Id);
            Assert.True(updatedNode.IsAdmin);
            Assert.Equal("HPC", updatedNode.AccountName);
            Assert.Equal("hpc-secret", (await secretStore.LoadAsync(nodeId))?.Password);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ProxyNodeSyncSource_does_not_let_non_admin_node_overwrite_local_admin_node()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rf-sync-admin-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var sshId = Guid.NewGuid();
            var adminNodeId = Guid.NewGuid();
            var memberNodeId = Guid.NewGuid();
            var certPem = CreateSelfSignedPem();
            var fp = SshAccelerationDeployer.ComputeCertFingerprintSha256(certPem);

            var settingsA = new AppSettings();
            settingsA.Acceleration.Nodes.Add(new AccelerationNode
            {
                Id = adminNodeId, Name = "Srv · Hy2", ServerHost = "203.0.113.99", ServerPort = 8443,
                CertificatePem = certPem, TlsFingerprintSha256 = fp, LinkedSshProfileId = sshId,
                AccountName = "ADMIN-PC", IsAdmin = true,
            });
            var storeA = new JsonSettingsStore(Path.Combine(tempDir, "settings-a.json"), NullLogger<JsonSettingsStore>.Instance);
            var secretsA = new FakeSecretStore();
            await secretsA.SaveAsync(adminNodeId, new AccelerationSecret("admin-secret"));

            // 模拟普通设备 B 将其非管理员节点推上云端，再同步到管理员设备 A。
            var settingsB = new AppSettings();
            settingsB.Acceleration.Nodes.Add(new AccelerationNode
            {
                Id = memberNodeId, Name = "Srv · Hy2", ServerHost = "203.0.113.99", ServerPort = 8443,
                CertificatePem = certPem, TlsFingerprintSha256 = fp, LinkedSshProfileId = sshId,
                AccountName = "MEMBER-PC", IsAdmin = false,
            });
            var storeB = new JsonSettingsStore(Path.Combine(tempDir, "settings-b.json"), NullLogger<JsonSettingsStore>.Instance);
            var secretsB = new FakeSecretStore();
            await secretsB.SaveAsync(memberNodeId, new AccelerationSecret("member-secret"));

            var sourceB = new ProxyNodeSyncSource(settingsB, storeB, secretsB);
            var plaintext = await sourceB.GetPlaintextAsync(SyncEntityTypes.ProxyNode, memberNodeId.ToString());
            Assert.NotNull(plaintext);

            var sourceA = new ProxyNodeSyncSource(settingsA, storeA, secretsA);
            await sourceA.ApplyAsync(SyncEntityTypes.ProxyNode, memberNodeId.ToString(), plaintext, deleted: false, schemaVersion: 1);

            Assert.Single(settingsA.Acceleration.Nodes);
            Assert.Equal(adminNodeId, settingsA.Acceleration.Nodes[0].Id);
            Assert.True(settingsA.Acceleration.Nodes[0].IsAdmin);
            Assert.Equal("admin-secret", (await secretsA.LoadAsync(adminNodeId))?.Password);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SyncNodeForEditedProfileAsync_updates_node_name_and_host_on_profile_edit()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rf-acc-rename-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new AppSettings();
            var store = new JsonSettingsStore(Path.Combine(tempDir, "settings.json"), NullLogger<JsonSettingsStore>.Instance);
            var secretStore = new FakeSecretStore();
            var certPem = CreateSelfSignedPem();
            var fp = SshAccelerationDeployer.ComputeCertFingerprintSha256(certPem);
            var sshProfile = new ConnectionProfile { Name = "Old-VPS", Host = "203.0.113.60", Port = 22, Protocol = ProtocolType.Ssh };
            var node = new AccelerationNode
            {
                Id = Guid.NewGuid(), Name = "Old-VPS · Hy2", ServerHost = "203.0.113.60", ServerPort = 8443,
                CertificatePem = certPem, TlsFingerprintSha256 = fp, LinkedSshProfileId = sshProfile.Id,
                AccountName = "HPC", IsAdmin = true,
            };
            settings.Acceleration.Nodes.Add(node);

            var creds = new CredentialService(new FakeCredentialRepo(), new FakeVault(), NullLogger<CredentialService>.Instance);
            await using var service = new AccelerationService(
                new FakeConfigBuilder(), new FakeEngine(), new FakeSystemProxy(), secretStore,
                new FakeDeployer(sshProfile, certPem), creds, settings, store, NullLogger<AccelerationService>.Instance);

            sshProfile.Name = "New-VPS";
            sshProfile.Host = "new-vps.example.com";
            await service.SyncNodeForEditedProfileAsync(sshProfile, previousName: "Old-VPS");

            Assert.Equal("New-VPS · Hy2", node.Name);
            Assert.Equal("new-vps.example.com", node.ServerHost);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task UninstallRemoteAsync_blocks_non_admin_and_unjoined_devices()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rf-acc-uninst-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new AppSettings();
            var store = new JsonSettingsStore(Path.Combine(tempDir, "settings.json"), NullLogger<JsonSettingsStore>.Instance);
            var secretStore = new FakeSecretStore();
            var sshProfile = new ConnectionProfile { Name = "Azure-SG", Host = "203.0.113.10", Port = 22, Protocol = ProtocolType.Ssh };
            var deployer = new FakeDeployer(sshProfile, CreateSelfSignedPem());
            var creds = new CredentialService(new FakeCredentialRepo(), new FakeVault(), NullLogger<CredentialService>.Instance);

            await using var service = new AccelerationService(
                new FakeConfigBuilder(), new FakeEngine(), new FakeSystemProxy(), secretStore, deployer, creds, settings, store,
                NullLogger<AccelerationService>.Instance);

            var cred = new ResolvedCredential { Type = CredentialType.SshPassword, Username = "root", Password = "p" };

            // 1) 未接入本机且远端已有管理员时，拒绝卸载。
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.UninstallRemoteAsync(sshProfile, true, cred));

            // 2) 作为非管理员第 2 台设备接入后，仍拒绝卸载。
            var adopted = await service.AdoptRemoteAsync(sshProfile, enteredCredential: cred);
            Assert.False(adopted.Node.IsAdmin);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.UninstallRemoteAsync(sshProfile, true, cred));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class StubDialogService : IDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message, string confirmText = "确定", bool isDanger = false) => Task.FromResult(true);
        public Task ShowMessageAsync(string title, string message, DialogKind kind = DialogKind.Info) => Task.CompletedTask;
        public Task CopyToClipboardAsync(string text) => Task.CompletedTask;
        public Task<ConnectionEditorResult?> EditConnectionAsync(ConnectionProfile? existing, ProtocolType? preselectedProtocol = null) => Task.FromResult<ConnectionEditorResult?>(null);
        public Task<CredentialEditorResult?> EditCredentialAsync(Credential? existing) => Task.FromResult<CredentialEditorResult?>(null);
        public Task<string?> EditGroupNameAsync(GroupNamePrompt prompt) => Task.FromResult<string?>(null);
        public Task<DefaultGroupOption?> PickDefaultGroupAsync(string deletedDefaultName, IReadOnlyList<DefaultGroupOption> options) => Task.FromResult<DefaultGroupOption?>(null);
        public Task<TagEditorResult?> EditTagAsync(TagEditorPrompt prompt) => Task.FromResult<TagEditorResult?>(null);
        public Task<IReadOnlyList<Tag>> ManageTagsAsync() => Task.FromResult<IReadOnlyList<Tag>>([]);
        public Task<bool> ConfirmHostKeyAsync(RemoteFlow.Core.Sessions.SshHostKeyVerificationContext context) => Task.FromResult(false);
        public Task<string?> PromptPasswordAsync(string title, string message, bool confirm) => Task.FromResult<string?>(null);
        public string? PickFileToOpen(string title, string filter) => null;
        public string? PickFileToSave(string title, string filter, string defaultFileName) => null;
        public string? PickFolder(string title) => null;
        public Task ShowConnectionTestAsync(ConnectionProfile profile) => Task.CompletedTask;
    }

    [Fact]
    public async Task AccelerationService_deploy_saves_secret_outside_settings_and_start_stop_rolls_back()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rf-acc-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settingsPath = Path.Combine(tempDir, "settings.json");
            var settings = new AppSettings();
            var store = new JsonSettingsStore(settingsPath, NullLogger<JsonSettingsStore>.Instance);
            var secretStore = new FakeSecretStore();
            var engine = new FakeEngine();
            var proxy = new FakeSystemProxy();
            var configBuilder = new FakeConfigBuilder();
            var certPem = CreateSelfSignedPem();
            var sshProfile = new ConnectionProfile { Name = "HK-VPS", Host = "203.0.113.10", Port = 22, Protocol = ProtocolType.Ssh };
            var deployer = new FakeDeployer(sshProfile, certPem);
            var creds = new CredentialService(new FakeCredentialRepo(), new FakeVault(), NullLogger<CredentialService>.Instance);

            await using var service = new AccelerationService(
                configBuilder, engine, proxy, secretStore, deployer, creds, settings, store,
                NullLogger<AccelerationService>.Instance,
                (_, _, _) => Task.FromResult(new AccelerationProbeResult(true, 42, "ok")));

            var cred = new ResolvedCredential { Type = CredentialType.SshPassword, Username = "root", Password = "ssh-password" };
            var deployed = await service.DeployRemoteAsync(sshProfile, new AccelerationDeployOptions(ListenPort: 8443), cred);

            // 密钥不在 settings.json 中明文出现。
            var rawSettings = await File.ReadAllTextAsync(settingsPath);
            Assert.DoesNotContain(deployed.Secret.Password, rawSettings);
            Assert.Equal(deployed.Secret.Password, (await secretStore.LoadAsync(deployed.Node.Id))?.Password);
            Assert.Single(settings.Acceleration.Nodes);

            await service.StartAsync(deployed.Node.Id);
            Assert.Equal(AccelerationState.Active, service.State);
            Assert.True(engine.IsRunning);
            Assert.True(proxy.IsProxySet);
            Assert.True(proxy.LastSyncCliEnv);

            var probe = await service.TestConnectivityAsync();
            Assert.True(probe.Success);
            Assert.Contains("203.0.113.10:8443 (UDP)", probe.Message);
            Assert.Contains("127.0.0.1:10808", probe.Message);
            Assert.Contains("BBR", probe.Message);
            Assert.Contains("42 ms", probe.Message);
            Assert.Contains("TLS 指纹", probe.Message);

            // 模拟代理应用失败：引擎应被自动停止并回到 Error。
            await service.StopAsync();
            Assert.Equal(AccelerationState.Idle, service.State);
            Assert.False(engine.IsRunning);
            Assert.False(proxy.IsProxySet);

            proxy.ThrowOnApply = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(deployed.Node.Id));
            Assert.Equal(AccelerationState.Error, service.State);
            Assert.False(engine.IsRunning);
            Assert.False(proxy.IsProxySet);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task AccelerationService_probe_failure_rolls_back_before_touching_system_proxy()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rf-acc-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new AppSettings();
            var store = new JsonSettingsStore(Path.Combine(tempDir, "settings.json"), NullLogger<JsonSettingsStore>.Instance);
            var secretStore = new FakeSecretStore();
            var engine = new FakeEngine { LastErrorSummary = "QUIC 握手超时（请检查远程 UDP 端口、网络安全组或防火墙）" };
            var proxy = new FakeSystemProxy();
            var sshProfile = new ConnectionProfile { Name = "HK-VPS", Host = "203.0.113.10", Port = 22, Protocol = ProtocolType.Ssh };
            var deployer = new FakeDeployer(sshProfile, CreateSelfSignedPem());
            var creds = new CredentialService(new FakeCredentialRepo(), new FakeVault(), NullLogger<CredentialService>.Instance);

            await using var service = new AccelerationService(
                new FakeConfigBuilder(), engine, proxy, secretStore, deployer, creds, settings, store,
                NullLogger<AccelerationService>.Instance,
                (_, _, _) => Task.FromResult(new AccelerationProbeResult(false, 5000, "timeout")));

            var deployed = await service.DeployRemoteAsync(
                sshProfile, new AccelerationDeployOptions(ListenPort: 8443),
                new ResolvedCredential { Type = CredentialType.SshPassword, Username = "root", Password = "p" });

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(deployed.Node.Id));
            Assert.Contains("UDP", ex.Message);
            Assert.False(proxy.IsProxySet);
            Assert.False(engine.IsRunning);
            Assert.Equal(AccelerationState.Error, service.State);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static string CreateSelfSignedPem()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=remoteflow.internal", ecdsa, HashAlgorithmName.SHA256);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));
        return cert.ExportCertificatePem();
    }

    private sealed class RecordingSyncTracker : ISyncChangeTracker
    {
        public List<(string Type, string Id, bool Deleted)> Events { get; } = [];
        public Task TrackUpsertAsync(string entityType, string entityId, CancellationToken ct = default)
        {
            Events.Add((entityType, entityId, false));
            return Task.CompletedTask;
        }
        public Task TrackDeleteAsync(string entityType, string entityId, CancellationToken ct = default)
        {
            Events.Add((entityType, entityId, true));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSecretStore : IAccelerationSecretStore
    {
        private readonly Dictionary<Guid, AccelerationSecret> _items = [];
        public Task SaveAsync(Guid nodeId, AccelerationSecret secret, CancellationToken ct = default)
        {
            _items[nodeId] = secret;
            return Task.CompletedTask;
        }
        public Task<AccelerationSecret?> LoadAsync(Guid nodeId, CancellationToken ct = default)
            => Task.FromResult(_items.GetValueOrDefault(nodeId));
        public Task DeleteAsync(Guid nodeId, CancellationToken ct = default)
        {
            _items.Remove(nodeId);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeConfigBuilder : IAccelerationConfigBuilder
    {
        public string BuildClientConfig(AccelerationNode node, AccelerationSecret secret, AccelerationMode mode, int localMixedPort, string bypassRules, IReadOnlyList<IPAddress> pinnedServerAddresses)
            => JsonSerializer.Serialize(new { port = localMixedPort, mode = mode.ToString() });
    }

    private sealed class FakeEngine : IAccelerationEngine
    {
        public bool IsRunning { get; private set; }
        public string? LastErrorSummary { get; set; }
        public void EnsureAvailable(AccelerationMode mode) { }
        public Task StartAsync(string configJson, AccelerationMode mode, int localMixedPort, IReadOnlyList<IPAddress> pinnedServerAddresses, CancellationToken ct = default)
        {
            IsRunning = true;
            return Task.CompletedTask;
        }
        public Task StopAsync(CancellationToken ct = default)
        {
            IsRunning = false;
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSystemProxy : IAccelerationSystemProxy
    {
        public bool ThrowOnApply { get; set; }
        public bool IsProxySet { get; private set; }
        public bool IsEffective => IsProxySet;
        public bool LastSyncCliEnv { get; private set; }
        public string? DescribeExistingProxy() => null;
        public void Apply(int mixedPort, string bypassRules, bool syncCommandLineEnv = false)
        {
            if (ThrowOnApply) throw new InvalidOperationException("模拟代理写入失败");
            LastSyncCliEnv = syncCommandLineEnv;
            IsProxySet = true;
        }
        public void Restore() => IsProxySet = false;
    }

    private sealed class FakeDeployer(ConnectionProfile profile, string certPem) : IAccelerationDeployer
    {
        public Task<RemoteBbrStatus> ProbeAsync(ConnectionProfile sshProfile, ResolvedCredential credential, CancellationToken ct = default)
            => Task.FromResult(new RemoteBbrStatus("Ubuntu", "x86_64", "6.8", "bbr", "fq", 0, 1, 16777216, 16777216, true, true, 8443));

        public Task<AccelerationDeployResult> DeployAsync(ConnectionProfile sshProfile, ResolvedCredential credential, AccelerationDeployOptions options, CancellationToken ct = default)
        {
            var node = new AccelerationNode
            {
                Id = Guid.NewGuid(),
                Name = profile.Name + " · Hy2",
                ServerHost = profile.Host,
                ServerPort = options.ListenPort,
                CertificatePem = certPem,
                TlsFingerprintSha256 = SshAccelerationDeployer.ComputeCertFingerprintSha256(certPem),
                LinkedSshProfileId = profile.Id,
            };
            var status = new RemoteBbrStatus("Ubuntu", "x86_64", "6.8", "bbr", "fq", 0, 1, 16777216, 16777216, true, true, options.ListenPort);
            return Task.FromResult(new AccelerationDeployResult(node, new AccelerationSecret("hy2-super-secret-password"), status, null));
        }

        public Task UninstallAsync(ConnectionProfile sshProfile, ResolvedCredential credential, bool removeBbrSysctl, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<AccelerationDeployResult> AdoptExistingAsync(ConnectionProfile sshProfile, ResolvedCredential credential, string? preferredUserName = null, CancellationToken ct = default)
        {
            var fp = SshAccelerationDeployer.ComputeCertFingerprintSha256(certPem);
            var node = new AccelerationNode
            {
                Id = Guid.NewGuid(),
                Name = profile.Name + " · Hy2",
                ServerHost = profile.Host,
                ServerPort = 8443,
                Sni = "remoteflow.internal",
                CertificatePem = certPem,
                TlsFingerprintSha256 = fp,
                LinkedSshProfileId = profile.Id,
                AccountName = preferredUserName ?? "LAPTOP-SECOND",
                IsAdmin = string.Equals(preferredUserName, "default", StringComparison.OrdinalIgnoreCase),
            };
            var status = new RemoteBbrStatus("Ubuntu", "x86_64", "6.8", "bbr", "fq", 0, 1, 16777216, 16777216, true, true, 8443);
            return Task.FromResult(new AccelerationDeployResult(node, new AccelerationSecret("existing-shared-secret"), status, null));
        }

        public Task<RemoteServerUsersSnapshot> ListUsersAsync(ConnectionProfile sshProfile, ResolvedCredential credential, CancellationToken ct = default)
            => Task.FromResult(new RemoteServerUsersSnapshot(
                profile.Host, 8443, "remoteflow.internal", certPem, SshAccelerationDeployer.ComputeCertFingerprintSha256(certPem),
                false, null, 0, 0, [new RemoteProxyUser("default", "existing-shared-secret")]));

        public Task<RemoteServerUsersSnapshot> AddUserAsync(ConnectionProfile sshProfile, ResolvedCredential credential, string userName, CancellationToken ct = default)
            => Task.FromResult(new RemoteServerUsersSnapshot(
                profile.Host, 8443, "remoteflow.internal", certPem, SshAccelerationDeployer.ComputeCertFingerprintSha256(certPem),
                false, null, 0, 0, [new RemoteProxyUser("default", "existing-shared-secret"), new RemoteProxyUser(userName, "new-user-secret")]));

        public Task<RemoteServerUsersSnapshot> RemoveUserAsync(ConnectionProfile sshProfile, ResolvedCredential credential, string userName, CancellationToken ct = default)
            => ListUsersAsync(sshProfile, credential, ct);

        public Task<RemoteServerUsersSnapshot> EnableOnlineMonitoringAsync(ConnectionProfile sshProfile, ResolvedCredential credential, CancellationToken ct = default)
            => Task.FromResult(new RemoteServerUsersSnapshot(
                profile.Host, 8443, "remoteflow.internal", certPem, SshAccelerationDeployer.ComputeCertFingerprintSha256(certPem),
                false, null, 0, 0, [new RemoteProxyUser("default", "existing-shared-secret")],
                [new RemoteProxyUserActivity("default", 1, 512, 1024, 1)],
                OnlineMonitoringEnabled: true));

        public Task<(AccelerationDeployResult DeployResult, RemoteServerUsersSnapshot Snapshot)> PromoteToAdminAsync(
            ConnectionProfile sshProfile,
            ResolvedCredential credential,
            string? existingAccountName = null,
            CancellationToken ct = default)
        {
            var promotedName = string.IsNullOrWhiteSpace(existingAccountName) ? "HPC" : existingAccountName.Trim();
            var promotedSecret = string.Equals(promotedName, "HPC", StringComparison.OrdinalIgnoreCase) ? "hpc-secret" : "promoted-secret";
            var fp = SshAccelerationDeployer.ComputeCertFingerprintSha256(certPem);
            var node = new AccelerationNode
            {
                Id = Guid.NewGuid(),
                Name = $"{sshProfile.Name} · Hy2",
                ServerHost = sshProfile.Host,
                ServerPort = 8443,
                Sni = "remoteflow.internal",
                CertificatePem = certPem,
                TlsFingerprintSha256 = fp,
                LinkedSshProfileId = sshProfile.Id,
                AccountName = promotedName,
                IsAdmin = true,
            };
            var status = new RemoteBbrStatus("Ubuntu", "x86_64", "6.8", "bbr", "fq", 0, 1, 16777216, 16777216, true, true, 8443);
            var snap = new RemoteServerUsersSnapshot(
                sshProfile.Host, 8443, "remoteflow.internal", certPem, fp, false, null, 0, 0,
                [new RemoteProxyUser(promotedName, promotedSecret), new RemoteProxyUser("default", "existing-shared-secret")],
                [new RemoteProxyUserActivity(promotedName, 0, 0, 0, 0)],
                OnlineMonitoringEnabled: true);
            return Task.FromResult((new AccelerationDeployResult(node, new AccelerationSecret(promotedSecret), status, null), snap));
        }
    }

    private sealed class UninstalledRemoteDeployer : IAccelerationDeployer
    {
        public System.Collections.Concurrent.ConcurrentBag<Guid> ListUsersCalledFor { get; } = [];
        public System.Collections.Concurrent.ConcurrentBag<Guid> ProbeCalledFor { get; } = [];
        public Task<RemoteBbrStatus> ProbeAsync(ConnectionProfile sshProfile, ResolvedCredential credential, CancellationToken ct = default)
        {
            ProbeCalledFor.Add(sshProfile.Id);
            return Task.FromResult(new RemoteBbrStatus("Ubuntu", "x86_64", "6.8", "bbr", "fq", 0, 1, 16777216, 16777216, false, false, null));
        }
        public Task<AccelerationDeployResult> DeployAsync(ConnectionProfile sshProfile, ResolvedCredential credential, AccelerationDeployOptions options, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task UninstallAsync(ConnectionProfile sshProfile, ResolvedCredential credential, bool removeBbrSysctl, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task<AccelerationDeployResult> AdoptExistingAsync(ConnectionProfile sshProfile, ResolvedCredential credential, string? preferredUserName = null, CancellationToken ct = default)
            => throw new RemoteProxyServiceNotDeployedException("读取远程代理配置失败（退出码 20）：远程服务器上尚未部署 RemoteFlow 网络代理服务。");
        public Task<RemoteServerUsersSnapshot> ListUsersAsync(ConnectionProfile sshProfile, ResolvedCredential credential, CancellationToken ct = default)
        {
            ListUsersCalledFor.Add(sshProfile.Id);
            throw new RemoteProxyServiceNotDeployedException("读取远程代理配置失败（退出码 20）：远程服务器上尚未部署 RemoteFlow 网络代理服务。");
        }
        public Task<RemoteServerUsersSnapshot> AddUserAsync(ConnectionProfile sshProfile, ResolvedCredential credential, string userName, CancellationToken ct = default)
            => throw new RemoteProxyServiceNotDeployedException("读取远程代理配置失败（退出码 20）：远程服务器上尚未部署 RemoteFlow 网络代理服务。");
        public Task<RemoteServerUsersSnapshot> RemoveUserAsync(ConnectionProfile sshProfile, ResolvedCredential credential, string userName, CancellationToken ct = default)
            => throw new RemoteProxyServiceNotDeployedException("读取远程代理配置失败（退出码 20）：远程服务器上尚未部署 RemoteFlow 网络代理服务。");
        public Task<RemoteServerUsersSnapshot> EnableOnlineMonitoringAsync(ConnectionProfile sshProfile, ResolvedCredential credential, CancellationToken ct = default)
            => throw new RemoteProxyServiceNotDeployedException("读取远程代理配置失败（退出码 20）：远程服务器上尚未部署 RemoteFlow 网络代理服务。");
        public Task<(AccelerationDeployResult DeployResult, RemoteServerUsersSnapshot Snapshot)> PromoteToAdminAsync(ConnectionProfile sshProfile, ResolvedCredential credential, string? existingAccountName = null, CancellationToken ct = default)
            => throw new RemoteProxyServiceNotDeployedException("读取远程代理配置失败（退出码 20）：远程服务器上尚未部署 RemoteFlow 网络代理服务。");
    }

    private sealed class MultiHostFakeDeployer(Dictionary<Guid, RemoteServerUsersSnapshot> snapshots) : IAccelerationDeployer
    {
        public System.Collections.Concurrent.ConcurrentBag<Guid> ListUsersCalledFor { get; } = [];
        public Task<RemoteBbrStatus> ProbeAsync(ConnectionProfile sshProfile, ResolvedCredential credential, CancellationToken ct = default)
            => Task.FromResult(new RemoteBbrStatus("Ubuntu", "x86_64", "6.8", "bbr", "fq", 0, 1, 16777216, 16777216, true, true, 8443));
        public Task<AccelerationDeployResult> DeployAsync(ConnectionProfile sshProfile, ResolvedCredential credential, AccelerationDeployOptions options, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task UninstallAsync(ConnectionProfile sshProfile, ResolvedCredential credential, bool removeBbrSysctl, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task<AccelerationDeployResult> AdoptExistingAsync(ConnectionProfile sshProfile, ResolvedCredential credential, string? preferredUserName = null, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<RemoteServerUsersSnapshot> ListUsersAsync(ConnectionProfile sshProfile, ResolvedCredential credential, CancellationToken ct = default)
        {
            ListUsersCalledFor.Add(sshProfile.Id);
            return Task.FromResult(snapshots[sshProfile.Id]);
        }
        public Task<RemoteServerUsersSnapshot> AddUserAsync(ConnectionProfile sshProfile, ResolvedCredential credential, string userName, CancellationToken ct = default)
            => ListUsersAsync(sshProfile, credential, ct);
        public Task<RemoteServerUsersSnapshot> RemoveUserAsync(ConnectionProfile sshProfile, ResolvedCredential credential, string userName, CancellationToken ct = default)
            => ListUsersAsync(sshProfile, credential, ct);
        public Task<RemoteServerUsersSnapshot> EnableOnlineMonitoringAsync(ConnectionProfile sshProfile, ResolvedCredential credential, CancellationToken ct = default)
            => ListUsersAsync(sshProfile, credential, ct);
        public Task<(AccelerationDeployResult DeployResult, RemoteServerUsersSnapshot Snapshot)> PromoteToAdminAsync(ConnectionProfile sshProfile, ResolvedCredential credential, string? existingAccountName = null, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private sealed class InMemoryCredentialRepo(IReadOnlyList<Credential> items) : RemoteFlow.Core.Abstractions.ICredentialRepository
    {
        public Task<IReadOnlyList<Credential>> GetAllAsync(CancellationToken ct = default) => Task.FromResult(items);
        public Task<Credential?> GetByIdAsync(Guid id, CancellationToken ct = default) => Task.FromResult(items.FirstOrDefault(c => c.Id == id));
        public Task AddAsync(Credential credential, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateAsync(Credential credential, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetSecretReferencesAsync(Guid id, string? passwordReference, string? privateKeyReference, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeCredentialRepo : RemoteFlow.Core.Abstractions.ICredentialRepository
    {
        public Task<IReadOnlyList<Credential>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Credential>>([]);
        public Task<Credential?> GetByIdAsync(Guid id, CancellationToken ct = default) => Task.FromResult<Credential?>(null);
        public Task AddAsync(Credential credential, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateAsync(Credential credential, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetSecretReferencesAsync(Guid id, string? passwordReference, string? privateKeyReference, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeVault : RemoteFlow.Core.Abstractions.ICredentialVault
    {
        public Task<string> StoreSecretAsync(string reference, string secret, CancellationToken ct = default) => Task.FromResult(reference);
        public Task<string?> RetrieveSecretAsync(string reference, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task DeleteSecretAsync(string reference, CancellationToken ct = default) => Task.CompletedTask;
        public Task<ResolvedCredential> ResolveAsync(Credential credential, CancellationToken ct = default)
            => Task.FromResult(new ResolvedCredential { Type = credential.Type, Username = credential.Username });
    }
}
