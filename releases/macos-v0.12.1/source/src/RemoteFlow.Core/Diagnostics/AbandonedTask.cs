namespace RemoteFlow.Core.Diagnostics;

/// <summary>
/// 处理「等不及就放弃」的后台任务。
/// <para>
/// 用 <c>WaitAsync</c> 加超时、或在取消后直接返回时，原任务仍在运行，之后往往因为资源被释放而出错。
/// 没有代码读取这个异常，终结器线程就会把它当作「未观察的任务异常」抛出，
/// 日志里留下与真实故障无关的错误。放弃任务时调用 <see cref="ObserveFault"/>，明确表示结果不再需要。
/// </para>
/// </summary>
public static class AbandonedTask
{
    /// <summary>接收该任务将来可能出现的异常并丢弃；任务正常结束时无任何作用。</summary>
    public static void ObserveFault(this Task task)
    {
        ArgumentNullException.ThrowIfNull(task);
        task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
