using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using FanControl.LianLi.Worker;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

public class FanControllerTests {
    // Fan control goes out as FEATURE reports (matching L-Connect): manual-mode is a 6-byte
    // SetFanMotherboardSync(ch, off); SL is a v1 family so duty 50 is sent raw as byte 50.
    private static readonly byte[] SlManualCh0 = { 224, 16, 49, 0x10, 0, 0 };
    private static readonly byte[] SlSpeedCh0Duty50 = { 224, 32, 0, 50 };

    private static readonly bool[] NoStartStop = { false, false, false, false };

    private static (FanController controller, FakeDeviceTransport transport, FakeClock clock) NewSlController() {
        var transport = new FakeDeviceTransport();
        var clock = new FakeClock();
        var controller = new FanController(0, transport, new SlProtocol(), NoStartStop, clock, new FakeLogger());
        return (controller, transport, clock);
    }

#if ENABLE_ARGB
    [Fact]
    public void AssertManualMode_EmitsArgbSyncThenManualModeOnEveryChannel() {
        var (controller, transport, _) = NewSlController();

        controller.AssertManualMode();

        Assert.Equal(5, transport.Features.Count); // ARGB sync + 4 manual mode, all feature reports
        Assert.Equal(new byte[] { 224, 16, 48, 1, 0, 0, 0 }, transport.Features[0]); // SL ARGB register, on
        Assert.Equal(new byte[] { 224, 16, 49, 0x10, 0, 0 }, transport.Features[1]); // ch0 manual
        Assert.Equal(new byte[] { 224, 16, 49, 0x80, 0, 0 }, transport.Features[4]); // ch3 manual -> 0x80
        Assert.Empty(transport.Writes); // the fan path uses no output reports
    }
#else
    [Fact]
    public void AssertManualMode_EmitsManualModeOnEveryChannel() {
        var (controller, transport, _) = NewSlController();

        controller.AssertManualMode();

        Assert.Equal(4, transport.Features.Count);
        Assert.Equal(new byte[] { 224, 16, 49, 0x10, 0, 0 }, transport.Features[0]); // ch0
        Assert.Equal(new byte[] { 224, 16, 49, 0x80, 0, 0 }, transport.Features[3]); // ch3 -> 0x80
        Assert.Empty(transport.Writes); // the fan path uses no output reports
    }
#endif

    [Fact]
    public void Constructor_DoesNoIo() {
        // Setup writes live in AssertManualMode, called - and guarded - by the composition root
        // after construction: a hub that rejects a setup write must degrade to a logged fault,
        // never lose the whole controller by aborting construction.
        var (_, transport, _) = NewSlController();
        Assert.Empty(transport.Transfers);
        Assert.Equal(0, transport.ReadCount);
    }

    // The control/RPM sensor identifiers are the contract with a user's saved FanControl config:
    // FanControl binds every fan curve to these exact strings. If a change alters an identifier, the
    // binding to it silently breaks - the curve now points at an id nothing exposes. (Auto-hide
    // stops exposing an *empty* channel, which is safe: FanControl greys that one
    // binding out and re-links it if the fan returns, leaving the rest of the config intact - so
    // hiding an empty slot is fine, but *re-keying* a populated channel is not.) These are pinned so
    // a change that re-keys a control fails a test loudly BEFORE it ships. Do not "fix" this test by
    // editing the expected strings without accepting that you are re-keying every existing user's controls.
    [Theory]
    [InlineData(0, 0, "LianLi/0/ch0/ctl", "Lian Li Uni #1 Ch 1", "LianLi/0/ch0/fan", "Lian Li Uni #1 Ch 1 RPM")]
    [InlineData(0, 3, "LianLi/0/ch3/ctl", "Lian Li Uni #1 Ch 4", "LianLi/0/ch3/fan", "Lian Li Uni #1 Ch 4 RPM")]
    [InlineData(1, 1, "LianLi/1/ch1/ctl", "Lian Li Uni #2 Ch 2", "LianLi/1/ch1/fan", "Lian Li Uni #2 Ch 2 RPM")]
    [InlineData(2, 0, "LianLi/2/ch0/ctl", "Lian Li Uni #3 Ch 1", "LianLi/2/ch0/fan", "Lian Li Uni #3 Ch 1 RPM")]
    [InlineData(2, 3, "LianLi/2/ch3/ctl", "Lian Li Uni #3 Ch 4", "LianLi/2/ch3/fan", "Lian Li Uni #3 Ch 4 RPM")]
    public void Describe_SensorIdentifiers_AreStable(
        int index, int channel, string controlId, string controlName, string rpmId, string rpmName) {
        var controller = new FanController(
            index, new FakeDeviceTransport(), new SlProtocol(), NoStartStop, new FakeClock(), new FakeLogger());

        ChannelDescriptor descriptor = controller.Describe(channel);

        Assert.Equal(controlId, descriptor.ControlId);
        Assert.Equal(controlName, descriptor.ControlName);
        Assert.Equal(rpmId, descriptor.RpmId);
        Assert.Equal(rpmName, descriptor.RpmName);
    }

    [Fact]
    public void ChannelCount_IsAlwaysFour_AndModelsEveryPhysicalChannel() {
        // A Uni controller always MODELS four physical channels. Auto-hide skips *registering* an
        // empty channel at the plugin layer (see LianLiPlugin.Load / IsChannelPopulated) - it never
        // renumbers or drops a physical channel here, because that is what keeps a populated
        // channel's sensor id stable so a saved binding survives. Pinned so a change to the physical
        // channel set fails a test before it ships.
        var controller = new FanController(
            0, new FakeDeviceTransport(), new SlProtocol(), NoStartStop, new FakeClock(), new FakeLogger());

        Assert.Equal(4, controller.ChannelCount);
    }

    [Fact]
    public void IsChannelPopulated_DefaultsToAllShown_BeforeDetection() {
        // Until DetectPopulation runs, every channel is shown - the controller is never hidden by
        // default, so a controller whose probe never runs (or faults) still shows all channels.
        var (controller, _, _) = NewSlController();

        for (int channel = 0; channel < 4; channel++) {
            Assert.True(controller.IsChannelPopulated(channel));
        }
    }

    [Fact]
    public void DetectPopulation_HidesChannelsThatReadNoRpm() {
        // ch0 and ch2 spin (a plausible non-zero RPM on every probe); ch1 and ch3 read 0 - an empty
        // slot. Detection must mark only the spinning channels populated.
        var transport = new FakeDeviceTransport();
        var buffer = new byte[65];
        buffer[1] = 0x05; buffer[2] = 0xDC; // ch0 (SL rpm offset 1) -> 1500
        buffer[5] = 0x05; buffer[6] = 0xDC; // ch2 (offset 5)        -> 1500
        transport.InputReport = buffer;
        var controller = new FanController(0, transport, new SlProtocol(), NoStartStop, new FakeClock(), new FakeLogger());

        controller.DetectPopulation();

        Assert.True(controller.IsChannelPopulated(0));
        Assert.False(controller.IsChannelPopulated(1));
        Assert.True(controller.IsChannelPopulated(2));
        Assert.False(controller.IsChannelPopulated(3));
    }

    [Fact]
    public void DetectPopulation_WhenNothingReadsRpm_ShowsAllChannels() {
        // An all-idle probe (fans not spun up yet, or every read is 0/garbage) is inconclusive:
        // never hide the whole controller. The default all-zero input report reads 0 on every channel.
        var (controller, _, _) = NewSlController();

        controller.DetectPopulation();

        for (int channel = 0; channel < 4; channel++) {
            Assert.True(controller.IsChannelPopulated(channel));
        }
    }

    [Fact]
    public void ApplyPending_WritesManualModeBeforeSpeed() {
        var (controller, transport, _) = NewSlController();
        transport.Clear();

        controller.SetTarget(0, 50);
        controller.ApplyPending();

        Assert.Equal(2, transport.Features.Count);
        Assert.Equal(SlManualCh0, transport.Features[0]);       // manual mode re-asserted FIRST
        Assert.Equal(SlSpeedCh0Duty50, transport.Features[1]);  // then the speed write
    }

    [Fact]
    public void ApplyPending_UnchangedAndFresh_WritesNothing() {
        var (controller, transport, _) = NewSlController();
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        transport.Clear();

        controller.ApplyPending(); // same target, clock not advanced

        Assert.Empty(transport.Features);
    }

    [Fact]
    public void ApplyPending_StaleAfterFifteenSeconds_ReassertsBothReports() {
        var (controller, transport, clock) = NewSlController();
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        transport.Clear();

        clock.Advance(TimeSpan.FromSeconds(15));
        controller.ApplyPending();

        Assert.Equal(2, transport.Features.Count);
        Assert.Equal(SlManualCh0, transport.Features[0]);
        Assert.Equal(SlSpeedCh0Duty50, transport.Features[1]);
    }

#if ENABLE_ARGB
    private const int SetupWrites = 5; // ARGB sync + manual mode on four channels
#else
    private const int SetupWrites = 4; // manual mode on four channels
#endif

    [Fact]
    public void ApplyPending_LogsTheFirstSpeed_ButNotALaterChangeOrTheKeepaliveResend() {
        var clock = new FakeClock();
        var logger = new FakeLogger();
        var controller = new FanController(0, new FakeDeviceTransport(), new SlProtocol(), NoStartStop, clock, logger);
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        Assert.Contains("Set C0:0 = 50%", logger.Messages);
        int before = logger.Messages.Count;

        clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        controller.SetTarget(0, 60);
        controller.ApplyPending();

        Assert.Equal(before, logger.Messages.Count);
    }

    [Fact]
    public void ApplyPending_AfterTransportReopened_ReplaysSetupThenResendsEveryChannel() {
        var (controller, transport, _) = NewSlController();
        var replayedAt = new List<int>();
        controller.ReplayOnReconnect(() => {
            replayedAt.Add(transport.Features.Count);
            return true;
        });
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        transport.Clear();

        // The transport lost and reopened the device (a wake): the saved-look replay runs first,
        // then the setup writes, then the unchanged-and-fresh duty is re-sent anyway - the device
        // may have reset.
        transport.Generation = 1;
        controller.ApplyPending();

        Assert.Equal(new[] { 0 }, replayedAt);
        Assert.Equal(SlManualCh0, transport.Features[SetupWrites - 4]);
        Assert.Equal(new byte[] { 224, 16, 49, 0x80, 0, 0 }, transport.Features[SetupWrites - 1]);
        Assert.Equal(SlManualCh0, transport.Features[SetupWrites]);
        Assert.Equal(SlSpeedCh0Duty50, transport.Features[SetupWrites + 1]);
        Assert.Equal(SetupWrites + 2, transport.Features.Count);
    }

    [Fact]
    public void ApplyPending_SameTransportGeneration_DoesNotReplaySetup() {
        var (controller, transport, _) = NewSlController();
        int replays = 0;
        controller.ReplayOnReconnect(() => {
            replays++;
            return true;
        });
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        transport.Clear();

        controller.ApplyPending();

        Assert.Equal(0, replays);
        Assert.Empty(transport.Features);
    }

    [Fact]
    public void ApplyPending_SetupFaults_RetriesTheSetupOnTheNextTick_ButNotTheLookItAlreadyReplayed() {
        var (controller, transport, _) = NewSlController();
        int replays = 0;
        controller.ReplayOnReconnect(() => {
            replays++;
            return true;
        });
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        transport.Clear();

        // The device is back but still refuses writes: the fault reaches the worker and the
        // generation stays unrecorded, so the setup runs again once writes succeed. The look was
        // replayed for this reconnect already and is not sent again.
        transport.Generation = 1;
        transport.FailFeatures = true;
        Assert.Throws<IOException>(() => controller.ApplyPending());
        transport.FailFeatures = false;
        controller.ApplyPending();

        Assert.Equal(1, replays);
        Assert.Equal(SetupWrites + 2, transport.Features.Count);
    }

    // While the handle is still faulted the device is off the bus: nothing is replayed (a look sent
    // then would be refused, or reopen the path itself), and the fan writes go out as usual, since
    // one of them is what reopens the device on the backoff. The replay follows once it is back.
    [Fact]
    public void ApplyPending_WhileTheTransportIsStillFaulted_ReplaysNothing_UntilTheDeviceIsBack() {
        var transport = new FakeDeviceTransport();
        var logger = new FakeLogger();
        var clock = new FakeClock();
        var controller = new FanController(0, transport, new SlProtocol(), NoStartStop, clock, logger);
        int replays = 0;
        controller.ReplayOnReconnect(() => {
            replays++;
            return true;
        });
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        transport.Clear();

        transport.Generation = 1;
        transport.IsFaulted = true;
        clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();

        Assert.Equal(0, replays);
        Assert.Equal(new[] { SlManualCh0, SlSpeedCh0Duty50 }, transport.Features); // the duty's own refresh, nothing replayed
        Assert.DoesNotContain(logger.Messages, m => m.Contains("reconnected"));

        transport.IsFaulted = false;
        transport.Clear();
        controller.ApplyPending();

        Assert.Equal(1, replays);
        Assert.Equal(SetupWrites + 2, transport.Features.Count);
        Assert.Contains("C0 reconnected: setup replayed (transport generation 1)", logger.Messages);
    }

    // A look the device refused (the replay reports failure) does not hold up fan control: the
    // setup is replayed and recorded, and the look alone stays owed, tried again with the next
    // keepalive re-send until it succeeds.
    [Fact]
    public void ApplyPending_ALookTheDeviceRefused_StaysOwedOnItsOwn_AndIsTriedAgainOnTheKeepaliveInterval() {
        var (controller, transport, clock) = NewSlController();
        int replays = 0;
        controller.ReplayOnReconnect(() => ++replays >= 2);
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        transport.Clear();

        transport.Generation = 1;
        controller.ApplyPending();

        Assert.Equal(1, replays);
        Assert.Equal(SetupWrites + 2, transport.Features.Count); // manual mode and the duty went out regardless
        controller.ApplyPending();
        Assert.Equal(1, replays); // not every tick

        clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        Assert.Equal(2, replays);
        clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        Assert.Equal(2, replays); // done
    }

    // A device that refuses manual mode after a reconnect has the setup tried again every tick, but
    // the look, already replayed for that reconnect, is not re-sent with it each time.
    [Fact]
    public void ApplyPending_AReconnectWhoseManualModeIsRefused_DoesNotReplayTheLookEveryTick() {
        var (controller, transport, clock) = NewSlController();
        int replays = 0;
        controller.ReplayOnReconnect(() => {
            replays++;
            return true;
        });

        transport.Generation = 1;
        transport.FailFeatures = true;
        for (int tick = 0; tick < 10; tick++) {
            Assert.Throws<IOException>(controller.ApplyPending);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(1, replays);

        transport.FailFeatures = false;
        controller.ApplyPending();
        Assert.Equal(1, replays);
        Assert.Equal(SetupWrites, transport.Features.Count); // manual mode went through in the end
    }

    // A look the device keeps refusing while it also refuses manual mode is still tried on the
    // keepalive interval, not every tick.
    [Fact]
    public void ApplyPending_ALookRefusedWhileManualModeIsRefused_IsTriedOnTheKeepaliveInterval() {
        var (controller, transport, clock) = NewSlController();
        int replays = 0;
        controller.ReplayOnReconnect(() => {
            replays++;
            return false;
        });

        transport.Generation = 1;
        transport.FailFeatures = true;
        for (int tick = 0; tick < 30; tick++) {
            Assert.Throws<IOException>(controller.ApplyPending);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(2, replays); // at once, then fifteen seconds on
    }

    [Fact]
    public void ReplayOnReconnect_RejectsNull() {
        var (controller, _, _) = NewSlController();
        Assert.Throws<ArgumentNullException>(() => controller.ReplayOnReconnect(null!));
    }

    [Fact]
    public void ReleaseChannel_StopsKeepaliveForThatChannel() {
        var (controller, transport, clock) = NewSlController();
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        controller.ReleaseChannel(0);
        transport.Clear();

        clock.Advance(TimeSpan.FromSeconds(30));
        controller.ApplyPending();

        Assert.Empty(transport.Features);
    }

    [Fact]
    public void ApplyPending_HonorsPerChannelStartStopAtZeroDuty() {
        // SL-Infinity is a floored family: a 0% request is the stop value 1 on a channel with
        // start/stop enabled, and the 10 spin floor on a channel with it disabled.
        var transport = new FakeDeviceTransport();
        var startStop = new[] { true, false, false, false };
        var controller = new FanController(0, transport, new SlV2Protocol(), startStop, new FakeClock(), new FakeLogger());
        transport.Clear();

        controller.SetTarget(0, 0);
        controller.SetTarget(1, 0);
        controller.ApplyPending();

        // Each written channel emits (manual mode, speed); assert the speed reports.
        Assert.Equal(new byte[] { 224, 32, 0, 1 }, transport.Features[1]);  // ch0 start/stop on -> stop value
        Assert.Equal(new byte[] { 224, 33, 0, 10 }, transport.Features[3]); // ch1 start/stop off -> floor 10
    }

    [Fact]
    public void Constructor_RejectsWrongLengthStartStopArray() {
        var transport = new FakeDeviceTransport();
        Assert.Throws<ArgumentException>(() =>
            new FanController(0, transport, new SlProtocol(), new[] { true, false }, new FakeClock(), new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() =>
            new FanController(0, transport, new SlProtocol(), null!, new FakeClock(), new FakeLogger()));
    }

    [Fact]
    public void PollRpm_DecodesCachedRpm() {
        var (controller, transport, _) = NewSlController();
        var buffer = new byte[65];
        buffer[1] = 0x0A; // ch0 high
        buffer[2] = 0x28; // ch0 low -> 2600
        transport.InputReport = buffer;

        controller.PollRpm();

        Assert.Equal(2600f, controller.GetRpm(0));
    }

    [Fact]
    public void ForgetReadings_ReadsNothing_UntilTheNextPoll() {
        var (controller, transport, _) = NewSlController();
        var buffer = new byte[65];
        buffer[1] = 0x0A;
        buffer[2] = 0x28; // ch0 -> 2600
        transport.InputReport = buffer;
        controller.PollRpm();

        controller.ForgetReadings();
        Assert.Null(controller.GetRpm(0));

        controller.PollRpm();
        Assert.Equal(2600f, controller.GetRpm(0));
    }

    [Fact]
    public void PollRpm_SendsRpmPrimerFeatureReportBeforeEachRead() {
        var (controller, transport, _) = NewSlController();
        transport.Clear();

        controller.PollRpm();

        // L-Connect primes the device before every RPM read; the primer (a feature report) must be
        // sent so the device refreshes its input report instead of returning the stale idle buffer.
        Assert.Single(transport.Features);                                // exactly one primer per poll
        Assert.Equal(new byte[] { 0xE0, 0x50, 0x00 }, transport.Features[0]); // the transport pads to the feature length
        Assert.Equal(1, transport.ReadCount);                            // and the read happened
    }

    [Fact]
    public void PollRpm_IgnoresImplausibleReading_AndKeepsLastGood() {
        var (controller, transport, _) = NewSlController();
        var good = new byte[65];
        good[1] = 0x05; // ch0 high
        good[2] = 0xDC; // ch0 low -> 1500
        transport.InputReport = good;
        controller.PollRpm();
        Assert.Equal(1500f, controller.GetRpm(0));

        // The post-hibernate idle buffer decodes to ~50000 rpm; it must be ignored, not cached.
        var garbage = new byte[65];
        garbage[1] = 0xC3; // ch0 high
        garbage[2] = 0x50; // ch0 low -> 50000
        transport.InputReport = garbage;
        controller.PollRpm();

        Assert.Equal(1500f, controller.GetRpm(0)); // unchanged: the last good value is kept
    }

    [Fact]
    public void PollRpm_ResumesUpdating_WhenReadingBecomesPlausibleAgain() {
        var (controller, transport, _) = NewSlController();
        var garbage = new byte[65];
        garbage[1] = 0xC3;
        garbage[2] = 0x50; // ch0 -> 50000
        transport.InputReport = garbage;
        controller.PollRpm();
        Assert.Null(controller.GetRpm(0)); // no good value yet: still no reading, not 0

        var good = new byte[65];
        good[1] = 0x05;
        good[2] = 0xDC; // ch0 -> 1500
        transport.InputReport = good;
        controller.PollRpm();

        Assert.Equal(1500f, controller.GetRpm(0)); // recovers once a plausible reading returns
    }

    [Fact]
    public void PollRpm_LogsImplausibleOnsetOnce_ThenRecovery() {
        var transport = new FakeDeviceTransport();
        var logger = new FakeLogger();
        var controller = new FanController(0, transport, new SlProtocol(), NoStartStop, new FakeClock(), logger);

        var garbage = new byte[65];
        garbage[1] = 0xC3;
        garbage[2] = 0x50; // ch0 -> 50000
        transport.InputReport = garbage;
        controller.PollRpm();
        controller.PollRpm(); // a second garbage poll must NOT log again: the onset is logged once

        Assert.Single(logger.Messages, m => m.Contains("implausible rpm") && m.Contains("C0:0"));
        Assert.Contains("C0:0 implausible rpm 50000 ignored, keeping no reading", logger.Messages);
        Assert.Null(controller.GetRpm(0)); // nothing measured yet: no reading, never 0

        var good = new byte[65];
        good[1] = 0x05;
        good[2] = 0xDC; // ch0 -> 1500
        transport.InputReport = good;
        controller.PollRpm();

        Assert.Contains(logger.Messages, m => m.Contains("rpm recovered") && m.Contains("C0:0"));
    }

    [Fact]
    public void Dispose_DisposesTransport() {
        var (controller, transport, _) = NewSlController();
        controller.Dispose();
        Assert.True(transport.IsDisposed);
    }

    [Fact]
    public void Constructor_RejectsMissingDependencies() {
        var transport = new FakeDeviceTransport();
        var protocol = new SlProtocol();
        var flags = new bool[4];

        Assert.Throws<ArgumentNullException>(() => new FanController(0, null!, protocol, flags, new FakeClock(), new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() => new FanController(0, transport, null!, flags, new FakeClock(), new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() => new FanController(0, transport, protocol, flags, null!, new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() => new FanController(0, transport, protocol, flags, new FakeClock(), null!));
    }

    [Fact]
    public void ApplyPending_AfterAReopen_WithNoReplayRegistered_StillReplaysTheSetup() {
        var (controller, transport, _) = NewSlController();
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        transport.Clear();

        transport.Generation = 1; // lost and reopened; the standard build registers no lighting replay
        controller.ApplyPending();

        Assert.NotEmpty(transport.Features); // manual mode and the duty went out again
    }

    [Fact]
    public void DetectPopulation_AnImplausibleReading_DoesNotCountAsAFan() {
        var (controller, transport, _) = NewSlController();
        var buffer = new byte[65];
        buffer[1] = 0xC3; buffer[2] = 0x50; // ch0 reads 50000 rpm: garbage, not a fan
        transport.InputReport = buffer;

        controller.DetectPopulation();

        Assert.True(controller.IsChannelPopulated(0)); // nothing read plausibly anywhere: all shown
        Assert.True(controller.IsChannelPopulated(1));
    }

    // A good reading refreshed every second stays current past the lifetime; a run of garbage reads
    // keeps the last good one only for thirty polls, rather than for ever.
    [Fact]
    public void PollRpm_ARunOfImplausibleReadsLongerThanTheLifetime_ReadsNothing_ButAGoodRunStaysCurrent() {
        var (controller, transport, clock) = NewSlController();
        var good = new byte[65];
        good[1] = 0x05;
        good[2] = 0xDC; // ch0 -> 1500
        transport.InputReport = good;
        for (int second = 0; second < 90; second++) {
            controller.PollRpm();
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(1500f, controller.GetRpm(0));

        var garbage = new byte[65];
        garbage[1] = 0xC3;
        garbage[2] = 0x50; // ch0 -> 50000
        transport.InputReport = garbage;
        for (int poll = 0; poll < 30; poll++) {
            controller.PollRpm();
        }

        Assert.Equal(1500f, controller.GetRpm(0)); // thirty polls old: still shown
        controller.PollRpm();
        Assert.Null(controller.GetRpm(0));
    }

    // ---------- log volume (operational-awareness.md, "Log Volume") ----------

    private static (FanController controller, FakeDeviceTransport transport, FakeClock clock, FakeLogger log) NewLoggedSlController() {
        var transport = new FakeDeviceTransport();
        var clock = new FakeClock();
        var log = new FakeLogger();
        return (new FanController(0, transport, new SlProtocol(), NoStartStop, clock, log), transport, clock, log);
    }

    [Fact]
    public void LogVolume_ADayOfSteadyRunning_WithTheDutiesMovingAndTheRefreshResending_WritesNothing() {
        var (controller, transport, clock, log) = NewLoggedSlController();
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        controller.SetTarget(0, 50);
        controller.SetTarget(3, 50);
        loop.Tick();
        int startup = log.Messages.Count;

        LongRun.Run(loop, clock, LongRun.Day, tick => {
            if (LongRun.MovingDuty(tick) is int duty) {
                controller.SetTarget(0, duty);
                controller.SetTarget(3, 100 - duty);
            }
        });

        LongRun.AssertLines(Array.Empty<string>(), LongRun.Since(log, startup));
        Assert.True(transport.Features.Count >= 2 * LongRun.Day / 15); // the refresh re-sent all day
    }

    [Fact]
    public void LogVolume_AnHourLongOutage_AndItsRecovery_WriteTheFailuresOnce_ThenTheReconnect() {
        var (controller, transport, clock, log) = NewLoggedSlController();
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        controller.SetTarget(0, 50);
        loop.Tick();
        int startup = log.Messages.Count;

        transport.FailFeatures = true;
        transport.FailReads = true;
        transport.IsFaulted = true;
        transport.Generation = 1;
        LongRun.Run(loop, clock, LongRun.Hour, tick => controller.SetTarget(0, LongRun.MovingDuty(tick) ?? 50));
        transport.FailFeatures = false;
        transport.FailReads = false;
        transport.IsFaulted = false;
        LongRun.Run(loop, clock, LongRun.Hour);

        LongRun.AssertLines(new[] {
            "apply err C0: simulated device feature-report failure",
            "poll err C0: simulated device feature-report failure",
            "C0 reconnected: setup replayed (transport generation 1)",
            "Set C0:0 = 50%",
            "apply C0 recovered after 3587 failed tick(s)",
            "poll C0 recovered after 3600 failed tick(s)",
        }, LongRun.Since(log, startup));
    }

    // A channel that reads the idle buffer's 50000 rpm one poll in ten, all day, as one can on the first
    // read after each reconnect: the reading is ignored every time, while the log has the first three
    // runs of it, when each starts and ends, then one line an hour.
    [Fact]
    public void LogVolume_AChannelThatReadsGarbageOnAndOff_AllDay_LogsThreeRunsInFull_ThenOneLineAnHour() {
        var (controller, transport, clock, log) = NewLoggedSlController();
        var good = new byte[65];
        good[1] = 0x05;
        good[2] = 0xDC; // ch0 -> 1500
        var garbage = new byte[65];
        garbage[1] = 0xC3;
        garbage[2] = 0x50; // ch0 -> 50000
        transport.InputReport = good;
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        loop.Tick();
        int startup = log.Messages.Count;

        LongRun.RunFlappingDay(loop, clock, down => transport.InputReport = down ? garbage : good);

        var firstRuns = new List<string>();
        for (int run = 0; run < 3; run++) {
            firstRuns.Add("C0:0 implausible rpm 50000 ignored, keeping 1500");
            firstRuns.Add("C0:0 rpm recovered (1500)");
        }

        LongRun.AssertLines(LongRun.RunLogDayLines(firstRuns, "C0", "rpm 0: implausible rpm 50000"), LongRun.Since(log, startup));
        Assert.Equal(1500f, controller.GetRpm(0));
    }

    // A device that works for a few ticks after each reopen and then fails a transfer, all day,
    // through the real HidTransport, controller and loop: reopened on the next transfer after each
    // fault, as it always was, while the log has the failure, reopen, reconnect and recovery of its
    // first three runs, then one line an hour, then nothing once an hour has nothing to sum up.
    // The reopen counts are v1.1.47's on the same run.
    [Theory]
    [InlineData(3, 17280)]
    [InlineData(10, 7200)]
    public void LogVolume_ADeviceThatWorksBrieflyAfterEachReopen_AllDay_WritesItsFirstThreeRunsInFull_ThenOneLineAnHour(int workTicks, int headReopens) {
        const string Path = @"\\?\hid#vid_0cf2&pid_a100&mi_01#fake";
        var hid = new FakeHidApi();
        var callClock = new FakeDeviceCallClock();
        var clock = new FakeClock();
        var log = new FakeLogger();
        var gate = new DeviceCallGate(new FakeDeviceCallRunner(), callClock, log);
        var device = new HidInterface(0x0CF2, 0xA100, Path, new HidCapabilities(0xFF72, 65, 65, 65));
        HidTransport transport = HidTransport.Open(device, hid, log, gate, new FakeTransferDelay(), System.Threading.CancellationToken.None);
        var controller = new FanController(0, transport, new SlProtocol(), NoStartStop, clock, log);
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        controller.SetTarget(0, 50);
        controller.SetTarget(1, 50);
        loop.Tick();
        int startup = log.Messages.Count;
        int lastOpens = 1;
        int sinceReopen = 0;
        LongRun.Run(
            loop,
            clock,
            LongRun.Day,
            tick => {
                int opens = hid.HandlesOf("stream").Count;
                if (opens != lastOpens) {
                    lastOpens = opens;
                    sinceReopen = 0;
                }

                if (!transport.IsFaulted) {
                    if (sinceReopen >= workTicks && hid.TransferResults.Count == 0) {
                        hid.TransferResults.Enqueue(1167);
                    }

                    sinceReopen++;
                }
            },
            callClock);
        int reopens = hid.HandlesOf("stream").Count - 1;
        LongRun.Run(loop, clock, 2 * LongRun.Hour, callClock: callClock);

        Assert.Equal(headReopens, reopens);
        const string LastFailure = "poll: HidD_SetFeature failed (error 1167); device gone, handle faulted.";
        string Summary(int runs) => string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "C0 is failing on and off: {0} more failure(s), {0} recovery(ies) and {0} failed tick(s) in the last hour, the last {1}",
            runs,
            LastFailure);
        var expected = new List<string>();
        for (int run = 1; run <= 3; run++) {
            expected.Add("poll err C0: HidD_SetFeature failed (error 1167); device gone, handle faulted.");
            expected.Add("  reopened " + Path + " after 1 faulted transfer(s)");
            expected.Add("poll C0 recovered after 1 failed tick(s)");
            expected.Add("C0 reconnected: setup replayed (transport generation " + run.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
            expected.Add("Set C0:0 = 50%");
            expected.Add("Set C0:1 = 50%");
        }

        // A run every workTicks + 2 ticks; the summaries start with the fourth.
        int perHour = LongRun.Hour / (workTicks + 2);
        expected.AddRange(Enumerable.Repeat(Summary(perHour), 23));
        expected.Add(Summary(perHour - 3));
        LongRun.AssertLines(expected, LongRun.Since(log, startup));
    }

    // A device that comes back a fourth time inside an hour is set up and sent its speeds again as
    // before, but neither the reconnect nor the speeds are logged: the loop sums up a device that
    // keeps coming back. One that comes back once fewer than three are in the hour before is logged again.
    [Fact]
    public void TheFourthReconnectInAnHour_IsReplayedButNotLogged_AndOneOnceFewerThanThreeAreInTheHourBefore_IsLoggedAgain() {
        var (controller, transport, clock, log) = NewLoggedSlController();
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        for (int generation = 1; generation <= 3; generation++) {
            clock.Advance(TimeSpan.FromMinutes(1));
            transport.Generation = generation;
            controller.ApplyPending();
            Assert.Contains("C0 reconnected: setup replayed (transport generation " + generation.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")", log.Messages);
        }

        int lines = log.Messages.Count;
        int sent = transport.Writes.Count + transport.Features.Count;

        clock.Advance(TimeSpan.FromMinutes(50));
        transport.Generation = 4;
        controller.ApplyPending();
        Assert.Equal(lines, log.Messages.Count);
        Assert.True(transport.Writes.Count + transport.Features.Count > sent, "the setup and the speed went out again");

        clock.Advance(TimeSpan.FromHours(1));
        transport.Generation = 5;
        controller.ApplyPending();
        Assert.Contains("C0 reconnected: setup replayed (transport generation 5)", log.Messages);
    }

    // FanControl refreshing again and again builds the controller again each time: with the process's
    // budgets the first speeds of its first three builds in an hour are logged, a fourth build's go
    // out without a line, and a logged reconnect of that build logs its speeds again.
    [Fact]
    public void AFourthBuildInAnHour_SendsItsFirstSpeedsWithoutALine_UntilALoggedReconnect() {
        var transport = new FakeDeviceTransport();
        var clock = new FakeClock();
        var log = new FakeLogger();
        var budgets = new LogBudgets();
        FanController Build() {
            var built = new FanController(0, transport, new SlProtocol(), NoStartStop, clock, log, budgets);
            built.SetTarget(0, 50);
            built.ApplyPending();
            clock.Advance(TimeSpan.FromSeconds(30));
            return built;
        }

        for (int build = 0; build < 3; build++) {
            _ = Build();
        }

        Assert.Equal(3, log.Messages.Count(m => m == "Set C0:0 = 50%"));
        int sent = transport.Features.Count;
        FanController fourth = Build();
        Assert.Equal(3, log.Messages.Count(m => m == "Set C0:0 = 50%"));
        Assert.True(transport.Features.Count > sent, "the fourth build's speed went out");

        int beforeReconnect = log.Messages.Count;
        clock.Advance(TimeSpan.FromHours(1));
        transport.Generation = 1;
        fourth.ApplyPending();
        Assert.Equal(4, log.Messages.Count(m => m == "Set C0:0 = 50%"));
        IReadOnlyList<string> reconnect = log.Messages.Skip(beforeReconnect).ToList();
        Assert.Contains("C0 reconnected: setup replayed (transport generation 1)", reconnect);
        Assert.Contains("Set C0:0 = 50%", reconnect);
    }

    // A reconnect that is not logged re-sends the speeds it had quietly, but a channel that had no
    // speed then has nothing re-sent: the first speed FanControl gives it later is its first, and logged.
    // A speed of 0% is a speed like any other: it is re-sent quietly, not logged again.
    [Theory]
    [InlineData(50)]
    [InlineData(0)]
    public void AChannelWithNoSpeedAtAReconnectThatIsNotLogged_HasItsFirstSpeedLogged(int duty) {
        var (controller, transport, clock, log) = NewLoggedSlController();
        controller.SetTarget(0, duty);
        controller.ApplyPending();
        for (int generation = 1; generation <= 3; generation++) {
            clock.Advance(TimeSpan.FromMinutes(1));
            transport.Generation = generation;
            controller.ApplyPending();
        }

        int lines = log.Messages.Count;
        clock.Advance(TimeSpan.FromMinutes(1));
        transport.Generation = 4;
        controller.ApplyPending();
        Assert.Equal(lines, log.Messages.Count); // the fourth reconnect and the speed it re-sends, 0% as much as any

        controller.SetTarget(1, 70);
        controller.ApplyPending();

        Assert.Equal(new[] { "Set C0:1 = 70%" }, log.Messages.Skip(lines));
    }
}

