using CommunityToolkit.Mvvm.ComponentModel;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>终端提醒：不在用户眼前的会话发出响铃或终端通知（任务完成、等待确认等）。</summary>
public sealed partial class SessionTabViewModel
{
    /// <summary>有尚未查看的提醒。切到该会话且应用在前台时清除。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AttentionToolTip), nameof(AttentionHelpText))]
    private bool _hasAttention;

    /// <summary>远端附带的提醒文字（已清洗）；只有响铃时为空。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AttentionToolTip), nameof(AttentionHelpText))]
    private string _attentionText = string.Empty;

    public string AttentionToolTip => AttentionText.Length > 0 ? $"需要查看：{AttentionText}" : "需要查看";

    /// <summary>供辅助技术读取的标签状态；没有提醒时为空。标签上的圆点图形不进入辅助功能树。</summary>
    public string AttentionHelpText => HasAttention ? AttentionToolTip : string.Empty;

    /// <summary>登记一条提醒。已有未查看的提醒时只更新文字，不重复通知。</summary>
    public void RequestAttention(string text)
    {
        if (text.Length > 0)
        {
            AttentionText = text;
        }

        HasAttention = true;
    }

    public void ClearAttention()
    {
        HasAttention = false;
        AttentionText = string.Empty;
    }
}
