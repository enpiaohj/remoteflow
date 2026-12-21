using System.Globalization;
using System.Runtime.Versioning;
using RemoteFlow.Core.Acceleration;
using RemoteFlow.Infrastructure.Proxy;

namespace RemoteFlow.Infrastructure.Acceleration;

/// <summary>接管 Windows 系统代理（以及可选的当前用户命令行代理环境变量），统一指向本地混合代理端口。</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsAccelerationSystemProxy : IAccelerationSystemProxy
{
    private readonly ISystemProxyController _lan;
    private readonly ICommandLineProxySettings _environment;

    public WindowsAccelerationSystemProxy(WindowsProxyHelper lan, UserProxyEnvironment environment)
        : this((ISystemProxyController)lan, environment) { }

    internal WindowsAccelerationSystemProxy(ISystemProxyController lan, ICommandLineProxySettings environment)
    {
        _lan = lan;
        _environment = environment;
    }

    public bool IsProxySet => _lan.IsProxySet || _environment.IsProxySet;
    public bool IsEffective => _lan.IsEffective && (!_environment.IsProxySet || _environment.IsEffective);

    public string? DescribeExistingProxy()
    {
        var lan = _lan.DescribeExistingProxy();
        if (!_environment.HasExistingProxy) return lan;
        return lan is null ? "当前用户已有命令行代理" : $"{lan}，并且已有命令行代理";
    }

    public void Apply(int mixedPort, string bypassRules, bool syncCommandLineEnv = false)
    {
        if (mixedPort is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(mixedPort));
        if (IsProxySet) throw new InvalidOperationException("请先停止当前网络代理并恢复代理设置。");

        try
        {
            if (syncCommandLineEnv)
                _environment.Apply(mixedPort, bypassRules);

            var endpoint = "127.0.0.1:" + mixedPort.ToString(CultureInfo.InvariantCulture);
            _lan.SetProxy($"http={endpoint};https={endpoint}", bypassRules);
            if (!IsEffective)
                throw new InvalidOperationException(syncCommandLineEnv
                    ? "未能确认 Windows 系统代理与命令行代理均已生效。"
                    : "未能确认 Windows 系统代理已生效。");
        }
        catch (Exception startError)
        {
            try { Restore(); }
            catch (Exception restoreError)
            {
                throw new InvalidOperationException("系统代理启用失败，且原设置尚未完全恢复。请重试停止代理。",
                    new AggregateException(startError, restoreError));
            }
            throw;
        }
    }

    public void Restore()
    {
        Exception? lanError = null;
        try { if (_lan.IsProxySet) _lan.Restore(); }
        catch (Exception ex) { lanError = ex; }

        try { if (_environment.IsProxySet) _environment.Restore(); }
        catch (Exception envError)
        {
            if (lanError is not null)
                throw new InvalidOperationException("Windows 系统代理与命令行代理均未能恢复，请重试停止。",
                    new AggregateException(lanError, envError));
            throw;
        }

        if (lanError is not null) throw lanError;
    }
}
