#if ENABLE_LIGHTING
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

public sealed class NativeWirelessConfigurationTests {
    private const string First = "010203040506";
    private const string Second = "020304050607";
    private const string Master = "111213141516";
    private const string Original = """
        "original":{"data":"AQID","index":"AQIDBA==","frames":30,"interval":55,"subFrames":0,"subInterval":0}
        """;
    private static readonly DateTime Now = new DateTime(2026, 11, 25, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void TLProfilesLeaveOtherFamiliesAndMastersOnTheirOwnSettings() {
        using var directory = new LConnectDirectory();
        var fallback = new FakeWirelessConfiguration();
        const string unrelated = "abcdef010203";
        fallback.Channels[unrelated] = 6;
        fallback.LockedDevices[unrelated] = Array.Empty<WirelessLockedDevice>();
        fallback.MotherboardArgbSync.Add(unrelated);
        fallback.Presentations[unrelated] = WirelessAioPresentation.Default;
        fallback.FanScreens[unrelated] = WirelessFanScreenPresentation.Default;
        int reads = 0;
        var native = new NativeWirelessConfiguration(directory.Locations.DataDirectory, Inventory(), new FakeLogger(),
            () => { reads++; return fallback; });
        Assert.True(native.OwnsGroup(First));
        Assert.False(native.OwnsGroup(unrelated));
        Assert.NotNull(native.FindEffect(First));
        Assert.Same(native, native.ForMaster(Master));
        Assert.False(native.FindMotherboardArgbSync(First));
        Assert.Equal(8, native.FindChannel(Master));
        Assert.Equal(2, native.FindLockedDevices(Master)!.Count);
        Assert.Equal(0, reads);
        Assert.Same(fallback, native.ForMaster(unrelated));
        fallback.Effects[unrelated] = native.FindEffect(First)!;
        Assert.Equal(6, native.FindChannel(unrelated));
        Assert.Same(fallback.LockedDevices[unrelated], native.FindLockedDevices(unrelated));
        Assert.Same(fallback.Effects[unrelated], native.FindEffect(unrelated));
        Assert.True(native.FindMotherboardArgbSync(unrelated));
        Assert.Same(fallback.Presentations[unrelated], native.FindPumpPresentation(unrelated));
        Assert.Same(fallback.FanScreens[unrelated], native.FindFanScreenPresentation(unrelated));
        Assert.Equal(1, reads);
    }

    [Fact]
    public void UsesImportedRfRoutingAndEffectWithoutTheVendorDirectory() {
        using var directory = new LConnectDirectory();
        string path = directory.Locations.DataDirectory;
        File.WriteAllText(Path.Combine(path, NativeWirelessConfiguration.InventoryName), Inventory());
        NativeWirelessConfiguration native = NativeWirelessConfiguration.Open(path, new FakeLogger());
        native.Refresh(Now);

        Assert.Equal(8, native.FindChannel(Master));
        Assert.Null(native.FindChannel("other"));
        Assert.Null(native.FindLockedDevices("other"));
        Assert.Equal(2, native.FindLockedDevices(Master)?.Count);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, native.FindEffect(First)?.EffectIndex);
        Assert.True(native.FindMotherboardArgbSync(Second));
        Assert.True(native.HasGroup(Second, 2));
        Assert.False(native.HasGroup(Second, 3));
        Assert.Null(native.FindEffect("other"));
    }

    [Fact]
    public void ReloadsSavedProfileAndRevertsExpiredOrDeletedPreview() {
        using var directory = new LConnectDirectory();
        string path = directory.Locations.DataDirectory;
        string profiles = Path.Combine(path, NativeWirelessConfiguration.ProfilesName);
        string preview = Path.Combine(path, NativeWirelessConfiguration.PreviewName);
        var log = new FakeLogger();
        var native = new NativeWirelessConfiguration(path, Inventory(), log);
        string scene = Scene("wave", "#88CCFF", sync: true);
        File.WriteAllText(profiles, "{\"version\":1,\"active\":\"Evening\",\"profiles\":{\"Evening\":" + scene + "}}");
        native.Refresh(Now);
        var savedFirst = native.FindEffect(First);
        var savedSecond = native.FindEffect(Second);
        Assert.NotNull(savedFirst);
        Assert.NotNull(savedSecond);
        Assert.Equal(savedFirst.Interval, savedSecond.Interval);
        Assert.Equal(52, savedSecond.LedNum);
        Assert.False(native.FindMotherboardArgbSync(Second));

        long expiry = new DateTimeOffset(Now.AddSeconds(15)).ToUnixTimeSeconds();
        File.WriteAllText(preview, "{\"version\":1,\"expires\":" + expiry.ToString(CultureInfo.InvariantCulture)
            + ",\"profile\":" + Scene("solid", "#FF0022", sync: false) + "}");
        native.Refresh(Now);
        Assert.True(native.IsPreview);
        Assert.False(native.FindMotherboardArgbSync(First));
        Assert.Equal(1, native.FindEffect(First)?.TotalFrame);
        Assert.Equal(30, native.FindEffect(Second)?.TotalFrame);
        native.Refresh(Now.AddSeconds(16));
        Assert.False(native.IsPreview);
        Assert.Same(savedFirst, native.FindEffect(First));
        File.Delete(preview);
        File.WriteAllText(profiles, "{broken");
        native.Refresh(Now.AddSeconds(17));
        Assert.Same(savedFirst, native.FindEffect(First));
        Assert.Contains(log.Messages, message => message.Contains("invalid edit", StringComparison.Ordinal));
        File.Delete(profiles);
        native.Refresh(Now.AddSeconds(18));
        Assert.Equal(30, native.FindEffect(First)?.TotalFrame);
    }

    [Theory]
    [InlineData("[\"\",\"#800000\"]", true)]
    [InlineData("[]", true)]
    [InlineData("[null]", false)]
    [InlineData("\"invalid\"", false)]
    [InlineData("[\"#X00000\"]", false)]
    public void NativeProfileValidatesIndividualLedColorsBeforeReplacingTheLook(string pixels, bool valid) {
        using var directory = new LConnectDirectory();
        string path = directory.Locations.DataDirectory;
        var log = new FakeLogger();
        var native = new NativeWirelessConfiguration(path, Inventory(), log);
        string scene = Scene("pixels", "#00FFCC", false).Replace("\"speed\":66", "\"speed\":66,\"pixels\":" + pixels, StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(path, NativeWirelessConfiguration.ProfilesName), "{\"version\":1,\"active\":\"P\",\"profiles\":{\"P\":" + scene + "}}");
        native.Refresh(Now);
        Assert.Equal(valid ? 1 : 30, native.FindEffect(First)?.TotalFrame);
    }

    [Fact]
    public void ExternalPreviewCannotReplaceAnUnknownLookThatCancelWouldFailToRestore() {
        using var directory = new LConnectDirectory();
        string path = directory.Locations.DataDirectory;
        var log = new FakeLogger();
        var native = new NativeWirelessConfiguration(path, Inventory(), log);
        File.WriteAllText(Path.Combine(path, NativeWirelessConfiguration.ProfilesName), "{\"version\":1,\"active\":\"P\",\"profiles\":{\"P\":"
            + Scene("keep", "#00FF00", false) + "}}");
        long expiry = new DateTimeOffset(Now.AddMinutes(1)).ToUnixTimeSeconds();
        File.WriteAllText(Path.Combine(path, NativeWirelessConfiguration.PreviewName), "{\"version\":1,\"expires\":" + expiry.ToString(CultureInfo.InvariantCulture)
            + ",\"profile\":" + Scene("solid", "#0000FF", false) + "}");
        native.Refresh(Now);
        Assert.False(native.IsPreview);
        Assert.Null(native.FindEffect(First));
        Assert.Contains(log.Messages, value => value.Contains("unknown lighting", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("version", null)]
    [InlineData("version", "null")]
    [InlineData("version", "0")]
    [InlineData("version", "2")]
    [InlineData("channel", "1.5")]
    [InlineData("locked", null)]
    [InlineData("locked", "null")]
    [InlineData("master", null)]
    [InlineData("master", "null")]
    [InlineData("master", "\"abc\"")]
    [InlineData("master", "\"AA22BB33CC44\"")]
    [InlineData("master", "\"aaaaaaaagggg\"")]
    [InlineData("master", "\"............\"")]
    [InlineData("groups", null)]
    [InlineData("groups", "{}")]
    [InlineData("groups", "[]")]
    [InlineData("group.fanTypes", "\"AA==\"")]
    [InlineData("group.fanTypes", "\"AQAAAA==\"")]
    [InlineData("group.original", null)]
    [InlineData("group.id", "\"020304050607\"")]
    [InlineData("original.interval", null)]
    [InlineData("original.interval", "null")]
    [InlineData("original.interval", "-2")]
    [InlineData("original.interval", "40000")]
    [InlineData("original.data", "\"\"")]
    public void InvalidInventoryIsRejectedBeforeRoutingIsAvailable(string field, string? json) {
        var root = JsonNode.Parse(Inventory())!;
        var group = root["groups"]![0]!;
        var parent = field.StartsWith("group.", StringComparison.Ordinal) ? group : field.StartsWith("original.", StringComparison.Ordinal) ? group["original"]! : root;
        string key = field.Split('.')[^1];
        if (json == null) {
            parent.AsObject().Remove(key);
        } else {
            parent[key] = JsonNode.Parse(json);
        }
        using var directory = new LConnectDirectory();
        Assert.Throws<FormatException>(() => new NativeWirelessConfiguration(directory.Locations.DataDirectory, root.ToJsonString(), new FakeLogger()));
    }

    [Fact]
    public void ExcessReceiverRowsOrEffectDataNeverCreateRoutes() {
        using var directory = new LConnectDirectory();
        string path = directory.Locations.DataDirectory;
        var root = JsonNode.Parse(Inventory())!;
        root["groups"]![0]!["original"]!["data"] = Convert.ToBase64String(new byte[254 * 220 + 1]);
        Assert.Throws<FormatException>(() => new NativeWirelessConfiguration(path, root.ToJsonString(), new FakeLogger()));
        root["groups"] = new JsonArray(Enumerable.Range(0, 14).Select(_ => new JsonObject()).ToArray());
        Assert.Throws<FormatException>(() => new NativeWirelessConfiguration(path, root.ToJsonString(), new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() => new NativeWirelessConfiguration(path, Inventory(), null!));
    }

    [Theory]
    [InlineData("noProfiles")]
    [InlineData("wrongActive")]
    [InlineData("noGroups")]
    [InlineData("wrongLeader")]
    [InlineData("missingGroup")]
    [InlineData("syncKeep")]
    [InlineData("syncImported")]
    [InlineData("noOriginal")]
    [InlineData("unknownEffect")]
    [InlineData("shortColor")]
    [InlineData("wrongPrefix")]
    [InlineData("invalidHex")]
    [InlineData("tooManyLeds")]
    public void InvalidActiveProfileLeavesThePreviousNativeEffectIntact(string failure) {
        using var directory = new LConnectDirectory();
        string path = directory.Locations.DataDirectory;
        var root = JsonNode.Parse(Inventory())!;
        root["locked"] = false;
        root["groups"]![1]!.AsObject().Remove("original");
        var configuration = new NativeWirelessConfiguration(path, root.ToJsonString(), new FakeLogger());
        string filename = Path.Combine(path, NativeWirelessConfiguration.ProfilesName);
        var scene = JsonNode.Parse(Scene("solid", "#C00000", false))!;
        scene["groups"]![Second]!["effect"] = "keep";
        var document = new JsonObject { ["version"] = 1, ["active"] = "P", ["profiles"] = new JsonObject { ["P"] = scene } };
        File.WriteAllText(filename, document.ToJsonString());
        configuration.Refresh(Now);
        var saved = Assert.IsType<WirelessSavedEffect>(configuration.FindEffect(First));
        var lamp = scene["groups"]![First]!;
        switch (failure) {
            case "noProfiles": document.Remove("profiles"); break;
            case "wrongActive": document["active"] = "missing"; break;
            case "noGroups": scene.AsObject().Remove("groups"); break;
            case "wrongLeader": scene["sync"] = true; scene["leader"] = "missing"; break;
            case "missingGroup": scene["groups"]!.AsObject().Remove(First); break;
            case "syncKeep": scene["sync"] = true; lamp["effect"] = "keep"; break;
            case "syncImported": scene["sync"] = true; lamp["effect"] = "imported"; break;
            case "noOriginal": scene["groups"]![Second]!["effect"] = "imported"; break;
            case "unknownEffect": lamp["effect"] = "unknown"; break;
            case "shortColor": lamp["color"] = "#fff"; break;
            case "wrongPrefix": lamp["color"] = "A123456"; break;
            case "invalidHex": lamp["color"] = "#12345G"; break;
            case "tooManyLeds":
                lamp["effect"] = "pixels";
                lamp["pixels"] = new JsonArray(Enumerable.Range(0, 105).Select(_ => JsonValueColor()).ToArray());
                break;
        }
        File.WriteAllText(filename, document.ToJsonString());
        File.SetLastWriteTimeUtc(filename, Now.AddSeconds(10));
        configuration.Refresh(Now.AddSeconds(10));
        Assert.Same(saved, configuration.FindEffect(First));
        Assert.False(configuration.HasGroup("missing", 1));
        Assert.False(configuration.FindMotherboardArgbSync("missing"));
        Assert.Null(configuration.FindPumpPresentation("missing"));
        Assert.Null(configuration.FindFanScreenPresentation("missing"));

        static JsonNode? JsonValueColor() => System.Text.Json.Nodes.JsonValue.Create("#ABCDEF");
    }

    [Theory]
    [InlineData("missingExpiry")]
    [InlineData("nullExpiry")]
    [InlineData("missingProfile")]
    [InlineData("past")]
    [InlineData("farFuture")]
    public void InvalidOrOutdatedPreviewHasNoEffect(string failure) {
        using var directory = new LConnectDirectory();
        string path = directory.Locations.DataDirectory;
        var native = new NativeWirelessConfiguration(path, Inventory(), new FakeLogger());
        long now = new DateTimeOffset(Now).ToUnixTimeSeconds();
        var preview = new JsonObject { ["version"] = 1, ["expires"] = now + 60, ["profile"] = JsonNode.Parse(Scene("solid", "#00FF00", false)) };
        switch (failure) {
            case "missingExpiry": preview.Remove("expires"); break;
            case "nullExpiry": preview["expires"] = null; break;
            case "missingProfile": preview.Remove("profile"); break;
            case "past": preview["expires"] = now; break;
            case "farFuture": preview["expires"] = now + 901; break;
        }
        File.WriteAllText(Path.Combine(path, NativeWirelessConfiguration.PreviewName), preview.ToJsonString());
        native.Refresh(Now);
        Assert.False(native.IsPreview);
        Assert.Equal(30, native.FindEffect(First)?.TotalFrame);
    }

    [Fact]
    public void TemporarilyLockedOrOversizeProfilesAreRetriedAfterTheyBecomeReadable() {
        using var directory = new LConnectDirectory();
        string path = directory.Locations.DataDirectory;
        var log = new FakeLogger();
        var native = new NativeWirelessConfiguration(path, Inventory(), log);
        string file = Path.Combine(path, NativeWirelessConfiguration.ProfilesName);
        File.WriteAllBytes(file, new byte[1024 * 1024 + 1]);
        native.Refresh(Now);
        using (var locked = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.None)) {
            native.Refresh(Now.AddSeconds(1));
        }
        Assert.Contains(log.Messages, message => message.Contains("too large", StringComparison.Ordinal));
        File.WriteAllText(file, "{\"version\":1,\"active\":\"P\",\"profiles\":{\"P\":" + Scene("solid", "#FFDDCC", false) + "}}");
        native.Refresh(Now.AddSeconds(2));
        Assert.Equal(1, native.FindEffect(First)?.TotalFrame);
        string previewPath = Path.Combine(path, NativeWirelessConfiguration.PreviewName);
        var stamp = File.GetLastWriteTimeUtc(file);
        File.SetLastWriteTimeUtc(file, stamp.AddMinutes(1));
        native.Refresh(Now.AddSeconds(3));
        File.AppendAllText(file, "   ");
        File.SetLastWriteTimeUtc(file, stamp.AddMinutes(1));
        native.Refresh(Now.AddSeconds(3));
        File.WriteAllText(previewPath, "{}");
        native.Refresh(Now.AddSeconds(4));
        File.Delete(previewPath);
        native.Refresh(Now.AddSeconds(5));
        Assert.False(native.IsPreview);
    }

    internal static string Inventory()
        => $$"""
            {"version":1,"master":"{{Master}}","channel":8,"locked":true,"groups":[
              {"id":"{{First}}","fans":1,"receiver":1,"targetReceiver":1,"fanTypes":"IQAAAA==",
               "pwm":"PT09PQ==","targetPwm":"PT09PQ==","motherboard":false,{{Original}}},
              {"id":"{{Second}}","fans":2,"receiver":2,"targetReceiver":2,"fanTypes":"HBwAAA==",
               "pwm":"PT09PQ==","targetPwm":"PT09PQ==","motherboard":true,{{Original}}}
            ]}
            """;

    private static string Scene(string mode, string color, bool sync)
        => $$"""
            {"sync":{{(sync ? "true" : "false")}},"leader":"{{First}}","groups":{
              "{{First}}":{"effect":"{{mode}}","color":"{{color}}","brightness":70,"speed":66,"reverse":false},
              "{{Second}}":{"effect":"imported"}
            }
            }
            """;
}
#endif
