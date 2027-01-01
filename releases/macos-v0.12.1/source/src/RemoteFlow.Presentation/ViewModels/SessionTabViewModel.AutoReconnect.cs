using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteFlow.Presentation.Host;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>标签上的自动重连倒计时：到点回调宿主，用户可以取消。</summary>
public sealed partial class SessionTabViewModel
{
    private IUiTimer? _reconnectTimer;
    private int _reconnectSecondsLeft;
    private Func<Task>? _reconnectNow;

    /// <summary>本标签是第几次自动重连建出来的；手动打开的为 0。</summary>
    public int AutoReconnectAttempt { get; set; }

    /// <summary>最近一次进入「已连接」的时刻（单调时钟毫秒）；未连上为 null。</summary>
    internal long? ConnectedAtTick { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAutoReconnectMessage))]
    private string _autoReconnectMessage = string.Empty;

    [ObservableProperty]
    private bool _isAutoReconnectPending;

    public bool HasAutoReconnectMessage => AutoReconnectMessage.Length > 0;

    /// <summary>
    /// 在后台建出、还没开始连接。会话视图加载后才发起连接，而内容区对未选中的标签用 Collapsed，
    /// 界面根本不会生成；这段时间需要让它参与布局（但不显示）。连接一开始就复位。
    /// </summary>
    [ObservableProperty]
    private bool _isStartingInBackground;

    internal void ScheduleAutoReconnect(
        IUiTimerFactory timers, int attempt, int maxAttempts, TimeSpan delay, Func<Task> reconnect)
    {
        StopReconnectTimer();
        _reconnectNow = reconnect;
        _reconnectSecondsLeft = (int)Math.Ceiling(delay.TotalSeconds);
        IsAutoReconnectPending = true;
        UpdateCountdown(attempt, maxAttempts);

        var timer = timers.Create(TimeSpan.FromSeconds(1));
        timer.Tick += async (_, _) =>
        {
            if (!ReferenceEquals(timer, _reconnectTimer) || --_reconnectSecondsLeft > 0)
            {
                if (ReferenceEquals(timer, _reconnectTimer))
                {
                    UpdateCountdown(attempt, maxAttempts);
                }

                return;
            }

            var action = _reconnectNow;
            StopReconnectTimer();
            AutoReconnectMessage = "正在重新连接…";
            if (action is not null)
            {
                await action();
            }
        };
        _reconnectTimer = timer;
        timer.Start();
    }

    private void UpdateCountdown(int attempt, int maxAttempts)
        => AutoReconnectMessage = $"{_reconnectSecondsLeft} 秒后自动重新连接（第 {attempt} 次，共 {maxAttempts} 次）";

    [RelayCommand]
    private void CancelAutoReconnect()
    {
        StopReconnectTimer();
        AutoReconnectMessage = "已取消自动重新连接。";
    }

    internal void StopReconnectTimer()
    {
        _reconnectTimer?.Stop();
        _reconnectTimer?.Dispose();
        _reconnectTimer = null;
        _reconnectNow = null;
        IsAutoReconnectPending = false;
    }
}
