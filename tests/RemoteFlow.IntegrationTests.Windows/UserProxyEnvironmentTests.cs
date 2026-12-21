using Microsoft.Win32;
using RemoteFlow.Infrastructure.Proxy;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Cryptography;
using Xunit;

namespace RemoteFlow.IntegrationTests;

// 只在随机的测试专属注册表子树内运行（模拟 HKCU、HKLM 和租约），不广播、不接触真正的 Environment。
public sealed class UserProxyEnvironmentTests : IDisposable
{
    private readonly string _path = @"Software\RemoteFlow-Tests-" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _root;
    private int _notified;
    public UserProxyEnvironmentTests() => _root = Registry.CurrentUser.CreateSubKey(_path);
    public void Dispose() { _root.Dispose(); Registry.CurrentUser.DeleteSubKeyTree(_path); }
    private UserProxyEnvironment Instance(Func<int, long, bool>? alive = null) =>
        new(_root, "User", _root, "Machine", "Journal", _path.Replace('\\', '-'), alive ?? UserProxyEnvironment.IsAlive, () => _notified++, s => s.Replace("%BYPASS%", "inherited.example"));

    [Fact]
    public void AppliesAllEndpointsAndRestoresRawValuesCasingKindAndAbsence()
    {
        using var user = _root.CreateSubKey("User");
        using var machine = _root.CreateSubKey("Machine");
        user.SetValue("hTtP_pRoXy", "%SystemRoot%\\synthetic-secret", RegistryValueKind.ExpandString);
        user.SetValue("https_proxy", new byte[] { 0, 255, 2 }, RegistryValueKind.Binary);
        machine.SetValue("NO_PROXY", "existing.example");
        machine.SetValue("ALL_PROXY", "machine-only");
        var service = Instance();
        Assert.True(service.HasExistingProxy);
        service.Apply(54321, "localhost;127.*;198.51.*;203.0.113.*;LOCALHOST;existing.example;<local>");
        Assert.True(service.IsProxySet);
        Assert.True(service.IsEffective);
        foreach (var n in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" }) Assert.Equal("socks5h://127.0.0.1:54321", user.GetValue(n));
        Assert.Equal("existing.example,localhost,127.0.0.0/8,198.51.0.0/16,203.0.113.0/24", user.GetValue("NO_PROXY"));
        using var journal = _root.OpenSubKey("Journal")!;
        var blob = Assert.IsType<byte[]>(journal.GetValue(Assert.Single(journal.GetValueNames())));
        var plain = ProtectedData.Unprotect(blob, "RemoteFlow.UserProxyEnvironment.v1"u8.ToArray(), DataProtectionScope.CurrentUser);
        try { Assert.Contains("hTtP_pRoXy", Encoding.UTF8.GetString(plain)); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        machine.SetValue("ALL_PROXY", "changed-in-machine");
        service.Restore();
        Assert.False(service.IsProxySet);
        Assert.False(service.IsEffective);
        Assert.Equal(2, _notified);
        Assert.Equal(["hTtP_pRoXy", "https_proxy"], user.GetValueNames().Order().ToArray());
        Assert.Equal("%SystemRoot%\\synthetic-secret", user.GetValue("HTTP_PROXY", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
        Assert.Equal(RegistryValueKind.ExpandString, user.GetValueKind("HTTP_PROXY"));
        Assert.Equal(new byte[] { 0, 255, 2 }, user.GetValue("HTTPS_PROXY"));
        Assert.Equal("changed-in-machine", machine.GetValue("ALL_PROXY"));
        Assert.Empty(journal.GetValueNames());
    }

    [Fact]
    public void UserBypassShadowsMachineAndThirdPartyEditsSurviveRestore()
    {
        using var user = _root.CreateSubKey("User");
        using var machine = _root.CreateSubKey("Machine");
        user.SetValue("no_proxy", "from-user");
        machine.SetValue("NO_PROXY", "from-machine");
        machine.SetValue("HTTPS_PROXY", "machine-proxy");
        var service = Instance();
        Assert.True(service.HasExistingProxy);
        service.Apply(12345, "localhost");
        Assert.Equal("from-user,localhost", user.GetValue("NO_PROXY"));
        user.SetValue("no_proxy", "user-edit");
        user.SetValue("https_proxy", "other-endpoint");
        user.DeleteValue("HTTP_PROXY");
        Assert.False(service.IsEffective);
        service.Restore();
        Assert.Equal("user-edit", user.GetValue("NO_PROXY"));
        Assert.Equal("other-endpoint", user.GetValue("HTTPS_PROXY"));
        Assert.Null(user.GetValue("HTTP_PROXY"));
        Assert.Null(user.GetValue("ALL_PROXY"));
    }

    [Fact]
    public void MergedExpandableMachineRulesStayExpandableAndAreNotFrozenIntoUserScope()
    {
        using var machine = _root.CreateSubKey("Machine");
        machine.SetValue("no_proxy", "%BYPASS%", RegistryValueKind.ExpandString);
        var service = Instance();
        Assert.False(service.HasExistingProxy);
        service.Apply(3210, "inherited.example;localhost");
        using var user = _root.OpenSubKey("User")!;
        Assert.Equal(RegistryValueKind.ExpandString, user.GetValueKind("NO_PROXY"));
        Assert.Equal("%BYPASS%,localhost", user.GetValue("NO_PROXY", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
        service.Restore();
        Assert.Null(user.GetValue("NO_PROXY"));
        Assert.Equal("%BYPASS%", machine.GetValue("NO_PROXY", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
    }

    [Fact]
    public void ConcurrentApplyHasOneWinnerAndForeignLiveInstanceCannotRestore()
    {
        var candidates = new[] { Instance(), Instance() };
        Parallel.ForEach(candidates, c => { try { c.Apply(9999, ""); } catch (InvalidOperationException) { } });
        var owner = Assert.Single(candidates, x => x.IsProxySet);
        var other = Assert.Single(candidates, x => !x.IsProxySet);
        other.RecoverStale();
        other.Restore();
        Assert.Throws<InvalidOperationException>(() => other.Apply(8080, ""));
        Assert.True(owner.IsEffective);
        Assert.Equal(1, _notified);
        owner.Restore();
        other.Apply(8080, "");
        Assert.True(other.IsEffective);
        other.Restore();
    }

    [Fact]
    public void NativeStubsLoadOnlyFromSystem32()
    {
        var stubs = typeof(UserProxyEnvironment).Assembly.GetTypes()
            .Where(t => t.Namespace == typeof(UserProxyEnvironment).Namespace)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttribute<DllImportAttribute>() is not null).ToList();
        Assert.Contains(stubs, m => m.GetCustomAttribute<DllImportAttribute>()!.Value == "KtmW32.dll");
        Assert.All(stubs, m => Assert.Equal(DllImportSearchPath.System32, m.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>()?.Paths));
    }

    [Fact]
    public void ProcessIdentityRequiresPidAndCreationTime()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var started = process.StartTime.ToUniversalTime().Ticks;
        Assert.True(UserProxyEnvironment.IsAlive(process.Id, started));
        Assert.False(UserProxyEnvironment.IsAlive(process.Id, started - 1));
        Assert.False(UserProxyEnvironment.IsAlive(int.MaxValue, started));
    }

    [Fact]
    public void StartupOnlyRestoresConfirmedDeadOwnerAndOnlyUnchangedValues()
    {
        var recovery = Instance((pid, started) => { Assert.Equal(Environment.ProcessId, pid); Assert.True(started > 0); return false; });
        recovery.RecoverStale();
        Assert.Empty(_root.GetSubKeyNames());
        Assert.Equal(0, _notified);
        Instance().Apply(9999, "<local>");
        using var user = _root.OpenSubKey("User", writable: true)!;
        user.SetValue("HTTP_PROXY", "external");
        recovery.RecoverStale();
        recovery.RecoverStale();
        Assert.Equal(2, _notified);
        Assert.Equal(["HTTP_PROXY"], user.GetValueNames());
        Assert.Equal("external", user.GetValue("HTTP_PROXY"));
    }

    [Fact]
    public void FailureAfterThreeWritesRollsBackEverythingIncludingJournal()
    {
        using var user = _root.CreateSubKey("User");
        user.SetValue("no_proxy", new string('a', 32764));
        var service = Instance();
        Assert.Throws<InvalidOperationException>(() => service.Apply(1234, "localhost"));
        Assert.Equal(["no_proxy"], user.GetValueNames());
        Assert.Null(_root.OpenSubKey("Journal"));
        Assert.False(service.IsProxySet);
        Assert.Equal(0, _notified);
        service.Apply(1234, "");
        service.Restore();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOrReplacedJournalDisclaimsOwnershipWithoutTouchingEnvironment(bool replace)
    {
        var owner = Instance();
        owner.Apply(9222, "");
        using var journal = _root.OpenSubKey("Journal", writable: true)!;
        journal.DeleteValue(Assert.Single(journal.GetValueNames()));
        var other = Instance();
        if (replace) other.Apply(8222, "");
        Assert.Throws<InvalidOperationException>(owner.Restore);
        Assert.False(owner.IsProxySet);
        using var user = _root.OpenSubKey("User")!;
        Assert.Equal(replace ? "socks5h://127.0.0.1:8222" : "socks5h://127.0.0.1:9222", user.GetValue("ALL_PROXY"));
        if (replace) Assert.True(other.IsEffective);
    }

    [Fact]
    public void CorruptJournalIsNotSilentlyReplacedOrRestored()
    {
        Instance().Apply(9222, "");
        using var journal = _root.OpenSubKey("Journal", writable: true)!;
        var name = Assert.Single(journal.GetValueNames());
        journal.SetValue(name, "bad-data");
        var recovery = Instance((_, _) => false);
        Assert.Throws<InvalidDataException>(recovery.RecoverStale);
        Assert.Throws<InvalidDataException>(() => recovery.Apply(8222, ""));
        Assert.Equal("bad-data", journal.GetValue(name));
        using var user = _root.OpenSubKey("User")!;
        Assert.Equal("socks5h://127.0.0.1:9222", user.GetValue("HTTP_PROXY"));
        Assert.Equal(1, _notified);
    }

    [Theory]
    [InlineData(null, "<local>;*.example.org;host:80;127.1*;127.999.*;012.*;127.*.1;127.1;https://example.org", null)]
    [InlineData("*", "localhost", "*")]
    [InlineData("already", "*", "*")]
    [InlineData("archive, .example.org", "::1;203.0.113.0/24;ARCHIVE", "archive, .example.org,::1,203.0.113.0/24")]
    public void MergesOnlySupportedRules(string? original, string rules, string? expected) =>
        Assert.Equal(expected, CurlProxyBypass.Merge(original, rules));
}
