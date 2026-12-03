using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Infrastructure.Data;
using RemoteFlow.Infrastructure.Settings;
using RemoteFlow.Presentation.Host;
using RemoteFlow.Presentation.ViewModels;
using Xunit;

namespace RemoteFlow.IntegrationTests;

/// <summary>首页“需要注意”：逐条列出、可定位、可忽略。</summary>
public sealed class HomeAttentionTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly AppSettings _settings = new();
    private readonly SqliteConnectionRepository _connections;
    private readonly SqliteHistoryRepository _history;
    private readonly CredentialService _credentials;
    private readonly HomePageViewModel _home;

    public HomeAttentionTests()
    {
        var database = new RemoteFlowDatabase(_workspace.DatabasePath, NullLogger<RemoteFlowDatabase>.Instance);
        database.Initialize();
        _connections = new SqliteConnectionRepository(database);
        _history = new SqliteHistoryRepository(database);
        _credentials = new CredentialService(new SqliteCredentialRepository(database), new InMemoryCredentialVault(), NullLogger<CredentialService>.Instance);
        var sessions = new SessionManager(
            Array.Empty<IConnectionProvider>(), _credentials, _connections, _history, new TrustNothing(),
            NullLogger<SessionManager>.Instance);
        _home = new HomePageViewModel(
            new ConnectionService(_connections, new SqliteGroupRepository(database), new SqliteTagRepository(database)),
            _history, sessions, _settings,
            new JsonSettingsStore(Path.Combine(_workspace.Root, "settings.json"), NullLogger<JsonSettingsStore>.Instance),
            SynchronousUiDispatcher.Instance, NullLogger<HomePageViewModel>.Instance, probe: null, _credentials);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _workspace.Dispose();
    }

    private async Task<ConnectionProfile> AddDeviceAsync(string name)
    {
        var profile = new ConnectionProfile { Name = name, Protocol = ProtocolType.Ssh, Host = "host.example.test", Port = 22 };
        await _connections.AddAsync(profile, default);
        return profile;
    }

    private Task AddFailureAsync(ConnectionProfile profile, int minutesAgo)
        => _history.AddAsync(new ConnectionHistoryEntry
        {
            ConnectionId = profile.Id,
            ConnectionName = profile.Name,
            Host = profile.Host,
            Protocol = profile.Protocol,
            StartedAt = DateTimeOffset.Now.AddMinutes(-minutesAgo),
            EndedAt = DateTimeOffset.Now.AddMinutes(-minutesAgo),
            Result = ConnectionResult.Failed,
            ErrorCode = ConnectionErrorCode.NetworkUnreachable
        });

    [Fact]
    public async Task 每台设备一条_忽略后不再出现_再次失败重新提醒()
    {
        var alpha = await AddDeviceAsync("alpha");
        var bravo = await AddDeviceAsync("bravo");
        await AddFailureAsync(alpha, 30);
        await AddFailureAsync(bravo, 20);

        await _home.LoadAsync();
        Assert.Equal(["bravo", "alpha"], _home.AttentionItems.Select(i => i.Title));
        Assert.Equal(2, _home.AttentionCount);

        await _home.DismissAttentionCommand.ExecuteAsync(_home.AttentionItems[0]);
        Assert.Equal(1, _home.AttentionCount);
        await _home.LoadAsync();
        Assert.Equal(["alpha"], _home.AttentionItems.Select(i => i.Title));

        await AddFailureAsync(bravo, 1);
        await _home.LoadAsync();
        Assert.Equal(2, _home.AttentionCount);

        await _home.DismissAllAttentionCommand.ExecuteAsync(null);
        await _home.LoadAsync();
        Assert.False(_home.HasAttention);
    }

    [Fact]
    public async Task 点提醒定位到那台设备或那条凭据()
    {
        var alpha = await AddDeviceAsync("alpha");
        await AddFailureAsync(alpha, 5);
        var credential = await _credentials.CreateAsync(
            new Credential { Name = "旧账号", Type = CredentialType.SshPassword, Username = "ops" }, "x", null);
        // 仓储保存时会把更新时间写成现在，过期凭据只能直接改库。
        await using (var raw = new SqliteConnection($"Data Source={_workspace.DatabasePath}"))
        {
            await raw.OpenAsync();
            await using var command = raw.CreateCommand();
            command.CommandText = "UPDATE credentials SET updated_at = $at";
            command.Parameters.AddWithValue("$at", DateTimeOffset.Now.AddDays(-400).ToString("O"));
            await command.ExecuteNonQueryAsync();
        }
        await _home.LoadAsync();

        Guid? device = null, account = null;
        _home.ShowDeviceRequested += (_, id) => device = id;
        _home.ShowCredentialRequested += (_, id) => account = id;
        foreach (var item in _home.AttentionItems.ToList())
        {
            _home.OpenAttentionCommand.Execute(item);
        }

        Assert.Equal(alpha.Id, device);
        Assert.Equal(credential.Id, account);
    }

    private sealed class TrustNothing : ISshHostKeyPolicy
    {
        public SshHostKeyVerificationContext Lookup(SshHostKeyVerificationContext context) => context;

        public Task<bool> ConfirmAndRememberAsync(SshHostKeyVerificationContext context, CancellationToken cancellationToken)
            => Task.FromResult(false);
    }
}
