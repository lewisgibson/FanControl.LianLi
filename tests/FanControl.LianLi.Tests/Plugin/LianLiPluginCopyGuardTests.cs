using System;
using System.IO;
using System.Linq;
using System.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

/// <summary>
/// The plugin when FanControl has loaded another copy of it: a copy that is not the one driving the
/// fans registers nothing, opens nothing and stops whatever it was running, and takes over again
/// once it is the only copy.
/// </summary>
public class LianLiPluginCopyGuardTests {
    private static readonly string OwnPath = Path.Combine(Path.GetTempPath(), "lianli-plugin-guard", "FanControl.LianLi.dll");
    private static readonly string NewerPath = Path.Combine(Path.GetTempPath(), "lianli-plugin-guard", "FanControl.LianLi-Argb.dll");

    private readonly FakeLogger _log = new FakeLogger();
    private readonly FakePluginCopyScanner _scanner = new FakePluginCopyScanner(new PluginCopy(OwnPath, new Version(1, 1, 40), hasGuard: true));
    private readonly FakePluginCopyClaim _claim = new FakePluginCopyClaim();
    private readonly FakePluginFileSystem _files = new FakePluginFileSystem();
    private readonly PluginCopyGuard _guard;
    private readonly PluginRuntime _runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());

    public LianLiPluginCopyGuardTests() {
        _guard = new PluginCopyGuard(_scanner, _files, _claim);
    }

    private static LocatedDevice Sli(int index) => new LocatedDevice(0x0CF2, 0xA102, "fake/" + index, null);

    private LianLiPlugin NewPlugin(FakeEnumerator enumerator)
        => PluginFixture.NewPlugin(enumerator, _runtime, _log, guard: _guard);

    // A newer copy that is driving the fans: one with the guard holding the claim, or one without
    // it whose file FanControl still loads.
    private void NewerCopyLoaded(bool hasGuard = true) {
        _scanner.Copies.Add(new PluginCopy(NewerPath, new Version(1, 1, 41), hasGuard));
        _files.Add(NewerPath, DateTime.UtcNow);
        _claim.HeldElsewhere = hasGuard;
    }

    [Fact]
    public void Initialize_WhileANewerCopyIsLoaded_RegistersNothingAndOpensNothing() {
        NewerCopyLoaded();
        var enumerator = new FakeEnumerator(Sli(0));
        using LianLiPlugin plugin = NewPlugin(enumerator);
        var refreshes = 0;
        plugin.RefreshRequested += () => refreshes++;

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);
        plugin.Update();
        plugin.Close();

        Assert.Empty(container.ControlSensors);
        Assert.Empty(container.FanSensors);
        Assert.Empty(container.TempSensors);
        Assert.Empty(enumerator.OpenedPaths);
        Assert.Equal(0, refreshes);
        Assert.False(_claim.Held);
        Assert.Contains(_log.Messages, message => message.Contains("stays idle: the copy at " + NewerPath, StringComparison.Ordinal));
    }

    [Fact]
    public void Initialize_WhenANewerCopyAppears_StopsWhatThisCopyWasRunning_AndTakesOverWhenItIsGone() {
        var enumerator = new FakeEnumerator(Sli(0));
        using LianLiPlugin first = NewPlugin(enumerator);
        first.Initialize();
        var registered = new FakeSensorsContainer();
        first.Load(registered);
        Assert.Equal(4, registered.ControlSensors.Count);
        Assert.True(_runtime.IsOwnedBy(first));

        // FanControl refreshes with a newer copy loaded beside this one, which never steps aside.
        NewerCopyLoaded(hasGuard: false);
        using LianLiPlugin second = NewPlugin(enumerator);
        second.Initialize();
        var idle = new FakeSensorsContainer();
        second.Load(idle);

        Assert.False(_runtime.IsOwnedBy(first));
        Assert.False(_claim.Held);
        Assert.Empty(idle.ControlSensors);

        // And refreshes again once it is the only copy.
        _scanner.Copies.Clear();
        _claim.HeldElsewhere = false;
        using LianLiPlugin third = NewPlugin(enumerator);
        third.Initialize();
        var back = new FakeSensorsContainer();
        third.Load(back);

        Assert.Equal(4, back.ControlSensors.Count);
        Assert.True(_claim.Held);
        Assert.Contains(_log.Messages, message => message.Contains("now drives the fans", StringComparison.Ordinal));
    }

    [Fact]
    public void Initialize_AfterClose_TakesTheClaimAgain() {
        var enumerator = new FakeEnumerator(Sli(0));
        using LianLiPlugin plugin = NewPlugin(enumerator);

        plugin.Initialize();
        Assert.True(_claim.Held);
        plugin.Close();
        Assert.False(_claim.Held);

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.True(_claim.Held);
        Assert.Equal(4, container.ControlSensors.Count);
    }

    [Fact]
    public void Initialize_WhenTheCheckForAnotherCopyFails_LogsItAndDrivesTheFans() {
        _scanner.Failure = new InvalidOperationException("scan failed");
        var enumerator = new FakeEnumerator(Sli(0));
        using LianLiPlugin plugin = NewPlugin(enumerator);

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Equal(4, container.ControlSensors.Count);
        Assert.Contains(_log.Messages, message => message.Contains("could not check for another copy of the plugin, so this copy drives the fans", StringComparison.Ordinal)
            && message.Contains("scan failed", StringComparison.Ordinal));
    }

    [Fact]
    public void Update_WhenANewerCopyRenamesThisDrivingCopyAway_AsksFanControlForARefresh() {
        // The newer copy was loaded but had not started when this one took the fans.
        _files.Add(OwnPath, DateTime.UtcNow);
        _scanner.Copies.Add(new PluginCopy(NewerPath, new Version(1, 1, 41), hasGuard: true));
        var enumerator = new FakeEnumerator(Sli(0));
        using LianLiPlugin plugin = NewPlugin(enumerator);
        var refreshes = 0;
        plugin.RefreshRequested += () => refreshes++;
        plugin.Initialize();
        plugin.Load(new FakeSensorsContainer());

        plugin.Update();
        Assert.Equal(0, refreshes);

        _files.Move(OwnPath, OwnPath + PluginCopyGuard.RemovedSuffix);
        plugin.Update();
        plugin.Update();

        Assert.Equal(1, refreshes);
        Assert.Contains(_log.Messages, message => message.Contains("a newer copy of the plugin removed this copy's file", StringComparison.Ordinal));
    }
    // Two copies in one FanControl process, each its own assembly with its own runtime, sharing the
    // driving claim as two copies share the named semaphore. FanControl creates the older copy first;
    // it takes the claim and no device answers on that pass. FanControl closes only an instance that
    // registered a sensor (and hears its refresh only then), so an older copy that registered nothing
    // would hold the claim for good once the newer copy has renamed its file away: FanControl never
    // creates it again, and the newer copy would stay idle at every refresh until a restart. Holding
    // the claim beside another copy, it registers the placeholder instead, so FanControl closes it at
    // the next refresh, which it asks for once its file is gone, and the newer copy takes over.
    [Fact]
    public void Load_ACopyDrivingBesideAnotherWithNothingToRegister_RegistersThePlaceholder_SoTheOtherTakesOverAtTheNextRefresh() {
        string plugins = Path.Combine(Path.GetTempPath(), "lianli-plugin-guard-two", "FanControl", "Plugins");
        string winnerPath = Path.Combine(plugins, "LianLi-Argb", "FanControl.LianLi-Argb.dll");
        string loserPath = Path.Combine(plugins, "FanControl.LianLi.Argb.dll");
        var files = new FakePluginFileSystem();
        files.Add(loserPath, DateTime.UtcNow - TimeSpan.FromDays(16));
        files.Add(winnerPath, DateTime.UtcNow);
        var slot = new FakePluginCopyClaim.Slot();
        var loserCopy = new PluginCopy(loserPath, new Version(1, 1, 39), hasGuard: true);
        var winnerCopy = new PluginCopy(winnerPath, new Version(1, 1, 40), hasGuard: true);
        var loserScanner = new FakePluginCopyScanner(loserCopy);
        loserScanner.Copies.Add(winnerCopy);
        var winnerScanner = new FakePluginCopyScanner(winnerCopy);
        winnerScanner.Copies.Add(loserCopy);
        var loserClaim = new FakePluginCopyClaim(slot);
        var loserGuard = new PluginCopyGuard(loserScanner, files, loserClaim);
        var winnerGuard = new PluginCopyGuard(winnerScanner, files, new FakePluginCopyClaim(slot));
        var loserRuntime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        var winnerRuntime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        LianLiPlugin Plugin(FakeEnumerator enumerator, PluginRuntime runtime, PluginCopyGuard guard)
            => PluginFixture.NewPlugin(enumerator, runtime, _log, guard: guard);

        try {
            // Pass 1: no device answers yet.
            using LianLiPlugin loser = Plugin(new FakeEnumerator(), loserRuntime, loserGuard);
            var refreshes = 0;
            loser.RefreshRequested += () => refreshes++;
            loser.Initialize();
            var loserSensors = new FakeSensorsContainer();
            loser.Load(loserSensors);
            Assert.True(loserClaim.Held);
            Assert.Empty(loserSensors.ControlSensors);
            Assert.Single(loserSensors.TempSensors); // the placeholder: FanControl closes this instance
            Assert.Contains(_log.Messages, m => m.Contains("another copy of the plugin is loaded; a placeholder sensor is registered", StringComparison.Ordinal));

            using LianLiPlugin winnerFirst = Plugin(new FakeEnumerator(), winnerRuntime, winnerGuard);
            winnerFirst.Initialize();
            winnerFirst.Load(new FakeSensorsContainer());
            Assert.False(files.Exists(loserPath)); // the winner renamed the loser away

            // The loser hears that its file is gone and asks for the refresh; FanControl closes it,
            // since it registered a sensor, and creates only the winner from then on.
            loser.Update();
            Assert.Equal(1, refreshes);
            loser.Close();

            using LianLiPlugin winner = Plugin(new FakeEnumerator(Sli(0)), winnerRuntime, winnerGuard);
            winner.Initialize();
            var sensors = new FakeSensorsContainer();
            winner.Load(sensors);
            Assert.Equal(4, sensors.ControlSensors.Count);
            winner.Close();
        } finally {
            loserRuntime.Stop();
            winnerRuntime.Stop();
        }
    }

    // Close waits a bounded time for the loops, and a loop still inside a device call keeps its
    // device open after it. The device-path claim that keeps the next instance of this copy off that
    // path is this assembly's; what keeps another copy (another assembly) off it is the driving
    // claim, so that is given up only once every loop this instance ran has stopped and closed its
    // device.
    [Fact]
    public void Close_KeepsTheDrivingClaim_UntilEveryControllerItRanHasClosedItsDevice() {
        var enumerator = new FakeEnumerator(Sli(0));
        using LianLiPlugin plugin = NewPlugin(enumerator);
        plugin.Initialize();
        plugin.Load(new FakeSensorsContainer());
        FakeDeviceTransport transport = enumerator.TransportFor("fake/0");
        using var hold = new ManualResetEventSlim();
        transport.BlockReadsUntil = hold;
        int before = transport.ReadCount;
        _runtime.Wake();
        Assert.True(SpinWait.SpinUntil(() => transport.ReadCount > before, TestWait.Eventually)); // the loop is inside a read

        plugin.Close(); // waits its two seconds for the loop, then returns
        bool claimHeldAfterClose = _claim.Held;
        bool deviceOpenAfterClose = !transport.IsDisposed;

        hold.Set();
        Assert.True(deviceOpenAfterClose, "the loop was not still inside its device call when Close returned");
        Assert.True(claimHeldAfterClose, "Close released the driving claim while its controller was still inside a device call with the device open");
        Assert.True(SpinWait.SpinUntil(() => transport.IsDisposed, TestWait.Eventually));
        Assert.True(SpinWait.SpinUntil(() => !_claim.Held, TestWait.Eventually)); // and gives it up once the loop has stopped
    }

    // A loop of this instance inside a device call, the plugin loaded and driving: the transport the
    // loop is blocked in, released by the returned gate.
    private FakeDeviceTransport BlockALoop(LianLiPlugin plugin, FakeEnumerator enumerator, ManualResetEventSlim hold) {
        plugin.Initialize();
        plugin.Load(new FakeSensorsContainer());
        FakeDeviceTransport transport = enumerator.TransportFor("fake/0");
        transport.BlockReadsUntil = hold;
        int before = transport.ReadCount;
        _runtime.Wake();
        Assert.True(SpinWait.SpinUntil(() => transport.ReadCount > before, TestWait.Eventually)); // the loop is inside a read
        return transport;
    }

    // FanControl is documented to make a new plugin object per refresh, but a second Close, or a
    // Dispose after Close, on the same object while its loop is still inside a device call must not
    // give the claim up early: the first Close's stop still owes that release, with the device open.
    [Fact]
    public void ASecondCloseOrADispose_WhileTheFirstClosesStopStillOwesTheRelease_KeepsTheClaim() {
        var enumerator = new FakeEnumerator(Sli(0));
        LianLiPlugin plugin = NewPlugin(enumerator);
        using var hold = new ManualResetEventSlim();
        FakeDeviceTransport transport = BlockALoop(plugin, enumerator, hold);

        plugin.Close(); // waits its two seconds for the loop, then returns, the release owed
        plugin.Close();
        plugin.Dispose();
        bool claimHeld = _claim.Held;
        bool deviceOpen = !transport.IsDisposed;

        hold.Set();
        Assert.True(deviceOpen, "the loop was not still inside its device call");
        Assert.True(claimHeld, "a second Close gave the claim up while the first one's loop still had the device open");
        Assert.True(SpinWait.SpinUntil(() => transport.IsDisposed, TestWait.Eventually));
        Assert.True(SpinWait.SpinUntil(() => !_claim.Held, TestWait.Eventually)); // the owed release still comes
    }

    // Close, then Initialize on the same object, while the first activation's loop is still inside a
    // device call: the new activation drives and holds the claim, and the release the first one's
    // stop owes, when its loop finally returns, is that activation's alone, so it leaves the claim
    // with the instance now driving.
    [Fact]
    public void CloseThenInitializeOnTheSameObject_TheLateReleaseOfTheFirstActivation_LeavesTheNewOnesClaim() {
        var enumerator = new FakeEnumerator(Sli(0));
        using LianLiPlugin plugin = NewPlugin(enumerator);
        using var hold = new ManualResetEventSlim();
        FakeDeviceTransport stuck = BlockALoop(plugin, enumerator, hold);

        plugin.Close();
        plugin.Initialize();
        Assert.True(_runtime.IsOwnedBy(plugin));
        Assert.True(_claim.Held);

        hold.Set();
        Assert.True(SpinWait.SpinUntil(() => stuck.IsDisposed, TestWait.Eventually));

        // The first activation's stop releases right after its loop has closed the device; give it
        // a second to do so, which a broken release takes well inside.
        Assert.False(SpinWait.SpinUntil(() => !_claim.Held, 1000), "the first activation's late release gave up the claim of the activation now driving");
        Assert.True(_runtime.IsOwnedBy(plugin));
        plugin.Close();
        Assert.True(SpinWait.SpinUntil(() => !_claim.Held, TestWait.Eventually));
    }

    // The newest copy is left idle because the claim is still held: the copy it replaces is closing,
    // and a loop of its that was inside a device call keeps the claim until it returns, after its
    // Close, with nothing then to refresh FanControl. The idle copy registers the placeholder, so
    // FanControl hears it, looks at the claim every five seconds from Update, and once it is free asks
    // for the refresh that hands it the fans: logged once, and asked again at most every thirty
    // seconds while no refresh comes.
    [Fact]
    public void TheNewestCopyLeftIdleByAClaimStillHeld_AsksForARefreshOnceTheClaimFrees_AtMostEveryThirtySeconds() {
        _claim.HeldElsewhere = true;
        var clock = new FakeClock();
        var enumerator = new FakeEnumerator(Sli(0));
        using LianLiPlugin plugin = PluginFixture.NewPlugin(enumerator, _runtime, _log, clock, guard: _guard);
        int refreshes = 0;
        Action counted = () => refreshes++;
        plugin.RefreshRequested += counted;
        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Empty(container.ControlSensors);
        Assert.IsType<WaitingSensor>(Assert.Single(container.TempSensors));
        Assert.Empty(enumerator.OpenedPaths);
        for (int second = 0; second < 60; second++) {
            clock.Advance(TimeSpan.FromSeconds(1));
            plugin.Update();
        }

        Assert.Equal(0, refreshes);

        // The other copy's loop returns and it lets the claim go: seen at the next look.
        _claim.HeldElsewhere = false;
        int lines = _log.Messages.Count;
        for (int second = 0; second < 5; second++) {
            clock.Advance(TimeSpan.FromSeconds(1));
            plugin.Update();
        }

        Assert.Equal(1, refreshes);
        Assert.False(_claim.Held); // looked at, not kept
        for (int second = 0; second < 120; second++) {
            clock.Advance(TimeSpan.FromSeconds(1));
            plugin.Update();
        }

        Assert.Equal(1 + 4, refreshes);
        Assert.Equal(
            new[] { "requesting a FanControl refresh: the other copy of the plugin has let the fans go, so this copy takes them over" },
            _log.Messages.Skip(lines));

        // FanControl no longer listening: asking is harmless.
        plugin.RefreshRequested -= counted;
        clock.Advance(PluginCopyGuard.TakeOverAskInterval);
        plugin.Update();
        Assert.Equal(1 + 4, refreshes);

        // The refresh: this copy takes the claim and drives.
        plugin.Close();
        Assert.Equal(4, PluginFixture.Load(plugin).ControlSensors.Count);
        Assert.True(_claim.Held);
        plugin.Close();
    }

    // FanControl makes a new plugin object on every refresh. One that still finds the claim free
    // (the refresh it asked for has come, and this copy is still waiting) neither asks again inside
    // thirty seconds of the last ask nor writes the line again: the bounds are the process's, not
    // the object's, so no state of the copies can make FanControl refresh as fast as it can.
    [Fact]
    public void ANewPluginObjectStillWaiting_DoesNotAskAgainInsideThirtySeconds_NorLogTheAskAgain() {
        _claim.HeldElsewhere = true;
        var clock = new FakeClock();
        int refreshes = 0;
        using LianLiPlugin first = PluginFixture.NewPlugin(new FakeEnumerator(Sli(0)), _runtime, _log, clock, guard: _guard);
        first.RefreshRequested += () => refreshes++;
        PluginFixture.Load(first);
        _claim.HeldElsewhere = false;
        int lines = _log.Messages.Count;
        clock.Advance(PluginCopyGuard.ClaimLookInterval);
        first.Update();
        Assert.Equal(1, refreshes);

        // The refresh: the claim is held again as the new object initialises, so it waits too, and
        // the claim frees straight after.
        first.Close();
        _claim.HeldElsewhere = true;
        using LianLiPlugin second = PluginFixture.NewPlugin(new FakeEnumerator(Sli(0)), _runtime, _log, clock, guard: _guard);
        second.RefreshRequested += () => refreshes++;
        Assert.IsType<WaitingSensor>(Assert.Single(PluginFixture.Load(second).TempSensors));
        _claim.HeldElsewhere = false;
        for (int tick = 0; tick < 29; tick++) {
            second.Update();
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(1, refreshes);
        clock.Advance(TimeSpan.FromSeconds(1));
        second.Update();
        Assert.Equal(2, refreshes);
        Assert.Single(_log.Messages.Skip(lines), message => message.StartsWith("requesting a FanControl refresh", StringComparison.Ordinal));
        second.Close();
    }

    // The look at the claim creates a named semaphore, which can throw. It runs on FanControl's
    // Update thread, and FanControl stops a plugin after five exceptions from Update, looked up by
    // name, which a driving copy of the same build shares: so nothing leaves Update, the waiting
    // copy keeps waiting, each failure's text is logged once for the life of the process, and the
    // end of a logged failure is logged with how many looks failed.
    [Fact]
    public void ALookAtTheClaimThatThrows_NeverLeavesUpdate_IsLoggedOncePerText_AndTheCopyStillTakesOver() {
        _claim.HeldElsewhere = true;
        var clock = new FakeClock();
        int refreshes = 0;
        using LianLiPlugin plugin = PluginFixture.NewPlugin(new FakeEnumerator(Sli(0)), _runtime, _log, clock, guard: _guard);
        plugin.RefreshRequested += () => refreshes++;
        PluginFixture.Load(plugin);
        int lines = _log.Messages.Count;

        void Seconds(int count) {
            for (int second = 0; second < count; second++) {
                clock.Advance(TimeSpan.FromSeconds(1));
                plugin.Update();
            }
        }

        _claim.TakeFailure = new UnauthorizedAccessException("denied");
        Seconds(60);
        _claim.TakeFailure = new IOException("no handles");
        Seconds(10);
        Assert.Equal(0, refreshes);

        // Working again while another copy still holds it: the end of the failure, no ask.
        _claim.TakeFailure = null;
        Seconds(5);
        Assert.Equal(0, refreshes);

        // The first text again: not logged a second time, and so neither is its end.
        _claim.TakeFailure = new UnauthorizedAccessException("denied");
        Seconds(20);
        _claim.TakeFailure = null;
        _claim.HeldElsewhere = false;
        Seconds(5);
        Assert.Equal(1, refreshes);

        string[] written = _log.Messages.Skip(lines).ToArray();
        Assert.Equal(4, written.Length);
        Assert.StartsWith("could not look whether the other copy of the plugin has let the fans go, so this copy keeps waiting: System.UnauthorizedAccessException: denied", written[0], StringComparison.Ordinal);
        Assert.StartsWith("could not look whether the other copy of the plugin has let the fans go, so this copy keeps waiting: System.IO.IOException: no handles", written[1], StringComparison.Ordinal);
        Assert.Equal("looking whether the other copy of the plugin has let the fans go works again, after 14 failed looks", written[2]);
        Assert.Equal("requesting a FanControl refresh: the other copy of the plugin has let the fans go, so this copy takes them over", written[3]);
        plugin.Close();
    }
}
