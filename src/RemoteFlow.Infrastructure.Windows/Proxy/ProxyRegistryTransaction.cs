using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace RemoteFlow.Infrastructure.Proxy;

/// <summary>环境值与租约同一笔 Windows 注册表事务提交。关闭未提交的 KTM 句柄即回滚，崩溃亦然。</summary>
internal sealed partial class ProxyRegistryTransaction : IDisposable
{
    private readonly SafeFileHandle _transaction = CreateTransaction(0, 0, 0, 0, 0, 0, 0);

    internal ProxyRegistryTransaction()
    {
        if (_transaction.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    internal RegistryKey? Open(RegistryKey root, string path, bool create = false)
    {
        const int read = 0x20019, setValue = 2;
        SafeRegistryHandle handle;
        var error = create
            ? RegCreateKeyTransactedW(root.Handle, path, 0, 0, 0, read | setValue, 0, out handle, out _, _transaction, 0)
            : RegOpenKeyTransactedW(root.Handle, path, 0, read, out handle, _transaction, 0);
        if (error == 0) return RegistryKey.FromHandle(handle);
        handle.Dispose();
        if (!create && error is 2 or 3) return null;
        throw new Win32Exception(error);
    }

    internal void Commit()
    {
        if (!CommitTransaction(_transaction)) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    public void Dispose() => _transaction.Dispose();

    // 按原始字节保存，不让 RegistryKey.GetValue 展开变量、修整字符串终止符或转换非字符串类型。
    internal sealed record Value(string Name, uint Kind, string Bytes)
    {
        internal static Value String(string name, string text) =>
            new(name, (uint)RegistryValueKind.String, Convert.ToBase64String(Encoding.Unicode.GetBytes(text + '\0')));

        internal string? Text()
        {
            if (Kind is not (1 or 2)) return null;
            var raw = Encoding.Unicode.GetString(Convert.FromBase64String(Bytes));
            var end = raw.IndexOf('\0');
            return end < 0 ? raw : raw[..end];
        }
    }

    internal static unsafe Value? Read(RegistryKey? key, string name)
    {
        var actual = key?.GetValueNames().FirstOrDefault(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (actual is null) return null;
        uint size = 0;
        var error = RegQueryValueExW(key!.Handle, actual, 0, out _, null, ref size);
        if (error != 0) throw new Win32Exception(error);
        var bytes = new byte[Math.Max(size, 1)];
        fixed (byte* buffer = bytes)
        {
            error = RegQueryValueExW(key.Handle, actual, 0, out var type, buffer, ref size);
            if (error != 0) throw new Win32Exception(error);
            return new(actual, type, Convert.ToBase64String(bytes, 0, checked((int)size)));
        }
    }

    internal static unsafe void Write(RegistryKey key, string name, Value? value)
    {
        if (value is null) { key.DeleteValue(name); return; }
        var bytes = Convert.FromBase64String(value.Bytes);
        fixed (byte* buffer = bytes)
        {
            var error = RegSetValueExW(key.Handle, value.Name, 0, value.Kind, buffer, bytes.Length);
            if (error != 0) throw new Win32Exception(error);
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("KtmW32.dll", SetLastError = true)]
    private static partial SafeFileHandle CreateTransaction(nint attributes, nint id, uint options, uint isolation, uint flags, uint timeout, nint description);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("KtmW32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CommitTransaction(SafeFileHandle transaction);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegOpenKeyTransactedW(SafeRegistryHandle root, string path, int options, int access, out SafeRegistryHandle key, SafeFileHandle transaction, nint extra);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegCreateKeyTransactedW(SafeRegistryHandle root, string path, int reserved, nint keyClass, int options, int access, nint attributes, out SafeRegistryHandle key, out int disposition, SafeFileHandle transaction, nint extra);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int RegQueryValueExW(SafeRegistryHandle key, string name, nint reserved, out uint type, byte* data, ref uint size);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int RegSetValueExW(SafeRegistryHandle key, string name, int reserved, uint type, byte* data, int size);
}
