using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Infrastructure.Data;
using RemoteFlow.Infrastructure.Settings;
using RemoteFlow.Presentation.Host;
using RemoteFlow.Presentation.Services;
using RemoteFlow.Presentation.ViewModels;
using Xunit;

namespace RemoteFlow.IntegrationTests;

/// <summary>首页最近连接与收藏卡片的在线状态刷新回归。</summary>
public sealed class HomePagePresenceTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly RemoteFlowDatabase _database;
    private readonly ConnectionService _connections;
    private readonly IHistoryRepository _history;
    private readonly SessionManager _sessions;
    private readonly AppSettings _settings = new() { PresenceProbeEnabled = true };
    private readonly JsonSettingsStore _settingsStore;
    private readonly FakeSshProvider _provider = new();

    public HomePagePresenceTests()
    {
        _database = new RemoteFlowDatabase(_workspace.DatabasePath, NullLogger<RemoteFlowDatabase>.Instance);
        _database.Initialize();

        var connectionRepository = new SqliteConnectionRepository(_database);
        _connections = new ConnectionService(
            connectionRepository,
            new SqliteGroupRepository(_database),
            new SqliteTagRepository(_database));
        _history = new SqliteHistoryRepository(_database);

        var credentials = new CredentialService(
            new SqliteCredentialRepository(_database),
            new InMemoryCredentialVault(),
            NullLogger<CredentialService>.Instance);
        _sessions = new SessionManager(
            new IConnectionProvider[] { _provider },
            credentials,
            connectionRepository,
            _history,
            new NoOpSshHostKeyPolicy(),
            NullLogger<SessionManager>.Instance);

        _settingsStore = new JsonSettingsStore(
            Path.Combine(_workspace.Root, "settings.json"),
            NullLogger<JsonSettingsStore>.Instance);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _workspace.Dispose();
    }

    [Fact]
    public async Task 同一设备同时出现在最近和收藏时只探测一次并同步在线状态()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var acceptCts = new CancellationTokenSource();
        var accepted = 0;
        var acceptLoop = AcceptConnectionsAsync(listener, () => Interlocked.Increment(ref accepted), acceptCts.Token);

        await _connections.CreateAsync(new ConnectionProfile
        {
            Name = "重复卡片",
            Host = "127.0.0.1",
            Port = port,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Ssh,
            Favorite = true,
            LastConnectedAt = DateTimeOffset.Now,
        });

        var viewModel = CreateViewModel(new PresenceProbeService());
        await viewModel.LoadAsync();
        await WaitUntilAsync(
            () => viewModel.RecentItems.Single().Presence == PresenceState.Online
                  && viewModel.FavoriteItems.Single().Presence == PresenceState.Online);
        await Task.Delay(100);

        Assert.Equal(1, Volatile.Read(ref accepted));

        acceptCts.Cancel();
        listener.Stop();
        await IgnoreCancellationAsync(acceptLoop);
    }

    [Fact]
    public async Task 首页最近与常用设备的行也拿到在线状态_仍只探测一次()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var acceptCts = new CancellationTokenSource();
        var accepted = 0;
        var acceptLoop = AcceptConnectionsAsync(listener, () => Interlocked.Increment(ref accepted), acceptCts.Token);

        // 没有连接记录，只有「最近连接时间」：「最近」用它补齐成一行，「常用设备」也会列出它。
        await _connections.CreateAsync(new ConnectionProfile
        {
            Name = "常用主机",
            Host = "127.0.0.1",
            Port = port,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Ssh,
            LastConnectedAt = DateTimeOffset.Now.AddDays(-1),
        });

        var viewModel = CreateViewModel(new PresenceProbeService());
        await viewModel.LoadAsync();
        await WaitUntilAsync(
            () => viewModel.RecentDays.SelectMany(d => d.Rows).Single().Item?.Presence == PresenceState.Online
                  && viewModel.FrequentDevices.Single().Item.Presence == PresenceState.Online);
        await Task.Delay(100);

        // 同一台设备出现在最近连接、按天分组的「最近」、常用设备几处，只建立一次探测连接。
        Assert.Equal(1, Volatile.Read(ref accepted));

        acceptCts.Cancel();
        listener.Stop();
        await IgnoreCancellationAsync(acceptLoop);
    }

    [Fact]
    public async Task 最近里同一台设备只出现一次_取最近那条_PowerShell单列()
    {
        var profile = await _connections.CreateAsync(new ConnectionProfile
        {
            Name = "反复连接的主机",
            Host = "192.0.2.20",
            Port = 22,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Ssh,
        });
        var now = DateTimeOffset.Now;
        foreach (var minutesAgo in new[] { 90, 30, 5 })
        {
            await _history.AddAsync(new ConnectionHistoryEntry
            {
                ConnectionId = profile.Id, ConnectionName = profile.Name, Host = profile.Host,
                Protocol = profile.Protocol, StartedAt = now.AddMinutes(-minutesAgo),
                EndedAt = now.AddMinutes(-minutesAgo + 2), Result = ConnectionResult.Success,
            });
        }

        await _history.AddAsync(new ConnectionHistoryEntry
        {
            ConnectionId = profile.Id, ConnectionName = profile.Name, Host = profile.Host,
            Protocol = profile.Protocol, SessionKind = SessionKind.PowerShell, StartedAt = now.AddMinutes(-60),
            EndedAt = now.AddMinutes(-59), Result = ConnectionResult.Success,
        });

        var viewModel = CreateViewModel(new PresenceProbeService());
        await viewModel.LoadAsync();

        var rows = viewModel.RecentDays.SelectMany(d => d.Rows).Where(r => r.Entry.ConnectionId == profile.Id).ToList();
        Assert.Equal(2, rows.Count);
        var normal = Assert.Single(rows, r => !r.IsPowerShell);
        Assert.Equal(now.AddMinutes(-5).ToLocalTime().ToString("HH:mm"), normal.TimeText);
        Assert.Single(rows, r => r.IsPowerShell);
    }

    [Fact]
    public async Task 开着远程会话时_同一设备的PowerShell记录不显示已连接()
    {
        _provider.Factory = request => new ConnectedSession(request.Profile);
        var profile = await _connections.CreateAsync(new ConnectionProfile
        {
            Name = "双用法主机",
            Host = "192.0.2.30",
            Port = 22,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Ssh,
        });
        var now = DateTimeOffset.Now;
        await _history.AddAsync(new ConnectionHistoryEntry
        {
            ConnectionId = profile.Id, ConnectionName = profile.Name, Host = profile.Host, Protocol = profile.Protocol,
            StartedAt = now.AddMinutes(-2), Result = ConnectionResult.Success,
        });
        await _history.AddAsync(new ConnectionHistoryEntry
        {
            ConnectionId = profile.Id, ConnectionName = profile.Name, Host = profile.Host, Protocol = profile.Protocol,
            SessionKind = SessionKind.PowerShell, StartedAt = now.AddMinutes(-30), EndedAt = now.AddMinutes(-25),
            Result = ConnectionResult.Success,
        });
        await _sessions.CreateSessionAsync(profile);

        var viewModel = CreateViewModel(new PresenceProbeService());
        await viewModel.LoadAsync();

        var rows = viewModel.RecentDays.SelectMany(d => d.Rows).Where(r => r.Entry.ConnectionId == profile.Id).ToList();
        var normal = Assert.Single(rows, r => !r.IsPowerShell);
        var powerShell = Assert.Single(rows, r => r.IsPowerShell);
        Assert.True(normal.Item!.IsConnected);
        Assert.True(normal.IsLive);
        Assert.False(powerShell.Item!.IsConnected);
        Assert.False(powerShell.Item.HasActiveSession);
        Assert.False(powerShell.IsLive);
        // 常用设备按设备算：有任意会话即「已连接」。
        Assert.True(viewModel.FrequentDevices.Single(f => f.Item.Id == profile.Id).Item.IsConnected);
    }

    [Fact]
    public async Task 有会话的设备在最近与常用设备里显示已连接_不是在线()
    {
        _provider.Factory = request => new ConnectedSession(request.Profile);
        var profile = await _connections.CreateAsync(new ConnectionProfile
        {
            Name = "会话中的主机",
            Host = "192.0.2.10",
            Port = 22,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Ssh,
            LastConnectedAt = DateTimeOffset.Now.AddDays(-1),
        });
        await _sessions.CreateSessionAsync(profile);

        var viewModel = CreateViewModel(new PresenceProbeService());
        await viewModel.LoadAsync();

        var recent = viewModel.RecentDays.SelectMany(d => d.Rows).Single(r => r.Item?.Id == profile.Id).Item!;
        var frequent = viewModel.FrequentDevices.Single(f => f.Item.Id == profile.Id).Item;
        Assert.True(recent.IsConnected);
        Assert.True(frequent.IsConnected);
        Assert.Equal("已连接", recent.ConnectionStatusDisplay);
        Assert.Equal("已连接", frequent.ConnectionStatusDisplay);
    }

    [Fact]
    public async Task 会话状态变化触发的首页刷新不重复探测也不清空在线状态()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var acceptCts = new CancellationTokenSource();
        var accepted = 0;
        var acceptLoop = AcceptConnectionsAsync(listener, () => Interlocked.Increment(ref accepted), acceptCts.Token);

        var profile = await _connections.CreateAsync(new ConnectionProfile
        {
            Name = "会话变化",
            Host = "127.0.0.1",
            Port = port,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Ssh,
            Favorite = true,
        });

        var viewModel = CreateViewModel(new PresenceProbeService());
        await viewModel.LoadAsync();
        await WaitUntilAsync(() => viewModel.FavoriteItems.Single().Presence == PresenceState.Online);
        await Task.Delay(100);
        Assert.Equal(1, Volatile.Read(ref accepted));

        // 任一会话集合变化都会触发首页 150ms 去抖全量刷新；该刷新只同步会话状态，不应重新探测。
        await _sessions.CreateSessionAsync(profile);
        await Task.Delay(600);

        Assert.Equal(1, Volatile.Read(ref accepted));
        Assert.Equal(PresenceState.Online, viewModel.FavoriteItems.Single().Presence);

        acceptCts.Cancel();
        listener.Stop();
        await IgnoreCancellationAsync(acceptLoop);
    }

    [Fact]
    public async Task 从会话标签切回首页只做轻量刷新不重新探测()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var acceptCts = new CancellationTokenSource();
        var accepted = 0;
        var acceptLoop = AcceptConnectionsAsync(listener, () => Interlocked.Increment(ref accepted), acceptCts.Token);

        await _connections.CreateAsync(new ConnectionProfile
        {
            Name = "往返",
            Host = "127.0.0.1",
            Port = port,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Ssh,
            Favorite = true,
        });

        _settings.DefaultLandingPage = LandingPage.Home;
        var home = CreateViewModel(new PresenceProbeService());
        var main = new MainViewModel(
            _sessions,
            home,
            (ConnectionsPageViewModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ConnectionsPageViewModel)),
            new CredentialsPageViewModel(
                new CredentialService(new SqliteCredentialRepository(_database), new InMemoryCredentialVault(), NullLogger<CredentialService>.Instance),
                _connections,
                new NullDialogs()),
            (SettingsPageViewModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SettingsPageViewModel)),
            new NullDialogs(),
            _settings,
            SynchronousUiDispatcher.Instance,
            new ManualTimerFactory(),
            NullLogger<MainViewModel>.Instance);

        // 进入首页（启动落地页）会探测一次。
        await WaitUntilAsync(() => home.FavoriteItems.Count == 1 && home.FavoriteItems[0].Presence == PresenceState.Online);
        await Task.Delay(100);
        Assert.Equal(1, Volatile.Read(ref accepted));

        var sessionTab = new SessionTabViewModel(new FakeSession(), _ => Task.CompletedTask, _ => Task.CompletedTask,
            SynchronousUiDispatcher.Instance, new ManualTimerFactory());
        main.Tabs.Add(sessionTab);
        main.SelectedTab = sessionTab;
        main.SelectedTab = main.WorkspaceTab;
        await Task.Delay(600);

        Assert.Equal(1, Volatile.Read(ref accepted));
        Assert.Equal(PresenceState.Online, home.FavoriteItems.Single().Presence);
        main.Dispose();

        acceptCts.Cancel();
        listener.Stop();
        await IgnoreCancellationAsync(acceptLoop);
    }

    private sealed class NullDialogs : IDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message, string confirmText = "确定", bool isDanger = false) => Task.FromResult(false);
        public Task ShowMessageAsync(string title, string message, DialogKind kind = DialogKind.Info) => Task.CompletedTask;
        public Task CopyToClipboardAsync(string text) => Task.CompletedTask;
        public Task<ConnectionEditorResult?> EditConnectionAsync(ConnectionProfile? existing, RemoteFlow.Core.Models.ProtocolType? preselectedProtocol = null) => Task.FromResult<ConnectionEditorResult?>(null);
        public Task<CredentialEditorResult?> EditCredentialAsync(Credential? existing) => Task.FromResult<CredentialEditorResult?>(null);
        public Task<string?> EditGroupNameAsync(GroupNamePrompt prompt) => Task.FromResult<string?>(null);
        public Task<DefaultGroupOption?> PickDefaultGroupAsync(string deletedDefaultName, IReadOnlyList<DefaultGroupOption> options) => Task.FromResult<DefaultGroupOption?>(null);
        public Task<TagEditorResult?> EditTagAsync(TagEditorPrompt prompt) => Task.FromResult<TagEditorResult?>(null);
        public Task<IReadOnlyList<Tag>> ManageTagsAsync() => Task.FromResult<IReadOnlyList<Tag>>([]);
        public Task<bool> ConfirmHostKeyAsync(SshHostKeyVerificationContext context) => Task.FromResult(false);
        public Task<string?> PromptPasswordAsync(string title, string message, bool confirm) => Task.FromResult<string?>(null);
        public string? PickFileToOpen(string title, string filter) => null;
        public string? PickFileToSave(string title, string filter, string defaultFileName) => null;
        public string? PickFolder(string title) => null;
        public Task ShowConnectionTestAsync(ConnectionProfile profile) => Task.CompletedTask;
    }

    private HomePageViewModel CreateViewModel(PresenceProbeService probe)
    {
        var constructor = typeof(HomePageViewModel).GetConstructor(
        [
            typeof(ConnectionService),
            typeof(IHistoryRepository),
            typeof(SessionManager),
            typeof(AppSettings),
            typeof(JsonSettingsStore),
            typeof(IUiDispatcher),
            typeof(ILogger<HomePageViewModel>),
            typeof(PresenceProbeService),
        ]);
        Assert.NotNull(constructor);

        return (HomePageViewModel)constructor.Invoke(
        [
            _connections,
            _history,
            _sessions,
            _settings,
            _settingsStore,
            SynchronousUiDispatcher.Instance,
            NullLogger<HomePageViewModel>.Instance,
            probe,
        ]);
    }

    private static async Task AcceptConnectionsAsync(
        TcpListener listener,
        Action onAccepted,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                onAccepted();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (SocketException) when (ct.IsCancellationRequested)
        {
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!predicate())
        {
            Assert.True(DateTime.UtcNow < deadline, "首页在线探测未在时限内完成。");
            await Task.Delay(20);
        }
    }

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private sealed class FakeSshProvider : IConnectionProvider
    {
        public RemoteFlow.Core.Models.ProtocolType Protocol => RemoteFlow.Core.Models.ProtocolType.Ssh;

        public int DefaultPort => 22;

        public bool IsAvailable(out string? unavailableReason)
        {
            unavailableReason = null;
            return true;
        }

        /// <summary>测试可替换：默认给空闲的假会话。</summary>
        public Func<SessionRequest, IRemoteSession> Factory { get; set; } = _ => new FakeSession();

        public IRemoteSession CreateSession(SessionRequest request) => Factory(request);
    }

    /// <summary>一开始就处于「已连接」的假会话，Profile 用请求里的那台设备。</summary>
    private sealed class ConnectedSession(ConnectionProfile profile) : IRemoteSession
    {
        public Guid SessionId { get; } = Guid.NewGuid();

        public RemoteFlow.Core.Models.ProtocolType Protocol => profile.Protocol;

        public ConnectionProfile Profile => profile;

        public ConnectionState State => ConnectionState.Connected;

        public ConnectionErrorCode ErrorCode => ConnectionErrorCode.None;

        public string? ErrorMessage => null;

        public event EventHandler<SessionStateChangedEventArgs>? StateChanged
        {
            add { }
            remove { }
        }

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DisconnectAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoOpSshHostKeyPolicy : ISshHostKeyPolicy
    {
        public SshHostKeyVerificationContext Lookup(SshHostKeyVerificationContext context) => context;

        public Task<bool> ConfirmAndRememberAsync(
            SshHostKeyVerificationContext context,
            CancellationToken cancellationToken)
            => Task.FromResult(true);
    }
}
