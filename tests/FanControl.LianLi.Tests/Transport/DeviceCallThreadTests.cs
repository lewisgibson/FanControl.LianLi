using System;
using System.Threading;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Transport;

/// <summary>The threads device calls run on: reused while calls return in time, never once one is given up on.</summary>
public sealed class DeviceCallThreadTests {
    private static readonly Action<Exception> NoLateFailure =
        failure => throw new InvalidOperationException("Unexpected late failure: " + failure.Message);

    // The thread itself, not its managed id: an id is reused once its thread has ended, so a new
    // thread can carry the id of one given up on.
    private static Thread RunOn(DeviceCallThreadPool pool) {
        Thread? thread = null;
        Assert.True(BoundedDeviceCall.TryRun(
            _ => thread = Thread.CurrentThread, TestWait.EventuallyMilliseconds, () => { }, NoLateFailure, () => { }, new FakeThreadCanceller(), pool));
        Assert.NotNull(thread);
        return thread;
    }

    [Fact]
    public void ACallThatReturnsInTime_LeavesItsThreadForTheNextCall() {
        var pool = new DeviceCallThreadPool(DeviceCallThreadPool.DefaultMaximumIdle);

        Thread first = RunOn(pool);
        Assert.Equal(1, pool.IdleCount);
        Thread second = RunOn(pool);

        Assert.Same(first, second);
        Assert.NotSame(Thread.CurrentThread, first);
        Assert.Equal(1, pool.IdleCount);
    }

    [Fact]
    public void ACallGivenUpOn_IsNeverFollowedByAnotherOnItsThread() {
        AbandonedCallScenario.Run(() => {
            var pool = new DeviceCallThreadPool(DeviceCallThreadPool.DefaultMaximumIdle);
            using var release = new ManualResetEventSlim(false);
            using var returned = new ManualResetEventSlim(false);
            Thread? abandoned = null;

            bool completed = BoundedDeviceCall.TryRun(
                _ => {
                    abandoned = Thread.CurrentThread;
                    release.Wait(TestWait.Eventually, CancellationToken.None);
                },
                50,
                () => { },
                NoLateFailure,
                returned.Set,
                new FakeThreadCanceller(),
                pool);

            Assert.False(completed);
            release.Set();
            Assert.True(returned.Wait(TestWait.Eventually, TestContext.Current.CancellationToken));
            Assert.Equal(0, pool.IdleCount);

            // A thread that got going only after the deadline never runs the call, so there is no
            // thread the call was given up on to compare with.
            if (abandoned is null) {
                return false;
            }

            Assert.NotSame(abandoned, RunOn(pool));
            return true;
        });
    }

    [Fact]
    public void ThreadsBeyondWhatThePoolKeeps_End() {
        var pool = new DeviceCallThreadPool(1);
        DeviceCallThread kept = pool.Take();
        DeviceCallThread extra = pool.Take();

        kept.Release();
        extra.Release();

        Assert.Equal(1, pool.IdleCount);
        Assert.Same(kept, pool.Take());
        Assert.Equal(0, pool.IdleCount);
    }

    [Fact]
    public void Wait_ReturnsFalse_WhileTheWorkIsStillRunning() {
        var pool = new DeviceCallThreadPool(1);
        DeviceCallThread thread = pool.Take();
        using var release = new ManualResetEventSlim(false);

        thread.Run(() => release.Wait(TestWait.Eventually));

        Assert.False(thread.Wait(20));
        release.Set();
        Assert.True(thread.Wait(TestWait.EventuallyMilliseconds));
        thread.Retire();
    }

    [Fact]
    public void Wait_ReturnsTrueAtOnce_ForWorkThatHasAlreadyReturned() {
        var pool = new DeviceCallThreadPool(1);
        DeviceCallThread thread = pool.Take();

        thread.Run(() => { });
        Assert.True(thread.Wait(TestWait.EventuallyMilliseconds)); // the thread has marked the work done

        Assert.True(thread.Wait(0));
        thread.Retire();
    }

    [Fact]
    public void TryRun_NullPool_Throws()
        => Assert.Throws<ArgumentNullException>(() => BoundedDeviceCall.TryRun(
            _ => { }, 1000, () => { }, NoLateFailure, () => { }, new FakeThreadCanceller(), null!));
}
