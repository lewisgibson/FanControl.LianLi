#if ENABLE_LIGHTING
using System;
using System.Linq;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

public sealed class WirelessBindingTests : IDisposable {
    private readonly FakeClock _clock = new FakeClock();
    private readonly FakeWirelessRig _rig = new FakeWirelessRig();
    private readonly FakeWirelessRecord _fan = new FakeWirelessRecord(new byte[] { 3, 4, 5, 6, 7, 8 }, new byte[6]) {
        Channel = 9,
        Receiver = 0,
        FanCountByte = 2,
        FanTypes = new byte[] { 36, 36, 0, 0 },
        Pwm = new byte[] { 120, 95, 0, 0 },
    };
    private WirelessController? _controller;
    public void Dispose() => _controller?.Dispose();

    private WirelessDeviceOverview Start(WirelessProcessState? state = null) {
        _rig.Records.Add(_fan);
        _controller = new WirelessController(0, _rig.Transmitter, _rig.Receiver, new FakeWirelessConfiguration(),
            _clock, new FakeDelay(_clock), new FakeLogger(), state ?? new WirelessProcessState());
        return _controller.ManagementDevices.Single(d => d.Address == "030405060708");
    }

    private WirelessDeviceOverview Poll() {
        _clock.Advance(TimeSpan.FromSeconds(1));
        _controller!.ApplyPending();
        _controller.PollRpm();
        return _controller.ManagementDevices.Single(d => d.Address == "030405060708");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(255)]
    public void SpecialAddressesAreNeverPairingTargets(byte fill) {
        Assert.False(WirelessBinding.IsIndividual(Enumerable.Repeat(fill, 6).ToArray()));
        _fan.Mac = Enumerable.Repeat(fill, 6).ToArray();
        _rig.Records.Add(_fan);
        _controller = new WirelessController(0, _rig.Transmitter, _rig.Receiver, new FakeWirelessConfiguration(),
            _clock, new FakeDelay(_clock), new FakeLogger(), new WirelessProcessState());
        Assert.Null(Assert.Single(_controller.ManagementDevices).Request);
    }

    [Fact]
    public void AConcurrentControllerCannotTakeOverAnInflightRequest() {
        var shared = new WirelessProcessState();
        var first = new WirelessBinding("a00000000001", "a00000000002", true, _clock.UtcNow);
        var second = new WirelessBinding("a00000000001", "a00000000003", true, _clock.UtcNow);
        Assert.True(shared.TryBeginBinding(first));
        Assert.False(shared.TryBeginBinding(second));
        shared.EndBinding(second);
        Assert.False(shared.TryBeginBinding(second));
        shared.EndBinding(first);
        Assert.True(shared.TryBeginBinding(second));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ClosingReleasesAQueuedClaimAndSavesExistingWorkOnlyBeforeAnOwnershipWrite(bool sent) {
        var state = new WirelessProcessState();
        var row = Start(state);
        state.SaveSchedule(_clock.UtcNow).EffectStreamed(_clock.UtcNow);
        Assert.True(row.Request!(row, true));
        if (sent) { _ = Poll(); }
        _controller!.Dispose();
        Assert.Empty(_controller.ManagementDevices);
        Assert.Equal(sent ? 0 : 1, _rig.Payloads().Count(p => p.Payload[1] == 0x15));
        Assert.True(state.TryBeginBinding(new WirelessBinding(row.Address, row.ControllerAddress!, true, _clock.UtcNow)));
    }

    [Fact]
    public void AReceiverFirmwareReplyIsRetainedThroughSubsequentMotherboardPwmReplies() {
        _rig.Receiver.Responder = packet => {
            byte[] result = _rig.ListReply(packet[1])!;
            result[2] = 0xAB;
            result[3] = 0xCD;
            return result;
        };
        var row = Start();
        Assert.Equal(0x2BCD, row.ReceiverFirmware);
        _rig.Receiver.Responder = packet => _rig.ListReply(packet[1]);
        Assert.Equal(0x2BCD, Poll().ReceiverFirmware);
        var missing = new WirelessDeviceOverview(new WirelessDevice(WirelessProtocol.DecodeDeviceList(_rig.ListReply(1)!, 1)!.Records[0]), null);
        Assert.False(row.Request!(missing, true));
    }

    [Fact]
    public void ClosingDuringReceiverReadbackPreventsThePendingOwnershipWrite() {
        var clock = new CallbackClock(_clock);
        _rig.Records.Add(_fan);
        _controller = new WirelessController(0, _rig.Transmitter, _rig.Receiver, new FakeWirelessConfiguration(),
            clock, new FakeDelay(_clock), new FakeLogger(), new WirelessProcessState());
        var row = Assert.Single(_controller.ManagementDevices);
        Assert.True(row.Request!(row, true));
        _rig.Receiver.Responder = packet => {
            clock.Next = _controller.Dispose;
            return _rig.ListReply(packet[1]);
        };
        _clock.Advance(TimeSpan.FromSeconds(1));
        _controller.PollRpm();
        Assert.DoesNotContain(_rig.Payloads(), p => p.Payload[1] == 0x10);
        Assert.Empty(_controller.ManagementDevices);
    }

    private sealed class CallbackClock(FakeClock inner) : IClock {
        internal Action? Next { get; set; }
        public DateTime UtcNow {
            get {
                var callback = Next;
                Next = null;
                callback?.Invoke();
                return inner.UtcNow;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WriteFailureAndConfirmedButUnsavedRouteAreReportedSeparately(bool failSave) {
        var row = Start();
        Assert.True(row.Request!(row, true));
        _rig.Transmitter.FailWrite = packet => packet[0] == 0x10 && packet[1] == 0 && packet[3] == 255
            && packet[5] == (failSave ? 0x15 : 0x10);
        var sent = Poll();
        if (!failSave) {
            Assert.Equal(WirelessBinding.Result.WriteFailed, sent.BindingResult);
            return;
        }
        Assert.Equal(WirelessBinding.Result.Waiting, sent.BindingResult);
        _fan.Master = _rig.Master;
        _fan.Receiver = 1;
        _fan.Channel = 8;
        Assert.Equal(WirelessBinding.Result.SaveFailed, Poll().BindingResult);
        Assert.True(Poll().OwnedByThisController);
    }

    [Fact]
    public void APartialRouteCannotDriveSensorsOnTimeoutAndLateConfirmationDoesNotIssueASave() {
        var row = Start();
        Assert.True(row.Request!(row, true));
        _ = Poll();
        _fan.Master = _rig.Master;
        _clock.Advance(TimeSpan.FromSeconds(7));
        Assert.Equal(WirelessBinding.Result.Timeout, Poll().BindingResult);
        Assert.Empty(_controller!.DrivenSensorIds);
        _fan.Receiver = 1;
        _fan.Channel = 8;
        _ = Poll();
        Assert.NotEmpty(_controller.DrivenSensorIds);
        Assert.DoesNotContain(_rig.Payloads(), p => p.Payload[1] == 0x15);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExplicitRequest_PreservesDuties_AndPersistsOnlyAfterReceiverConfirmation(bool pair) {
        if (!pair) {
            _fan.Master = _rig.Master;
            _fan.Channel = 8;
            _fan.Receiver = 1;
        }
        var row = Start();
        Assert.Equal(0x0102, row.TransmitterFirmware);
        Assert.Null(row.ReceiverFirmware);
        Assert.False(row.Request!(row, !pair));
        Assert.True(row.Request(row, pair));
        Assert.False(row.Request(row, pair));
        Assert.DoesNotContain(_rig.Payloads(), p => p.Header[3] == 255 && p.Payload[1] == 0x10);

        Assert.Equal(WirelessBinding.Result.Waiting, Poll().BindingResult);
        var sent = Assert.Single(_rig.Payloads(), p => p.Header[3] == 255 && p.Payload[1] == 0x10);
        var expected = new byte[240];
        expected[0] = 0x12;
        expected[1] = 0x10;
        _fan.Mac.CopyTo(expected, 2);
        (pair ? _rig.Master : new byte[6]).CopyTo(expected, 8);
        expected[14] = expected[16] = pair ? (byte)1 : (byte)0;
        expected[15] = 8;
        _fan.Pwm.CopyTo(expected, 17);
        Assert.Equal(expected, sent.Payload);
        Assert.Equal(_fan.Channel, sent.Header[2]);
        Assert.DoesNotContain(_rig.Payloads(), p => p.Payload[1] == 0x15);

        _fan.Master = pair ? _rig.Master : new byte[6];
        Assert.Equal(WirelessBinding.Result.Waiting, Poll().BindingResult);
        Assert.DoesNotContain(_rig.Payloads(), p => p.Payload[1] == 0x15);
        if (pair) {
            Assert.Empty(_controller!.DrivenSensorIds);
        }
        _fan.Receiver = expected[14];
        _fan.Channel = 8;
        Assert.Equal(WirelessBinding.Result.Confirmed, Poll().BindingResult);
        Assert.Single(_rig.Payloads(), p => p.Payload[1] == 0x15);
        Assert.Equal(pair ? 1 : 0, _controller!.DeviceCount);
        _controller.Dispose();
        Assert.False(row.Request(row, pair));
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("malformed")]
    [InlineData("unresponsive")]
    [InlineData("replacement")]
    [InlineData("inferred duty")]
    public void ChangedState_CannotSendARequestedBind(string condition) {
        var row = Start();
        Assert.True(row.Request!(row, true));
        switch (condition) {
            case "foreign": _fan.Master = new byte[] { 7, 7, 7, 7, 7, 7 }; break;
            case "malformed": _rig.Total = 2; break;
            case "unresponsive": _rig.MasterAnswers = false; break;
            case "replacement": _rig.Master = new byte[] { 8, 8, 8, 8, 8, 8 }; break;
            default: _fan.Pwm = new byte[4]; _fan.Rpm[0] = 1000; break;
        }
        _ = Poll();
        Assert.DoesNotContain(_rig.Payloads(), p => p.Header[3] == 255 && p.Payload[1] == 0x10);
        _clock.Advance(TimeSpan.FromSeconds(10));
        _ = Poll();
        Assert.DoesNotContain(_rig.Payloads(), p => p.Payload[1] == 0x15);
    }
}
#endif
