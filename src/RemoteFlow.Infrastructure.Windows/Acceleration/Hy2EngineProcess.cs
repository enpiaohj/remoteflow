using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using RemoteFlow.Infrastructure.Tunnels;

namespace RemoteFlow.Infrastructure.Acceleration;

/// <summary>固定映像、私有工作目录、最小环境和句柄白名单。引擎自第一条指令起就在 kill-on-close 作业内。</summary>
internal sealed partial class Hy2EngineProcess : IDisposable
{
    private readonly KillOnCloseJob _job;
    private readonly SafeProcessHandle _process;
    private readonly uint _pid;
    private string? _ownedWorkspace;
    private volatile bool _started;
    private readonly object _diagLock = new();
    private readonly Queue<string> _errorSummaries = new();

    private Hy2EngineProcess(KillOnCloseJob job, SafeProcessHandle process, uint pid)
        => (_job, _process, _pid) = (job, process, pid);

    public bool Exited => WaitForSingleObject(_process, 0) switch { 0 => true, 258 => false, _ => throw Error() };
    public bool Started => _started;

    public string? LastErrorSummary
    {
        get
        {
            lock (_diagLock)
                return _errorSummaries.Count == 0 ? null : string.Join("；", _errorSummaries.Distinct(StringComparer.Ordinal));
        }
    }

    internal static Hy2EngineProcess Start(string json)
    {
        var workspace = Hy2EngineInstallation.MaterializeForUser();
        KillOnCloseJob? job = null;
        Hy2EngineProcess? child = null;
        AnonymousPipeServerStream? input = null, output = null;
        try
        {
            job = KillOnCloseJob.Create();
            input = new(PipeDirection.Out, HandleInheritability.Inheritable);
            output = new(PipeDirection.In, HandleInheritability.Inheritable);
            child = Spawn(
                Path.Combine(workspace, Hy2EngineInstallation.ImageName),
                "run -c stdin",
                workspace,
                job,
                input.ClientSafePipeHandle,
                output.ClientSafePipeHandle);
            child._ownedWorkspace = workspace;
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
            var writer = input;
            var reader = output;
            _ = Task.Run(() => SendConfig(writer, json));
            _ = Task.Run(() => child.Drain(reader));
            return child;
        }
        catch (Exception startError)
        {
            try
            {
                job?.Dispose();
                input?.Dispose();
                output?.Dispose();
                if (child != null) child.Dispose();
                else if (!Hy2EngineInstallation.IsCachedUserWorkspace(workspace))
                    Hy2EngineInstallation.CleanupUserWorkspace(workspace);
            }
            catch (Exception cleanupError)
            {
                throw new AggregateException("加速引擎启动失败，且未能清理工作目录。", startError, cleanupError);
            }
            throw;
        }
    }

    private static void SendConfig(AnonymousPipeServerStream writer, string json)
    {
        using (writer)
        {
            try { writer.Write(Encoding.UTF8.GetBytes(json)); }
            catch (IOException) { /* 子进程提前退出或作业被关闭，控制器会报告启动失败。 */ }
        }
    }

    private void Drain(AnonymousPipeServerStream reader)
    {
        using (reader)
        {
            ReadOnlySpan<byte> marker = "remoteflow-hy2 started"u8;
            byte[] buffer = new byte[4096];
            var lineBuilder = new StringBuilder(256);
            int n, matched = 0;
            try
            {
                while ((n = reader.Read(buffer)) > 0)
                {
                    for (int i = 0; i < n; i++)
                    {
                        byte b = buffer[i];
                        if (!_started)
                        {
                            matched = b == marker[matched] ? matched + 1 : b == marker[0] ? 1 : 0;
                            if (matched == marker.Length) _started = true;
                        }
                        if (b == (byte)'\n')
                        {
                            CaptureSanitizedError(lineBuilder.ToString());
                            lineBuilder.Clear();
                        }
                        else if (b != (byte)'\r' && lineBuilder.Length < 512)
                        {
                            lineBuilder.Append((char)b);
                        }
                    }
                }
                if (lineBuilder.Length > 0) CaptureSanitizedError(lineBuilder.ToString());
            }
            catch (IOException) { /* EOF／作业结束。 */ }
        }
    }

    internal void CaptureSanitizedError(string line)
    {
        var summary = ClassifyEngineError(line);
        if (summary is null) return;
        lock (_diagLock)
        {
            if (_errorSummaries.Count >= 6) _errorSummaries.Dequeue();
            _errorSummaries.Enqueue(summary);
        }
    }

    // 仅映射为固定中文故障类别，绝不保留原始 URL、IP、域名、证书正文或密码。
    internal static string? ClassifyEngineError(string line)
    {
        if (!line.Contains("ERROR", StringComparison.OrdinalIgnoreCase) &&
            !line.Contains("FATAL", StringComparison.OrdinalIgnoreCase))
            return null;

        if (line.Contains("address already in use", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Only one usage of each socket address", StringComparison.OrdinalIgnoreCase))
            return "本地监听端口已被占用";
        if (line.Contains("no recent network activity", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("handshake timeout", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("context deadline exceeded", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("i/o timeout", StringComparison.OrdinalIgnoreCase))
            return "QUIC 握手超时（请检查远程 UDP 端口、网络安全组或防火墙）";
        if (line.Contains("certificate", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("x509", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("tls", StringComparison.OrdinalIgnoreCase))
            return "TLS 证书校验失败（请重新部署以同步指纹）";
        if (line.Contains("authentication", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("bad password", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("status 404", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))
            return "Hysteria2 认证失败（请重新部署以同步密钥）";
        if (line.Contains("decode", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("invalid config", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("parse", StringComparison.OrdinalIgnoreCase))
            return "引擎配置格式无效";
        if (line.Contains("connection refused", StringComparison.OrdinalIgnoreCase))
            return "远程服务器拒绝连接（服务未运行或端口错误）";
        return null;
    }

    internal static unsafe Hy2EngineProcess Spawn(
        string image,
        string arguments,
        string workspace,
        KillOnCloseJob job,
        SafePipeHandle read,
        SafePipeHandle write)
    {
        const uint extendedStartupInfo = 0x80000, unicodeEnvironment = 0x400, newProcessGroup = 0x200;
        nuint size = 0;
        InitializeProcThreadAttributeList(0, 2, 0, ref size);
        if (size == 0) throw Error();
        var attrs = Marshal.AllocHGlobal(checked((nint)size));
        try
        {
            if (!InitializeProcThreadAttributeList(attrs, 2, 0, ref size)) throw Error();
            try
            {
                nint jobHandle = job.Handle.DangerousGetHandle();
                nint* handles = stackalloc nint[2] { read.DangerousGetHandle(), write.DangerousGetHandle() };
                if (!UpdateProcThreadAttribute(attrs, 0, 0x2000D, (nint)(&jobHandle), (nuint)sizeof(nint), 0, 0) ||
                    !UpdateProcThreadAttribute(attrs, 0, 0x20002, (nint)handles, (nuint)(2 * sizeof(nint)), 0, 0)) throw Error();
                var startup = new StartupInfoEx
                {
                    Size = (uint)sizeof(StartupInfoEx),
                    Attributes = attrs,
                    Flags = 0x101, // USESTDHANDLES | USESHOWWINDOW (SW_HIDE)
                    StdInput = handles[0],
                    StdOutput = handles[1],
                    StdError = handles[1],
                };
                var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
                var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                var environment = $"PATH={system}\0SystemRoot={windows}\0TEMP={workspace}\0TMP={workspace}\0WINDIR={windows}\0\0";
                var command = ($"\"{image}\" {arguments}\0").ToCharArray();
                fixed (char* env = environment, cmd = command)
                {
                    if (!CreateProcess(image, cmd, 0, 0, true, extendedStartupInfo | unicodeEnvironment | newProcessGroup,
                        env, workspace, ref startup, out var child)) throw Error();
                    using var thread = new SafeFileHandle(child.Thread, true);
                    return new Hy2EngineProcess(job, new SafeProcessHandle(child.Process, true), child.ProcessId);
                }
            }
            finally { DeleteProcThreadAttributeList(attrs); }
        }
        finally
        {
            Marshal.FreeHGlobal(attrs);
            GC.KeepAlive(job); GC.KeepAlive(read); GC.KeepAlive(write);
        }
    }

    public async Task StopAsync()
    {
        if (!Exited && SignalGroup()) await WaitExitAsync(TimeSpan.FromMilliseconds(400)).ConfigureAwait(false);
        _job.Dispose();
        if (!await WaitExitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
            throw new TimeoutException("无法确认本次加速引擎已退出。");
    }

    private bool SignalGroup()
    {
        if (GenerateConsoleCtrlEvent(1, _pid)) return true;
        if (Exited || !AttachConsole(_pid)) return false;
        try { return GenerateConsoleCtrlEvent(1, _pid); }
        finally { FreeConsole(); }
    }

    private async Task<bool> WaitExitAsync(TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (!Exited && clock.Elapsed < timeout) await Task.Delay(30).ConfigureAwait(false);
        return Exited;
    }

    public void Dispose()
    {
        _job.Dispose();
        if (_ownedWorkspace is { } workspace)
        {
            var wait = WaitForSingleObject(_process, 4000);
            if (wait == 258) throw new TimeoutException("无法确认本次加速引擎已退出，保留运行目录。");
            if (wait != 0) throw Error();
            if (!Hy2EngineInstallation.IsCachedUserWorkspace(workspace))
                Hy2EngineInstallation.CleanupUserWorkspace(workspace);
            _ownedWorkspace = null;
        }
        _process.Dispose();
    }

    private static Win32Exception Error() => new(Marshal.GetLastPInvokeError());

    [StructLayout(LayoutKind.Sequential)] private struct StartupInfoEx
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, Reserved2Size;
        public nint Reserved2, StdInput, StdOutput, StdError, Attributes;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInformation { public nint Process, Thread; public uint ProcessId, ThreadId; }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static unsafe partial bool CreateProcess(string image, char* command, nint processAttrs, nint threadAttrs,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, char* environment, string directory, ref StartupInfoEx start, out ProcessInformation child);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool UpdateProcThreadAttribute(nint list, uint flags, nuint key, nint value, nuint size, nint previous, nint returned);
    [LibraryImport("kernel32.dll")] private static partial void DeleteProcThreadAttributeList(nint list);
    [LibraryImport("kernel32.dll", SetLastError = true)] private static partial uint WaitForSingleObject(SafeProcessHandle process, uint timeout);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GenerateConsoleCtrlEvent(uint control, uint group);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AttachConsole(uint pid);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool FreeConsole();
}
