using System.Collections.Specialized;
using System.ComponentModel;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>汇总各会话标签的终端提醒，供折叠的会话选择器显示标记、供宿主发通知。</summary>
public sealed partial class MainViewModel
{
    private readonly HashSet<SessionTabViewModel> _attentionWatched = [];

    /// <summary>某个会话出现了新的未查看提醒。</summary>
    public event EventHandler<SessionTabViewModel>? SessionAttentionRaised;

    /// <summary>是否有任何会话带着未查看的提醒。</summary>
    public bool HasAttentionSession => Tabs.OfType<SessionTabViewModel>().Any(t => t.HasAttention);

    // 标签换位也会触发集合变化，因此按当前集合整体对账，不按增删明细处理。
    private void WatchSessionAttention(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var current = Tabs.OfType<SessionTabViewModel>().ToHashSet();
        foreach (var gone in _attentionWatched.Where(t => !current.Contains(t)).ToList())
        {
            gone.PropertyChanged -= OnSessionAttentionChanged;
            _attentionWatched.Remove(gone);
        }

        foreach (var tab in current.Where(_attentionWatched.Add))
        {
            tab.PropertyChanged += OnSessionAttentionChanged;
        }

        OnPropertyChanged(nameof(HasAttentionSession));
    }

    private void OnSessionAttentionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SessionTabViewModel.HasAttention) || sender is not SessionTabViewModel tab)
        {
            return;
        }

        OnPropertyChanged(nameof(HasAttentionSession));
        if (tab.HasAttention)
        {
            SessionAttentionRaised?.Invoke(this, tab);
        }
    }
}
