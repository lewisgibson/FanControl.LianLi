#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.IO;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

// The Lighting build's saved looks on their own: read from L-Connect's directory, and applied to a
// device with what is logged. The plugin's use of them, for every product, is covered end to end by
// LianLiPluginLightingTests.
public sealed class SavedLookApplierTests : IDisposable {
    // A realistic SL-Infinity device path; the instance token (9c2f7a3) is what the saved look is matched by.
    private const string DevicePath = @"\\?\hid#vid_0cf2&pid_a102&mi_01#7&9c2f7a3&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";

    private readonly LConnectDirectory _lConnect = new LConnectDirectory();
    private readonly FakeClock _clock = new FakeClock();
    private readonly FakeLogger _log = new FakeLogger();

    public void Dispose() => _lConnect.Dispose();

    [Fact]
    public void Constructor_RejectsMissingParts() {
        Assert.Throws<ArgumentNullException>(() => new SavedLookApplier(null!, _lConnect.Locations, _clock));
        Assert.Throws<ArgumentNullException>(() => new SavedLookApplier(_log, null!, _clock));
        Assert.Throws<ArgumentNullException>(() => new SavedLookApplier(_log, _lConnect.Locations, null!));
    }

    [Fact]
    public void WithoutLConnect_NoLookIsRead_AndNothingIsLogged() {
        var looks = new SavedLookApplier(_log, LConnectDirectory.Absent, _clock);

        Assert.Empty(looks.ReadLooks());
        Assert.Empty(_log.Messages);
    }

    [Fact]
    public void ASavedLook_IsReadAndApplied_InTheEncodersOrder_AndLogged() {
        string folder = Path.Combine(_lConnect.Locations.DeviceDirectory, "controller");
        Directory.CreateDirectory(folder);
        LConnectDirectory.WriteGzip(folder, "port0", Setting("LightingPort0", "{\"Port\":0,\"Mode\":26,\"Speed\":0,\"Direction\":0,\"Brightness\":0,\"Colors\":[{\"R\":255,\"G\":0,\"B\":0}]}"));
        LConnectDirectory.WriteGzip(folder, "quantity", Setting("FanQuantity", "[4,4,4,4]"));
        var looks = new SavedLookApplier(_log, _lConnect.Locations, _clock);
        var transport = new FakeDeviceTransport();

        IReadOnlyList<LConnectControllerConfiguration> configurations = looks.ReadLooks();
        bool done = looks.Apply(
            transport,
            new LocatedDevice(0x0CF2, DeviceCatalog.SlInfinityProductId, DevicePath, null),
            configurations,
            new AttemptLog("lighting for " + DevicePath, _log, _clock),
            new RepeatWindow(_clock));

        Assert.True(done);
        IReadOnlyList<LightingTransfer> expected = SlInfinityLightingEncoder.Encode(
            new[] { new LightingPortState(0, 26, 0, 0, 0, new[] { new RgbColor(255, 0, 0) }) },
            new[] { 4, 4, 4, 4 });
        Assert.Equal(expected.Count, transport.Transfers.Count);
        for (int i = 0; i < expected.Count; i++) {
            Assert.Equal(expected[i].IsFeature, transport.Transfers[i].Key);
            Assert.Equal(expected[i].Report, transport.Transfers[i].Value);
        }

        Assert.Equal(
            new[] { "Lighting: read 1 L-Connect controller look(s)", "  lighting applied for 9c2f7a3 (" + expected.Count + " writes)" },
            _log.Messages);
    }

    private static string Setting(string type, string dataJson)
        => "{\"DeviceID\":\"" + DevicePath.Replace("\\", "\\\\") + "\",\"Type\":\"" + type + "\",\"Data\":" + dataJson + "}";
}
#endif
