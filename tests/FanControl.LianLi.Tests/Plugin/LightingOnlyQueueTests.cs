#if ENABLE_LIGHTING
using System;
using System.Threading;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public sealed class LightingOnlyQueueTests {
    [Fact]
    public void MissingArgumentsFailBeforeStartingAThread() {
        var queue = new LightingOnlyQueue();
        var log = new FakeLogger();
        Assert.Throws<ArgumentNullException>(() => queue.Schedule(null!, () => { }, log));
        Assert.Throws<ArgumentNullException>(() => queue.Schedule("HID", null!, log));
        Assert.Throws<ArgumentNullException>(() => queue.Schedule("HID", () => { }, null!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnotherInterfaceRemainsIndependentAndOnlyTheLatestLiveRefreshFollowsAFailure(bool cancel) {
        var queue = new LightingOnlyQueue();
        var log = new FakeLogger();
        var cancellation = TestContext.Current.CancellationToken;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var other = new ManualResetEventSlim();
        Thread? worker = null;
        int obsolete = 0;
        int newest = 0;
        queue.Schedule("HID-A", () => {
            worker = Thread.CurrentThread;
            entered.Set();
            release.Wait(cancellation);
            throw new InvalidOperationException("failed transfer");
        }, log);
        try {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5), cancellation));
            queue.Schedule("hid-a", () => Interlocked.Increment(ref obsolete), log);
            queue.Schedule("HID-A", () => Interlocked.Increment(ref newest), log);
            queue.Schedule("hid-b", other.Set, log);
            Assert.True(other.Wait(TimeSpan.FromSeconds(5), cancellation));
            if (cancel) {
                queue.CancelPending();
            }
        } finally {
            release.Set();
        }
        Assert.True(worker!.Join(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, Volatile.Read(ref obsolete));
        Assert.Equal(cancel ? 0 : 1, Volatile.Read(ref newest));
        Assert.Contains(log.Messages, message => message.Contains("failed transfer", StringComparison.Ordinal));
    }
}
#endif
