using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using static RemoteFlow.Infrastructure.Proxy.ProxyRegistryTransaction;

namespace RemoteFlow.Infrastructure.Proxy;

/// <summary>当前用户新进程使用的命令行代理。与 WinINet 分开保存原值，并独立判断所有权。</summary>
public interface ICommandLineProxySettings
{
    bool HasExistingProxy { get; }
    bool IsProxySet { get; }
    bool IsEffective { get; }
    void Apply(int port, string noProxyRules);
    void Restore();
}

/// <summary>当前用户持久环境的独占租约。只影响重新加载环境后启动的程序，不修改当前进程或机器环境。</summary>
public sealed partial class UserProxyEnvironment : ICommandLineProxySettings
{
    private static readonly string[] Names = ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY"];
    private const string Journal = "CommandLineProxyLease.v1";
    private static readonly byte[] Entropy = "RemoteFlow.UserProxyEnvironment.v1"u8.ToArray();
    private sealed record Entry(string Name, Value? Original, Value? Applied);
    private sealed record Lease(Guid Id, int Pid, long StartedUtc, Entry[] Entries);
    private readonly Guid _id = Guid.NewGuid();
    private readonly RegistryKey _user, _machine;
    private readonly string _envPath, _machinePath, _leasePath, _mutexName;
    private readonly Func<int, long, bool> _alive;
    private readonly Action _notify;
    private readonly Func<string, string> _expand;
    private volatile bool _owned; // 不在活动会话期间把原代理凭据保存在托管对象中。

    public UserProxyEnvironment() : this(Registry.CurrentUser, "Environment", Registry.LocalMachine,
        @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment", @"Software\RemoteFlow\Proxy",
        UserMutexName(), IsAlive, ProxyEnvironmentNotification.Broadcast, ExpandForCurrentUser) { }

    internal UserProxyEnvironment(RegistryKey user, string envPath, RegistryKey machine, string machinePath,
        string leasePath, string mutexName, Func<int, long, bool> alive, Action notify, Func<string, string> expand)
    {
        (_user, _envPath, _machine, _machinePath, _leasePath, _mutexName, _alive, _notify, _expand) =
            (user, envPath, machine, machinePath, leasePath, mutexName, alive, notify, expand);
    }

    public bool IsProxySet => _owned;
    public bool IsEffective => _owned && Locked(() =>
    {
        using var tx = new ProxyRegistryTransaction();
        using var journal = tx.Open(_user, _leasePath);
        if (Load(journal) is not { } lease || lease.Id != _id) return false;
        using var env = tx.Open(_user, _envPath);
        return lease.Entries.All(e => Read(env, e.Name) == e.Applied);
    });

    public bool HasExistingProxy => Locked(() =>
    {
        using var tx = new ProxyRegistryTransaction();
        using var user = tx.Open(_user, _envPath);
        using var machine = tx.Open(_machine, _machinePath);
        return Names[..3].Any(n => !string.IsNullOrWhiteSpace(Expanded(Source(Read(user, n), machine, n))));
    });

    public void Apply(int port, string noProxyRules)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        ArgumentNullException.ThrowIfNull(noProxyRules);
        if (noProxyRules.Contains('\0')) throw new ArgumentException("代理绕过规则含有无效字符。", nameof(noProxyRules));
        var changed = Locked(() =>
        {
            using var tx = new ProxyRegistryTransaction();
            using var journal = tx.Open(_user, _leasePath, create: true)!;
            if (_owned || Load(journal) is not null)
                throw new InvalidOperationException("命令行代理已有租约；请先停止代理或恢复已退出实例的设置。");
            using var user = tx.Open(_user, _envPath, create: true)!;
            using var machine = tx.Open(_machine, _machinePath);
            var endpoint = "socks5h://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
            var entries = new List<Entry>();
            foreach (var name in Names)
            {
                var original = Read(user, name);
                Value? applied;
                if (name == "NO_PROXY")
                {
                    var source = Source(original, machine, name);
                    var inherited = source?.Text();
                    var expanded = Expanded(source);
                    var merged = CurlProxyBypass.Merge(inherited, noProxyRules, expanded);
                    var expandedLength = merged == "*" ? 1 : (merged?.Length ?? 0) - (inherited?.Length ?? 0) + (expanded?.Length ?? 0);
                    if (merged?.Length >= 32767 || expandedLength >= 32767)
                        throw new InvalidOperationException("合并后的 NO_PROXY 超过 Windows 环境变量长度限制。");
                    applied = merged == inherited ? original : Value.String(original?.Name ?? name, merged!) with { Kind = source?.Kind ?? 1 };
                }
                else applied = Value.String(original?.Name ?? name, endpoint);
                entries.Add(new(name, original, applied));
                if (original != applied) Write(user, name, applied);
            }
            using var process = Process.GetCurrentProcess();
            var lease = new Lease(_id, process.Id, process.StartTime.ToUniversalTime().Ticks, [.. entries]);
            var plain = JsonSerializer.SerializeToUtf8Bytes(lease);
            try { journal.SetValue(Journal, ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser), RegistryValueKind.Binary); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            tx.Commit();
            _owned = true;
            return entries.Any(e => e.Original != e.Applied);
        });
        if (changed) _notify();
    }

    public void Restore() => Release(staleOnly: false);
    public void RecoverStale() => Release(staleOnly: true);

    private void Release(bool staleOnly)
    {
        if (!staleOnly && !_owned) return;
        var changed = Locked(() =>
        {
            using var tx = new ProxyRegistryTransaction();
            using var readJournal = tx.Open(_user, _leasePath);
            var lease = Load(readJournal);
            if (!staleOnly && _owned && lease?.Id != _id)
            {
                _owned = false;
                throw new InvalidOperationException("命令行代理租约已丢失或被替换；未覆盖环境变量，请检查 Windows 用户环境设置。");
            }
            if (lease is null || (staleOnly ? _alive(lease.Pid, lease.StartedUtc) : lease.Id != _id)) return false;
            using var readEnv = tx.Open(_user, _envPath);
            var owned = lease.Entries.Where(e => e.Original != e.Applied && Read(readEnv, e.Name) == e.Applied).ToArray();
            if (owned.Length > 0)
            {
                using var env = tx.Open(_user, _envPath, create: true)!;
                foreach (var entry in owned) Write(env, entry.Name, entry.Original);
            }
            using var journal = tx.Open(_user, _leasePath, create: true)!;
            journal.DeleteValue(Journal);
            tx.Commit();
            if (lease.Id == _id) _owned = false;
            return owned.Length > 0;
        });
        if (changed) _notify();
    }

    private static Value? Source(Value? user, RegistryKey? machine, string name)
    {
        if (user?.Kind is 1 or 2) return user;
        var value = Read(machine, name);
        return value?.Kind is 1 or 2 ? value : null;
    }

    private string? Expanded(Value? value)
    {
        var text = value?.Text();
        if (value?.Kind != 2 || text is null || !text.Contains('%')) return text;
        // 当前进程环境可能是旧的，甚至含仅本进程可见的变量。按登录用户的持久环境展开。
        return _expand(text);
    }

    private static unsafe string ExpandForCurrentUser(string text)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var chars = new char[32767];
        fixed (char* buffer = chars)
        {
            if (!ExpandEnvironmentStringsForUserW(identity.AccessToken, text, buffer, chars.Length))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return new string(buffer);
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("userenv.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool ExpandEnvironmentStringsForUserW(SafeAccessTokenHandle token, string source, char* dest, int size);

    private static Lease? Load(RegistryKey? key)
    {
        var stored = key?.GetValue(Journal, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (stored is null && key?.GetValueNames().Contains(Journal, StringComparer.OrdinalIgnoreCase) != true) return null;
        if (stored is not byte[] cipher) throw BadJournal();
        var plain = ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
        try
        {
            var lease = JsonSerializer.Deserialize<Lease>(plain);
            if (lease is null || lease.Id == Guid.Empty || lease.Pid <= 0 || lease.StartedUtc <= 0 ||
                lease.Entries is not { Length: 4 } || !lease.Entries.Select(e => e?.Name).SequenceEqual(Names) ||
                lease.Entries.Any(e => !Valid(e.Original, e.Name) || !Valid(e.Applied, e.Name))) throw BadJournal();
            return lease;
        }
        catch (JsonException) { throw BadJournal(); }
        finally { CryptographicOperations.ZeroMemory(plain); }

        static bool Valid(Value? v, string name) => v is null || (v.Bytes is not null && string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
        static InvalidDataException BadJournal() => new("无法识别命令行代理租约；未更改环境变量。");
    }

    private T Locked<T>(Func<T> action)
    {
        using var gate = new Mutex(false, _mutexName);
        try { if (!gate.WaitOne(TimeSpan.FromSeconds(5))) throw new TimeoutException("命令行代理设置正忙。"); }
        catch (AbandonedMutexException) { /* 已取得锁；未提交的注册表事务由系统回滚。 */ }
        try { return action(); }
        finally { gate.ReleaseMutex(); }
    }

    private static string UserMutexName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return @"Global\RemoteFlow.CommandLineProxy." + identity.User!.Value;
    }

    internal static bool IsAlive(int pid, long startedUtc)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == startedUtc;
        }
        catch (ArgumentException) { return false; } // PID 已退出
        catch (InvalidOperationException) { return false; } // 查询期间退出
        catch (Win32Exception) { return true; } // 无权确认时绝不推定租约陈旧
    }
}
