using CoreFoundation;
using Foundation;
using RemoteFlow.Presentation.Host;

namespace RemoteFlow.App.Mac.Host;

/// <summary>创建基于 <see cref="NSTimer"/> 的 <see cref="IUiTimer"/>（Tick 在主线程 RunLoop 上）。</summary>
public sealed class AppKitUiTimerFactory : IUiTimerFactory
{
    public IUiTimer Create(TimeSpan interval) => new AppKitUiTimer(interval);
}

internal sealed class AppKitUiTimer : IUiTimer
{
    private NSTimer? _timer;
    private TimeSpan _interval;

    public AppKitUiTimer(TimeSpan interval) => _interval = interval;

    public TimeSpan Interval
    {
        get => _interval;
        set
        {
            if (_interval == value) return;
            _interval = value;
            if (_timer is not null)
            {
                Start();
            }
        }
    }

    public event EventHandler? Tick;

    public void Start()
    {
        Stop();
        _timer = NSTimer.CreateRepeatingTimer(_interval, _ => Tick?.Invoke(this, EventArgs.Empty));
        NSRunLoop.Main.AddTimer(_timer, NSRunLoopMode.Common);
    }

    public void Stop()
    {
        _timer?.Invalidate();
        _timer = null;
    }

    public void Dispose() => Stop();
}
