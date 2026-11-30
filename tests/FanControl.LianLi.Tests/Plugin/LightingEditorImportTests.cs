#if ENABLE_LIGHTING
using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public sealed class LightingEditorImportTests {
    private const string Address = "010203040506";
    private const string Record = """
        {"MasterMacStr":"AA:BB:CC:DD:EE:FF","mac_addr":"AQIDBAUG","master_mac_addr":"qrvM3e7/",
         "channel":6,"_rx_type":1,"dev_type":0,"fan_num":1,"effect_index":"AQIDBA==","fans_type":"GwAAAA==",
         "fans_pwm":"KAAAAA==","target_fans_pwm":"KAAAAA==","_target_rx_type":1}
        """;
    private const string Effect = """{"data":"AQID","effect_index":"AQIDBA==","total_frame":1,"led_num":26,"interval":30}""";

    [Theory]
    [InlineData("noArray")]
    [InlineData("empty")]
    [InlineData("tooMany")]
    [InlineData("noMaster")]
    [InlineData("nullMaster")]
    [InlineData("wrongMaster")]
    [InlineData("wrongChannel")]
    [InlineData("wrongKind")]
    [InlineData("emptyFan")]
    [InlineData("wrongFan")]
    [InlineData("noEffect")]
    [InlineData("wrongSize")]
    [InlineData("valid")]
    public void OnlyACompleteAndCompatibleSetOfRowsCanBeImported(string input) {
        using var vendor = new LConnectDirectory();
        using var local = new LConnectDirectory();
        Directory.CreateDirectory(vendor.Locations.WirelessDirectory);
        var store = new LightingEditorStore(local.Locations.DataDirectory);
        var entry = JsonNode.Parse(Record)!;
        var entries = new JsonArray(entry);
        JsonNode root = entries;
        var effect = JsonNode.Parse(Effect)!;
        switch (input) {
            case "noArray": root = new JsonObject(); break;
            case "empty": entries.Clear(); break;
            case "tooMany": root = new JsonArray(Enumerable.Range(0, 14).Select(_ => JsonNode.Parse(Record)).ToArray()); break;
            case "noMaster": entry.AsObject().Remove("MasterMacStr"); break;
            case "nullMaster": entry["MasterMacStr"] = null; break;
            case "wrongMaster": entry["master_mac_addr"] = "AAAAAAAB"; break;
            case "wrongChannel":
                var second = JsonNode.Parse(Record)!;
                second["channel"] = 5;
                entries.Add(second);
                break;
            case "wrongKind": entry["dev_type"] = 65; break;
            case "emptyFan": entry["fan_num"] = 0; break;
            case "wrongFan": entry["fans_type"] = "AQAAAA=="; break;
            case "wrongSize": effect["led_num"] = 52; break;
            case "valid": entry["IsSyncMbLight"] = true; break;
        }
        File.WriteAllText(Path.Combine(vendor.Locations.WirelessDirectory, LConnectWirelessConfiguration.LockedDevicesFileName), root.ToJsonString());
        if (input != "noEffect") {
            File.WriteAllText(Path.Combine(vendor.Locations.WirelessDirectory, Address + ".effect"), effect.ToJsonString());
        }
        if (input == "valid") {
            Assert.Equal(1, LightingEditorImport.Import(vendor.Locations, store, new FakeLogger()));
            Assert.True(Assert.Single(store.ReadInventory()!.Groups).Motherboard);
        } else {
            Assert.Throws<FormatException>(() => LightingEditorImport.Import(vendor.Locations, store, new FakeLogger()));
            Assert.Null(store.ReadInventory());
            Assert.Null(store.ReadProfiles());
        }
    }
}
#endif
