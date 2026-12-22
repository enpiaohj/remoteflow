namespace RemoteFlow.Core.Acceleration;

/// <summary>进程内轻量化代理节点变更广播（用于云同步拉取代理节点后立即刷新界面图标与节点列表）。</summary>
public sealed class ProxyNodeChangeBus
{
    public event EventHandler? NodesChanged;
    public void NotifyChanged() => NodesChanged?.Invoke(this, EventArgs.Empty);
}
