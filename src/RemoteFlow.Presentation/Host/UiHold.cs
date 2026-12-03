namespace RemoteFlow.Presentation.Host;

/// <summary>
/// 界面上有右键 / 快捷菜单开着时为“占用”：后台刷新应暂缓重建列表。
/// 重建会销毁菜单所依附的那一行，菜单随即飘到别处，里面的操作也拿不到对应的对象。
/// 由各端界面层在菜单打开、关闭时调用。
/// </summary>
public static class UiHold
{
    private static int _count;

    public static bool IsActive => Volatile.Read(ref _count) > 0;

    public static void Enter() => Interlocked.Increment(ref _count);

    public static void Exit()
    {
        if (Interlocked.Decrement(ref _count) < 0)
        {
            Interlocked.Exchange(ref _count, 0);
        }
    }
}
