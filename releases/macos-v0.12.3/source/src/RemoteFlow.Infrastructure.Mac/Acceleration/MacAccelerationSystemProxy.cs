using System.Diagnostics;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Acceleration;

namespace RemoteFlow.Infrastructure.Mac.Acceleration;

/// <summary>
/// macOS 系统代理接管：通过 <c>/usr/sbin/networksetup</c> 为活跃网络服务开启 / 恢复 HTTP/HTTPS/SOCKS 代理。
/// </summary>
public sealed class MacAccelerationSystemProxy(ILogger<MacAccelerationSystemProxy> logger) : IAccelerationSystemProxy
{
    private readonly object _sync = new();
    private readonly List<string> _modifiedServices = [];

    public bool IsProxySet
    {
        get { lock (_sync) return _modifiedServices.Count > 0; }
    }

    public bool IsEffective => IsProxySet;

    public string? DescribeExistingProxy() => null;

    public void Apply(int mixedPort, string bypassRules, bool syncCommandLineEnv = false)
    {
        Restore();
        var services = ListActiveNetworkServices();
        var bypassList = bypassRules
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(r => !r.Equals("<local>", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        var applied = new List<string>();
        foreach (var svc in services)
        {
            try
            {
                var r1 = RunNetworkSetup("-setwebproxy", svc, "127.0.0.1", mixedPort.ToString());
                var r2 = RunNetworkSetup("-setsecurewebproxy", svc, "127.0.0.1", mixedPort.ToString());
                var r3 = RunNetworkSetup("-setsocksfirewallproxy", svc, "127.0.0.1", mixedPort.ToString());
                if (r1.ExitCode != 0 || r2.ExitCode != 0 || r3.ExitCode != 0)
                {
                    logger.LogWarning("设置网络服务 {Service} 系统代理返回非零退出码（{C1}/{C2}/{C3}）",
                        svc, r1.ExitCode, r2.ExitCode, r3.ExitCode);
                    continue;
                }
                if (bypassList.Length > 0)
                {
                    var args = new List<string> { "-setproxybypassdomains", svc };
                    args.AddRange(bypassList);
                    RunNetworkSetup(args.ToArray());
                }
                applied.Add(svc);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "设置网络服务 {Service} 系统代理失败", svc);
            }
        }

        lock (_sync)
        {
            _modifiedServices.AddRange(applied);
        }
    }

    public void Restore()
    {
        List<string> snapshot;
        lock (_sync)
        {
            if (_modifiedServices.Count == 0) return;
            snapshot = [.. _modifiedServices];
            _modifiedServices.Clear();
        }

        foreach (var svc in snapshot)
        {
            try
            {
                RunNetworkSetup("-setwebproxystate", svc, "off");
                RunNetworkSetup("-setsecurewebproxystate", svc, "off");
                RunNetworkSetup("-setsocksfirewallproxystate", svc, "off");
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "恢复网络服务 {Service} 系统代理失败", svc);
            }
        }
    }

    private static List<string> ListActiveNetworkServices()
    {
        var (exit, output, _) = RunNetworkSetup("-listallnetworkservices");
        if (exit != 0 || string.IsNullOrWhiteSpace(output)) return [];
        return output
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !l.StartsWith("An asterisk", StringComparison.OrdinalIgnoreCase) && !l.StartsWith('*'))
            .ToList();
    }

    private static (int ExitCode, string Stdout, string Stderr) RunNetworkSetup(params string[] args)
    {
        var psi = new ProcessStartInfo("/usr/sbin/networksetup")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi);
        if (p is null) return (-1, string.Empty, string.Empty);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var outTask = p.StandardOutput.ReadToEndAsync(cts.Token);
        var errTask = p.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            p.WaitForExitAsync(cts.Token).GetAwaiter().GetResult();
            var stdout = outTask.GetAwaiter().GetResult();
            var stderr = errTask.GetAwaiter().GetResult();
            return (p.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            return (-1, string.Empty, "timeout");
        }
        finally
        {
            _ = outTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = errTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }
}
