using System;
using System.Collections.Generic;
using System.Linq;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>
/// The original Uni Hub's controller over a scripted vendor-control transport: its sensor ids, the
/// startup firmware read and population probe, what a duty change puts on the wire (speed, commit,
/// then the fan mode and its commit), the 15-second re-send, the re-send after a reconnect, and how
/// rpm readings are cached, kept on garbage and forgotten.
/// </summary>
public class LegacyUniHubControllerTests {
    private readonly FakeDeviceTransport _transport = new FakeDeviceTransport();
    private readonly FakeClock _clock = new FakeClock();
    private readonly FakeDelay _delay = new FakeDelay();
    private readonly FakeLogger _log = new FakeLogger();

    private LegacyUniHubController NewController(int index = 0)
        => new LegacyUniHubController(index, _transport, _clock, _delay, _log);

    // A hub whose channels 1 and 3 (0 and 2) read the given rpm and whose others read 0.
    private void SpinChannels(params int[] rpms) {
        _transport.VendorReplyFor = (index, length) => {
            for (int channel = 0; channel < rpms.Length; channel++) {
                if (index == LegacyUniHubProtocol.RpmRegister(channel)) {
                    return new[] { (byte)(rpms[channel] & 0xFF), (byte)(rpms[channel] >> 8) };
                }
            }

            return index == LegacyUniHubProtocol.VersionRegister
                ? new byte[] { 0xE0, 0x50, 0x16, 0x01, 0x03 }
                : null;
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
    public void ReadFirmwareVersion_FormatsTheFiveBytesAsHex() {
        SpinChannels();
        using LegacyUniHubController controller = NewController();

        Assert.Equal("e0.50.16.1.3", controller.ReadFirmwareVersion());
        Assert.Equal(new[] { LegacyUniHubProtocol.VersionRegister }, _transport.VendorReads);
    }

    [Fact]
    public void ProbePopulation_ShowsOnlyTheChannelsWithASpinningFan() {
        SpinChannels(855, 0, 840, 0);
        using LegacyUniHubController controller = NewController();
        Assert.True(controller.IsChannelPopulated(1)); // every channel is shown before the probe

        controller.ProbePopulation();

        Assert.Equal(new[] { true, false, true, false }, Enumerable.Range(0, 4).Select(controller.IsChannelPopulated));
        Assert.Equal(4 * LegacyUniHubController.PopulationProbeReads, _transport.VendorReads.Count);
    }

    [Fact]
    public void ProbePopulation_ShowsEveryChannel_WhenNoneSpins_OrTheReadsFail() {
        _transport.FailVendor = true;
        using LegacyUniHubController controller = NewController();

        controller.ProbePopulation();

        Assert.All(Enumerable.Range(0, 4), channel => Assert.True(controller.IsChannelPopulated(channel)));
    }

    [Fact]
    public void ApplyPending_WritesNothing_UntilATargetIsSet() {
        using LegacyUniHubController controller = NewController();

        controller.ApplyPending();

        Assert.Empty(_transport.VendorWrites);
    }

    [Fact]
    public void ApplyPending_WritesTheSpeedAndCommit_ThenTheModeAndCommit_SettlingAfterEachCommit() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(0, 100);
        controller.SetTarget(2, 0);

        controller.ApplyPending();

        AssertWrites(
            Written(0xE8A0, 0x6C, 0x07), // 1900 rpm
            Written(0xE890, 0x01),
            Written(0xE8A4, 0x20, 0x03), // 800 rpm
            Written(0xE892, 0x01),
            Written(0xE021, 0x31, 0xF0),
            Written(0xE02F, 0x01));
        Assert.Equal(3, _delay.Waits.Count);
        Assert.All(_delay.Waits, wait => Assert.Equal(LegacyUniHubController.CommitSettle, wait));
        Assert.Contains(_log.Messages, line => line.Contains("Set U0:0 = 100% (1900 rpm target)"));
    }

    [Fact]
    public void ApplyPending_ResendsOnlyWhatChanged_OrIsDueForItsRefresh() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        _transport.VendorWrites.Clear();

        controller.ApplyPending();
        Assert.Empty(_transport.VendorWrites);

        controller.SetTarget(0, 60);
        controller.ApplyPending();
        Assert.Equal(new ushort[] { 0xE8A0, 0xE890, 0xE021, 0xE02F }, _transport.VendorWrites.Select(w => w.Key));
        _transport.VendorWrites.Clear();

        _clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        Assert.Equal(new ushort[] { 0xE8A0, 0xE890, 0xE021, 0xE02F }, _transport.VendorWrites.Select(w => w.Key));
    }

    [Fact]
    public void ReleaseChannel_StopsItsWrites() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(1, 40);
        controller.ReleaseChannel(1);

        controller.ApplyPending();

        Assert.Empty(_transport.VendorWrites);
    }

    [Fact]
    public void ApplyPending_AfterAReconnect_ResendsEverySpeed() {
        using LegacyUniHubController controller = NewController();
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        _transport.VendorWrites.Clear();

        _transport.Generation = 1;
        _transport.IsFaulted = true;
        controller.ApplyPending(); // still faulted: nothing is replayed, and the speed is not due
        Assert.Empty(_transport.VendorWrites);

        _transport.IsFaulted = false;
        controller.ApplyPending();

        Assert.Equal(new ushort[] { 0xE8A0, 0xE890, 0xE021, 0xE02F }, _transport.VendorWrites.Select(w => w.Key));
        Assert.Contains(_log.Messages, line => line.Contains("U0 reconnected"));
    }

    [Fact]
    public void ReplayOnReconnect_RunsTheRegisteredWork_AfterAReconnect() {
        using LegacyUniHubController controller = NewController();
        int replays = 0;
        controller.ReplayOnReconnect(() => {
            replays++;
            return true;
        });

        _transport.Generation = 1;
        controller.ApplyPending();

        Assert.Equal(1, replays);
    }

    [Fact]
    public void PollRpm_CachesEachChannel_AndKeepsTheLastGoodValueOnAShortReply() {
        SpinChannels(855, 0, 840, 0);
        using LegacyUniHubController controller = NewController();
        Assert.Null(controller.GetRpm(0));

        controller.PollRpm();
        Assert.Equal(855f, controller.GetRpm(0));
        Assert.Equal(0f, controller.GetRpm(1));
        Assert.Equal(840f, controller.GetRpm(2));

        _transport.VendorReplyFor = (index, length) => new byte[] { 0x01 };
        controller.PollRpm();
        Assert.Equal(855f, controller.GetRpm(0));
        Assert.Contains(_log.Messages, line => line.Contains("U0:0 implausible rpm (short reply) ignored, keeping 855"));

        controller.PollRpm(); // logged once per run of garbage
        Assert.Single(_log.Messages, line => line.Contains("U0:0 implausible"));

        SpinChannels(900, 0, 840, 0);
        controller.PollRpm();
        Assert.Equal(900f, controller.GetRpm(0));
        Assert.Contains(_log.Messages, line => line.Contains("U0:0 rpm recovered (900)"));
    }

    [Fact]
    public void PollRpm_IgnoresAnImplausibleReading() {
        _transport.VendorReplyFor = (index, length) => new byte[] { 0xFF, 0xFF }; // 65535 rpm
        using LegacyUniHubController controller = NewController();

        controller.PollRpm();

        Assert.Null(controller.GetRpm(0));
        Assert.Contains(_log.Messages, line => line.Contains("U0:0 implausible rpm 65535 ignored, keeping no reading"));
    }

    [Fact]
    public void ForgetReadings_ClearsEveryChannel() {
        SpinChannels(855, 0, 840, 0);
        using LegacyUniHubController controller = NewController();
        controller.PollRpm();

        controller.ForgetReadings();

        Assert.All(Enumerable.Range(0, 4), channel => Assert.Null(controller.GetRpm(channel)));
    }

    [Fact]
    public void Dispose_ClosesTheTransport() {
        LegacyUniHubController controller = NewController();

        controller.Dispose();

        Assert.True(_transport.IsDisposed);
    }
}
