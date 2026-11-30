#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.Linq;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using Xunit;
using Result = FanControl.LianLi.Devices.WirelessBinding.Result;

namespace FanControl.LianLi.Tests.Devices;

public sealed class WirelessBindingRouteTests {
    private readonly FakeWirelessRig _rig = new FakeWirelessRig();
    private readonly WirelessDeviceTable _table = new WirelessDeviceTable(0, new FakeLogger());
    private readonly FakeClock _clock = new FakeClock();
    private readonly FakeWirelessRecord _target;
    private WirelessDeviceList? _list;
    private readonly List<WirelessLockedDevice> _inventory = new List<WirelessLockedDevice>();
    private readonly List<(int Channel, byte[] Payload)> _writes = new List<(int, byte[])>();
    private int _channel = 8;
    private byte[]? _master;

    public WirelessBindingRouteTests() {
        _master = _rig.Master;
        _target = Fan(42, 0, false);
    }

    private FakeWirelessRecord Fan(byte id, byte receiver, bool owned = true) {
        var fan = new FakeWirelessRecord(new byte[] { 2, 3, 4, 5, 6, id }, owned ? _rig.Master : new byte[6]) {
            FanCountByte = 1,
            Pwm = new byte[] { 83, 0, 0, 0 },
            Receiver = receiver,
            Channel = 0,
        };
        _rig.Records.Add(fan);
        return fan;
    }

    private void Scan() {
        _list = WirelessProtocol.DecodeDeviceList(_rig.ListReply(4)!, 4);
        _table.Apply(_list, _rig.Master, 0);
    }

    private WirelessBinding NewRequest(bool pair = true)
        => new WirelessBinding(WirelessDeviceRecord.FormatMac(_target.Mac), WirelessDeviceRecord.FormatMac(_rig.Master), pair, _clock.UtcNow);

    private Result Step(WirelessBinding job) => job.Advance(_clock.UtcNow, _master, _channel, _list, _table, true,
        _inventory, (channel, payload) => { _writes.Add((channel, payload)); return true; }, _ => true);

    [Theory]
    [InlineData("no master")]
    [InlineData("invalid master")]
    [InlineData("low channel")]
    [InlineData("high channel")]
    [InlineData("locked")]
    [InlineData("channel moved")]
    public void IncompleteOrChangedMasterRoutePreventsTheOwnershipWrite(string state) {
        Scan();
        var request = NewRequest();
        switch (state) {
            case "no master": _master = null; break;
            case "invalid master": _master = new byte[6]; break;
            case "low channel": _channel = 0; break;
            case "high channel": _channel = 40; break;
            case "locked": _table.Lock(_inventory); break;
            default:
                Assert.Equal(Result.Waiting, Step(request));
                _channel = 16;
                _writes.Clear();
                break;
        }
        Assert.Equal(Result.RouteChanged, Step(request));
        Assert.Empty(_writes);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("absent")]
    [InlineData("unheard")]
    [InlineData("read failed")]
    public void OnlyAFreshUniqueObservationCanStartTransmission(string state) {
        var request = NewRequest();
        if (state == "unheard") {
            Scan();
        }
        if (state == "duplicate") {
            _rig.Records.Add(_target);
        } else {
            _rig.Records.Clear();
        }
        Scan();
        if (state == "read failed") {
            _list = null;
        }
        Assert.Equal(Result.Waiting, Step(request));
        Assert.Empty(_writes);
    }

    [Theory]
    [InlineData("AIO")]
    [InlineData("broadcast")]
    [InlineData("master as target")]
    [InlineData("empty chain")]
    [InlineData("effect uploading")]
    [InlineData("invalid channel")]
    [InlineData("lost ownership")]
    [InlineData("foreign unpair")]
    [InlineData("refused unpair")]
    public void UnsupportedOrTransientTargetsAreLeftAlone(string state) {
        bool pair = !state.EndsWith("unpair", StringComparison.Ordinal);
        switch (state) {
            case "AIO": _target.DeviceType = 10; break;
            case "broadcast": Array.Fill(_target.Mac, (byte)255); break;
            case "master as target": _target.Mac = _rig.Master; break;
            case "empty chain": _target.FanCountByte = 0; break;
            case "invalid channel": _target.Channel = 78; break;
            case "foreign unpair": _target.Master = new byte[] { 8, 8, 8, 8, 8, 8 }; break;
            case "refused unpair": _target.Master = _rig.Master; break;
        }
        Scan();
        var device = _table.Find(WirelessDeviceRecord.FormatMac(_target.Mac))!;
        if (state == "effect uploading") { device.ChangingEffect = true; }
        if (state == "lost ownership") { device.TakeAsBound(); }
        if (state == "refused unpair") { device.ClearConfirmedBinding(); }
        Assert.Equal(Result.Unavailable, Step(NewRequest(pair)));
        Assert.Empty(_writes);
    }

    [Theory]
    [InlineData("capacity")]
    [InlineData("unheard peer")]
    [InlineData("refused peer")]
    [InlineData("zero receiver")]
    [InlineData("invalid receiver")]
    [InlineData("duplicate receiver")]
    [InlineData("saved offline")]
    [InlineData("saved elsewhere")]
    [InlineData("all reserved")]
    [InlineData("slot taken later")]
    [InlineData("new member later")]
    public void OccupiedUncertainAndReassignedSlotsPreventABind(string state) {
        var job = NewRequest();
        var peer = Fan(1, state == "zero receiver" ? (byte)0 : state == "invalid receiver" ? (byte)16 : (byte)1);
        if (state is "capacity" or "all reserved") {
            int members = state == "capacity" ? 10 : 7;
            for (byte slot = 2; slot <= members; slot++) { Fan(slot, slot); }
        }
        if (state == "duplicate receiver") { Fan(2, 1); }
        Scan();
        WirelessDevice first = _table.Find(WirelessDeviceRecord.FormatMac(peer.Mac))!;
        switch (state) {
            case "unheard peer":
                _rig.Records.Remove(peer);
                Scan();
                break;
            case "refused peer": first.ClearConfirmedBinding(); break;
            case "saved offline":
            case "saved elsewhere":
                _inventory.Add(new WirelessLockedDevice(first.Record, 7, first.Record.Pwm));
                if (state == "saved offline") {
                    _table.Lock(Array.Empty<WirelessLockedDevice>());
                    _table.Unlock();
                    _rig.Records.Remove(peer);
                    Scan();
                }
                break;
            case "all reserved":
                foreach (var other in _table.Devices.Where(d => d.Record.IsBoundTo(_rig.Master))) {
                    other.TakeAsBound((byte)(7 + other.Record.ReceiverType), other.Record.Pwm);
                }
                break;
            case "slot taken later":
            case "new member later":
                Assert.Equal(Result.Waiting, Step(job));
                Fan(2, state == "slot taken later" ? (byte)2 : (byte)5);
                Scan();
                _writes.Clear();
                break;
        }
        Assert.Equal(Result.Conflict, Step(job));
        Assert.Empty(_writes);
    }

    [Fact]
    public void AValidRetainedPeerAndTheTargetsOwnReservationAllowAFreeSlot() {
        Fan(1, 1);
        Fan(2, 2);
        Scan();
        foreach (var device in _table.Devices) {
            _inventory.Add(new WirelessLockedDevice(device.Record, device.Record.ReceiverType, device.Record.Pwm));
        }
        Assert.Equal(Result.Waiting, Step(NewRequest()));
        var (channel, payload) = Assert.Single(_writes);
        Assert.Equal(8, channel);
        Assert.Equal(3, payload[14]);
        Assert.Equal(3, payload[16]);
    }
}
#endif
