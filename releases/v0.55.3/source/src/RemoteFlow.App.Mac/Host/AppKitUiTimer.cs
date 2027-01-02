using AppKit;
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
    private volatile bool _disposed;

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
        if (_disposed) return;
        if (!NSThread.IsMain)
        {
            NSApplication.SharedApplication.BeginInvokeOnMainThread(Start);
            return;
        }
        StopOnMain();
        if (_disposed) return;
        _timer = NSTimer.CreateRepeatingTimer(_interval, _ =>
        {
            if (!_disposed) Tick?.Invoke(this, EventArgs.Empty);
        });
        NSRunLoop.Main.AddTimer(_timer, NSRunLoopMode.Common);
    }

    public void Stop()
    {
        if (!NSThread.IsMain)
        {
            NSApplication.SharedApplication.BeginInvokeOnMainThread(StopOnMain);
            return;
        }
        StopOnMain();
    }

    private void StopOnMain()
    {
        _timer?.Invalidate();
        _timer = null;
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
