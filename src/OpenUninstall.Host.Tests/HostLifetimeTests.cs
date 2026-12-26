using Xunit;

namespace OpenUninstall.Host.Tests;

public class HostLifetimeTests
{
    [Fact]
    public void WriteCoversBothSidesOfEngineAwaitAndBlocksExitEvenAfterFatalError()
    {
        var state = new HostLifetime();
        Assert.True(state.TryBeginWrite(false));
        Assert.False(state.TryBeginWrite(false));
        Assert.False(state.TryClose(false));
        Assert.False(state.TryBeginRestart(false));
        state.Fail();
        Assert.False(state.Accepting);
        Assert.False(state.TryClose(false));
        state.EndWrite();
        Assert.True(state.TryClose(false));
        Assert.False(state.TryBeginWrite(false));
    }

    [Fact]
    public void CancellationReopensGateAndSuccessfulRestartClosesItPermanently()
    {
        var state = new HostLifetime();
        Assert.False(state.TryClose(true));
        Assert.False(state.TryBeginRestart(true));
        Assert.False(state.TryBeginWrite(true));
        Assert.True(state.TryBeginRestart(false));
        Assert.False(state.TryBeginRestart(false));
        Assert.False(state.TryBeginWrite(false));
        Assert.False(state.TryClose(false));
        state.EndRestart(false);
        Assert.True(state.Accepting);
        Assert.True(state.TryBeginWrite(false));
        state.EndWrite();
        Assert.True(state.TryBeginRestart(false));
        state.EndRestart(true);
        Assert.True(state.Closing);
        Assert.False(state.TryBeginWrite(false));
        Assert.False(state.TryBeginRestart(false));
        Assert.True(state.TryClose(false));
    }

    [Fact]
    public void OrdinaryClosePreventsNewWork()
    {
        var state = new HostLifetime();
        Assert.True(state.TryClose(false));
        Assert.False(state.TryBeginWrite(false));
        Assert.False(state.TryBeginRestart(false));
    }

    [Fact]
    public void NewInstanceAcquiresPreviouslyCreatedButReleasedMutex()
    {
        var name = @"Local\OU.Test." + Guid.NewGuid().ToString("N");
        using var previous = new Mutex(false, name);
        using var next = new Mutex(false, name, out var createdNew);
        Assert.False(createdNew);
        Assert.True(InstanceLock.Acquire(next));
        next.ReleaseMutex();
    }

    [Fact]
    public void AbandonedMutexReturnsOwnership()
    {
        using var mutex = new Mutex(false);
        var worker = new Thread(() => mutex.WaitOne()) { IsBackground = true };
        worker.Start();
        Assert.True(worker.Join(5000));
        Assert.True(InstanceLock.Acquire(mutex));
        mutex.ReleaseMutex();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestartSignalsReadinessThenWaitsForOldInstanceOrTimesOut(bool release)
    {
        var nonce = Guid.NewGuid();
        var mutexName = @"Local\OU.Test." + nonce.ToString("N");
        using var parent = new Mutex(true, mutexName);
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, InstanceLock.ReadyName(nonce));
        var acquired = false;
        var duplicate = false;
        Exception? error = null;
        var worker = new Thread(() =>
        {
            try
            {
                using var child = new Mutex(false, mutexName);
                duplicate = InstanceLock.Acquire(child);
                if (duplicate) child.ReleaseMutex();
                acquired = InstanceLock.Acquire(child, nonce, release ? 5000 : 100);
                if (acquired) child.ReleaseMutex();
            }
            catch (Exception ex) { error = ex; }
        }) { IsBackground = true };
        worker.Start();
        try
        {
            Assert.True(ready.WaitOne(5000));
            if (!release) Assert.True(worker.Join(5000));
        }
        finally { parent.ReleaseMutex(); }
        Assert.True(worker.Join(5000));
        Assert.Null(error);
        Assert.False(duplicate);
        Assert.Equal(release, acquired);
    }

    [Fact]
    public void OrphanHandoffCannotStartInteractiveSession()
    {
        using var mutex = new Mutex(false);
        Assert.Throws<WaitHandleCannotBeOpenedException>(() => InstanceLock.Acquire(mutex, Guid.NewGuid(), 100));
    }
}
