#if ENABLE_LIGHTING
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.Json.Nodes;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public sealed class WiredLightingSnapshotTests {
    [Fact]
    public void AnExplicitImportKeepsOnlyLightingAndSurvivesRemovalOfTheSourceDirectory() {
        using var vendor = new LConnectDirectory();
        using var local = new LConnectDirectory();
        var store = new LightingEditorStore(local.Locations.DataDirectory);
        Assert.Null(store.ReadWiredLooks());
        Assert.Throws<InvalidDataException>(() => store.ImportWiredLooks(vendor.Locations));
        string folder = Directory.CreateDirectory(Path.Combine(vendor.Locations.DeviceDirectory, "hub")).FullName;
        void Setting(string name, string data) {
            using var file = File.Create(Path.Combine(folder, name + ".0"));
            using var compressed = new GZipStream(file, CompressionMode.Compress);
            using var writer = new StreamWriter(compressed);
            writer.Write("{\"DeviceID\":\"mi_01#a&abcde77&0#{\",\"Type\":\"" + name + "\",\"Data\":" + data + "}");
        }
        Setting("LightingPort2", """{"Port":2,"Mode":46,"Brightness":3,"Speed":5,"Direction":1,"Colors":[{"R":52,"G":86,"B":120}]}""");
        Setting("OtherSetting", "\"private-data-never-copy\"");
        Assert.Equal(1, store.ImportWiredLooks(vendor.Locations));
        Directory.Delete(vendor.Locations.DeviceDirectory, true);
        Assert.True(store.HasWiredLooks);
        Assert.Throws<InvalidOperationException>(() => store.ImportWiredLooks(vendor.Locations));
        var recovered = Assert.Single(store.ReadWiredLooks()!);
        Assert.Equal("abcde77", recovered.InstanceToken);
        Assert.Equal(0x34, Assert.Single(Assert.Single(recovered.Ports).Colors).R);
        string raw = File.ReadAllText(Path.Combine(local.Locations.DataDirectory, "wired-lighting.json"));
        Assert.DoesNotContain("private-data-never-copy", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("mi_01", raw, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryFamilyPreservesTheExactModelConsumedByItsEncoder() {
        var colors = new[] { new RgbColor(0x12, 0x34, 0x56) };
        var input = new LConnectControllerConfiguration("abcdef",
            new[] { new LightingPortState(3, 46, 1, 2, 3, colors) }, new[] { 1, 2, 3, 4 },
            new[] { new TlFanLightingState(2, 3, 1002, 3, 4, 2, colors) },
            new Galahad2FanLightingState(4, 2, 3, 4, 24, true, colors),
            new[] { new Galahad2PumpLightingState(1, 2004, 3, 2, 1, colors) }, true,
            new Galahad2ScreenLightingState(7, true, int.MinValue, 75, 1, colors), new[] { 3, 1, 0, 2 });
        var snapshot = WiredLightingSnapshot.Capture(new[] { input });
        var result = Assert.Single(Decode(LightingEditorStore.Serialize(snapshot)).Restore());
        Assert.Equal(input.InstanceToken, result.InstanceToken);
        Assert.Equal(input.Quantity, result.Quantity);
        Assert.Equal(input.MergeOrder, result.MergeOrder);
        Assert.True(result.MotherboardArgbSync);
        var port = Assert.Single(result.Ports);
        Assert.Equal((3, 46, 1, 2, 3), (port.Port, port.Mode, port.Speed, port.Direction, port.Brightness));
        var tl = Assert.Single(result.TlFans!);
        Assert.Equal((2, 3, 1002, 3, 4, 2), (tl.Port, tl.FanIndex, tl.Mode, tl.Speed, tl.Direction, tl.Brightness));
        var fan = result.GalahadFan!;
        Assert.Equal((4, 2, 3, 4, 24, true), (fan.Mode, fan.Speed, fan.Direction, fan.Brightness, fan.NumberOfLed, fan.SyncToPump));
        var pump = Assert.Single(result.GalahadPumps!);
        Assert.Equal((1, 2004, 3, 2, 1), (pump.Scope, pump.Mode, pump.Speed, pump.Direction, pump.Brightness));
        var screen = result.GalahadScreen!;
        Assert.Equal((7, true, int.MinValue, 75, 1), (screen.Mode, screen.IsDynamicMode, screen.Speed, screen.Brightness, screen.Direction));
        foreach (var saved in new[] { port.Colors, tl.Colors, fan.Colors, pump.Colors, screen.Colors }) {
            var pixel = Assert.Single(saved);
            Assert.Equal((0x12, 0x34, 0x56), ((int)pixel.R, (int)pixel.G, (int)pixel.B));
        }
    }

    [Theory]
    [InlineData("version", "2")]
    [InlineData("controllers", "[]")]
    [InlineData("controllers", "null")]
    [InlineData("controllers", "[null]")]
    [InlineData("token", "\"aa\"")]
    [InlineData("token", "null")]
    [InlineData("token", "\"not-a-token\"")]
    [InlineData("ports", "[null]")]
    [InlineData("ports", "null")]
    [InlineData("tlFans", "[null]")]
    [InlineData("pumps", "[null]")]
    [InlineData("colors", "null")]
    [InlineData("colors", "[-1]")]
    [InlineData("colors", "[16777216]")]
    public void CorruptLocalCopiesCannotProvidePartialRouting(string field, string value) {
        var controller = new LConnectControllerConfiguration("abcde", new[] { new LightingPortState(0, 1, 2, 3, 4, Array.Empty<RgbColor>()) }, null);
        var bytes = LightingEditorStore.Serialize(WiredLightingSnapshot.Capture(new[] { controller }));
        var document = JsonNode.Parse(bytes)!;
        var item = document["controllers"]![0]!;
        var node = field switch {
            "controllers" or "version" => document,
            "colors" => item["ports"]![0]!,
            _ => item,
        };
        node[field] = JsonNode.Parse(value);
        Assert.Throws<InvalidDataException>(() => Decode(Encoding.UTF8.GetBytes(document.ToJsonString())).Restore());
        Assert.Throws<InvalidDataException>(() => WiredLightingSnapshot.Capture(Enumerable.Repeat(controller, 2).ToArray()).Restore());
        var longToken = new LConnectControllerConfiguration(new string('a', 129), Array.Empty<LightingPortState>(), null);
        Assert.Throws<InvalidDataException>(() => WiredLightingSnapshot.Capture(new[] { longToken }).Restore());
    }

    private static WiredLightingSnapshot Decode(byte[] bytes) {
        using var stream = new MemoryStream(bytes);
        return Assert.IsType<WiredLightingSnapshot>(new DataContractJsonSerializer(typeof(WiredLightingSnapshot)).ReadObject(stream));
    }
}
#endif
