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

/// <summary>
/// The original Uni Hub's controller over a scripted transport: its sensor ids, the startup firmware
/// check and population probe, what a duty change puts on the wire and with which pauses (a speed
/// and its rpm switch, or a channel's handover to the motherboard header, 50 ms after each, then the
/// mode and its commit, 50 ms, as L-Connect 1's SetFan sends them), every transition of a channel
/// between FanControl and the header, a mode that is still owed after a failed tick, the 15-second
/// re-send, the re-send after a reconnect, and how rpm readings are cached, kept on garbage, aged out
/// and forgotten.
/// </summary>
public sealed class LegacyUniHubControllerTests : IDisposable {
    private static readonly byte[] HubVersion = { 0xE0, 0x50, 0x16, 0x01, 0x03 };

    private readonly FakeDeviceTransport _transport = new FakeDeviceTransport();
    private readonly FakeClock _clock = new FakeClock();
    private readonly FakeDelay _delay = new FakeDelay();
    private readonly FakeLogger _log = new FakeLogger();

    public void Dispose() => _transport.Dispose();

    private LegacyUniHubController NewController(int index = 0)
        => new LegacyUniHubController(index, _transport, _clock, _delay, _log);

    // A hub whose channels read the given rpm in order and whose others read 0.
    private void SpinChannels(params int[] rpms) {
        _transport.VendorReplyFor = (index, length) => {
            for (int channel = 0; channel < rpms.Length; channel++) {
                if (index == LegacyUniHubProtocol.RpmRegister(channel)) {
                    return new[] { (byte)(rpms[channel] & 0xFF), (byte)(rpms[channel] >> 8) };
                }
            }

            return index == LegacyUniHubProtocol.VersionRegister ? HubVersion : null;
        };
    }

    private static KeyValuePair<ushort, byte[]> Written(int register, params byte[] data)
        => new KeyValuePair<ushort, byte[]>((ushort)register, data);

    private void AssertWrites(params KeyValuePair<ushort, byte[]>[] expected) {
        Assert.Equal(expected.Select(w => w.Key), _transport.VendorWrites.Select(w => w.Key));
        for (int i = 0; i < expected.Length; i++) {
            Assert.Equal(expected[i].Value, _transport.VendorWrites[i].Value);
        }
    }

    // The first speed starts the hub's wait for the rest of FanControl's first pass
    // (LegacyUniHubController.EngageGrace); this runs the wait out, writing nothing, so the next
    // ApplyPending sets the hub up.
    private void RunOutTheEngageGrace(LegacyUniHubController controller) {
        controller.ApplyPending();
        Assert.Empty(_transport.VendorWrites);
        _clock.Advance(LegacyUniHubController.EngageGrace);
    }

    private ushort[] WrittenRegisters() => _transport.VendorWrites.Select(w => w.Key).ToArray();

    [Fact]
    public void Constructor_RejectsMissingParts() {
        Assert.Throws<ArgumentNullException>(() => new LegacyUniHubController(0, null!, _clock, _delay, _log));
        Assert.Throws<ArgumentNullException>(() => new LegacyUniHubController(0, _transport, null!, _delay, _log));
        Assert.Throws<ArgumentNullException>(() => new LegacyUniHubController(0, _transport, _clock, null!, _log));
        Assert.Throws<ArgumentNullException>(() => new LegacyUniHubController(0, _transport, _clock, _delay, null!));
    }

    [Fact]
    public void Describe_UsesTheUniIdScheme_WithTheHubsName() {
        using LegacyUniHubController controller = NewController(index: 1);

        ChannelDescriptor descriptor = controller.Describe(2);

        Assert.Equal(4, controller.ChannelCount);
        Assert.Equal("LianLi/1/ch2/ctl", descriptor.ControlId);
        Assert.Equal("Lian Li Uni Hub #2 Ch 3", descriptor.ControlName);
        Assert.Equal("LianLi/1/ch2/fan", descriptor.RpmId);
        Assert.Equal("Lian Li Uni Hub #2 Ch 3 RPM", descriptor.RpmName);
    }

    [Fact]
    public void ReadFirmwareVersion_ReadsTheFiveBytesWithTheReadRequest_AndFormatsThemAsHex() {
        SpinChannels();
        using LegacyUniHubController controller = NewController();

        Assert.Equal("e0.50.16.1.3", controller.ReadFirmwareVersion());
        Assert.Equal(new[] { LegacyUniHubProtocol.VersionRegister }, _transport.VendorReads);
        Assert.Equal(new byte[] { 0x81 }, _transport.VendorRequests);
        Assert.Empty(_log.Messages);
    }

    [Fact]
    public void ReadFirmwareVersion_Throws_ForAReplyThatIsNotTheHubs() {
        _transport.VendorReplyFor = (index, length) => new byte[] { 0xE0, 0x50 };
        using LegacyUniHubController controller = NewController();

        IOException failure = Assert.Throws<IOException>(() => controller.ReadFirmwareVersion());

        Assert.Equal("U0 firmware version reply [e0.50] is not an original Uni Hub's (five bytes, the first 0xe0)", failure.Message);
    }

    [Theory]
    [InlineData(0x03)]
    [InlineData(0x00)]
    [InlineData(0x1F)]
    public void ReadFirmwareVersion_OfAKindLConnectOneRefuses_Throws_AndWritesNothing(byte fourth) {
        _transport.VendorReplyFor = (index, length) => new byte[] { 0xE0, 0x50, 0x16, fourth, 0x03 };
        using LegacyUniHubController controller = NewController();

        IOException refused = Assert.Throws<IOException>(() => controller.ReadFirmwareVersion());

        Assert.Equal(
            "U0 firmware e0.50.16." + fourth.ToString("x", System.Globalization.CultureInfo.InvariantCulture)
                + ".3 is of a kind L-Connect 1 refuses (the fourth byte's low nibble is not 1 or 2), so it is not driven",
            refused.Message);
        Assert.Empty(_transport.VendorWrites);
        Assert.Empty(_log.Messages);
    }

    [Fact]
    public void ReadFirmwareVersion_OfTheSecondKindLConnectOneKnows_IsDriven() {
        _transport.VendorReplyFor = (index, length) => new byte[] { 0xE0, 0x50, 0x16, 0x12, 0x03 };
        using LegacyUniHubController controller = NewController();

        Assert.Equal("e0.50.16.12.3", controller.ReadFirmwareVersion());
        Assert.Empty(_log.Messages);
    }

    [Fact]
    public void ProbePopulation_ShowsOnlyTheChannelsWithASpinningFan() {
        // Channel 3 reads above any fan's speed, which counts as garbage, not as a fan.
        SpinChannels(855, 0, 840, 7000);
        using LegacyUniHubController controller = NewController();
        Assert.True(controller.IsChannelPopulated(1)); // every channel is shown before the probe

        controller.ProbePopulation();

        Assert.Equal(new[] { true, false, true, false }, Enumerable.Range(0, 4).Select(controller.IsChannelPopulated));
        Assert.Equal(4 * LegacyUniHubController.PopulationProbeReads, _transport.VendorReads.Count);
    }

    [Fact]
    public void ProbePopulation_ShowsEveryChannel_WhenNoneSpinsOrEveryReplyIsShort() {
        _transport.VendorReplyFor = (index, length) => new byte[] { 0x01 };
        using LegacyUniHubController controller = NewController();

        controller.ProbePopulation();

        Assert.All(Enumerable.Range(0, 4), channel => Assert.True(controller.IsChannelPopulated(channel)));
    }

    [Fact]
    public void ProbePopulation_LetsAFailedReadThrow_LeavingEveryChannelShown() {
        _transport.FailVendor = true;
        using LegacyUniHubController controller = NewController();

        Assert.Throws<IOException>(() => controller.ProbePopulation());

        Assert.All(Enumerable.Range(0, 4), channel => Assert.True(controller.IsChannelPopulated(channel)));
    }

    [Fact]
    public void ApplyPending_WritesNothing_UntilATargetIsSet() {
        using LegacyUniHubController controller = NewController();

        controller.ApplyPending();

        Assert.Empty(_transport.VendorWrites);
        Assert.Empty(_delay.Waits);
    }

    // FanControl refreshing again and again builds the hub again each time: its channels' first
    // speeds and hand-overs are logged for its first three builds in an hour, and a fourth's go out
    // without a line.
    [Fact]
    public void AFourthBuildInAnHour_SendsItsFirstSpeedsWithoutALine() {
        var budgets = new LogBudgets();
        for (int build = 0; build < 4; build++) {
            var built = new LegacyUniHubController(0, _transport, _clock, _delay, _log, budgets);
            built.SetTarget(0, 50);
            built.ApplyPending();
            _clock.Advance(LegacyUniHubController.EngageGrace);
            int sent = _transport.VendorWrites.Count;
            built.ApplyPending();
            Assert.True(_transport.VendorWrites.Count > sent, "the build's speeds went out");
            _clock.Advance(TimeSpan.FromSeconds(30));
        }

        Assert.Equal(3, _log.Messages.Count(m => m == "Set U0:0 = 50% (1350 rpm target)"));
        Assert.Equal(3, _log.Messages.Count(m => m == "U0:1 has no speed from FanControl; handed to the motherboard header"));
    }

    // FanControl sets the controls of its first pass after Load one after another, each waking the
    // worker: the hub writes nothing until the pass is in, so a channel whose Set comes a moment
    // after the first is never handed to the header and taken back.
    [Fact]
    public void ApplyPending_WaitsOutTheEngageGrace_SoNoChannelIsHandedOverBeforeItsSetArrives() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(0, 50);
        controller.ApplyPending(); // the worker's wake at the first Set
        _clock.Advance(TimeSpan.FromSeconds(1));
        controller.SetTarget(2, 50);
        controller.ApplyPending();
        Assert.Empty(_transport.VendorWrites);

        _clock.Advance(LegacyUniHubController.EngageGrace - TimeSpan.FromSeconds(1));
        controller.ApplyPending();

        Assert.Equal(
            new[] {
                "Set U0:0 = 50% (1350 rpm target)",
                "U0:1 has no speed from FanControl; handed to the motherboard header",
                "Set U0:2 = 50% (1350 rpm target)",
                "U0:3 has no speed from FanControl; handed to the motherboard header",
            },
            _log.Messages);
        Assert.Equal(new byte[] { 0x31, 0xFA }, _transport.VendorWrites[_transport.VendorWrites.Count - 2].Value);
    }

    // A speed taken back before the wait is over leaves the hub as found, and the next one starts the
    // wait again.
    [Fact]
    public void ApplyPending_ASpeedReleasedBeforeTheGraceRunsOut_StartsTheWaitAgain() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        _clock.Advance(TimeSpan.FromSeconds(1));
        controller.ReleaseChannel(0);
        controller.ApplyPending();
        controller.SetTarget(0, 50);
        _clock.Advance(TimeSpan.FromSeconds(1));
        controller.ApplyPending();
        Assert.Empty(_transport.VendorWrites);

        _clock.Advance(LegacyUniHubController.EngageGrace);
        controller.ApplyPending();

        Assert.Equal(0xE8A0, _transport.VendorWrites[0].Key);
    }

    [Fact]
    public void ApplyPending_SetsEveryChannelAsLConnectOnesSetFan_ThenTheModeAndItsCommit_FiftyMillisecondsAfterEach() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(0, 100);
        controller.SetTarget(2, 0);

        RunOutTheEngageGrace(controller);
        controller.ApplyPending();

        // deviceFan.js, SetFan: SetFanRPM for a channel the hub drives, SetFanDuty(i, 0) for one on
        // the motherboard header, 50 ms after each, then SwitchFan naming the header's channels.
        AssertWrites(
            Written(0xE8A0, 0x6C, 0x07), // 1900 rpm
            Written(0xE890, 0x01),       // its switch to rpm
            Written(0xE891, 0x00),       // channel 1 to duty...
            Written(0xE81A, 0x00),       // ...of 0, on the header
            Written(0xE8A4, 0x20, 0x03), // 800 rpm
            Written(0xE892, 0x01),
            Written(0xE893, 0x00),
            Written(0xE81E, 0x00),
            Written(0xE021, 0x31, 0xFA), // channels 1 and 3 on the header
            Written(0xE02F, 0x01));
        Assert.All(_transport.VendorRequests, request => Assert.Equal(0x80, request));
        Assert.Equal(Enumerable.Repeat(TimeSpan.FromMilliseconds(50), 5), _delay.Waits);
        Assert.Equal(
            new[] {
                "Set U0:0 = 100% (1900 rpm target)",
                "U0:1 has no speed from FanControl; handed to the motherboard header",
                "Set U0:2 = 0% (800 rpm target)",
                "U0:3 has no speed from FanControl; handed to the motherboard header",
            },
            _log.Messages);
    }

    [Fact]
    public void ApplyPending_EveryChannelDriven_PutsAllFourUnderTheHub() {
        using LegacyUniHubController controller = NewController();
        for (int channel = 0; channel < 4; channel++) {
            controller.SetTarget(channel, 50);
        }

        RunOutTheEngageGrace(controller);
        controller.ApplyPending();

        Assert.Equal(new ushort[] { 0xE8A0, 0xE890, 0xE8A2, 0xE891, 0xE8A4, 0xE892, 0xE8A6, 0xE893, 0xE021, 0xE02F }, WrittenRegisters());
        Assert.Equal(new byte[] { 0x31, 0xF0 }, _transport.VendorWrites[8].Value);
    }

    [Fact]
    public void ApplyPending_AReleasedChannel_GoesBackToTheHeader_AndIsTakenBackWhenDrivenAgain() {
        using LegacyUniHubController controller = NewController();
        for (int channel = 0; channel < 4; channel++) {
            controller.SetTarget(channel, 50);
        }

        RunOutTheEngageGrace(controller);
        controller.ApplyPending();
        _transport.VendorWrites.Clear();

        controller.ReleaseChannel(2);
        controller.ApplyPending();
        AssertWrites(Written(0xE892, 0x00), Written(0xE81C, 0x00), Written(0xE021, 0x31, 0xF4), Written(0xE02F, 0x01));
        Assert.Equal("U0:2 has no speed from FanControl; handed to the motherboard header", _log.Messages[_log.Messages.Count - 1]);
        _transport.VendorWrites.Clear();

        controller.ApplyPending(); // handed over once: nothing more to send
        Assert.Empty(_transport.VendorWrites);

        controller.SetTarget(2, 60);
        controller.ApplyPending();
        AssertWrites(Written(0xE8A4, 0xB4, 0x05), Written(0xE892, 0x01), Written(0xE021, 0x31, 0xF0), Written(0xE02F, 0x01));
        Assert.Equal("Set U0:2 = 60% (1460 rpm target)", _log.Messages[_log.Messages.Count - 1]);
    }

    [Fact]
    public void ApplyPending_EveryChannelReleased_HandsAllFourToTheHeader_AndKeepsThemThereAfterAReconnect() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(0, 50);
        RunOutTheEngageGrace(controller);
        controller.ApplyPending();
        controller.ReleaseChannel(0);
        controller.ApplyPending();
        Assert.Equal(new byte[] { 0x31, 0xFF }, _transport.VendorWrites[_transport.VendorWrites.Count - 2].Value);
        _transport.VendorWrites.Clear();

        // The hub may have reset while it was gone: every channel is handed over again, though none
        // has a speed, since FanControl drove the hub before.
        _transport.Generation = 1;
        controller.ApplyPending();

        Assert.Equal(new ushort[] { 0xE890, 0xE818, 0xE891, 0xE81A, 0xE892, 0xE81C, 0xE893, 0xE81E, 0xE021, 0xE02F }, WrittenRegisters());
        Assert.Equal(new byte[] { 0x31, 0xFF }, _transport.VendorWrites[8].Value);
    }

    [Fact]
    public void ApplyPending_TheRefreshResendsTheSpeeds_AndTheModeWithTheHeadersChannels_ButNotTheHandover() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(1, 50);
        RunOutTheEngageGrace(controller);
        controller.ApplyPending();
        _transport.VendorWrites.Clear();
        int logged = _log.Messages.Count;

        _clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();

        AssertWrites(Written(0xE8A2, 0x46, 0x05), Written(0xE891, 0x01), Written(0xE021, 0x31, 0xFD), Written(0xE02F, 0x01));
        Assert.Equal(logged, _log.Messages.Count);
    }

    [Fact]
    public void ApplyPending_ResendsOnlyWhatChanged_OrIsDueForItsRefresh_AndLogsOnlyTheFirstSpeed() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(0, 50);
        RunOutTheEngageGrace(controller);
        controller.ApplyPending();
        _transport.VendorWrites.Clear();
        int logged = _log.Messages.Count;

        controller.ApplyPending();
        Assert.Empty(_transport.VendorWrites);

        controller.SetTarget(0, 60);
        controller.ApplyPending();
        Assert.Equal(new ushort[] { 0xE8A0, 0xE890, 0xE021, 0xE02F }, WrittenRegisters());
        _transport.VendorWrites.Clear();

        _clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        Assert.Equal(new ushort[] { 0xE8A0, 0xE890, 0xE021, 0xE02F }, WrittenRegisters());
        Assert.Equal(logged, _log.Messages.Count);
    }

    // 0% is a speed like any other: it engages the hub and is sent as the slowest target, and only
    // the channel's first speed is logged, even when that first speed was 0%.
    [Fact]
    public void ApplyPending_AZeroPercentSpeed_EngagesTheHub_AndAChangeFromItIsNotLoggedAgain() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(0, 0);
        RunOutTheEngageGrace(controller);
        controller.ApplyPending();

        Assert.Equal((ushort)0xE8A0, _transport.VendorWrites[0].Key);
        Assert.Equal(new byte[] { 0x20, 0x03 }, _transport.VendorWrites[0].Value); // 800 rpm
        Assert.Contains("Set U0:0 = 0% (800 rpm target)", _log.Messages);
        int logged = _log.Messages.Count;

        controller.SetTarget(0, 60);
        controller.ApplyPending();

        Assert.Equal(logged, _log.Messages.Count);
    }

    [Fact]
    public void ApplyPending_AModeThatFailed_IsSentOnTheNextTick_WithNothingElseDue() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(0, 50);
        _transport.FailVendorWriteWhen = register => register == LegacyUniHubProtocol.ActionRegister;
        RunOutTheEngageGrace(controller);
        Assert.Throws<IOException>(() => controller.ApplyPending());
        _transport.VendorWrites.Clear();

        _transport.FailVendorWriteWhen = null;
        controller.ApplyPending();
        Assert.Equal(new ushort[] { 0xE021, 0xE02F }, WrittenRegisters());
        _transport.VendorWrites.Clear();

        controller.ApplyPending(); // paid: nothing more is owed
        Assert.Empty(_transport.VendorWrites);
    }

    // L-Connect 1 carries on to the next channel when one fails (deviceFan.js, SetFan): a speed the
    // hub refuses holds up neither the other channels nor the mode, which names what went through,
    // and is tried again, with the mode after it, on the next tick.
    [Fact]
    public void ApplyPending_ARefusedSpeed_HoldsUpNeitherTheOtherChannelsNorTheMode_AndIsRetried() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(0, 50);
        controller.SetTarget(1, 50);
        _transport.FailVendorWriteWhen = register => register == LegacyUniHubProtocol.SpeedRegister(1);
        RunOutTheEngageGrace(controller);

        IOException refused = Assert.Throws<IOException>(() => controller.ApplyPending());
        Assert.Equal("ch1: simulated vendor write failure", refused.Message);
        Assert.Equal(new ushort[] { 0xE8A0, 0xE890, 0xE892, 0xE81C, 0xE893, 0xE81E, 0xE021, 0xE02F }, WrittenRegisters());
        Assert.Equal(new byte[] { 0x31, 0xFC }, _transport.VendorWrites[6].Value); // channels 2 and 3 on the header
        _transport.VendorWrites.Clear();

        _transport.FailVendorWriteWhen = null;
        controller.ApplyPending();

        Assert.Equal(new ushort[] { 0xE8A2, 0xE891, 0xE021, 0xE02F }, WrittenRegisters());
    }

    [Fact]
    public void ApplyPending_ARefusedHandover_HoldsUpNeitherTheOtherChannelsNorTheMode_AndIsRetried() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(0, 50);
        _transport.FailVendorWriteWhen = register => register == LegacyUniHubProtocol.DutyRegister(1);
        RunOutTheEngageGrace(controller);

        Assert.Throws<IOException>(() => controller.ApplyPending());
        Assert.Equal(new ushort[] { 0xE8A0, 0xE890, 0xE891, 0xE892, 0xE81C, 0xE893, 0xE81E, 0xE021, 0xE02F }, WrittenRegisters());
        Assert.Equal(new byte[] { 0x31, 0xFC }, _transport.VendorWrites[7].Value);
        _transport.VendorWrites.Clear();

        _transport.FailVendorWriteWhen = null;
        controller.ApplyPending();

        Assert.Equal(new ushort[] { 0xE891, 0xE81A, 0xE021, 0xE02F }, WrittenRegisters());
        Assert.Equal(new byte[] { 0x31, 0xFE }, _transport.VendorWrites[2].Value);
    }

    // A channel the hub refuses on every tick: it is tried each tick and the refusal named each
    // time, for the loop to log once, while the mode, which nothing new went through for, is not
    // sent again; two refused channels are named together.
    [Fact]
    public void ApplyPending_ChannelsRefusedOnEveryTick_AreTriedEachTick_WithoutTheModeGoingOutAgain() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(0, 50);
        controller.SetTarget(1, 50);
        controller.SetTarget(3, 50);
        _transport.FailVendorWriteWhen = register => register == LegacyUniHubProtocol.SpeedRegister(1) || register == LegacyUniHubProtocol.SpeedRegister(3);
        RunOutTheEngageGrace(controller);
        Assert.Throws<IOException>(() => controller.ApplyPending());
        _transport.VendorWrites.Clear();

        IOException refused = Assert.Throws<IOException>(() => controller.ApplyPending());

        Assert.Equal("ch1: simulated vendor write failure; ch3: simulated vendor write failure", refused.Message);
        Assert.Empty(_transport.VendorWrites);
    }

    // A handle that faults on a channel reaches nothing more that tick: the rest, and the mode, wait
    // for the reopen, after which everything is sent again.
    [Fact]
    public void ApplyPending_AHandleThatFaultsOnAChannel_StopsTheTick_WithoutTheMode() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(0, 50);
        controller.SetTarget(1, 50);
        _transport.FailVendorWriteWhen = register => {
            if (register != LegacyUniHubProtocol.SpeedRegister(1)) {
                return false;
            }

            _transport.IsFaulted = true;
            return true;
        };
        RunOutTheEngageGrace(controller);

        IOException failed = Assert.Throws<IOException>(() => controller.ApplyPending());

        Assert.Equal("ch1: simulated vendor write failure", failed.Message);
        Assert.Equal(new ushort[] { 0xE8A0, 0xE890 }, WrittenRegisters());
    }

    [Fact]
    public void ReleaseChannel_BeforeAnythingWasWritten_LeavesTheHubAsFound() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(1, 40);
        controller.ReleaseChannel(1);

        controller.ApplyPending();

        Assert.Empty(_transport.VendorWrites);
        Assert.Empty(_log.Messages);
    }

    [Fact]
    public void ApplyPending_AfterAReconnect_ResendsEverySpeed_EveryHandover_AndTheMode() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(0, 50);
        RunOutTheEngageGrace(controller);
        controller.ApplyPending();
        _transport.VendorWrites.Clear();

        _transport.Generation = 1;
        _transport.IsFaulted = true;
        controller.ApplyPending(); // still faulted: nothing is replayed, and the speed is not due
        Assert.Empty(_transport.VendorWrites);

        _transport.IsFaulted = false;
        controller.ApplyPending();

        Assert.Equal(new ushort[] { 0xE8A0, 0xE890, 0xE891, 0xE81A, 0xE892, 0xE81C, 0xE893, 0xE81E, 0xE021, 0xE02F }, WrittenRegisters());
        Assert.Contains("U0 reconnected: speeds re-sent (transport generation 1)", _log.Messages);
        Assert.Equal(2, _log.Messages.Count(line => line == "Set U0:0 = 50% (1350 rpm target)"));
    }

    [Fact]
    public void ReplayOnReconnect_RunsTheRegisteredWork_AfterAReconnect_AndNotBefore() {
        using LegacyUniHubController controller = NewController();
        int replays = 0;
        controller.ReplayOnReconnect(() => {
            replays++;
            return true;
        });

        controller.ApplyPending();
        Assert.Equal(0, replays);

        _transport.Generation = 1;
        controller.ApplyPending();
        Assert.Equal(1, replays); // on the tick that sets the reopened hub up, not a tick later

        controller.ApplyPending();
        Assert.Equal(1, replays);
    }

    [Fact]
    public void ReplayOnReconnect_ARefusedReplay_IsTriedAgainOnTheKeepaliveInterval_WithoutAnotherReconnect() {
        using LegacyUniHubController controller = NewController();
        int replays = 0;
        controller.ReplayOnReconnect(() => ++replays >= 2);

        _transport.Generation = 1;
        controller.ApplyPending();
        Assert.Equal(1, replays);

        controller.ApplyPending(); // refused: not again before the keepalive interval
        Assert.Equal(1, replays);

        _clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        _clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending(); // done the time before: nothing more is owed
        Assert.Equal(2, replays);
    }

#if ENABLE_ARGB
    [Fact]
    public void HandLightingToMotherboard_WritesTheLightingSourceAndItsCommit_ThenWaitsFiftyMilliseconds() {
        using LegacyUniHubController controller = NewController();

        controller.HandLightingToMotherboard();

        AssertWrites(Written(0xE021, 0x30, 0x01), Written(0xE02F, 0x01));
        Assert.Equal(new byte[] { 0x80, 0x80 }, _transport.VendorRequests);
        Assert.Equal(new[] { TimeSpan.FromMilliseconds(50) }, _delay.Waits);
    }

    [Fact]
    public void OweReplay_RunsTheRegisteredWorkOnTheNextTick_AndAgainOnTheKeepaliveIntervalUntilItIsDone() {
        using LegacyUniHubController controller = NewController();
        int replays = 0;
        controller.ReplayOnReconnect(() => ++replays >= 2);

        controller.OweReplay();
        controller.ApplyPending();
        Assert.Equal(1, replays);

        controller.ApplyPending(); // refused: not again before the keepalive interval
        Assert.Equal(1, replays);

        _clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        _clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending(); // done the time before: nothing more is owed
        Assert.Equal(2, replays);
    }
#endif

    [Fact]
    public void PollRpm_CachesEachChannel_AndKeepsTheLastGoodValueOnAShortReply() {
        SpinChannels(855, 0, 840, 0);
        using LegacyUniHubController controller = NewController();
        Assert.Null(controller.GetRpm(0));

        controller.PollRpm();
        Assert.Equal(855f, controller.GetRpm(0));
        Assert.Equal(0f, controller.GetRpm(1));
        Assert.Equal(840f, controller.GetRpm(2));
        Assert.All(_transport.VendorRequests, request => Assert.Equal(0x81, request));

        _transport.VendorReplyFor = (index, length) => new byte[] { 0x01 };
        controller.PollRpm();
        Assert.Equal(855f, controller.GetRpm(0));
        Assert.Contains("U0:0 implausible rpm (short reply) ignored, keeping 855", _log.Messages);

        controller.PollRpm(); // logged once per run of garbage
        Assert.Single(_log.Messages, line => line.Contains("U0:0 implausible", StringComparison.Ordinal));

        SpinChannels(900, 0, 840, 0);
        controller.PollRpm();
        Assert.Equal(900f, controller.GetRpm(0));
        Assert.Contains("U0:0 rpm recovered (900)", _log.Messages);
    }

    [Fact]
    public void PollRpm_IgnoresAnImplausibleReading() {
        _transport.VendorReplyFor = (index, length) => new byte[] { 0xFF, 0xFF }; // 65535 rpm
        using LegacyUniHubController controller = NewController();

        controller.PollRpm();

        Assert.Null(controller.GetRpm(0));
        Assert.Contains("U0:0 implausible rpm 65535 ignored, keeping no reading", _log.Messages);
    }

    [Fact]
    public void PollRpm_ARunOfDifferentImplausibleReadings_IsLoggedOnce() {
        SpinChannels(855, 0, 840, 0);
        using LegacyUniHubController controller = NewController();
        controller.PollRpm();

        _transport.VendorReplyFor = (index, length) => new byte[] { 0xFF, 0xFF }; // 65535 rpm
        controller.PollRpm();
        _transport.VendorReplyFor = (index, length) => new byte[] { 0x01 };
        controller.PollRpm();

        Assert.Equal(855f, controller.GetRpm(0));
        Assert.Single(_log.Messages, line => line.StartsWith("U0:0 implausible", StringComparison.Ordinal));
    }

    [Fact]
    public void GetRpm_ReadsNothing_OnceTheLastGoodReadingIsOlderThanItsLifetime() {
        SpinChannels(855, 0, 840, 0);
        using LegacyUniHubController controller = NewController();
        controller.PollRpm();
        _transport.VendorReplyFor = (index, length) => new byte[] { 0x01 };

        for (long poll = 0; poll < PolledReading.LifetimePolls; poll++) {
            controller.PollRpm();
        }

        Assert.Equal(855f, controller.GetRpm(0));

        controller.PollRpm();
        Assert.Null(controller.GetRpm(0));
    }

    [Fact]
    public void ForgetReadings_ClearsEveryChannel() {
        SpinChannels(855, 0, 840, 0);
        using LegacyUniHubController controller = NewController();
        controller.PollRpm();

        controller.ForgetReadings();

        Assert.All(Enumerable.Range(0, 4), channel => Assert.Null(controller.GetRpm(channel)));
    }

    // ---------- log volume (operational-awareness.md, "Log Volume") ----------

    [Fact]
    public void LogVolume_ADayOfSteadyRunning_WithTheDutiesMovingAndTheRefreshResending_WritesNothing() {
        SpinChannels(855, 0, 840, 0);
        using LegacyUniHubController controller = NewController();
        using var loop = new ControllerLoop(0, controller, _log, 1000, _clock);
        controller.SetTarget(0, 50);
        controller.SetTarget(2, 50);
        RunOutTheEngageGrace(controller);
        loop.Tick();
        int startup = _log.Messages.Count;

        LongRun.Run(loop, _clock, LongRun.Day, tick => {
            if (LongRun.MovingDuty(tick) is int duty) {
                controller.SetTarget(0, duty);
                controller.SetTarget(2, 100 - duty);
            }
        });

        Assert.Empty(LongRun.Since(_log, startup));
        // The refresh did re-send all day: every fifteen seconds, both speeds and the mode.
        Assert.True(_transport.VendorWrites.Count(w => w.Key == LegacyUniHubProtocol.ActionRegister) >= LongRun.Day / 15);
    }

    [Fact]
    public void LogVolume_AnHourLongOutage_AndItsRecovery_WriteTheFailuresOnce_ThenTheReconnect() {
        SpinChannels(855, 0, 840, 0);
        using LegacyUniHubController controller = NewController();
        using var loop = new ControllerLoop(0, controller, _log, 1000, _clock);
        controller.SetTarget(0, 50);
        controller.SetTarget(2, 50);
        RunOutTheEngageGrace(controller);
        loop.Tick();
        int startup = _log.Messages.Count;

        _transport.FailVendor = true;
        _transport.IsFaulted = true;
        _transport.Generation = 1;
        LongRun.Run(loop, _clock, LongRun.Hour, tick => controller.SetTarget(0, LongRun.MovingDuty(tick) ?? 50));
        _transport.FailVendor = false;
        _transport.IsFaulted = false;
        LongRun.Run(loop, _clock, LongRun.Hour);

        IReadOnlyList<string> lines = LongRun.Since(_log, startup);
        Assert.Equal(
            new[] {
                "apply err C0: ch0: simulated vendor write failure",
                "poll err C0: simulated vendor read failure",
                "U0 reconnected: speeds re-sent (transport generation 1)",
                "Set U0:0 = 50% (1350 rpm target)",
                "U0:1 has no speed from FanControl; handed to the motherboard header",
                "Set U0:2 = 50% (1350 rpm target)",
                "U0:3 has no speed from FanControl; handed to the motherboard header",
            },
            lines.Take(7));
        Assert.Matches(@"^apply C0 recovered after \d+ failed tick\(s\)$", lines[7]);
        Assert.Equal("poll C0 recovered after 3600 failed tick(s)", lines[8]);
        Assert.Equal(9, lines.Count);
    }

    // A hub that keeps faulting a few ticks after each reconnect, all day: every reconnect re-sends
    // the speeds, the handovers and the mode, but only the first three in an hour are logged, and the
    // loop sums the rest up once an hour.
    [Fact]
    public void LogVolume_AHubThatKeepsFaultingAfterEachReconnect_LogsThreeRunsInFull_ThenOneLineAnHour() {
        SpinChannels(855, 0, 840, 0);
        using LegacyUniHubController controller = NewController();
        using var loop = new ControllerLoop(0, controller, _log, 1000, _clock);
        controller.SetTarget(0, 50);
        RunOutTheEngageGrace(controller);
        loop.Tick();
        int startup = _log.Messages.Count;

        LongRun.Run(loop, _clock, LongRun.Day, tick => {
            bool down = tick % 10 == 0;
            if (down && !_transport.IsFaulted) {
                _transport.Generation++;
            }

            _transport.IsFaulted = down;
            _transport.FailVendor = down;
        });
        _transport.IsFaulted = false;
        _transport.FailVendor = false;
        int resends = _transport.VendorWrites.Count(w => w.Key == LegacyUniHubProtocol.SpeedRegister(0));
        LongRun.Run(loop, _clock, 2 * LongRun.Hour);

        IReadOnlyList<string> lines = LongRun.Since(_log, startup);
        Assert.True(resends > LongRun.Day / 10, "every reconnect re-sends the speed");
        var firstRuns = new List<string>();
        for (int generation = 1; generation <= 3; generation++) {
            firstRuns.Add("poll err C0: simulated vendor read failure");
            firstRuns.Add("U0 reconnected: speeds re-sent (transport generation " + generation.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
            firstRuns.Add("Set U0:0 = 50% (1350 rpm target)");
            firstRuns.Add("U0:1 has no speed from FanControl; handed to the motherboard header");
            firstRuns.Add("U0:2 has no speed from FanControl; handed to the motherboard header");
            firstRuns.Add("U0:3 has no speed from FanControl; handed to the motherboard header");
            firstRuns.Add("poll C0 recovered after 1 failed tick(s)");
        }

        LongRun.AssertLines(LongRun.FlappingDayLines(firstRuns, "poll: simulated vendor read failure"), lines);
    }

    // A channel that gives a short reply one poll in ten, all day: the reading is ignored every time,
    // while the log has the first three runs of it, when each starts and ends, then one line an hour.
    [Fact]
    public void LogVolume_AChannelThatReadsGarbageOnAndOff_AllDay_LogsThreeRunsInFull_ThenOneLineAnHour() {
        SpinChannels(855, 0, 840, 0);
        using LegacyUniHubController controller = NewController();
        using var loop = new ControllerLoop(0, controller, _log, 1000, _clock);
        loop.Tick();
        int startup = _log.Messages.Count;
        Func<ushort, int, byte[]?> spinning = _transport.VendorReplyFor!;
        Func<ushort, int, byte[]?> garbage = (index, length) => index == LegacyUniHubProtocol.RpmRegister(0) ? new byte[] { 0x01 } : spinning(index, length);

        LongRun.RunFlappingDay(loop, _clock, down => _transport.VendorReplyFor = down ? garbage : spinning);

        var firstRuns = new List<string>();
        for (int run = 0; run < 3; run++) {
            firstRuns.Add("U0:0 implausible rpm (short reply) ignored, keeping 855");
            firstRuns.Add("U0:0 rpm recovered (855)");
        }

        LongRun.AssertLines(LongRun.RunLogDayLines(firstRuns, "U0", "rpm 0: implausible rpm (short reply)"), LongRun.Since(_log, startup));
    }

    // A hub that opens but times out on one register every time, through the real transport: the
    // poll is one long run of failures and the first three reopens are logged, so nothing repeats.
    [Fact]
    public void LogVolume_AHubThatReopensAndFailsAgain_AllDay_WritesItsFirstFailureOnly() {
        const string Path = @"\\?\usb#vid_0cf2&pid_7750&mi_00#8&59c9463&0&0000#{6987b675-8cbc-4bd3-a557-c627cea223dc}";
        var api = new FakeWinUsbApi {
            ControlReplyFor = index => index == LegacyUniHubProtocol.RpmRegister(0) ? new byte[] { 0x57, 0x03 } : new byte[] { 0x00, 0x00 },
            ControlFailureFor = index => index == LegacyUniHubProtocol.RpmRegister(2) ? FakeWinUsbApi.ErrorSemTimeout : 0,
        };
        var callClock = new FakeDeviceCallClock();
        var gate = new DeviceCallGate(new FakeDeviceCallRunner(), callClock, _log);
        using WinUsbControlTransport transport = WinUsbControlTransport.Open(Path, _log, api, gate, System.Threading.CancellationToken.None);
        var controller = new LegacyUniHubController(0, transport, _clock, _delay, _log);
        using var loop = new ControllerLoop(0, controller, _log, 1000, _clock);
        controller.SetTarget(0, 50);

        RunOutTheEngageGrace(controller);
        LongRun.Run(loop, _clock, LongRun.Day, callClock: callClock);

        int opens = api.Calls.Count(call => call.StartsWith("OpenDevice", StringComparison.Ordinal));
        Assert.Equal(LongRun.Day, opens); // reopened at every poll, as the other transports are
        Assert.Equal(
            new[] {
                "Set U0:0 = 50% (1350 rpm target)",
                "U0:1 has no speed from FanControl; handed to the motherboard header",
                "U0:2 has no speed from FanControl; handed to the motherboard header",
                "U0:3 has no speed from FanControl; handed to the motherboard header",
                "poll err C0: vendor read 0xE804 failed (error 121); handle faulted for a reopen.",
                "  reopened " + Path + " after 1 faulted transfer(s)",
                "  reopened " + Path + " after 1 faulted transfer(s)",
                "  reopened " + Path + " after 1 faulted transfer(s)",
            },
            _log.Messages);
    }

    [Fact]
    public void Dispose_ClosesTheTransport() {
        LegacyUniHubController controller = NewController();

        controller.Dispose();

        Assert.True(_transport.IsDisposed);
    }

    // A run summed up rather than logged in full - the fourth in an hour - is written when the hub
    // is closed, not lost with it.
    [Fact]
    public void Dispose_WritesWhatIsStillToBeSummedUp() {
        SpinChannels(855, 0, 840, 0);
        Func<ushort, int, byte[]?> spinning = _transport.VendorReplyFor!;
        LegacyUniHubController controller = NewController();
        controller.PollRpm();
        for (int run = 0; run < 4; run++) {
            _clock.Advance(TimeSpan.FromMinutes(1));
            _transport.VendorReplyFor = (index, length) => index == LegacyUniHubProtocol.RpmRegister(0) ? new byte[] { 0x01 } : spinning(index, length);
            controller.PollRpm();
            _transport.VendorReplyFor = spinning;
            controller.PollRpm();
        }

        int logged = _log.Messages.Count;
        controller.Dispose();

        Assert.Equal(
            "U0 is failing on and off: 1 more failure(s) and 1 recovery(ies) before it was closed, the last rpm 0: implausible rpm (short reply)",
            Assert.Single(_log.Messages.Skip(logged)));
    }
}
