using RemoteFlow.Core.Tunnels;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.Presentation.Services;

/// <summary>反向隧道编辑对话框。只有支持反向隧道的平台提供。</summary>
public interface ITunnelDialogService
{
    /// <summary>返回编辑结果；用户取消返回 null。</summary>
    Task<TunnelDefinition?> EditTunnelAsync(TunnelEditorViewModel editor);
}
