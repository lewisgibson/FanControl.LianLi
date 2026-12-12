using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

/// <summary>
/// The process-wide state: which instance's worker is running, the controllers remembered across
/// the new plugin object FanControl makes on every refresh, the indices they keep, and the
/// rate-limited refresh request.
/// </summary>
public sealed class PluginRuntimeTests {
    private static RememberedController Remembered(string path, int index)
        => new RememberedController(
            new ControllerPlan(DeviceKind.UniFan, new LocatedDevice(0x0CF2, 0xA102, path, null)),
            index,
            new FakeFanDevice(new[] { "LianLi/" + index + "/ch0/ctl" }, Array.Empty<string>()),
            new FakeClock().UtcNow);

    private static RememberedController Sensorless(string path, int index)
        => new RememberedController(
            new ControllerPlan(DeviceKind.UniFan, new LocatedDevice(0x0CF2, 0xA102, path, null)),
            index,
            new FakeFanDevice(Array.Empty<string>(), Array.Empty<string>()),
            new FakeClock().UtcNow);

    private static RememberedController Group(DeviceKind kind, int vendorId, int productId, string path, int index, params string[] ids)
        => new RememberedController(
            new ControllerPlan(kind, new LocatedDevice(vendorId, productId, path, null), new LocatedDevice(vendorId, productId, path + "/rx", null)),
            index,
            new FakeFanGroupDevice(ids[0], ids.Skip(1).ToArray()),
            new FakeClock().UtcNow);

    private static RememberedController Receiver(string path, int index, params string[] ids)
        => new RememberedController(
            new ControllerPlan(DeviceKind.FlexReceiver, new LocatedDevice(0x43A8, 0x0101, path, null)),
            index,
            ids.Length == 0 ? new FakeFanDevice() : new FakeFanGroupDevice(ids[0], ids.Skip(1).ToArray()),
            new FakeClock().UtcNow);

    private static RememberedController Pair(string path, int index, params string[] ids)
        => Group(DeviceKind.WirelessTransmitter, 0x0416, 0x8040, path, index, ids);

    private static ControllerPlan PairPlan(string path)
        => new ControllerPlan(DeviceKind.WirelessTransmitter, new LocatedDevice(0x0416, 0x8040, path, null), new LocatedDevice(0x0416, 0x8041, path + "/rx", null));

    private static ControllerPlan ReceiverPlan(string path)
        => new ControllerPlan(DeviceKind.FlexReceiver, new LocatedDevice(0x43A8, 0x0101, path, null));

    // A FLEX chain has the same ids on its USB receiver and on the dongles; whichever reports it
    // takes it from the other's memory, so only one stands in with it.
    [Fact]
    public void Remember_TakesTheSensorsAControllerReports_FromEveryOtherRememberedController() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        _ = runtime.Remember("dongles", Pair("dongles", 0, "LianLi/wa/ctl", "LianLi/wa/f0/fan", "LianLi/wb/ctl", "LianLi/wb/f0/fan"));

        _ = runtime.Remember("usb", Receiver("usb", 1, "LianLi/wa/ctl", "LianLi/wa/f0/fan"));
        Assert.Equal(new[] { "LianLi/wb/ctl", "LianLi/wb/f0/fan" }, runtime.Recall("dongles")!.Ids);
        Assert.Equal(new[] { "LianLi/wa/ctl", "LianLi/wa/f0/fan" }, runtime.Recall("usb")!.Ids);

        _ = runtime.Remember("dongles", Pair("dongles", 0, "LianLi/wa/ctl", "LianLi/wa/f0/fan"));
        Assert.Empty(runtime.Recall("usb")!.Ids);
        Assert.Equal(new[] { "LianLi/wa/ctl", "LianLi/wb/ctl", "LianLi/wb/f0/fan", "LianLi/wa/f0/fan" }, runtime.Recall("dongles")!.Ids);
    }

    // The wireless controller keeps a group's sensors after the group is unbound; a receiver keeps
    // its chain's after the radio takes it. What a controller only retains is not added to its
    // memory and is not taken from another controller: only what it drives is. A chain no controller
    // drives stays with the one that drove it last.
    [Fact]
    public void Remember_AddsAndClaimsOnlyTheSensorsAControllerDrives_NotThoseItRetains() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        _ = runtime.Remember("usb", Receiver("usb", 1, "LianLi/wa/ctl", "LianLi/wa/f0/fan"));

        var pair = new FakeFanGroupDevice("LianLi/wa/ctl", "LianLi/wa/f0/fan");
        pair.Retained.UnionWith(new[] { "LianLi/wa/ctl", "LianLi/wa/f0/fan" });
        RememberedController pairMemory = runtime.Remember(
            "dongles", new RememberedController(PairPlan("dongles"), 0, pair, new FakeClock().UtcNow), out IReadOnlyCollection<string> claimed);

        Assert.Empty(pairMemory.Ids);
        Assert.Empty(claimed);
        Assert.Equal(new[] { "LianLi/wa/ctl", "LianLi/wa/f0/fan" }, runtime.Recall("usb")!.Ids);
        Assert.True(runtime.IsNew("dongles"));

        // Driven now: taken from the receiver, and the receiver retaining it adds nothing back.
        pair.Retained.Clear();
        _ = runtime.Remember("dongles", new RememberedController(PairPlan("dongles"), 0, pair, new FakeClock().UtcNow), out claimed);
        Assert.Equal(new[] { "LianLi/wa/ctl", "LianLi/wa/f0/fan" }, claimed);
        Assert.Empty(runtime.Recall("usb")!.Ids);
        var receiver = new FakeFanGroupDevice("LianLi/wa/ctl", "LianLi/wa/f0/fan");
        receiver.Retained.UnionWith(new[] { "LianLi/wa/ctl", "LianLi/wa/f0/fan" });
        _ = runtime.Remember("usb", new RememberedController(ReceiverPlan("usb"), 1, receiver, new FakeClock().UtcNow), out claimed);
        Assert.Empty(claimed);
        Assert.Empty(runtime.Recall("usb")!.Ids);
        Assert.Equal(new[] { "LianLi/wa/ctl", "LianLi/wa/f0/fan" }, runtime.Recall("dongles")!.Ids);

        // Nothing drives it now: it stays where it was.
        pair.Retained.UnionWith(new[] { "LianLi/wa/ctl", "LianLi/wa/f0/fan" });
        _ = runtime.Remember("dongles", new RememberedController(PairPlan("dongles"), 0, pair, new FakeClock().UtcNow), out claimed);
        Assert.Empty(claimed);
        Assert.Equal(new[] { "LianLi/wa/ctl", "LianLi/wa/f0/fan" }, runtime.Recall("dongles")!.Ids);
        Assert.Equal("dongles", runtime.OwnerOf("LianLi/wa/ctl"));
        Assert.Null(runtime.OwnerOf("LianLi/wz/ctl"));
        Assert.Throws<ArgumentNullException>(() => runtime.OwnerOf(null!));
    }

    [Fact]
    public void Remember_SaysWhichIdsItTookFromOtherControllers() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        _ = runtime.Remember("dongles", Pair("dongles", 0, "LianLi/wa/ctl", "LianLi/wa/f0/fan", "LianLi/wb/ctl"), out IReadOnlyCollection<string> claimed);
        Assert.Empty(claimed);

        _ = runtime.Remember("usb", Receiver("usb", 1, "LianLi/wa/ctl", "LianLi/wa/f0/fan"), out claimed);
        Assert.Equal(new[] { "LianLi/wa/ctl", "LianLi/wa/f0/fan" }, claimed);
        Assert.Equal("usb", runtime.OwnerOf("LianLi/wa/ctl"));
        Assert.Equal("dongles", runtime.OwnerOf("LianLi/wb/ctl"));

        _ = runtime.Remember("usb", Receiver("usb", 1, "LianLi/wa/ctl", "LianLi/wa/f0/fan"), out claimed);
        Assert.Empty(claimed); // nothing left to take
    }

    // Load decides whose each id is from one snapshot of the memory, so a change of hands the
    // worker makes while the pass runs cannot leave an id registered under both or neither.
    [Fact]
    public void Owners_IsASnapshotOfEveryIdAndItsController() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        _ = runtime.Remember("dongles", Pair("dongles", 0, "LianLi/wa/ctl", "LianLi/wb/ctl"));
        _ = runtime.Remember("usb", Receiver("usb", 1, "LianLi/wa/ctl"));

        Dictionary<string, string> owners = runtime.Owners();

        Assert.Equal(new Dictionary<string, string> { ["LianLi/wa/ctl"] = "usb", ["LianLi/wb/ctl"] = "dongles" }, owners);
        _ = runtime.Remember("dongles", Pair("dongles", 0, "LianLi/wa/ctl", "LianLi/wb/ctl"));
        Assert.Equal("usb", owners["LianLi/wa/ctl"]); // the snapshot does not follow the memory
        Assert.Equal("dongles", runtime.OwnerOf("LianLi/wa/ctl"));
    }

    [Fact]
    public void Remember_LeavesOtherControllersAlone_WhenNothingItReportsIsTheirs() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        RememberedController pair = runtime.Remember("dongles", Pair("dongles", 0, "LianLi/wa/ctl", "LianLi/wa/f0/fan"));

        _ = runtime.Remember("usb", Receiver("usb", 1, "LianLi/wb/ctl", "LianLi/wb/f0/fan"));
        _ = runtime.Remember("empty", Receiver("empty", 2));

        Assert.Same(pair, runtime.Recall("dongles"));
    }

    // New: never remembered, or first remembered by this process and still without a sensor.
    [Fact]
    public void IsNew_UntilASensorIsRemembered_OrAnEarlierProcessRememberedIt() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        runtime.Restore(new FakeLogger());
        Assert.True(runtime.IsNew("a"));

        _ = runtime.Remember("a", Sensorless("a", 0));
        Assert.True(runtime.IsNew("a"));

        _ = runtime.Remember("a", Remembered("a", 0));
        Assert.False(runtime.IsNew("a"));
    }

    [Fact]
    public void IndexFor_OnAFreshProcess_NumbersInScanOrder() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        var taken = new HashSet<int>();

        Assert.Equal(new[] { 0, 1, 2 }, new[] { "a", "b", "c" }.Select(key => runtime.IndexFor(key, taken)));
    }

    [Fact]
    public void IndexFor_KeepsARememberedIndex_AndNeverHandsAnotherControllersToANewDevice() {
        // A was built at 0, B at 1, C at 2. On this scan A is missing and a new device D appears
        // first in path order: B and C keep 1 and 2, and D must not take A's 0.
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        runtime.Remember("a", Remembered("a", 0));
        runtime.Remember("b", Remembered("b", 1));
        runtime.Remember("c", Remembered("c", 2));
        var taken = new HashSet<int>();

        Assert.Equal(3, runtime.IndexFor("d", taken));
        Assert.Equal(1, runtime.IndexFor("b", taken));
        Assert.Equal(2, runtime.IndexFor("c", taken));
        Assert.Equal(new HashSet<int> { 1, 2, 3 }, taken);
    }

    [Fact]
    public void IndexFor_ARememberedIndexAlreadyTaken_FallsBackToAFreeOne() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        runtime.Remember("a", Remembered("a", 0));
        var taken = new HashSet<int> { 0 };

        Assert.Equal(1, runtime.IndexFor("a", taken));
    }

    [Fact]
    public void Remember_MergesWithWhatWasRemembered_AndRecallReadsBack_InIndexOrder() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        RememberedController first = Remembered("b", 5);
        Assert.Same(first, runtime.Remember("b", first));
        RememberedController merged = runtime.Remember("b", Remembered("b", 1));
        _ = runtime.Remember("a", Remembered("a", 0));

        Assert.Same(merged, runtime.Recall("b"));
        Assert.Equal(1, merged.Index);
        Assert.Equal(new[] { "LianLi/5/ch0/ctl", "LianLi/1/ch0/ctl" }, merged.Channels.Select(c => c.ControlId));
        Assert.Null(runtime.Recall("z"));
        Assert.Equal(new[] { "a", "b" }, runtime.Remembered().Select(entry => entry.Key));
        Assert.Equal(2, runtime.RememberedCount);
    }

    [Fact]
    public void TakeOverMoved_TakesTheOnlyCandidate_NeverGuessesBetweenSeveral_AndOnlyForANewPath() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        _ = runtime.Remember("old-high", Remembered("old-high", 4));
        _ = runtime.Remember("old-low", Remembered("old-low", 1));
        _ = runtime.Remember("known", Remembered("known", 0));
        var planned = new HashSet<string> { "known", "new", "newer", "newest", "old-high" };

        Assert.Null(runtime.TakeOverMoved(Plan("known"), planned));
        Assert.Equal("old-low", runtime.TakeOverMoved(Plan("new"), planned)); // old-high was found: only old-low is missing
        Assert.Equal(1, runtime.Recall("new")!.Index);
        Assert.Equal("new", runtime.Recall("new")!.Plan.Key);
        Assert.Null(runtime.TakeOverMoved(Plan("newest"), planned));

        _ = runtime.Remember("gone-a", Remembered("gone-a", 7));
        _ = runtime.Remember("gone-b", Remembered("gone-b", 8));
        Assert.Null(runtime.TakeOverMoved(Plan("newer"), planned)); // two missing: nothing says which moved
        Assert.Null(runtime.TakeOverMoved(
            new ControllerPlan(DeviceKind.TlFan, new LocatedDevice(0x0416, 0x7372, "tl", null)), planned));
        Assert.Throws<ArgumentNullException>(() => runtime.TakeOverMoved(null!, planned));
        Assert.Throws<ArgumentNullException>(() => runtime.TakeOverMoved(Plan("x"), null!));
        Assert.Throws<ArgumentNullException>(() => runtime.CountMissing(DeviceKind.LegacyUniHub, 0x7750, null!));
    }

    // Of two remembered units, the one Windows kept in the same container is the one that moved.
    [Fact]
    public void TakeOverMoved_PrefersTheCandidateInTheSameContainer_OverTheLowerIndex() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        _ = runtime.Remember("low", RememberedIn("low", 0, "{other}"));
        _ = runtime.Remember("high", RememberedIn("high", 1, "{unit}"));
        _ = runtime.Remember("none", RememberedIn("none", 2, null));
        var planned = new HashSet<string> { "new", "newer" };

        Assert.Equal("high", runtime.TakeOverMoved(
            new ControllerPlan(DeviceKind.UniFan, new LocatedDevice(0x0CF2, 0xA102, "new", null, "{UNIT}")), planned));
        Assert.Null(runtime.TakeOverMoved(
            new ControllerPlan(DeviceKind.UniFan, new LocatedDevice(0x0CF2, 0xA102, "newer", null, "{elsewhere}")), planned));
    }

    private static RememberedController RememberedIn(string path, int index, string? container)
        => new RememberedController(
            new ControllerPlan(DeviceKind.UniFan, new LocatedDevice(0x0CF2, 0xA102, path, null, container)),
            index,
            new FakeFanDevice(new[] { "LianLi/" + index + "/ch0/ctl" }, Array.Empty<string>()),
            new FakeClock().UtcNow);

    private static ControllerPlan Plan(string path) => new ControllerPlan(DeviceKind.UniFan, new LocatedDevice(0x0CF2, 0xA102, path, null));

    [Fact]
    public void Persist_FromTwoThreads_SavesOneAtATime() {
        var store = new FakeRememberedControllerStore();
        var runtime = new PluginRuntime(new FakeClock(), store);
        runtime.Restore(new FakeLogger());
        _ = runtime.Remember("a", Remembered("a", 0));
        using var inside = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        store.DuringSave = () => {
            inside.Set();
            release.Wait();
        };
        var first = new Thread(() => runtime.Persist(new FakeLogger()));
        first.Start();
        Assert.True(inside.Wait(TestWait.Eventually, TestContext.Current.CancellationToken));
        var second = new Thread(() => runtime.Persist(new FakeLogger()));
        second.Start();
        // The second is blocked - on the save gate, the only place it can wait - not in the store.
        Assert.True(SpinWait.SpinUntil(() => (second.ThreadState & ThreadState.WaitSleepJoin) != 0, TestWait.Eventually));
        Assert.Equal(1, store.MostAtOnce);

        release.Set();
        first.Join();
        second.Join();

        Assert.Equal(1, store.MostAtOnce);
        Assert.Equal(2, store.Saves);
    }

    // A saved file that cannot be read for a long while (another program holding it): every scan,
    // close and sensor report asks for a save, and the save that is refused says why once, not each time.
    [Fact]
    public void Persist_WhileTheFileHasNotBeenRead_SaysSoOnce_NotAtEverySave() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore { UnreadableLoads = 1000 };
        var runtime = new PluginRuntime(clock, store);
        var logger = new FakeLogger();

        for (int scan = 0; scan < 100; scan++) {
            runtime.Restore(logger);
            runtime.Persist(logger);
            runtime.Persist(logger);
        }

        Assert.Equal(0, store.Saves);
        Assert.Single(logger.Messages, m => m == "remembered controllers not saved: the saved ones have not been read yet");
    }

    // The lines of the last scan written, kept for the next plugin object's scan to compare with.
    [Fact]
    public void LastScan_IsNoneAtFirst_ThenACopyOfTheLinesKept() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        Assert.Empty(runtime.LastScan);

        var lines = new System.Collections.Generic.List<string> { "a", "b" };
        runtime.LastScan = lines;
        lines.Add("c");

        Assert.Equal(new[] { "a", "b" }, runtime.LastScan);
        Assert.Throws<ArgumentNullException>(() => runtime.LastScan = null!);
    }

    // A saved file that could not be read at boot is read again at the next scan, and nothing is
    // saved over it before then.
    [Fact]
    public void Restore_OfAFileThatCouldNotBeRead_IsTriedAgain_AndNothingIsSavedOverItMeanwhile() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore { UnreadableLoads = 1 };
        store.Stored.Add(new StoredController("a", Remembered("a", 0), clock.UtcNow));
        var runtime = new PluginRuntime(clock, store);
        var logger = new FakeLogger();

        runtime.Restore(logger);
        _ = runtime.Remember("b", Remembered("b", 1));
        runtime.Persist(logger);

        Assert.Equal(0, store.Saves);
        Assert.Contains("remembered controllers not saved: the saved ones have not been read yet", logger.Messages);
        runtime.Restore(logger);
        Assert.NotNull(runtime.Recall("a"));
        runtime.Persist(logger);
        Assert.Equal(new[] { "a", "b" }, store.Stored.Select(c => c.Key));
    }

    // A clock that stepped back (a dual-boot clock, a time sync at boot) forgets nothing: what was
    // seen "in the future" was seen a moment ago.
    [Fact]
    public void AClockThatSteppedBack_ForgetsNoControllerOrSensor() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        DateTime ahead = clock.UtcNow + TimeSpan.FromHours(1);
        var plan = new ControllerPlan(DeviceKind.UniFan, new LocatedDevice(0x0CF2, 0xA102, "a", null));
        store.Stored.Add(new StoredController(
            "a",
            RememberedFixture.Of(plan, 0, new[] { new ChannelDescriptor("c", "n", "r", "n") }, Array.Empty<FanSpeedDescriptor>(), Array.Empty<TemperatureDescriptor>(), ahead),
            ahead));
        var runtime = new PluginRuntime(clock, store);

        runtime.Restore(new FakeLogger());
        runtime.ForgetExpired(new FakeLogger());

        RememberedController kept = runtime.Recall("a")!;
        Assert.Single(kept.Channels);
        _ = runtime.Remember("a", RememberedFixture.Of(kept.Plan, 0, Array.Empty<ChannelDescriptor>(), Array.Empty<FanSpeedDescriptor>(), Array.Empty<TemperatureDescriptor>(), clock.UtcNow));
        Assert.Single(runtime.Recall("a")!.Channels);
    }

    [Fact]
    public void Restore_ASecondEntryAtAnIndexAlreadyTaken_IsNotUsed() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        store.Stored.Add(new StoredController("a", Remembered("a", 0), clock.UtcNow));
        store.Stored.Add(new StoredController("b", Remembered("b", 0), clock.UtcNow));
        var runtime = new PluginRuntime(clock, store);
        var logger = new FakeLogger();

        runtime.Restore(logger);

        Assert.NotNull(runtime.Recall("a"));
        Assert.Null(runtime.Recall("b"));
        Assert.Contains("remembered controller b not used: index 0 is already another's", logger.Messages);
        Assert.Contains(logger.Messages, m => m.Contains("remembered 1 controller(s) from earlier runs; 0 not built for 30 days were let go"));
    }

    [Fact]
    public void ABuildInFlight_HoldsItsIndex_AndIsTheOnlyBuildOfItsDevice_UntilItEnds() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        Assert.True(runtime.TryBeginBuild("slow", 3));

        Assert.False(runtime.TryBeginBuild("slow", 3));
        Assert.Equal(3, runtime.IndexFor("slow", new HashSet<int>()));
        Assert.Equal(4, runtime.IndexFor("other", new HashSet<int> { 0, 1, 2 })); // 3 is held
        runtime.EndBuild("slow");
        runtime.EndBuild("never-started");
        Assert.Equal(3, runtime.IndexFor("other", new HashSet<int> { 0, 1, 2 }));
        Assert.True(runtime.TryBeginBuild("slow", 3));
        Assert.Throws<ArgumentNullException>(() => runtime.TryBeginBuild(null!, 0));
        Assert.Throws<ArgumentNullException>(() => runtime.ForgetExpired(null!));
    }

    [Fact]
    public void Start_StopsWhatWasRunning_WhoeverStartedIt() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        var first = new FakeFanDevice(new[] { "c0" }, Array.Empty<string>());
        var second = new FakeFanDevice(new[] { "c1" }, Array.Empty<string>());
        object ownerA = new object();
        object ownerB = new object();

        runtime.Start(ownerA, new IFanDevice[] { first }, new FakeLogger());
        runtime.Start(ownerB, new IFanDevice[] { second }, new FakeLogger());

        Assert.True(first.IsDisposed);
        Assert.False(second.IsDisposed);
        Assert.False(runtime.IsOwnedBy(ownerA));
        Assert.True(runtime.IsOwnedBy(ownerB));
        runtime.Stop();
        Assert.True(second.IsDisposed);
        Assert.False(runtime.IsOwnedBy(ownerB));
    }

    // What follows the stop (the plugin giving up its claim on driving the fans) runs once the owner's
    // controllers are released, and not at all for an instance that runs nothing.
    [Fact]
    public void StopIfOwnedBy_LeavesAnotherInstancesWorkerRunning() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        var device = new FakeFanDevice(new[] { "c0" }, Array.Empty<string>());
        object owner = new object();
        runtime.Start(owner, new IFanDevice[] { device }, new FakeLogger());
        bool? disposedWhenStopped = null;

        Assert.Throws<ArgumentNullException>(() => runtime.StopIfOwnedBy(owner, null!));
        Assert.False(runtime.StopIfOwnedBy(new object(), () => disposedWhenStopped = false));
        Assert.False(device.IsDisposed);
        Assert.Null(disposedWhenStopped);

        Assert.True(runtime.StopIfOwnedBy(owner, () => disposedWhenStopped = device.IsDisposed));

        // The stop waits a bounded time for the loop; a starved one finishes after it, so its end is
        // waited for rather than assumed.
        Assert.True(SpinWait.SpinUntil(() => disposedWhenStopped.HasValue, TestWait.Eventually));
        Assert.True(device.IsDisposed);
        Assert.True(disposedWhenStopped);
    }

    [Fact]
    public void Wake_WithNothingRunning_IsANoOp() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());

        runtime.Wake();

        Assert.False(runtime.IsOwnedBy(new object()));
    }

    [Fact]
    public void TryTakeRefresh_OnlyTheRunningInstanceTakesIt_AtMostOnceEveryThirtySeconds() {
        var clock = new FakeClock();
        var runtime = new PluginRuntime(clock, new FakeRememberedControllerStore());
        var logger = new FakeLogger();
        object owner = new object();
        runtime.Start(owner, Array.Empty<IFanDevice>(), logger);

        Assert.False(runtime.TryTakeRefresh(owner, out _)); // nothing asked for

        runtime.RequestRefresh("first", logger);
        runtime.RequestRefresh("second", logger);
        Assert.False(runtime.TryTakeRefresh(new object(), out _)); // not the running instance
        Assert.True(runtime.TryTakeRefresh(owner, out string reason));
        Assert.Equal("first", reason);
        Assert.Single(logger.Messages, m => m.Contains("refresh wanted: first"));

        runtime.RequestRefresh("again", logger);
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.False(runtime.TryTakeRefresh(owner, out _));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(runtime.TryTakeRefresh(owner, out reason));
        Assert.Equal("again", reason);
    }

    [Fact]
    public void Process_IsOneSharedRuntime()
        => Assert.Same(PluginRuntime.Process, PluginRuntime.Process);

    [Fact]
    public void NullArgumentsThrow() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());

        Assert.Throws<ArgumentNullException>(() => new PluginRuntime(null!, new FakeRememberedControllerStore()));
        Assert.Throws<ArgumentNullException>(() => new PluginRuntime(new FakeClock(), null!));
        Assert.Throws<ArgumentNullException>(() => runtime.Restore(null!));
        Assert.Throws<ArgumentNullException>(() => runtime.Persist(null!));
        Assert.Throws<ArgumentNullException>(() => runtime.PersistIfDue(new object(), null!));
        Assert.Throws<ArgumentNullException>(() => runtime.Start(null!, Array.Empty<IFanDevice>(), new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() => runtime.Start(new object(), (IReadOnlyList<KeyValuePair<string, IFanDevice>>)null!, new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() => runtime.Start(null!, Array.Empty<KeyValuePair<string, IFanDevice>>(), new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() => runtime.Remember(null!, Remembered("a", 0)));
        Assert.Throws<ArgumentNullException>(() => runtime.Remember("a", null!));
        Assert.Throws<ArgumentNullException>(() => runtime.IndexFor(null!, new HashSet<int>()));
        Assert.Throws<ArgumentNullException>(() => runtime.IndexFor("a", null!));
        Assert.Throws<ArgumentNullException>(() => runtime.RequestRefresh(null!, new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() => runtime.RequestRefresh("a", null!));
    }

    [Fact]
    public void Restore_TakesWhatEarlierRunsSaved_OnceAProcess_AndLetsTheStaleGo() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        store.Stored.Add(new StoredController("fresh", Remembered("fresh", 0), clock.UtcNow - TimeSpan.FromDays(29)));
        store.Stored.Add(new StoredController("stale", Remembered("stale", 1), clock.UtcNow - TimeSpan.FromDays(31)));
        store.Stored.Add(new StoredController("newest", Remembered("newest", 3), clock.UtcNow));
        var runtime = new PluginRuntime(clock, store);
        var logger = new FakeLogger();

        runtime.Restore(logger);
        store.Stored.Add(new StoredController("later", Remembered("later", 2), clock.UtcNow));
        runtime.Restore(logger); // once a process

        Assert.NotNull(runtime.Recall("fresh"));
        Assert.Null(runtime.Recall("stale"));
        Assert.Null(runtime.Recall("later"));
        Assert.Single(logger.Messages, m => m.Contains("remembered 2 controller(s) from earlier runs; 1 not built for 30 days were let go"));
    }

    [Fact]
    public void Restore_LetsGoOfTheSensorsNotSeenFor30Days_OfAControllerItKeeps() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        ControllerPlan plan = new ControllerPlan(DeviceKind.UniFan, new LocatedDevice(0x0CF2, 0xA102, "a", null));
        var seen = new Dictionary<string, DateTime>(StringComparer.Ordinal) {
            ["fresh"] = clock.UtcNow - TimeSpan.FromDays(1),
            ["stale"] = clock.UtcNow - TimeSpan.FromDays(32), // 31 days before the controller was last built
        };
        store.Stored.Add(new StoredController(
            "a",
            new RememberedController(
                plan,
                0,
                new[] { new ChannelDescriptor("fresh", "n", "fresh/fan", "n"), new ChannelDescriptor("stale", "n", "stale/fan", "n") },
                Array.Empty<FanSpeedDescriptor>(),
                Array.Empty<TemperatureDescriptor>(),
                seen),
            clock.UtcNow - TimeSpan.FromDays(1)));
        var runtime = new PluginRuntime(clock, store);

        runtime.Restore(new FakeLogger());

        Assert.Equal(new[] { "fresh" }, runtime.Recall("a")!.Channels.Select(c => c.ControlId));
    }

    [Fact]
    public void Restore_KeepsWhatThisProcessAlreadyBuilt_AndIsQuietWithNothingSaved() {
        var store = new FakeRememberedControllerStore();
        var runtime = new PluginRuntime(new FakeClock(), store);
        RememberedController built = Remembered("a", 3);
        runtime.Remember("a", built);
        var logger = new FakeLogger();

        runtime.Restore(logger);

        Assert.Empty(logger.Messages);
        Assert.Same(built, runtime.Recall("a"));
    }

    // A scan that ran while the file could not be read numbered its controllers without it. When the
    // file is read, it wins: a controller keeps its saved index, and the sensors it saved are merged
    // with the ones the scan found.
    [Fact]
    public void Restore_ReadLate_KeepsASavedControllersIndex_AndEverySensorItSaved() {
        var clock = new FakeClock();
        var saved = new FakeRememberedControllerStore();
        saved.Stored.Add(new StoredController("a", Channels("a", 9, "LianLi/9/ch0/ctl", "LianLi/9/ch1/ctl"), clock.UtcNow));
        saved.Stored.Add(new StoredController("b", Channels("b", 4, "LianLi/4/ch0/ctl", "LianLi/4/ch1/ctl"), clock.UtcNow));
        var runtime = new PluginRuntime(clock, saved);
        _ = runtime.Remember("a", Channels("a", 3, "LianLi/3/ch0/ctl"));
        _ = runtime.Remember("b", Channels("b", 4, "LianLi/4/ch0/ctl"));

        runtime.Restore(new FakeLogger());

        Assert.Equal(9, runtime.Recall("a")!.Index);
        Assert.Equal(new[] { "LianLi/9/ch0/ctl", "LianLi/9/ch1/ctl" }, runtime.Recall("a")!.Channels.Select(c => c.ControlId));
        Assert.Equal(new[] { "LianLi/4/ch0/ctl", "LianLi/4/ch1/ctl" }, runtime.Recall("b")!.Channels.Select(c => c.ControlId));
        Assert.False(runtime.IsNew("a"));
    }

    // One the scan numbered onto a saved controller's index - that controller was late - is let go,
    // to be numbered again by the next scan, so the saved one's curves never move onto its fans.
    [Fact]
    public void Restore_ReadLate_LetsGoOfOneNumberedOntoASavedIndex() {
        var clock = new FakeClock();
        var saved = new FakeRememberedControllerStore();
        saved.Stored.Add(new StoredController("a", Channels("a", 0, "LianLi/0/ch0/ctl"), clock.UtcNow));
        saved.Stored.Add(new StoredController("b", Channels("b", 1, "LianLi/1/ch0/ctl"), clock.UtcNow));
        saved.Stored.Add(new StoredController("c", Channels("c", 5, "LianLi/5/ch0/ctl"), clock.UtcNow));
        var runtime = new PluginRuntime(clock, saved);
        _ = runtime.Remember("b", Channels("b", 0, "LianLi/0/ch0/ctl"));
        _ = runtime.Remember("new", Channels("new", 5, "LianLi/5/ch0/ctl"));
        var logger = new FakeLogger();

        runtime.Restore(logger);

        Assert.Equal(new[] { ("a", 0), ("b", 1), ("c", 5) }, runtime.Remembered().Select(e => (e.Key, e.Value.Index)));
        Assert.Contains("controller new was numbered 5 before the saved controllers could be read; it is numbered again at the next scan", logger.Messages);
    }

    // The numbering moves on only when the file is read after a scan numbered controllers without
    // it, and what a build under the earlier numbering reports is then not remembered.
    [Fact]
    public void NumberingEpoch_MovesOnWhenTheFileIsReadLate_AndRememberUnderRefusesTheOldOne() {
        var normal = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        normal.Restore(new FakeLogger());
        Assert.Equal(0, normal.NumberingEpoch);
        Assert.NotNull(normal.RememberUnder(0, "a", Remembered("a", 0)));

        var store = new FakeRememberedControllerStore { UnreadableLoads = 1 };
        var late = new PluginRuntime(new FakeClock(), store);
        late.Restore(new FakeLogger());
        _ = late.Remember("a", Remembered("a", 0));
        late.Restore(new FakeLogger());

        Assert.Equal(1, late.NumberingEpoch);
        Assert.Null(late.RememberUnder(0, "b", Remembered("b", 1)));
        Assert.Null(late.Recall("b"));
        Assert.NotNull(late.RememberUnder(1, "b", Remembered("b", 1)));
    }

    // A rebuild from an instance of the earlier numbering cannot claim its device after the late
    // read, so it never holds a guessed index the next scan would have to number around.
    [Fact]
    public void TryBeginBuildUnder_AnEarlierNumbering_ClaimsNothing() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore { UnreadableLoads = 1 };
        store.Stored.Add(new StoredController("b", Remembered("b", 0), clock.UtcNow));
        var runtime = new PluginRuntime(clock, store);
        runtime.Restore(new FakeLogger());
        _ = runtime.Remember("a", Remembered("a", 0));
        runtime.Restore(new FakeLogger());

        Assert.False(runtime.TryBeginBuildUnder(0, "a", 0));

        var taken = new HashSet<int>();
        Assert.NotEqual(0, runtime.IndexFor("a", taken));
        Assert.Equal(0, runtime.IndexFor("b", taken));
        Assert.True(runtime.TryBeginBuildUnder(1, "a", 1));
    }

    // What Load registered is published under the memory's lock and handed to each instance that remembers a
    // controller, so a claim and the publication are ordered: one remembered before is in the
    // memory Load reads after publishing, one remembered after is handed the published set.
    [Fact]
    public void Publish_KeepsWhatLoadRegistered_HandedToEveryClaimAfterIt_AndClearedWhenANewInstanceStarts() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        var registered = new Dictionary<string, string>(StringComparer.Ordinal) { ["LianLi/wa/ctl"] = "usb" };
        Assert.Null(runtime.Registered);
        Assert.NotNull(runtime.RememberUnder(0, "usb", Receiver("usb", 0, "LianLi/wa/ctl"), out _, out Dictionary<string, string>? before));
        Assert.Null(before);

        runtime.Publish(registered);

        Assert.Same(registered, runtime.Registered);
        Assert.NotNull(runtime.RememberUnder(0, "dongles", Pair("dongles", 1, "LianLi/wa/ctl"), out IReadOnlyCollection<string> claimed, out Dictionary<string, string>? after));
        Assert.Same(registered, after);
        Assert.Equal(new[] { "LianLi/wa/ctl" }, claimed);
        Assert.Throws<ArgumentNullException>(() => runtime.Publish(null!));

        runtime.Start(new object(), Array.Empty<IFanDevice>(), new FakeLogger());
        Assert.Null(runtime.Registered);
        runtime.Stop();
    }

    [Fact]
    public void IsBuilding_SaysWhetherABuildOfTheControllerIsRunning() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());

        Assert.False(runtime.IsBuilding("a"));
        Assert.True(runtime.TryBeginBuild("a", 0));
        Assert.True(runtime.IsBuilding("a"));
        runtime.EndBuild("a");
        Assert.False(runtime.IsBuilding("a"));
        Assert.Throws<ArgumentNullException>(() => runtime.IsBuilding(null!));
    }

    [Fact]
    public void RememberUnder_AnEarlierNumbering_RemembersNothing_AndTakesNothing() {
        var store = new FakeRememberedControllerStore { UnreadableLoads = 1 };
        var runtime = new PluginRuntime(new FakeClock(), store);
        var log = new FakeLogger();
        runtime.Restore(log);
        _ = runtime.Remember("usb", Receiver("usb", 0, "LianLi/wa/ctl", "LianLi/wa/f0/fan"));
        runtime.Restore(log); // read now: the numbering moves on

        Assert.Null(runtime.RememberUnder(0, "dongles", Pair("dongles", 1, "LianLi/wa/ctl", "LianLi/wa/f0/fan"), out IReadOnlyCollection<string> claimed, out _));
        Assert.Empty(claimed);
        Assert.Equal("usb", runtime.OwnerOf("LianLi/wa/ctl"));
    }

    // A stand-in's rebuild claims the device only for the instance that owns the worker, under the
    // current numbering, and while no other build has it; an instance that has stopped, or been
    // succeeded, claims nothing however late its rebuild thread gets here.
    [Fact]
    public void TryBeginRebuild_ClaimsOnlyForTheOwner_UnderTheCurrentNumbering_WhileNoOtherBuildHasTheDevice() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore { UnreadableLoads = 1 };
        store.Stored.Add(new StoredController("b", Remembered("b", 0), clock.UtcNow));
        var runtime = new PluginRuntime(clock, store);
        object owner = new object();
        Assert.Throws<ArgumentNullException>(() => runtime.TryBeginRebuild(null!, 0, "a", 0));
        Assert.False(runtime.TryBeginRebuild(owner, 0, "a", 0)); // nothing running

        runtime.Start(owner, Array.Empty<IFanDevice>(), new FakeLogger());
        Assert.True(runtime.TryBeginRebuild(owner, 0, "a", 0));
        Assert.False(runtime.TryBeginRebuild(owner, 0, "a", 0)); // that build still has it
        runtime.EndBuild("a");
        Assert.False(runtime.TryBeginRebuild(new object(), 0, "a", 0)); // another instance

        runtime.Restore(new FakeLogger());
        _ = runtime.Remember("a", Remembered("a", 0));
        runtime.Restore(new FakeLogger()); // the numbering moves on
        Assert.False(runtime.TryBeginRebuild(owner, 0, "a", 0));
        Assert.True(runtime.TryBeginRebuild(owner, 1, "a", 1));
        runtime.EndBuild("a");

        runtime.Stop();
        Assert.False(runtime.TryBeginRebuild(owner, 1, "a", 1));
        Assert.False(runtime.IsBuilding("a"));
    }

    private static RememberedController Channels(string path, int index, params string[] ids)
        => new RememberedController(Plan(path), index, new FakeFanDevice(ids), new FakeClock().UtcNow);

    // A first-run controller that moves to a new path in the same process is still new; one that has
    // had a sensor is not new again once a prune empties it.
    [Fact]
    public void IsNew_FollowsAMove_AndIsNotRegainedWhenASensorIsPruned() {
        var clock = new FakeClock();
        var runtime = new PluginRuntime(clock, new FakeRememberedControllerStore());
        runtime.Restore(new FakeLogger());
        _ = runtime.Remember("old", Sensorless("old", 0));

        Assert.Equal("old", runtime.TakeOverMoved(Plan("moved"), new HashSet<string> { "moved" }));
        Assert.True(runtime.IsNew("moved"));

        _ = runtime.Remember("had", Channels("had", 1, "LianLi/1/ch0/ctl"));
        clock.Advance(PluginRuntime.ForgetAfter + TimeSpan.FromDays(1));
        _ = runtime.Remember("had", Sensorless("had", 1));
        runtime.ForgetExpired(new FakeLogger());

        Assert.Empty(runtime.Recall("had")!.Channels);
        Assert.False(runtime.IsNew("had"));
    }

    [Fact]
    public void Persist_SavesEveryRememberedController_InIndexOrder_WithWhenItWasLastBuilt() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        var runtime = new PluginRuntime(clock, store);
        runtime.Restore(new FakeLogger());
        runtime.Remember("b", Remembered("b", 1));
        clock.Advance(TimeSpan.FromMinutes(5));
        runtime.Remember("a", Remembered("a", 0));

        runtime.Persist(new FakeLogger());

        Assert.Equal(new[] { "a", "b" }, store.Stored.Select(stored => stored.Key));
        Assert.Equal(clock.UtcNow, store.Stored[0].LastSeenUtc);
        Assert.Equal(clock.UtcNow - TimeSpan.FromMinutes(5), store.Stored[1].LastSeenUtc);
    }

    [Fact]
    public void TryTakeRefresh_AfterTheClockWentBack_IsNotHeldForTheJump() {
        var clock = new FakeClock();
        var runtime = new PluginRuntime(clock, new FakeRememberedControllerStore());
        object owner = new object();
        runtime.Start(owner, Array.Empty<IFanDevice>(), new FakeLogger());
        runtime.RequestRefresh("first", new FakeLogger());
        Assert.True(runtime.TryTakeRefresh(owner, out _));

        clock.Advance(TimeSpan.FromHours(-1));
        runtime.RequestRefresh("second", new FakeLogger());

        Assert.True(runtime.TryTakeRefresh(owner, out _));
    }

    [Fact]
    public void Tick_RunsOneTickOfTheRunningWorker_OnTheCallingThread() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()) { TicksByHandOnly = true };
        var device = new FakeFanDevice("c0");
        runtime.Start(new object(), new IFanDevice[] { device }, new FakeLogger());

        runtime.Tick();
        Assert.Equal(1, device.PollCount);
        runtime.Tick();

        Assert.Equal(2, device.PollCount);
        runtime.Stop();
    }

    // A test driving the plugin by hand has the worker built without its loops' threads: nothing
    // ticks but the test, however long it waits, and stopping the worker still releases every
    // controller, as it does a loop that never started.
    [Fact]
    public void TicksByHandOnly_StartsNoLoopThread_AndAStopStillReleasesTheControllers() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()) { TicksByHandOnly = true, WorkerTickIntervalMilliseconds = 1 };
        var device = new FakeFanDevice("c0");
        object owner = new object();
        runtime.Start(owner, new IFanDevice[] { device }, new FakeLogger());
        runtime.Wake();

        Thread.Sleep(200); // a started loop ticking every millisecond would have polled by now
        Assert.Equal(0, device.PollCount);
        bool stopped = false;
        Assert.True(runtime.StopIfOwnedBy(owner, () => stopped = true));

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref stopped), TestWait.Eventually));
        Assert.True(device.IsDisposed);
        Assert.Equal(0, device.PollCount);
    }

    [Fact]
    public void Tick_WithNoWorkerRunning_DoesNothing() {
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());

        runtime.Tick();

        Assert.False(runtime.IsOwnedBy(new object()));
    }

    // ---------- the window counts only time the plugin ran, and a controller let go keeps its index ----------

    // The newest time in what was saved is when this account's plugin last ran a scan that built
    // something: the weeks since (the machine off, or the app's window not opened while the service
    // ran) count for nothing, so nothing saved is let go for them and no controller is numbered anew.
    [Fact]
    public void Restore_AgesWhatWasSaved_FromTheNewestTimeInIt() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        store.Stored.Add(new StoredController("a", Remembered("a", 2), clock.UtcNow));
        store.Stored.Add(new StoredController("b", Remembered("b", 0), clock.UtcNow - TimeSpan.FromDays(5)));
        clock.Advance(TimeSpan.FromDays(40));
        var runtime = new PluginRuntime(clock, store);

        runtime.Restore(new FakeLogger());

        Assert.Equal(2, runtime.Recall("a")!.Index);
        Assert.Contains("LianLi/0/ch0/ctl", runtime.Recall("b")!.Ids);
        Assert.Equal(1, runtime.IndexFor("c", new HashSet<int>()));
        runtime.Persist(new FakeLogger());
        Assert.Equal(clock.UtcNow - TimeSpan.FromDays(5), store.Stored.Single(stored => stored.Key == "b").LastSeenUtc);

        // From here the time runs as the plugin runs: b goes 25 days on, a not until 30.
        clock.Advance(TimeSpan.FromDays(26));
        runtime.ForgetExpired(new FakeLogger());
        Assert.NotNull(runtime.Recall("a"));
        Assert.Null(runtime.Recall("b"));
    }

    // A controller gone for good while FanControl is started every day for weeks: each run saves
    // when it ran, so only the nights off are moved on and the thirty days of running let it go.
    // Aged from its own last time alone, it would be moved on to now at every start and kept for good.
    [Fact]
    public void Restore_AgesWhatWasSaved_FromWhenItWasSaved_SoAControllerGoneForGoodIsLetGoAcrossRestarts() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        store.Stored.Add(new StoredController("gone", Remembered("gone", 0), clock.UtcNow));
        store.SavedUtc = clock.UtcNow;

        for (int day = 0; day < 100 && store.Stored.Any(stored => stored.Key == "gone" && !stored.IsReservation); day++) {
            clock.Advance(TimeSpan.FromHours(14)); // the PC off overnight
            var runtime = new PluginRuntime(clock, store);
            runtime.Restore(new FakeLogger());
            runtime.Persist(new FakeLogger());
            clock.Advance(TimeSpan.FromHours(10)); // a day's running, the device never found
            runtime.ForgetExpired(new FakeLogger());
            runtime.Persist(new FakeLogger());     // as FanControl closes the plugin
        }

        StoredController gone = Assert.Single(store.Stored);
        Assert.True(gone.IsReservation, "let go, its index kept");
        Assert.Equal(clock.UtcNow, store.SavedUtc);
    }

    // As above, but FanControl ends every session without closing the plugin (Windows shutting it
    // down with it running): the saves made about once an hour while it runs keep the time in the
    // file within an hour of the end, so the controller is still let go.
    [Fact]
    public void Restore_AgesWhatWasSaved_WhenEverySessionEndsWithoutClose_FromTheLastHourlySave() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        store.Stored.Add(new StoredController("gone", Remembered("gone", 0), clock.UtcNow));
        store.SavedUtc = clock.UtcNow;
        var owner = new object();

        for (int day = 0; day < 100 && store.Stored.Any(stored => stored.Key == "gone" && !stored.IsReservation); day++) {
            clock.Advance(TimeSpan.FromHours(14)); // the PC off overnight
            var runtime = new PluginRuntime(clock, store) { TicksByHandOnly = true };
            runtime.Restore(new FakeLogger());
            runtime.Persist(new FakeLogger());     // the start's scan
            runtime.Start(owner, Array.Empty<IFanDevice>(), new FakeLogger());
            for (int minute = 0; minute < 10 * 60; minute++) {
                clock.Advance(TimeSpan.FromMinutes(1)); // a day's running, the device never found
                runtime.PersistIfDue(owner, new FakeLogger());
            }

            runtime.ForgetExpired(new FakeLogger());
            runtime.Stop();                        // ended without Close: nothing saved
        }

        Assert.True(Assert.Single(store.Stored).IsReservation, "let go, its index kept");
    }

    // A PC used for forty minutes at a time and shut down with FanControl running, which never
    // closes the plugin: the saves made every quarter of an hour still count most of each session, so
    // a controller gone for good is let go. Saved once an hour, no session would ever count.
    [Fact]
    public void Restore_AgesWhatWasSaved_WhenEverySessionLastsFortyMinutes_AndEndsWithoutClose() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        store.Stored.Add(new StoredController("gone", Remembered("gone", 0), clock.UtcNow));
        store.SavedUtc = clock.UtcNow;
        var owner = new object();

        for (int session = 0; session < 3000 && store.Stored.Any(stored => stored.Key == "gone" && !stored.IsReservation); session++) {
            clock.Advance(TimeSpan.FromHours(5)); // the PC off between sessions
            var runtime = new PluginRuntime(clock, store) { TicksByHandOnly = true };
            runtime.Restore(new FakeLogger());
            runtime.Persist(new FakeLogger());     // the start's scan
            runtime.Start(owner, Array.Empty<IFanDevice>(), new FakeLogger());
            for (int minute = 0; minute < 40; minute++) {
                clock.Advance(TimeSpan.FromMinutes(1)); // the device never found
                runtime.PersistIfDue(owner, new FakeLogger());
            }

            runtime.ForgetExpired(new FakeLogger());
            runtime.Stop();                        // ended without Close: nothing saved
        }

        Assert.True(Assert.Single(store.Stored).IsReservation, "let go, its index kept");
    }

    // A FanControl left running for longer than the thirty days: each save made while it runs marks
    // the controllers the worker drives whose last poll went through as seen, with the sensors their
    // latest build reported, so they are kept. A controller whose device stopped answering, a stand-in
    // that has not reached its controller, one remembered only from the file, and a sensor another
    // controller has claimed since are left to age; one not remembered at all is not added.
    [Fact]
    public void PersistIfDue_MarksOnlyTheRunningControllersThatAnswer_AsSeen() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        store.Stored.Add(new StoredController("file", Remembered("file", 5), clock.UtcNow));
        store.SavedUtc = clock.UtcNow;
        var runtime = new PluginRuntime(clock, store) { TicksByHandOnly = true };
        var owner = new object();
        runtime.Restore(new FakeLogger());
        runtime.PersistIfDue(owner, new FakeLogger()); // read, but nothing running: nothing saved
        Assert.Equal(0, store.Saves);

        var answering = new FakeFanDevice(new[] { "LianLi/0/ch0/ctl", "LianLi/0/ch1/ctl" }, Array.Empty<string>());
        var silent = new FakeFanDevice(new[] { "LianLi/1/ch0/ctl" }, Array.Empty<string>()) { PollFault = new System.IO.IOException("gone") };
        var waiting = new ReconnectingFanDevice(
            2,
            new[] { new ChannelDescriptor("LianLi/2/ch0/ctl", "c", "LianLi/2/ch0/fan", "f") },
            Array.Empty<FanSpeedDescriptor>(),
            Array.Empty<TemperatureDescriptor>(),
            () => throw new System.IO.IOException("not there"),
            new FakeLogger(),
            _ => { },
            new FakeDeviceCallClock());
        var aroundBuilt = new FakeFanDevice(new[] { "LianLi/3/ch0/ctl" }, Array.Empty<string>());
        var around = ReconnectingFanDevice.Around(
            aroundBuilt,
            3,
            new[] { aroundBuilt.Describe(0) },
            Array.Empty<FanSpeedDescriptor>(),
            Array.Empty<TemperatureDescriptor>(),
            () => aroundBuilt,
            new FakeLogger());
        var fromFile = new FakeFanDevice(new[] { "LianLi/5/ch0/ctl" }, Array.Empty<string>());
        var unremembered = new FakeFanDevice(new[] { "LianLi/6/ch0/ctl" }, Array.Empty<string>());
        _ = runtime.Remember("a", new RememberedController(Plan("a"), 0, answering, clock.UtcNow));
        _ = runtime.Remember("b", new RememberedController(Plan("b"), 1, silent, clock.UtcNow));
        _ = runtime.Remember("c", new RememberedController(Plan("c"), 2, waiting, clock.UtcNow));
        _ = runtime.Remember("d", new RememberedController(Plan("d"), 3, around, clock.UtcNow));
        _ = runtime.Remember("claimer", new RememberedController(Plan("claimer"), 4, new FakeFanDevice("LianLi/0/ch1/ctl"), clock.UtcNow));
        runtime.Start(
            owner,
            new[] {
                new KeyValuePair<string, IFanDevice>("a", answering),
                new KeyValuePair<string, IFanDevice>("b", silent),
                new KeyValuePair<string, IFanDevice>("c", waiting),
                new KeyValuePair<string, IFanDevice>("d", around),
                new KeyValuePair<string, IFanDevice>("file", fromFile),
                new KeyValuePair<string, IFanDevice>("unremembered", unremembered),
            },
            new FakeLogger());
        runtime.Tick();

        for (int day = 0; day < 40; day++) {
            clock.Advance(TimeSpan.FromDays(1));
            runtime.Tick();
            runtime.PersistIfDue(owner, new FakeLogger());
        }

        runtime.ForgetExpired(new FakeLogger());
        runtime.Stop();

        RememberedController kept = runtime.Recall("a")!;
        Assert.Equal(new[] { "LianLi/0/ch0/ctl", "LianLi/0/ch0/ctl/fan" }, kept.Ids); // ch1 is the claimer's
        Assert.All(kept.Ids, id => Assert.Equal(clock.UtcNow, kept.LastSeenUtc(id)));
        Assert.NotNull(runtime.Recall("d"));
        Assert.Null(runtime.Recall("b"));
        Assert.Null(runtime.Recall("c"));
        Assert.Null(runtime.Recall("file"));
        Assert.Null(runtime.Recall("claimer"));
        Assert.Null(runtime.Recall("unremembered")); // not remembered by being marked
    }

    // A worker running while the saved controllers could not be read (the file held by another
    // process at the start) has nothing to save over the file yet: nothing is saved and nothing said.
    [Fact]
    public void PersistIfDue_WhileTheSavedOnesCouldNotBeRead_SavesNothing_AndSaysNothing() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore { UnreadableLoads = 1 };
        var runtime = new PluginRuntime(clock, store) { TicksByHandOnly = true };
        var log = new FakeLogger();
        var owner = new object();
        runtime.Restore(new FakeLogger());
        runtime.Start(owner, Array.Empty<IFanDevice>(), new FakeLogger());

        runtime.PersistIfDue(owner, log);

        Assert.Equal(0, store.Saves);
        Assert.Empty(log.Messages);
        runtime.Stop();
    }

    // A save while running is made at most once an interval, only by the instance running the
    // controllers; one that fails is logged once, not at every interval, and once when saves go through again.
    [Fact]
    public void PersistIfDue_SavesAtMostOnceAnInterval_LoggingAFailureOnceAndItsEnd() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        var runtime = new PluginRuntime(clock, store) { TicksByHandOnly = true };
        var log = new FakeLogger();
        var owner = new object();
        runtime.PersistIfDue(owner, log); // nothing read yet: nothing saved, nothing said
        runtime.Restore(new FakeLogger());
        runtime.Start(owner, Array.Empty<IFanDevice>(), new FakeLogger());
        runtime.PersistIfDue(new object(), log);
        Assert.Equal(0, store.Saves);

        runtime.PersistIfDue(owner, log);
        runtime.PersistIfDue(owner, log);
        Assert.Equal(1, store.Saves);

        store.FailSaves = true;
        for (int hour = 0; hour < 5; hour++) {
            clock.Advance(PluginRuntime.SaveWhileRunningInterval);
            runtime.PersistIfDue(owner, log);
            runtime.PersistIfDue(owner, log);
        }

        store.FailSaves = false;
        clock.Advance(PluginRuntime.SaveWhileRunningInterval);
        runtime.PersistIfDue(owner, log);

        Assert.Equal(2, store.Saves);
        Assert.Equal(new[] { "remembered controllers not saved: simulated failure", "remembered controllers saved again" }, log.Messages);
        runtime.Stop();
    }

    // FanControl's Update runs PersistIfDue holding the lock over every device it drives. With no
    // save due it returns at once, even while another thread (a worker remembering a sensor, a late
    // build) is inside a save, a file write flushed to disk that a stalled disk can hold for seconds.
    [Fact]
    public void PersistIfDue_WithNoSaveDue_DoesNotWaitForAnotherThreadsSave() {
        var store = new FakeRememberedControllerStore();
        var runtime = new PluginRuntime(new FakeClock(), store) { TicksByHandOnly = true };
        var log = new FakeLogger();
        var owner = new object();
        runtime.Restore(log);
        runtime.Start(owner, new[] { new KeyValuePair<string, IFanDevice>("a", new FakeFanDevice("c0")) }, log);
        runtime.Persist(log); // saved just now: nothing is due for a quarter of an hour
        using var inSave = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        store.DuringSave = () => {
            inSave.Set();
            release.Wait();
        };
        var saver = new Thread(() => runtime.Persist(log));
        saver.Start();
        Assert.True(inSave.Wait(TestWait.Eventually, TestContext.Current.CancellationToken));

        var update = new Thread(() => runtime.PersistIfDue(owner, log));
        update.Start();
        // Update must return while the other thread's write is still held: one that waited for it
        // would wait until the release below, which comes only after this bound.
        bool returnedWhileTheSaveRan = update.Join(TestWait.Eventually);

        release.Set();
        saver.Join();
        update.Join();
        runtime.Stop();
        Assert.True(returnedWhileTheSaveRan, "PersistIfDue was still blocked behind another thread's save, with no save due");
        Assert.Equal(2, store.Saves);
    }

    // A save is due, but another thread is inside one: Update skips its own rather than wait for that
    // write, since the save in flight is as new as its own would be and starts the interval again.
    [Fact]
    public void PersistIfDue_WhileAnotherThreadSaves_SkipsItsOwnSave_WithoutWaiting() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        var runtime = new PluginRuntime(clock, store) { TicksByHandOnly = true };
        var log = new FakeLogger();
        var owner = new object();
        runtime.Restore(log);
        runtime.Start(owner, new[] { new KeyValuePair<string, IFanDevice>("a", new FakeFanDevice("c0")) }, log);
        using var inSave = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        store.DuringSave = () => {
            inSave.Set();
            release.Wait();
        };
        var saver = new Thread(() => runtime.Persist(log));
        saver.Start();
        Assert.True(inSave.Wait(TestWait.Eventually, TestContext.Current.CancellationToken));
        clock.Advance(PluginRuntime.SaveWhileRunningInterval); // due by the time of the save in flight

        var update = new Thread(() => runtime.PersistIfDue(owner, log));
        update.Start();
        // Update must return while the other thread's write is still held: one that waited for it
        // would wait until the release below, which comes only after this bound.
        bool returnedWhileTheSaveRan = update.Join(TestWait.Eventually);

        release.Set();
        saver.Join();
        update.Join();
        runtime.Stop();
        Assert.True(returnedWhileTheSaveRan, "PersistIfDue was still blocked behind another thread's save");
        Assert.Equal(1, store.Saves);
        Assert.Empty(log.Messages);
    }

    // A save is due when Update looks, and another thread saves before Update reaches the gate: the
    // save that landed starts the interval again, so Update does not write the file a second time.
    [Fact]
    public void PersistIfDue_WhenAnotherThreadSavesAfterItFoundASaveDue_DoesNotSaveAgain() {
        var clock = new FakeClock();
        var hooked = new ClockWithHook(clock);
        var store = new FakeRememberedControllerStore();
        var runtime = new PluginRuntime(hooked, store) { TicksByHandOnly = true };
        var log = new FakeLogger();
        var owner = new object();
        runtime.Restore(log);
        runtime.Start(owner, new[] { new KeyValuePair<string, IFanDevice>("a", new FakeFanDevice("c0")) }, log);
        runtime.Persist(log);
        clock.Advance(PluginRuntime.SaveWhileRunningInterval);

        // Update's first read of the clock is the check that finds the save due, made with the time
        // of the last save already read; the other thread saves inside that read.
        hooked.RunOnRead(1, () => {
            var saver = new Thread(() => runtime.Persist(log));
            saver.Start();
            Assert.True(saver.Join(TestWait.Eventually));
        });
        runtime.PersistIfDue(owner, log);

        runtime.Stop();
        Assert.Equal(2, store.Saves);
    }

    // Restore marks the saved controllers as read, so saves go through again, only inside the lock
    // that merges them in: a save from another thread while Restore runs (a late build, a stand-in's
    // adoption, a loop that outlived its stop) either is refused or writes the file with them, never
    // the memory without them over the file. The file was unreadable at the first Initialize (the
    // only way a plugin thread runs before it has been read), and that scan built "b". The save is
    // made from the store's own load, after the file is read and before Restore merges it.
    [Fact]
    public void Restore_ASaveFromAnotherThreadWhileItRuns_NeverWritesTheFileWithoutWhatTheFileHeld() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore { UnreadableLoads = 1 };
        store.Stored.Add(new StoredController("a", Remembered("a", 0), clock.UtcNow));
        var runtime = new PluginRuntime(clock, store);
        var log = new FakeLogger();
        runtime.Restore(log);
        _ = runtime.Remember("b", Remembered("b", 1));
        bool savedBetweenReadAndMerge = false;
        int savesMidRestore = -1;
        store.AfterRead = () => {
            store.AfterRead = null;
            var late = new Thread(() => runtime.Persist(log));
            late.Start();
            Assert.True(late.Join(TestWait.Eventually));
            savesMidRestore = store.Saves;
            savedBetweenReadAndMerge = true;
        };

        runtime.Restore(log);

        // The save between the read and the merge was refused, so the file still holds "a".
        Assert.True(savedBetweenReadAndMerge);
        Assert.Equal(0, savesMidRestore);
        Assert.Equal(new[] { "a" }, store.Snapshot().Select(c => c.Key));
        runtime.Persist(log);
        Assert.Equal(new[] { "a", "b" }, store.Snapshot().Select(c => c.Key));
    }

    // A file an earlier version saved has no time of its own and is aged from its newest controller
    // time, as before; one with a saved time is aged from that, however old its controllers are.
    [Fact]
    public void Restore_AgesFromTheSavedTime_WhenTheFileHasOne() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        store.Stored.Add(new StoredController("a", Remembered("a", 0), clock.UtcNow - TimeSpan.FromDays(29)));
        store.SavedUtc = clock.UtcNow;
        clock.Advance(TimeSpan.FromDays(100));
        var runtime = new PluginRuntime(clock, store);

        runtime.Restore(new FakeLogger());
        clock.Advance(TimeSpan.FromDays(2));
        runtime.ForgetExpired(new FakeLogger());

        Assert.Null(runtime.Recall("a"));
    }

    // A controller time at the end of the calendar (a damaged file) beside a sane saved time: moved
    // on by the weeks off it would throw out of Initialize into FanControl at every start. It is taken
    // as now, and the rest are not moved on, since the latest time in the file is taken as the last run.
    [Fact]
    public void Restore_OfAControllerSeenInTheYear9999_DoesNotThrow_AndMovesNothingPastNow() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        store.Stored.Add(new StoredController("damaged", Remembered("damaged", 0), DateTime.MaxValue));
        store.Stored.Add(new StoredController("a", Remembered("a", 1), clock.UtcNow - TimeSpan.FromDays(20)));
        store.SavedUtc = clock.UtcNow;
        clock.Advance(TimeSpan.FromDays(40));
        var runtime = new PluginRuntime(clock, store);

        runtime.Restore(new FakeLogger());
        runtime.Persist(new FakeLogger());

        Assert.Equal(clock.UtcNow, store.Stored.Single(stored => stored.Key == "damaged").LastSeenUtc);
        Assert.Equal(clock.UtcNow - TimeSpan.FromDays(60), store.Stored.Single(stored => stored.Key == "a").LastSeenUtc);
        clock.Advance(PluginRuntime.ForgetAfter + TimeSpan.FromDays(1));
        runtime.ForgetExpired(new FakeLogger());
        Assert.Null(runtime.Recall("damaged"));
    }

    // A file saved on a boot with the clock years back, its controllers seen with the right clock
    // before: aged from that saved time, a controller missing for good would be moved years into the
    // future and kept for years. The later controller time is taken as the last run instead.
    [Fact]
    public void Restore_OfAFileSavedWithTheClockYearsBack_AgesFromItsNewestControllerTime() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        store.Stored.Add(new StoredController("gone", Remembered("gone", 0), clock.UtcNow - TimeSpan.FromDays(25)));
        store.Stored.Add(new StoredController("a", Remembered("a", 1), clock.UtcNow));
        store.SavedUtc = clock.UtcNow - TimeSpan.FromDays(7 * 365);
        clock.Advance(TimeSpan.FromDays(3));
        var runtime = new PluginRuntime(clock, store);

        runtime.Restore(new FakeLogger());
        runtime.Persist(new FakeLogger());

        Assert.All(store.Stored, stored => Assert.True(stored.LastSeenUtc <= clock.UtcNow, stored.Key + " is not in the future"));
        Assert.Equal(clock.UtcNow - TimeSpan.FromDays(25), store.Stored.Single(stored => stored.Key == "gone").LastSeenUtc);
        clock.Advance(TimeSpan.FromDays(6));
        runtime.ForgetExpired(new FakeLogger());
        Assert.Null(runtime.Recall("gone"));
    }

    // A newest time after now means the clock went back since it was saved: nothing is moved on, and
    // the time after now is brought back to now, so that controller is kept a whole window from now.
    [Fact]
    public void Restore_WithTheClockBehindWhatWasSaved_MovesNothingOn_AndBringsATimeAfterNowBackToNow() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        store.Stored.Add(new StoredController("ahead", Remembered("ahead", 0), clock.UtcNow + TimeSpan.FromDays(1)));
        store.Stored.Add(new StoredController("stale", Remembered("stale", 1), clock.UtcNow - TimeSpan.FromDays(31)));
        var runtime = new PluginRuntime(clock, store);

        runtime.Restore(new FakeLogger());

        Assert.NotNull(runtime.Recall("ahead"));
        Assert.Null(runtime.Recall("stale"));
        Assert.Equal(2, runtime.IndexFor("new", new HashSet<int>())); // 1 is kept for stale
        runtime.Persist(new FakeLogger());
        Assert.Equal(clock.UtcNow, store.Stored.Single(stored => stored.Key == "ahead").LastSeenUtc);
        Assert.Equal(clock.UtcNow - TimeSpan.FromDays(31), store.Stored.Single(stored => stored.Key == "stale").LastSeenUtc);
    }

    // The wired sensor ids carry the index, so a controller let go keeps its number: one that comes
    // back gets it again, and a new one never takes it meanwhile.
    [Fact]
    public void ForgetExpired_KeepsTheIndexOfWhatItLetsGo_ForItAlone() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        var runtime = new PluginRuntime(clock, store);
        runtime.Restore(new FakeLogger());
        _ = runtime.Remember("a", Remembered("a", 0));
        _ = runtime.Remember("b", Remembered("b", 1));
        clock.Advance(PluginRuntime.ForgetAfter + TimeSpan.FromDays(1));
        _ = runtime.Remember("b", Remembered("b", 1));

        runtime.ForgetExpired(new FakeLogger());

        Assert.Null(runtime.Recall("a"));
        Assert.Equal(2, runtime.IndexFor("new", new HashSet<int>()));
        runtime.Persist(new FakeLogger());
        StoredController kept = store.Stored.Single(stored => stored.IsReservation);
        Assert.Equal("a", kept.Key);
        Assert.Equal(0, kept.Controller.Index);
        Assert.Empty(kept.Controller.Ids);

        Assert.Equal(0, runtime.IndexFor("a", new HashSet<int>()));
        Assert.NotEqual(0, runtime.IndexFor("a", new HashSet<int> { 0 })); // already taken: a free one
        _ = runtime.Remember("a", Remembered("a", 0));
        runtime.Persist(new FakeLogger());
        Assert.DoesNotContain(store.Stored, stored => stored.IsReservation);
    }

    // A kept index is read back with the rest, and is not stood in for. One that a remembered
    // controller, or an earlier kept index, has is not kept, and neither is one under the key of a
    // controller still remembered.
    [Fact]
    public void Restore_KeepsTheIndicesSaved_UnlessAnotherControllerHasThem() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        store.Stored.Add(new StoredController("a", Remembered("a", 0), clock.UtcNow));
        store.Stored.Add(new StoredController("a", Remembered("a", 5), clock.UtcNow, isReservation: true));
        store.Stored.Add(new StoredController("b", Remembered("b", 0), clock.UtcNow, isReservation: true));
        store.Stored.Add(new StoredController("c", Remembered("c", 2), clock.UtcNow, isReservation: true));
        store.Stored.Add(new StoredController("d", Remembered("d", 2), clock.UtcNow, isReservation: true));
        var runtime = new PluginRuntime(clock, store);

        runtime.Restore(new FakeLogger());

        Assert.Equal(new[] { "a" }, runtime.Remembered().Select(entry => entry.Key));
        Assert.Equal(2, runtime.IndexFor("c", new HashSet<int>()));
        Assert.Equal(1, runtime.IndexFor("d", new HashSet<int>()));
        Assert.Equal(1, runtime.IndexFor("b", new HashSet<int>()));
    }

    // A file holding only kept indices has no time to age from: nothing is moved.
    [Fact]
    public void Restore_OfOnlyKeptIndices_KeepsThem() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        store.Stored.Add(new StoredController("a", Remembered("a", 0), clock.UtcNow - TimeSpan.FromDays(400), isReservation: true));
        var runtime = new PluginRuntime(clock, store);

        runtime.Restore(new FakeLogger());

        Assert.Equal(0, runtime.RememberedCount);
        Assert.Equal(1, runtime.IndexFor("new", new HashSet<int>()));
        Assert.Equal(0, runtime.IndexFor("a", new HashSet<int>()));
    }

    // A scan that ran while the file could not be read numbered without it. One it numbered onto an
    // index the file keeps for another controller is let go, to be numbered again; the controller
    // the index is kept for, built at it, is that controller back.
    [Fact]
    public void Restore_ReadLate_LetsGoOfOneNumberedOntoAnotherControllersKeptIndex() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore { UnreadableLoads = 1 };
        store.Stored.Add(new StoredController("gone", Remembered("gone", 0), clock.UtcNow, isReservation: true));
        store.Stored.Add(new StoredController("back", Remembered("back", 1), clock.UtcNow, isReservation: true));
        store.Stored.Add(new StoredController("moved", Remembered("moved", 3), clock.UtcNow, isReservation: true));
        var runtime = new PluginRuntime(clock, store);
        var logger = new FakeLogger();
        runtime.Restore(logger);
        _ = runtime.Remember("guess", Remembered("guess", 0));
        _ = runtime.Remember("back", Remembered("back", 1));
        _ = runtime.Remember("moved", Remembered("moved", 2));

        runtime.Restore(logger);

        Assert.Null(runtime.Recall("guess"));
        Assert.Contains("controller guess was numbered 0 before the saved controllers could be read; it is numbered again at the next scan", logger.Messages);
        Assert.Equal(1, runtime.Recall("back")!.Index);
        Assert.Equal(2, runtime.Recall("moved")!.Index);
        Assert.Equal(4, runtime.IndexFor("guess", new HashSet<int> { 3 })); // 0 kept for gone, 1 and 2 remembered
        runtime.Persist(logger);
        Assert.Equal(new[] { "gone" }, store.Stored.Where(stored => stored.IsReservation).Select(stored => stored.Key));
    }

    // A sensor id belongs to one controller. A file that gives one to two (not one this writes, or
    // a merge of a file read late) leaves it with the controller seen last, the lower index on a tie,
    // and OwnerOf and Owners give the same owner for every id.
    [Fact]
    public void Restore_ASensorRememberedUnderTwoControllers_IsLeftWithTheOneSeenLast() {
        var clock = new FakeClock();
        var store = new FakeRememberedControllerStore();
        store.Stored.Add(new StoredController("older", Pair("older", 0, "LianLi/wa/ctl", "LianLi/wb/ctl"), clock.UtcNow - TimeSpan.FromHours(1)));
        store.Stored.Add(new StoredController("newer", Receiver("newer", 1, "LianLi/wa/ctl"), clock.UtcNow));
        store.Stored.Add(new StoredController("tie", Receiver("tie", 2, "LianLi/wa/ctl"), clock.UtcNow));
        var runtime = new PluginRuntime(clock, store);
        var logger = new FakeLogger();

        runtime.Restore(logger);

        Assert.Equal(new[] { "LianLi/wb/ctl" }, runtime.Recall("older")!.Ids);
        Assert.Equal(new[] { "LianLi/wa/ctl" }, runtime.Recall("newer")!.Ids);
        Assert.Empty(runtime.Recall("tie")!.Ids);
        Assert.Contains("remembered controller older let go of 1 sensor(s) another controller seen later also had: LianLi/wa/ctl", logger.Messages);
        Dictionary<string, string> owners = runtime.Owners();
        Assert.All(owners, owner => Assert.Equal(runtime.OwnerOf(owner.Key), owner.Value));
        Assert.Equal("newer", owners["LianLi/wa/ctl"]);
    }
}
