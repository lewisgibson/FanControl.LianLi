#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public sealed class LightingPortableProfileTests {
    private static readonly LightingEditorStore.Group[] Groups = {
        new LightingEditorStore.Group { Id = "PRIVATE-FRONT", Name = "PERSONAL-NAME", Fans = 2 },
        new LightingEditorStore.Group { Id = "PRIVATE-REAR", Fans = 1 },
    };
    private static readonly WirelessLcdSettings Lcd = new WirelessLcdSettings("private/sensor/identifier", unchecked((int)0xFFABCDEF),
        new WirelessLcdAppearance(45, 270, WirelessLcdDesign.Dial, "CPU"));

    private static LightingEditorStore.Scene Scene() => new LightingEditorStore.Scene {
        Synchronized = true,
        Leader = Groups[0].Id,
        Groups = new Dictionary<string, LightingEditorStore.Lamp> {
            [Groups[0].Id] = new LightingEditorStore.Lamp { Effect = "pixels", Color = "aabbcc", Secondary = "112233", Pixels = new List<string> { "", "ffeedc" } },
            [Groups[1].Id] = new LightingEditorStore.Lamp { Effect = "imported", Color = "PRIVATE-ORIGINAL" },
        },
    };

    [Fact]
    public void APortablePictureMustMatchTheSelectedFileAndFitThePanel() {
        using var directory = new LConnectDirectory();
        var scene = new LightingEditorStore.Scene();
        var groups = Array.Empty<LightingEditorStore.Group>();
        var appearance = new WirelessLcdAppearance(100, 0, WirelessLcdDesign.Picture, "LCD");
        var settings = new WirelessLcdSettings("picture", null, appearance, pictureId: WirelessLcdPicture.Id(new byte[] { 1 }));
        Assert.Throws<InvalidDataException>(() => LightingPortableProfile.Capture(groups, scene, settings));
        Assert.Throws<InvalidDataException>(() => LightingPortableProfile.Capture(groups, scene, settings, new byte[WirelessLcdProtocol.FrameLength + 1]));
        Assert.Throws<InvalidDataException>(() => LightingPortableProfile.Capture(groups, scene, settings, new byte[] { 2 }));
        string file = Path.Combine(directory.Locations.DataDirectory, "test.lianli-lighting");
        LightingPortableProfile.Capture(groups, scene, Lcd).Save(file);
        var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        document["lcdDesign"] = "Picture";
        File.WriteAllText(file, document.ToJsonString());
        Assert.Throws<InvalidDataException>(() => LightingPortableProfile.Read(file).Restore(groups, scene));
        document["lcdPicture"] = new string('A', WirelessLcdProtocol.FrameLength * 2);
        File.WriteAllText(file, document.ToJsonString());
        Assert.Throws<InvalidDataException>(() => LightingPortableProfile.Read(file).Restore(groups, scene));
    }

    [Fact]
    public void OneFileTransfersNativeEffectsAndAppearanceAcrossDifferentMachineIds() {
        using var directory = new LConnectDirectory();
        string path = Path.Combine(directory.Locations.DataDirectory, "scene.LIANLI-LIGHTING");
        var original = Scene();
        var document = LightingPortableProfile.Capture(Groups, original, Lcd);
        document.Save(path);
        document.Save(path);
        string bytes = File.ReadAllText(path);
        Assert.DoesNotContain("private", bytes, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PERSONAL", bytes, StringComparison.Ordinal);
        var other = new[] { new LightingEditorStore.Group { Id = "local1" }, new LightingEditorStore.Group { Id = "local2" } };
        var current = new LightingEditorStore.Scene();
        current.Groups.Add("local2", new LightingEditorStore.Lamp { Effect = "keep" });
        var result = LightingPortableProfile.Read(path).Restore(other, current);
        Assert.Equal("local1", result.Scene.Leader);
        Assert.Equal("keep", result.Scene.Groups["local2"].Effect);
        Assert.Equal("#AABBCC", result.Scene.Groups["local1"].Color);
        Assert.Equal("#112233", result.Scene.Groups["local1"].Secondary);
        Assert.Equal(new[] { "", "#FFEEDC" }, result.Scene.Groups["local1"].Pixels);
        Assert.Equal(WirelessLcdDesign.Dial, result.Appearance.Design);
        Assert.Equal("CPU", result.Appearance.Label);
        Assert.Equal(45, result.Appearance.Brightness);
        Assert.Equal(270, result.Appearance.Rotation);
        Assert.Equal(0xABCDEF, result.Color);
        Assert.DoesNotContain("local1", current.Groups.Keys);
        Assert.Equal("ffeedc", original.Groups[Groups[0].Id].Pixels![1]);
        Assert.Throws<InvalidDataException>(() => document.Restore(Array.Empty<LightingEditorStore.Group>(), current));
        Assert.Throws<FormatException>(() => document.Save(path + ".json"));
    }

    [Fact]
    public void LcdOnlyProfileSupportsAnEmptyInventoryAndTheBuiltInColors() {
        var empty = Array.Empty<LightingEditorStore.Group>();
        var scene = new LightingEditorStore.Scene();
        var profile = LightingPortableProfile.Capture(empty, scene, new WirelessLcdSettings("clock", null, WirelessLcdAppearance.Default));
        var result = profile.Restore(empty, scene);
        Assert.Null(result.Color);
        Assert.Null(result.Scene.Leader);
        Assert.False(result.Scene.Synchronized);
    }

    [Fact]
    public void MachineDependentEffectsAreNeverPortableSynchronizationLeaders() {
        var scene = Scene();
        scene.Leader = "missing";
        Assert.Throws<FormatException>(() => LightingPortableProfile.Capture(Groups, scene, Lcd));
        scene.Leader = Groups[1].Id;
        Assert.Throws<FormatException>(() => LightingPortableProfile.Capture(Groups, scene, Lcd));
        scene.Groups[Groups[1].Id].Effect = "keep";
        Assert.Throws<FormatException>(() => LightingPortableProfile.Capture(Groups, scene, Lcd));
    }

    [Theory]
    [InlineData("version", "2")]
    [InlineData("groups", "null")]
    [InlineData("leader", "-1")]
    [InlineData("leader", "2")]
    [InlineData("lcdBrightness", "101")]
    [InlineData("lcdDesign", "\"999\"")]
    [InlineData("lcdDesign", "\"0\"")]
    [InlineData("lcdDesign", "\"Bad\"")]
    [InlineData("lcdColor", "\"XYZ\"")]
    [InlineData("lcdSecondLabel", "\"\"")]
    [InlineData("lcdSecondLabel", "\"12345678901234567\"")]
    [InlineData("lcdSecondLabel", "\"a\\nb\"")]
    public void BadTransfersNeverChangeTheCurrentDraft(string property, string value) {
        using var directory = new LConnectDirectory();
        string path = Path.Combine(directory.Locations.DataDirectory, "scene" + LightingPortableProfile.Extension);
        var draft = Scene();
        LightingPortableProfile.Capture(Groups, draft, Lcd).Save(path);
        var data = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        data[property] = System.Text.Json.Nodes.JsonNode.Parse(value);
        File.WriteAllText(path, data.ToJsonString());
        Assert.NotNull(Record.Exception(() => LightingPortableProfile.Read(path).Restore(Groups, draft)));
        Assert.Equal("aabbcc", draft.Groups[Groups[0].Id].Color);
    }

    [Theory]
    [InlineData("garbage", 10, 10, "#000000")]
    [InlineData("solid", -1, 10, "#000000")]
    [InlineData("solid", 101, 10, "#000000")]
    [InlineData("solid", 10, -1, "#000000")]
    [InlineData("off", 10, 101, "#000000")]
    [InlineData("wave", 10, 10, null)]
    [InlineData("wave", 10, 10, "#invalid")]
    public void InvalidLampDataDoesNotCreateAFile(string effect, int brightness, int speed, string? color) {
        var scene = Scene();
        scene.Groups[Groups[0].Id] = new LightingEditorStore.Lamp { Effect = effect, Brightness = brightness, Speed = speed, Color = color };
        Assert.Throws<FormatException>(() => LightingPortableProfile.Capture(Groups, scene, Lcd));
    }

    [Fact]
    public void OversizedAndMalformedFilesAndUnboundedMappingsAreRejected() {
        using var directory = new LConnectDirectory();
        string path = Path.Combine(directory.Locations.DataDirectory, "scene" + LightingPortableProfile.Extension);
        File.WriteAllText(path, "null");
        Assert.Throws<InvalidDataException>(() => LightingPortableProfile.Read(path));
        File.WriteAllText(path, "{}");
        Assert.Throws<SerializationException>(() => LightingPortableProfile.Read(path));
        File.WriteAllBytes(path, new byte[256 * 1024 + 1]);
        Assert.Throws<InvalidDataException>(() => LightingPortableProfile.Read(path));
        var scene = Scene();
        scene.Groups[Groups[0].Id].Pixels = Enumerable.Repeat("", 105).ToList();
        Assert.Throws<FormatException>(() => LightingPortableProfile.Capture(Groups, scene, Lcd));
        scene.Groups[Groups[0].Id].Pixels = new List<string> { null! };
        Assert.Throws<FormatException>(() => LightingPortableProfile.Capture(Groups, scene, Lcd));
        scene.Synchronized = false;
        scene.Groups[Groups[0].Id].Pixels = null;
        scene.Groups[Groups[0].Id].Secondary = null;
        Assert.False(LightingPortableProfile.Capture(Groups, scene, Lcd).Restore(Groups, scene).Scene.Synchronized);
    }
}
#endif
