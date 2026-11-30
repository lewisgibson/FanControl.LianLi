using System;
using System.Threading;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Worker;
using Xunit;

namespace FanControl.LianLi.Tests.Worker;

/// <summary>One controller's loop: its ticks, its wake, and the bounded two-party stop.</summary>
public sealed class ControllerLoopTests {
    [Fact]
    public void AFailedReadingResetDoesNotEscapeThePollingLoop() {
        var device = new FakeFanDevice("c0") {
            PollFault = new InvalidOperationException("offline"),
            ForgetFault = new InvalidOperationException("reset failed"),
        };
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(2, device, logger, 1000);
        for (int i = 0; i < ControllerLoop.ForgetReadingsAfterFailedPolls; i++) {
            loop.Tick();
        }
        device.PollFault = null;
        loop.Tick();
        Assert.Equal(1, device.ForgetCount);
        Assert.Equal(ControllerLoop.ForgetReadingsAfterFailedPolls + 1, device.ApplyCount);
        Assert.Contains("forget readings err C2: reset failed", logger.Messages);
        Assert.Contains("poll C2 recovered after 30 failed tick(s)", logger.Messages);
    }

    [Fact]
    public void NeverStarted_StoppingReleasesTheControllerAtOnce() {
        var device = new FakeFanDevice("c0");
        var loop = new ControllerLoop(0, device, new FakeLogger(), 1000);

        loop.Dispose();

        Assert.True(device.IsDisposed);
    }

    [Fact]
    public void Started_StoppingWaitsForTheLoop_ThenReleasesTheController() {
        var device = new FakeFanDevice("c0");
        var loop = new ControllerLoop(0, device, new FakeLogger(), 1000);
        loop.Start();
        Assert.True(SpinWait.SpinUntil(() => device.PollCount >= 1, TimeSpan.FromSeconds(5)));

        loop.Dispose();

        Assert.True(device.IsDisposed);
    }

    [Fact]
    public void Tick_LogsEachDifferentFailureOnce_ThenTheRecoveryWithItsCount() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(0, device, logger, 1000);
        device.ApplyFault = new InvalidOperationException("write refused");
        device.PollFault = new InvalidOperationException("reopen pending");

        loop.Tick();
        loop.Tick();
        device.PollFault = new InvalidOperationException("reopen failed");
        loop.Tick();
        device.PollFault = new InvalidOperationException("reopen pending");
        loop.Tick();
        device.ApplyFault = null;
        device.PollFault = null;
        loop.Tick();
        loop.Tick();

        Assert.Equal(
            new[] {
                "apply err C0: write refused",
                "poll err C0: reopen pending",
                "poll err C0: reopen failed",
                "apply C0 recovered after 4 failed tick(s)",
                "poll C0 recovered after 4 failed tick(s)",
            },
            logger.Messages);

        device.PollFault = new InvalidOperationException("reopen pending");
        loop.Tick();
        Assert.Equal("poll err C0: reopen pending", logger.Messages[logger.Messages.Count - 1]);
    }

    [Fact]
    public void Tick_BoundsDifferentMessagesDuringASingleOutageAndReportsTheFullCountOnRecovery() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(0, device, logger, 1000);
        for (int failure = 0; failure < 120; failure++) {
            device.PollFault = new InvalidOperationException("driver sequence " + failure);
            loop.Tick();
        }
        Assert.Equal(8, logger.Messages.Count);
        device.PollFault = null;
        loop.Tick();
        Assert.Contains("poll C0 recovered after 120 failed tick(s)", logger.Messages);
        device.PollFault = new InvalidOperationException("driver sequence 119");
        loop.Tick();
        Assert.Contains("poll err C0: driver sequence 119", logger.Messages);
    }

    [Fact]
    public void Tick_ForgetsTheReadingsOnce_WhenPollsHaveFailedLongEnough_AndAgainAfterARecovery() {
        var device = new FakeFanDevice("c0");
        using var loop = new ControllerLoop(0, device, new FakeLogger(), 1000);
        device.PollFault = new InvalidOperationException("gone");

        for (int i = 1; i < ControllerLoop.ForgetReadingsAfterFailedPolls; i++) {
            loop.Tick();
        }

        Assert.Equal(0, device.ForgetCount); // a shorter run of failures keeps the readings
        loop.Tick();
        Assert.Equal(1, device.ForgetCount);
        loop.Tick();
        Assert.Equal(1, device.ForgetCount); // once per run, not on every failed poll after it

        device.PollFault = null;
        loop.Tick();
        device.PollFault = new InvalidOperationException("gone");
        for (int i = 0; i < ControllerLoop.ForgetReadingsAfterFailedPolls; i++) {
            loop.Tick();
        }

        Assert.Equal(2, device.ForgetCount);
    }

    [Fact]
    public void Tick_AppliesThenPolls() {
        var device = new FakeFanDevice("c0");
        using var loop = new ControllerLoop(0, device, new FakeLogger(), 1000);

        loop.Tick();

        Assert.Equal(1, device.ApplyCount);
        Assert.Equal(1, device.PollCount);
    }

    [Fact]
    public void StoppingTwice_AndWakingAfterStopping_DoNothing() {
        var device = new FakeFanDevice("c0");
        var loop = new ControllerLoop(0, device, new FakeLogger(), 1000);
        loop.SignalStop();
        loop.SignalStop();
        loop.Wake();
        loop.WaitForStop(100);
        loop.WaitForStop(100);

        Assert.True(device.IsDisposed);
    }

    [Fact]
    public void AControllerThatThrowsOnDispose_IsLogged_NotLetEscapeTheLoopThread() {
        var device = new FakeFanDevice("c0") { DisposeFault = new InvalidOperationException("handle gone") };
        var logger = new FakeLogger();
        var loop = new ControllerLoop(2, device, logger, 1000);
        loop.Start();
        Assert.True(SpinWait.SpinUntil(() => device.PollCount >= 1, TimeSpan.FromSeconds(5)));

        loop.Dispose();

        Assert.True(loop.HasStopped);
        Assert.Contains("release err C2: handle gone", logger.Messages);
    }

    [Fact]
    public void WakingAndStopping_WhileTheLoopReleasesItself_NeverTouchesADisposedEvent() {
        // The loop's thread disposes its event as its last act; a wake or a stop from another thread
        // that lands in that moment must be ignored instead of setting a disposed handle.
        for (int round = 0; round < 200; round++) {
            var device = new FakeFanDevice("c0");
            var loop = new ControllerLoop(0, device, new FakeLogger(), 1);
            loop.Start();
            using var go = new ManualResetEventSlim(false);
            var waker = new Thread(() => {
                go.Wait();
                for (int i = 0; i < 1000 && !loop.HasStopped; i++) {
                    loop.Wake();
                }

                loop.Wake();
            });
            waker.Start();
            go.Set();
            loop.SignalStop();
            loop.SignalStop();
            Assert.True(loop.Join(5000));
            waker.Join();
            loop.Wake();
            Assert.True(device.IsDisposed);
        }
    }

    [Fact]
    public void Constructor_RejectsBadArguments() {
        Assert.Throws<ArgumentNullException>(() => new ControllerLoop(0, null!, new FakeLogger(), 1000));
        Assert.Throws<ArgumentNullException>(() => new ControllerLoop(0, new FakeFanDevice("c0"), null!, 1000));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ControllerLoop(0, new FakeFanDevice("c0"), new FakeLogger(), 0));
    }

    // A controller whose device call does not return while the loop is being stopped.
    private sealed class StuckDevice : FanControl.LianLi.Devices.IFanDevice {
        private readonly ManualResetEventSlim _release;

        public StuckDevice(ManualResetEventSlim release) => _release = release;

        public ManualResetEventSlim Entered { get; } = new ManualResetEventSlim(false);

        public int ChannelCount => 0;

        public bool IsChannelPopulated(int channel) => true;

        public FanControl.LianLi.Devices.ChannelDescriptor Describe(int channel) => throw new NotSupportedException();

        public void SetTarget(int channel, int duty) {
        }

        public void ReleaseChannel(int channel) {
        }

        public float? GetRpm(int channel) => 0f;

        public void ApplyPending() {
            Entered.Set();
            _release.Wait();
        }

        public void PollRpm() {
        }

        public void ForgetReadings() {
        }

        public void ReplayOnReconnect(Func<bool> replay) {
        }

        public void Dispose() {
        }
    }

    [Fact]
    public void WaitForStop_ThatRunsOut_SaysTheLoopIsStillInADeviceCall() {
        using var release = new ManualResetEventSlim(false);
        var device = new StuckDevice(release);
        var logger = new FakeLogger();
        var loop = new ControllerLoop(3, device, logger, 1000);
        loop.Start();
        Assert.True(device.Entered.Wait(5000, TestContext.Current.CancellationToken));

        loop.SignalStop();
        loop.WaitForStop(20);

        Assert.Contains("C3 still inside a device call at shutdown; it is released when the call returns", logger.Messages);
        Assert.False(loop.HasStopped);
        release.Set();
    }
}
