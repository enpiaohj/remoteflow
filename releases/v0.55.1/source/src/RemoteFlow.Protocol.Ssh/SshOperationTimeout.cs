using System.Runtime.CompilerServices;
using Renci.SshNet;

namespace RemoteFlow.Protocol.Ssh;

/// <summary>
/// 临时放宽某个 <see cref="ConnectionInfo"/> 的超时。终端会话与它打开的文件传输共用同一个
/// ConnectionInfo：写入堵塞、等待用户输入验证码都要放宽超时，各自「改完再改回基准值」会互相覆盖
/// （例如打开文件传输结束时把正在堵塞的写入重新限时）。这里记录全部在用的放宽请求，
/// 生效值取其中最宽的一个，全部结束后才恢复原值。
/// </summary>
internal static class SshOperationTimeout
{
    private sealed class State
    {
        public TimeSpan Original;
        public readonly List<TimeSpan> Active = [];
    }

    private static readonly ConditionalWeakTable<ConnectionInfo, State> States = new();

    /// <summary>放宽到 <paramref name="timeout"/>（可为无限），释放返回值时撤销本次请求。</summary>
    public static IDisposable Extend(ConnectionInfo info, TimeSpan timeout)
    {
        var state = States.GetOrCreateValue(info);
        lock (state)
        {
            if (state.Active.Count == 0)
            {
                state.Original = info.Timeout;
            }

            state.Active.Add(timeout);
            Apply(info, state);
        }

        return new Lease(info, state, timeout);
    }

    private static void Apply(ConnectionInfo info, State state)
    {
        var widest = state.Original;
        foreach (var requested in state.Active)
        {
            if (requested == Timeout.InfiniteTimeSpan || (widest != Timeout.InfiniteTimeSpan && requested > widest))
            {
                widest = requested;
            }
        }

        info.Timeout = widest;
    }

    private sealed class Lease(ConnectionInfo info, State state, TimeSpan timeout) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            lock (state)
            {
                if (_released)
                {
                    return;
                }

                _released = true;
                state.Active.Remove(timeout);
                Apply(info, state);
            }
        }
    }
}
