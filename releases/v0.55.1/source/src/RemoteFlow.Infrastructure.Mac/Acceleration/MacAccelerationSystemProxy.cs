using System.Diagnostics;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Acceleration;

namespace RemoteFlow.Infrastructure.Mac.Acceleration;

/// <summary>
/// macOS 系统代理接管：通过 <c>/usr/sbin/networksetup</c> 为活跃网络服务开启 / 恢复 HTTP/HTTPS/SOCKS 代理。
/// </summary>
public sealed class MacAccelerationSystemProxy(ILogger<MacAccelerationSystemProxy> logger) : IAccelerationSystemProxy
{
    private readonly List<string> _modifiedServices = [];

    public bool IsProxySet => _modifiedServices.Count > 0;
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

        foreach (var svc in services)
        {
            try
            {
                RunNetworkSetup("-setwebproxy", svc, "127.0.0.1", mixedPort.ToString());
                RunNetworkSetup("-setsecurewebproxy", svc, "127.0.0.1", mixedPort.ToString());
                RunNetworkSetup("-setsocksfirewallproxy", svc, "127.0.0.1", mixedPort.ToString());
                if (bypassList.Length > 0)
                {
                    var args = new List<string> { "-setproxybypassdomains", svc };
                    args.AddRange(bypassList);
                    RunNetworkSetup(args.ToArray());
                }
                _modifiedServices.Add(svc);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "设置网络服务 {Service} 系统代理失败", svc);
            }
        }
    }

    public void Restore()
    {
        foreach (var svc in _modifiedServices)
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
        _modifiedServices.Clear();
    }

    private static List<string> ListActiveNetworkServices()
    {
        var output = RunNetworkSetup("-listallnetworkservices");
        return output
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !l.StartsWith("An asterisk", StringComparison.OrdinalIgnoreCase) && !l.StartsWith('*'))
            .ToList();
    }

    private static string RunNetworkSetup(params string[] args)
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
        if (p is null) return string.Empty;
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit(3000);
        return text;
    }
}
