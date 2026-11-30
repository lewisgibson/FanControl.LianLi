#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using FanControl.LianLi.Worker;
using Xunit;

namespace FanControl.LianLi.Tests.Worker;

public sealed class WirelessLcdWorkerTests {
    private sealed class SingleFeedWorker : IDisposable {
        private readonly IClock _clock;
        private readonly WirelessLcdFeed _feed;
        private readonly WirelessLcdWorker _worker;

        public SingleFeedWorker(IDeviceEnumerator usb, IClock clock, IDelay delay, ILog log, Func<int?, float, byte[]> render, bool clockLayout = false) {
            _clock = clock;
            _feed = new WirelessLcdFeed((value, _, sweep) => render(value, sweep), clockLayout, !clockLayout, null);
            _worker = new WirelessLcdWorker(usb, clock, delay, log, _ => _feed);
        }

        public void Publish(float? value) => _feed.Publish(_clock.UtcNow, value, null);
        public void Tick() => _worker.Tick();
        public void Start() => _worker.Start();
        public void Dispose() => _worker.Dispose();
    }

    private static LocatedDevice Panel(string path) => new LocatedDevice(0x1CBE, 6, path, null);

    [Fact]
    public void ResumeDropsTheOldStatusOfAPanelThatWasUnplugged() {
        var clock = new FakeClock();
        var usb = new FakeEnumerator(Panel("temporarily present"));
        var feed = new WirelessLcdFeed((_, _, _) => new byte[] { 1 }, false, false, null);
        using var worker = new WirelessLcdWorker(usb, clock, new FakeDelay(clock), new FakeLogger(), _ => feed);
        feed.Publish(clock.UtcNow, 42, null);
        worker.Tick();
        string id = Assert.Single(worker.PanelIds);
        Assert.NotNull(worker.Status(id).Frame);
        usb.ReplaceDevices();
        clock.Advance(TimeSpan.FromSeconds(7));
        worker.Tick();
        Assert.Empty(worker.PanelIds);
        Assert.Equal(default, worker.Status(id));
        Assert.Equal(default, worker.Status(null));
    }

    [Fact]
    public void BacklightOffWithNoReplyRemainsUnconfirmedAndRetries() {
        var clock = new FakeClock();
        var usb = new FakeEnumerator(Panel("dark")) { ConfigureTransport = (_, t) => t.MissingRepliesThrow = true };
        var feed = new WirelessLcdFeed((_, _, _) => new byte[] { 1 }, false, false, 0);
        using var worker = new WirelessLcdWorker(usb, clock, new FakeDelay(clock), new FakeLogger(), _ => feed);
        worker.Tick();
        string id = Assert.Single(worker.PanelIds);
        Assert.True(worker.Status(id).Off);
        Assert.Null(worker.Status(id).Frame);
        var transport = Assert.Single(usb.Opened);
        transport.MissingRepliesThrow = false;
        for (int second = 0; second < 30; second++) {
            clock.Advance(TimeSpan.FromSeconds(1));
            worker.Tick();
        }
        Assert.Equal(clock.UtcNow, worker.Status(id).Frame);
        Assert.Equal(4, transport.Writes.Count);
    }

    [Fact]
    public void StatusKeepsTheLastValidSampleAndSeparatesItFromTheMostRecentFrame() {
        var clock = new FakeClock();
        var usb = new FakeEnumerator(Panel("lcd"));
        var feed = new WirelessLcdFeed((_, _, _) => new byte[] { 1 }, false, false, null);
        using var worker = new WirelessLcdWorker(usb, clock, new FakeDelay(clock), new FakeLogger(), _ => feed);
        Assert.Equal(default, worker.Status(null));
        DateTime first = clock.UtcNow;
        feed.Publish(first, null, 52);
        worker.Tick();
        string id = Assert.Single(worker.PanelIds);
        Assert.Equal((first, first, false), worker.Status(id));
        Assert.Equal(worker.Status(id), worker.Status(null));
        clock.Advance(TimeSpan.FromSeconds(4));
        feed.Publish(clock.UtcNow, null, null);
        worker.Tick();
        Assert.Equal((clock.UtcNow, first, false), worker.Status(id));
        Assert.Equal(default, worker.Status("missing"));
    }

    [Fact]
    public void OldOrMissingSamplesClearTheGaugeAndRecoveryRedrawsIt() {
        var clock = new FakeClock();
        var usb = new FakeEnumerator(Panel("lcd"), new LocatedDevice(0x0416, 0x8040, "fan dongle", null));
        var log = new FakeLogger();
        var frames = new List<int?>();
        using var worker = new SingleFeedWorker(usb, clock, new FakeDelay(clock), log, (value, _) => {
            frames.Add(value);
            return new byte[] { 1 };
        });

        worker.Publish(52.1f);
        worker.Tick();
        clock.Advance(TimeSpan.FromSeconds(1));
        worker.Publish(52.4f);
        worker.Tick();
        Assert.Equal(new int?[] { 52 }, frames);
        clock.Advance(TimeSpan.FromSeconds(4));
        worker.Tick();
        worker.Publish(null);
        worker.Tick();
        worker.Publish(53);
        worker.Tick();

        Assert.Equal(new int?[] { 52, null, 53 }, frames);
        Assert.Equal("lcd", Assert.Single(usb.OpenedPaths));
        var transport = Assert.Single(usb.Opened);
        Assert.Equal(5, transport.InterruptReadCount);
        Assert.Equal(WirelessLcdProtocol.FrameLength, transport.Writes[2].Length);
    }

    [Fact]
    public void AnUnchangedTemperatureRefreshesThePanelEveryThirtySeconds() {
        var clock = new FakeClock();
        var usb = new FakeEnumerator(Panel("lcd"));
        int renders = 0;
        using var worker = new SingleFeedWorker(usb, clock, new FakeDelay(clock), new FakeLogger(), (_, _) => {
            renders++;
            return new byte[] { 1 };
        });
        worker.Publish(52);
        worker.Tick();
        for (int second = 1; second <= 29; second++) {
            clock.Advance(TimeSpan.FromSeconds(1));
            worker.Publish(52);
            worker.Tick();
        }

        var transport = Assert.Single(usb.Opened);
        Assert.Equal(3, transport.Writes.Count);
        clock.Advance(TimeSpan.FromSeconds(1));
        worker.Publish(52);
        worker.Tick();
        Assert.Equal(4, transport.Writes.Count);
        Assert.Equal(1, renders);
    }

    [Fact]
    public void ATemperatureJumpEasesTheArcWithoutInterpolatingTheText() {
        var clock = new FakeClock();
        var usb = new FakeEnumerator(Panel("lcd"));
        var delay = new FakeDelay(clock);
        var temperatures = new List<int?>();
        var arcs = new List<float>();
        using var worker = new SingleFeedWorker(usb, clock, delay, new FakeLogger(), (temperature, sweep) => {
            temperatures.Add(temperature);
            arcs.Add(sweep);
            return new byte[] { 1 };
        });

        worker.Publish(50);
        worker.Tick();
        clock.Advance(TimeSpan.FromSeconds(1));
        worker.Publish(60);
        worker.Tick();
        Assert.Equal(new int?[] { 50, 60, 60, 60, 60 }, temperatures);
        Assert.Equal(new[] { 180f, 185.625f, 198f, 210.375f, 216f }, arcs);
        Assert.Equal(3, delay.Waits.Count);
        Assert.All(delay.Waits, pause => Assert.Equal(TimeSpan.FromMilliseconds(120), pause));

        worker.Publish(null);
        worker.Tick();
        Assert.Null(temperatures[^1]);
        Assert.Equal(0, arcs[^1]);
        Assert.Equal(3, delay.Waits.Count);
    }

    [Fact]
    public void AClockRefreshesAtMinuteBoundariesWithoutARequestedTemperature() {
        var clock = new FakeClock();
        var usb = new FakeEnumerator(Panel("lcd"));
        var frames = new List<DateTime>();
        using var worker = new SingleFeedWorker(usb, clock, new FakeDelay(clock), new FakeLogger(), (value, _) => {
            Assert.Null(value);
            frames.Add(clock.UtcNow);
            return new byte[] { 1 };
        }, clockLayout: true);
        worker.Tick();
        for (int second = 1; second <= 61; second++) {
            clock.Advance(TimeSpan.FromSeconds(1));
            worker.Publish(52 + second);
            worker.Tick();
        }

        Assert.Equal(2, frames.Count);
        Assert.Equal(0, frames[1].Second);
        Assert.Equal(5, Assert.Single(usb.Opened).Writes.Count);
    }

    [Fact]
    public void StartsOnceAndReleasesThePanelWhenTheWorkerStops() {
        var clock = new FakeClock();
        var usb = new FakeEnumerator(Panel("lcd"));
        var log = new FakeLogger();
        using var worker = new SingleFeedWorker(usb, clock, new FakeDelay(clock), log, (_, _) => new byte[] { 1 });
        worker.Start();
        worker.Start();
        Assert.True(SpinWait.SpinUntil(() => log.Messages.Count >= 2, TimeSpan.FromSeconds(5)));
        worker.Dispose();
        Assert.True(Assert.Single(usb.Opened).IsDisposed);
    }

    [Fact]
    public void ResumeReopensThePanelAndSendsEvenAnUnchangedReading() {
        var clock = new FakeClock();
        var usb = new FakeEnumerator(Panel("lcd"));
        using var worker = new SingleFeedWorker(usb, clock, new FakeDelay(clock), new FakeLogger(), (_, _) => new byte[] { 1 });
        worker.Publish(52);
        worker.Tick();
        clock.Advance(TimeSpan.FromMinutes(1));
        worker.Publish(52);
        worker.Tick();
        Assert.Equal(2, usb.Opened.Count);
        Assert.True(usb.Opened[0].IsDisposed);
        Assert.Equal(3, usb.Opened[1].Writes.Count);
    }

    [Fact]
    public void ResumeStillReconnectsWhenThePreviousHandleCannotBeClosedCleanly() {
        var clock = new FakeClock();
        var usb = new FakeEnumerator(Panel("lcd"));
        var log = new FakeLogger();
        using var worker = new SingleFeedWorker(usb, clock, new FakeDelay(clock), log, (_, _) => new byte[] { 1 });
        worker.Tick();
        Assert.Single(usb.Opened).DisposeFault = new InvalidOperationException("simulated close failure");

        clock.Advance(TimeSpan.FromMinutes(1));
        worker.Tick();

        Assert.Equal(2, usb.Opened.Count);
        Assert.Contains("TL Wireless LCD close failed: simulated close failure", log.Messages);
        Assert.Equal(3, usb.Opened[1].Writes.Count);
    }

    [Fact]
    public void AFailedWriteReleasesTheHandleAndRetriesAfterBackoff() {
        var clock = new FakeClock();
        var log = new FakeLogger();
        var usb = new FakeEnumerator(Panel("lcd")) { FailWrites = true };
        using var worker = new SingleFeedWorker(usb, clock, new FakeDelay(clock), log, (_, _) => new byte[] { 1 });
        worker.Tick();
        Assert.True(Assert.Single(usb.Opened).IsDisposed);
        Assert.Contains(log.Messages, line => line.Contains("simulated device write failure", StringComparison.Ordinal));
        usb.FailWrites = false;
        clock.Advance(TimeSpan.FromSeconds(1));
        worker.Tick();
        Assert.Single(usb.Opened);
        clock.Advance(TimeSpan.FromSeconds(4));
        worker.Tick();
        Assert.Equal(3, usb.Opened[1].Writes.Count);
    }

    [Fact]
    public void MultiplePanelsHaveIndependentSessionsAndTheSameLiveValue() {
        var usb = new FakeEnumerator(Panel("one"), Panel("two")) {
            ConfigureTransport = (device, transport) => transport.FailWrites = device.DevicePath == "one",
        };
        var clock = new FakeClock();
        var log = new FakeLogger();
        var samples = new List<int?>();
        using var worker = new SingleFeedWorker(usb, clock, new FakeDelay(clock), log, (value, _) => {
            samples.Add(value);
            return new byte[] { 1 };
        });
        worker.Publish(52);
        worker.Tick();
        Assert.True(usb.TransportFor("one").IsDisposed);
        Assert.Equal(3, usb.TransportFor("two").Writes.Count);

        usb.ConfigureTransport = null;
        clock.Advance(TimeSpan.FromSeconds(5));
        worker.Publish(52);
        worker.Tick();
        Assert.Equal(3, usb.TransportFor("one").Writes.Count);
        Assert.Equal(3, usb.TransportFor("two").Writes.Count);
        Assert.Equal(new int?[] { 52, 52 }, samples);
        Assert.Equal(new[] { "one", "two", "one" }, usb.OpenedPaths);
    }

    [Fact]
    public void ARescanDropsOnlyMissingPanelsAndDeduplicatesAnInterface() {
        var usb = new FakeEnumerator(Panel("one"), Panel("two"), Panel("TWO"));
        var clock = new FakeClock();
        using var worker = new SingleFeedWorker(usb, clock, new FakeDelay(clock), new FakeLogger(), (_, _) => new byte[] { 1 });
        worker.Tick();
        usb.ReplaceDevices(Panel("two"), Panel("three"));
        for (int second = 1; second <= 30; second++) {
            clock.Advance(TimeSpan.FromSeconds(1));
            worker.Tick();
        }

        Assert.Equal(new[] { "one", "two", "three" }, usb.OpenedPaths);
        Assert.True(usb.TransportFor("one").IsDisposed);
        Assert.False(usb.TransportFor("two").IsDisposed);
        Assert.Equal(3, usb.TransportFor("three").Writes.Count);
    }

    [Fact]
    public void AScanFaultIsRetriedWithoutWaitingForAHostRefresh() {
        var usb = new FakeEnumerator(Panel("lcd")) { FailLocate = true };
        var clock = new FakeClock();
        var log = new FakeLogger();
        using var worker = new SingleFeedWorker(usb, clock, new FakeDelay(clock), log, (_, _) => new byte[] { 1 });
        worker.Tick();
        Assert.Empty(usb.Opened);
        Assert.Contains(log.Messages, line => line.Contains("simulated device scan failure", StringComparison.Ordinal));

        usb.FailLocate = false;
        clock.Advance(TimeSpan.FromSeconds(5));
        worker.Tick();
        Assert.Equal(3, Assert.Single(usb.Opened).Writes.Count);
    }

    [Fact]
    public void RoutesDistinctFeedsByInterfaceAndAnOffPanelGetsNoFrames() {
        var clock = new FakeClock();
        var usb = new FakeEnumerator(Panel("front"), Panel("rear"), Panel("off"), Panel("unconfigured"));
        var readings = new List<(int?, int?)>();
        var first = new WirelessLcdFeed((_, _, _) => new byte[] { 1 }, false, false, null);
        var rear = new WirelessLcdFeed((a, b, _) => { readings.Add((a, b)); return new byte[] { 2 }; }, false, false, 50);
        var off = new WirelessLcdFeed((_, _, _) => throw new InvalidOperationException(), false, false, 0);
        var feeds = new Dictionary<string, WirelessLcdFeed> {
            [FanControl.LianLi.Devices.WirelessLcdPanelId.FromPath("FRONT")] = first,
            [FanControl.LianLi.Devices.WirelessLcdPanelId.FromPath("rear")] = rear,
            [FanControl.LianLi.Devices.WirelessLcdPanelId.FromPath("off")] = off,
        };
        using var worker = new WirelessLcdWorker(usb, clock, new FakeDelay(clock), new FakeLogger(), id => feeds.GetValueOrDefault(id));
        usb.ConfigureTransport = (device, transport) => {
            transport.ReadReplies.Enqueue(Array.Empty<byte>());
            transport.ReadReplies.Enqueue(device.DevicePath == "rear" ? new byte[] { 10, 0, 0, 0, 0, 0, 0, 0, 49, 46, 52 } : Array.Empty<byte>());
        };
        rear.Publish(clock.UtcNow, 54, 76);
        worker.Tick();
        Assert.Equal(4, worker.PanelIds.Count);
        Assert.Equal("1.4", worker.Firmware(WirelessLcdPanelId.FromPath("rear")));
        Assert.Null(worker.Firmware(WirelessLcdPanelId.FromPath("front")));
        Assert.Equal(new[] { "front", "rear", "off" }, usb.OpenedPaths);
        Assert.Equal(4, usb.TransportFor("rear").Writes.Count);
        Assert.Equal(3, usb.TransportFor("off").Writes.Count);
        Assert.Equal(3, usb.TransportFor("front").Writes.Count);
        Assert.Equal(1, usb.TransportFor("front").Writes[2][WirelessLcdProtocol.HeaderLength]);
        Assert.Equal(2, usb.TransportFor("rear").Writes[3][WirelessLcdProtocol.HeaderLength]);
        for (int i = 1; i <= 30; i++) {
            clock.Advance(TimeSpan.FromSeconds(1));
            rear.Publish(clock.UtcNow, 54, i > 1 ? null : 70);
            worker.Tick();
        }
        Assert.Equal(new (int?, int?)[] { (54, 76), (54, 70), (54, null) }, readings);
        Assert.Equal(4, usb.TransportFor("off").Writes.Count);
        Assert.All(usb.TransportFor("off").Writes, command => Assert.Equal(WirelessLcdProtocol.HeaderLength, command.Length));
        Assert.Equal(4, usb.TransportFor("front").Writes.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ClosingDuringOpenOrAnInitializationReplySendsNoSubsequentCommand(int accepted) {
        using var stalled = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var usb = new FakeEnumerator(Panel("closing-init"));
        int writes = 0;
        void Stall() {
            stalled.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) { throw new TimeoutException(); }
        }
        usb.ConfigureTransport = (_, transport) => {
            if (accepted == 0) { Stall(); }
            transport.ReplyFor = _ => {
                if (++writes == accepted) { Stall(); }
                return Array.Empty<byte>();
            };
        };
        var clock = new FakeClock();
        var feed = new WirelessLcdFeed((_, _, _) => new byte[] { 1 }, false, false, 20);
        using var worker = new WirelessLcdWorker(usb, clock, new FakeDelay(clock), new FakeLogger(), _ => feed);
        try {
            worker.Start();
            Assert.True(stalled.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            worker.Dispose();
        } finally {
            release.Set();
            worker.Dispose();
        }
        Assert.True(usb.TransportFor("closing-init").IsDisposed);
        Assert.Equal(accepted, usb.TransportFor("closing-init").Writes.Count);
    }

    [Theory]
    [InlineData(false, 60)]
    [InlineData(true, 60)]
    [InlineData(true, 52)]
    public void ClosingDuringAnAnimationAbandonsRemainingGauges(bool stallInDelay, int target) {
        using var initialFrame = new ManualResetEventSlim();
        using var stalled = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        void Stall() {
            stalled.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) { throw new TimeoutException(); }
        }

        var usb = new FakeEnumerator(Panel("closing-gauge"));
        var clock = new FakeClock();
        var delay = new FakeDelay(clock) { OnWait = stallInDelay ? Stall : null };
        using var worker = new SingleFeedWorker(usb, clock, delay, new FakeLogger(), (temperature, _) => {
            if (temperature == 50) { initialFrame.Set(); }
            if (temperature == target && !stallInDelay) { Stall(); }
            return new byte[] { 1 };
        });
        try {
            worker.Publish(50);
            worker.Start();
            Assert.True(initialFrame.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            worker.Publish(target);
            Assert.True(stalled.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            worker.Dispose();
        } finally {
            release.Set();
            worker.Dispose();
        }
        Assert.Equal(stallInDelay ? 4 : 3, usb.TransportFor("closing-gauge").Writes.Count);
        Assert.True(usb.TransportFor("closing-gauge").IsDisposed);
    }

    [Fact]
    public void ShutdownWhileWindowsRendersDoesNotSendTheAbandonedFrame() {
        var usb = new FakeEnumerator(Panel("first"), Panel("second"));
        var log = new FakeLogger();
        using var rendering = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var clock = new FakeClock();
        using var worker = new SingleFeedWorker(usb, clock, new FakeDelay(clock), log, (_, _) => {
            rendering.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) { throw new TimeoutException(); }
            return new byte[] { 1 };
        });
        try {
            worker.Start();
            Assert.True(rendering.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            worker.Dispose();
            Assert.Contains(log.Messages, line => line.Contains("still releasing", StringComparison.Ordinal));
        } finally {
            release.Set();
            worker.Dispose();
        }
        Assert.Equal(new[] { "first" }, usb.OpenedPaths);
        Assert.Equal(2, usb.TransportFor("first").Writes.Count);
        Assert.True(usb.TransportFor("first").IsDisposed);
    }

    [Fact]
    public void DisappearingScansReportOneWarningAndResumeWithANewDevice() {
        var usb = new FakeEnumerator();
        var log = new FakeLogger();
        var clock = new FakeClock();
        using var worker = new SingleFeedWorker(usb, clock, new FakeDelay(clock), log, (_, _) => new byte[] { 1 });
        worker.Tick();
        clock.Advance(TimeSpan.FromSeconds(5));
        worker.Tick();
        Assert.Single(log.Messages);
        usb.ReplaceDevices(Panel("returned"));
        clock.Advance(TimeSpan.FromSeconds(5));
        worker.Tick();
        Assert.Equal(3, usb.TransportFor("returned").Writes.Count);
    }

    [Fact]
    public void AThreadLevelFaultIsLoggedAndTheHostKeepsRunning() {
        var log = new FakeLogger();
        var usb = new FakeEnumerator();
        using var worker = new WirelessLcdWorker(usb, new FailingClock(), new FakeDelay(), log, _ => null);
        worker.Start();
        Assert.True(SpinWait.SpinUntil(() => log.Messages.Count > 0, TimeSpan.FromSeconds(3)));
        Assert.Contains("clock failed", Assert.Single(log.Messages), StringComparison.Ordinal);
    }

    private sealed class FailingClock : IClock {
        public DateTime UtcNow => throw new InvalidOperationException("clock failed");
    }

    [Fact]
    public void RejectsMissingWorkerDependenciesBeforeAnyInterfaceIsOpened() {
        var clock = new FakeClock();
        var usb = new FakeEnumerator();
        var delay = new FakeDelay();
        var log = new FakeLogger();
        Assert.Throws<ArgumentNullException>(() => new WirelessLcdWorker(null!, clock, delay, log, _ => null));
        Assert.Throws<ArgumentNullException>(() => new WirelessLcdWorker(usb, null!, delay, log, _ => null));
        Assert.Throws<ArgumentNullException>(() => new WirelessLcdWorker(usb, clock, null!, log, _ => null));
        Assert.Throws<ArgumentNullException>(() => new WirelessLcdWorker(usb, clock, delay, null!, _ => null));
        Assert.Throws<ArgumentNullException>(() => new WirelessLcdWorker(usb, clock, delay, log, null!));
        Assert.Throws<ArgumentNullException>(() => new WirelessLcdFeed(null!, false, false, null));
    }

    [Fact]
    public void SlowRepliesOrAnotherPanelsAnimationUseASharedTimeBudget() {
        var usb = new FakeEnumerator(Panel("first"), Panel("second"));
        var clock = new FakeClock();
        var delay = new FakeDelay(clock) { OnWait = () => clock.Advance(TimeSpan.FromMilliseconds(400)) };
        using var worker = new SingleFeedWorker(usb, clock, delay, new FakeLogger(), (_, _) => new byte[] { 1 });
        worker.Publish(40);
        worker.Tick();
        worker.Publish(60);
        worker.Tick();
        Assert.Single(delay.Waits);
        Assert.Equal(5, usb.TransportFor("first").Writes.Count);
        Assert.Equal(4, usb.TransportFor("second").Writes.Count);
        usb.TransportFor("first").MissingRepliesThrow = true;
        worker.Publish(75);
        worker.Tick();
        Assert.Equal(7, usb.TransportFor("first").Writes.Count);
    }

    [Fact]
    public void TwoHostOwnersNeverOpenTheSameLiveInterface() {
        var clock = new FakeClock();
        var usb = new FakeEnumerator(Panel("shared"));
        using var old = new SingleFeedWorker(usb, clock, new FakeDelay(clock), new FakeLogger(), (_, _) => new byte[] { 1 });
        using var next = new SingleFeedWorker(usb, clock, new FakeDelay(clock), new FakeLogger(), (_, _) => new byte[] { 2 });
        old.Tick();
        next.Tick();
        Assert.Single(usb.Opened);
        old.Dispose();
        clock.Advance(TimeSpan.FromSeconds(5));
        next.Tick();
        Assert.Equal(2, usb.Opened.Count);
        Assert.Equal(2, usb.Opened[1].Writes[2][WirelessLcdProtocol.HeaderLength]);
    }

    [Fact]
    public void MissingOptionalRepliesDoNotDropAWorkingPanel() {
        var log = new FakeLogger();
        var usb = new FakeEnumerator(Panel("lcd")) {
            ConfigureTransport = (_, transport) => transport.MissingRepliesThrow = true,
        };
        using var worker = new SingleFeedWorker(usb, new FakeClock(), new FakeDelay(), log, (_, _) => new byte[] { 1 });
        worker.Tick();
        Assert.Equal(3, Assert.Single(usb.Opened).Writes.Count);
        Assert.Single(log.Messages, message => message.Contains("optional reply missing", StringComparison.Ordinal));
    }
}
#endif
