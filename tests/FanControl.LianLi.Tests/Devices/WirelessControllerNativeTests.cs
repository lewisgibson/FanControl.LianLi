#if ENABLE_LIGHTING
using System;
using System.Linq;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>Exercise native RF replay through the cooling worker's regular tick and real local files.</summary>
public sealed class WirelessControllerNativeTests : IDisposable {
    private readonly LConnectDirectory _directory = new LConnectDirectory();
    private readonly FakeWirelessRig _rig = new FakeWirelessRig { Master = new byte[] { 17, 18, 19, 20, 21, 22 } };
    private readonly FakeClock _clock = new FakeClock();
    private readonly FakeLogger _log = new FakeLogger();
    private readonly FakeWirelessRecord _first;
    private readonly FakeWirelessRecord _second;
    private readonly LightingEditorStore _store;
    private WirelessController? _radio;

    public WirelessControllerNativeTests() {
        _store = new LightingEditorStore(_directory.Locations.DataDirectory);
        _first = new FakeWirelessRecord(new byte[] { 1, 2, 3, 4, 5, 6 }, _rig.Master) {
            FanCountByte = 1,
            FanTypes = new byte[] { 33, 0, 0, 0 },
            Pwm = new byte[] { 83, 0, 0, 0 },
        };
        _second = new FakeWirelessRecord(new byte[] { 2, 3, 4, 5, 6, 7 }, _rig.Master) {
            FanCountByte = 2,
            FanTypes = new byte[] { 28, 28, 0, 0 },
            Pwm = new byte[] { 83, 80, 0, 0 },
            Receiver = 2,
        };
        _rig.Records.Add(_first);
        _rig.Records.Add(_second);
    }

    public void Dispose() { _radio?.Dispose(); _directory.Dispose(); }

    private WirelessController Open(bool preferred = false, WirelessProcessState? state = null) {
        string inventory = NativeWirelessConfigurationTests.Inventory().Replace("\"locked\":true",
            preferred ? "\"locked\":false,\"preferChannel\":true" : "\"locked\":false", StringComparison.Ordinal);
        var native = new NativeWirelessConfiguration(_directory.Locations.DataDirectory, inventory, _log, () => new FakeWirelessConfiguration());
        return _radio = new WirelessController(0, _rig.Transmitter, _rig.Receiver, native, _clock, new FakeDelay(_clock), _log,
            state ?? new WirelessProcessState());
    }

    private void Tick() {
        _clock.Advance(TimeSpan.FromSeconds(1));
        _radio!.ApplyPending();
        _radio.PollRpm();
    }

    private static LightingEditorStore.Scene Scene(string color) => new LightingEditorStore.Scene {
        Groups = {
            ["010203040506"] = new LightingEditorStore.Lamp { Effect = "solid", Color = color },
            ["020304050607"] = new LightingEditorStore.Lamp { Effect = "solid", Color = color },
        },
    };

    private bool Streamed(FakeWirelessRecord group) => _rig.Payloads().Any(p => p.Payload[1] == 0x20 && p.Payload[2..8].SequenceEqual(group.Mac));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFaultedRadioOrActiveRgbPreviewPreventsAnOwnershipWrite(bool preview) {
        _first.EffectIndex = new byte[] { 1, 2, 3, 4 };
        var state = new WirelessProcessState();
        var radio = Open(state: state);
        var row = radio.ManagementDevices.Single(d => d.Address == "010203040506");
        Assert.True(row.Request!(row, false));
        if (preview) { _store.Preview(Scene("#881144"), new DateTimeOffset(_clock.UtcNow)); } else { _rig.Transmitter.IsFaulted = true; }
        Tick();
        Assert.Equal(WirelessBinding.Result.RouteChanged, radio.ManagementDevices.Single(d => d.Address == row.Address).BindingResult);
        Assert.DoesNotContain(_rig.Payloads(), p => p.Header[3] == 255 && p.Payload[1] == 0x10);
        if (preview) {
            state.SaveSchedule(_clock.UtcNow).EffectStreamed(_clock.UtcNow);
            radio.Dispose();
            Assert.DoesNotContain(_rig.Payloads(), p => p.Payload[1] == 0x15);
        }
    }

    [Fact]
    public void NativeChangesReplayOnTheOwnedGroupAndSkipEveryReplacedOrMixedStrip() {
        var radio = Open(true);
        Tick();
        Assert.True(Streamed(_first));
        Assert.True(Streamed(_second));
        _rig.Transmitter.Writes.Clear();
        radio.ApplyPending();
        Assert.False(Streamed(_first));
        _store.SaveProfile("Solid", Scene("#114477"));
        Tick();
        Assert.True(Streamed(_first));
        _store.SaveProfile("Same effects under another name", Scene("#114477"));
        Tick();
        _rig.Transmitter.Writes.Clear();
        _store.Preview(Scene("#441144"), new DateTimeOffset(_clock.UtcNow));
        Tick();
        Assert.True(Streamed(_first));
        _rig.Transmitter.Writes.Clear();
        _store.CancelPreview();
        _first.FanCountByte = 2;
        _second.FanTypes[1] = 3;
        Tick(); // read the new chain shape
        _rig.Transmitter.Writes.Clear();
        Tick();
        Assert.False(Streamed(_first));
        Assert.False(Streamed(_second));
        Assert.False(radio.ManagementDevices.Single(d => d.Address == "020304050607").CanConfigureTlLighting);
        _first.FanCountByte = 1;
        _second.FanTypes[1] = 28;
        Tick();
        Tick();
        Assert.True(Streamed(_first));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NativeSourceSwitchReadsBackItsStateBeforeStreaming(bool acknowledge) {
        _second.RpmHighNibbles[0] = 4;
        Open();
        _store.SaveProfile("Native", Scene("#4288AA"));
        for (int pass = 0; pass < 60; pass++) {
            Tick();
            var command = _rig.Payloads().LastOrDefault(packet => packet.Payload[1] == 0x27 && packet.Payload[2..8].SequenceEqual(_second.Mac));
            if (command.Payload != null) {
                _second.Sequence = command.Payload[17];
                if (acknowledge) { _second.RpmHighNibbles[0] = 0; }
            }
        }
        Assert.Equal(acknowledge, Streamed(_second));
        Assert.Contains(_log.Messages, message => message.Contains(acknowledge ? "resumed its wireless lighting" : "did not resume", StringComparison.Ordinal));
    }
}
#endif
