namespace OpenUninstall.Host;

// 所有状态只在 WPF Dispatcher 线程读写。RPC 在第一次 await 前占位，直至应答结束。
internal sealed class HostLifetime
{
    public bool Writing { get; private set; }
    public bool Restarting { get; private set; }
    public bool Closing { get; private set; }
    public bool Failed { get; private set; }
    public bool Accepting => !Closing && !Failed && !Restarting;
    public bool Busy(bool engineBusy) => Writing || Restarting || engineBusy;

    public bool TryBeginWrite(bool engineBusy)
    {
        if (!Accepting || Busy(engineBusy)) return false;
        return Writing = true;
    }

    public void EndWrite() => Writing = false;

    public bool TryBeginRestart(bool engineBusy)
    {
        if (!Accepting || Busy(engineBusy)) return false;
        return Restarting = true;
    }

    public void EndRestart(bool launched)
    {
        Restarting = false;
        if (launched) Closing = true;
    }

    public bool TryClose(bool engineBusy)
    {
        if (Busy(engineBusy)) return false;
        return Closing = true;
    }

    public void Fail() => Failed = true;
}

internal static class InstanceLock
{
    public static string ReadyName(Guid nonce) => $@"Local\OpenUninstall.Ready.{nonce:N}";

    // 创建与持有是两件事。旧实例释放后，只要还有句柄存在，createdNew 仍然会为 false。
    public static bool Acquire(Mutex mutex, Guid? handoff = null, int timeoutMs = 30000)
    {
        if (handoff.HasValue)
        {
            using var ready = EventWaitHandle.OpenExisting(ReadyName(handoff.Value));
            ready.Set();
        }
        try
        {
            return mutex.WaitOne(handoff.HasValue ? timeoutMs : 0);
        }
        catch (AbandonedMutexException)
        {
            // WaitOne 已取得因上个实例意外退出而遗弃的锁。
            return true;
        }
    }
}
