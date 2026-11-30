#if ENABLE_LIGHTING
using System;
using System.IO;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public sealed partial class LightingEditorStoreTests : IDisposable {
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lianli-lighting-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void InvalidLabelsAndOversizeDocumentsCannotReplaceTheSavedConfiguration() {
        Assert.Throws<ArgumentNullException>(() => new LightingEditorStore(null!));
        var store = new LightingEditorStore(_directory);
        const string address = "abcdef012345";
        string longLabel = new string('x', 65);
        Assert.Throws<FormatException>(() => store.SaveDeviceLabel("ab", "Case", "Group"));
        Assert.Throws<FormatException>(() => store.SaveDeviceLabel("not-a-mac!!!", "Case", "Group"));
        Assert.Throws<FormatException>(() => store.SaveDeviceLabel(address, longLabel, "Group"));
        Assert.Throws<FormatException>(() => store.SaveDeviceLabel(address, "Case", longLabel));
        store.SaveDeviceLabel(address, "", "Top");
        Assert.Equal("Top", store.ReadDeviceLabels()[address].Group);
        store.SaveDeviceLabel(address, "", "");
        Assert.Empty(store.ReadDeviceLabels());
        Assert.Throws<FormatException>(() => store.SaveProfile("", new LightingEditorStore.Scene()));
        Assert.Throws<FormatException>(() => store.SaveProfile(longLabel, new LightingEditorStore.Scene()));
        store.SaveProfile("Desk", new LightingEditorStore.Scene());
        string file = Path.Combine(_directory, NativeWirelessConfiguration.ProfilesName);
        byte[] original = File.ReadAllBytes(file);
        Assert.Throws<InvalidDataException>(() => LightingEditorStore.WriteFile(file, new byte[1024 * 1024 + 1]));
        Assert.Equal(original, File.ReadAllBytes(file));
        File.WriteAllText(file, "null");
        Assert.Throws<InvalidDataException>(() => store.ReadProfiles());
        File.WriteAllBytes(file, new byte[1024 * 1024 + 1]);
        Assert.Throws<InvalidDataException>(() => store.ReadProfiles());
    }

    [Fact]
    public void PreviewOfSynchronizedGroupsUsesTheSavedAndDraftLeaders() {
        var store = new LightingEditorStore(_directory);
        var scene = new LightingEditorStore.Scene { Synchronized = true, Leader = "A" };
        scene.Groups.Add("A", new LightingEditorStore.Lamp { Effect = "solid", Color = "#000000" });
        scene.Groups.Add("B", new LightingEditorStore.Lamp { Effect = "keep" });
        store.SaveProfile("Night", scene);
        var preview = scene.Copy();
        preview.Leader = "A";
        store.Preview(preview, DateTimeOffset.UtcNow);
        store.CancelPreview();
        scene.Leader = null;
        preview.Leader = null;
        store.SaveProfile("Incomplete", scene);
        store.Preview(preview, DateTimeOffset.UtcNow);
        store.CancelPreview();
    }

    [Fact]
    public void DesktopResolutionFindsTypesInTheAssemblyAlreadyLoadedByTheHost() {
        string assembly = typeof(LightingEditorStore).Assembly.GetName().Name!;
        string type = typeof(LightingEditorStore).FullName!;
        Assert.Equal(typeof(LightingEditorStore), WpfLightingView.DesktopType(type + ", " + assembly));
        Assert.Null(WpfLightingView.FindDesktopType("Missing.Type, " + assembly));
        Assert.Throws<TypeLoadException>(() => WpfLightingView.DesktopType("Missing.Type, Unavailable.Assembly"));
    }

    [Theory]
    [InlineData("#c0ffee", "#C0FFEE")]
    [InlineData(" C0Ffee ", "#C0FFEE")]
    public void HexUsesAnOpaqueSixDigitColor(string text, string expected)
        => Assert.Equal(expected, LightingColor.Format(LightingColor.Parse(text)));

    [Theory]
    [InlineData("#FFF")]
    [InlineData("#GG0000")]
    [InlineData("##123456")]
    [InlineData("#11223344")]
    public void InvalidHexDoesNotBecomeAColor(string text)
        => Assert.Throws<FormatException>(() => LightingColor.Parse(text));

    [Fact]
    public void SavingCustomColorsPreservesTheExistingV1Profile() {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, NativeWirelessConfiguration.ProfilesName),
            "{\"version\":1,\"active\":\"Desk\",\"profiles\":{\"Desk\":{\"sync\":false,\"groups\":{"
            + "\"test-group\":{\"effect\":\"breathe\",\"color\":\"#123456\",\"brightness\":72,\"speed\":33,\"reverse\":true}}}}}");
        var editor = new LightingEditorStore(_directory);
        editor.SaveSwatch("c0ffee");
        editor.SaveSwatch("#F0F1F2");
        editor.SaveSwatch("#C0FFEE");

        var saved = Assert.IsType<LightingEditorStore.Profiles>(new LightingEditorStore(_directory).ReadProfiles());
        Assert.Equal("Desk", saved.Active);
        Assert.Collection(saved.Palette!, color => Assert.Equal("#C0FFEE", color), color => Assert.Equal("#F0F1F2", color));
        var lamp = saved.Entries["Desk"].Groups["test-group"];
        Assert.Equal("breathe", lamp.Effect);
        Assert.Equal("#123456", lamp.Color);
        Assert.Equal(72, lamp.Brightness);
        Assert.Equal(33, lamp.Speed);
        Assert.True(lamp.Reverse);
        lamp.Color = "#C0FFEE";
        editor.SaveProfile("Custom", saved.Entries["Desk"]);
        Assert.Equal("#C0FFEE", editor.ReadProfiles()!.Entries["Custom"].Groups["test-group"].Color);
        Assert.Equal("#123456", editor.ReadProfiles()!.Entries["Desk"].Groups["test-group"].Color);
    }

    [Fact]
    public void CancellingPreviewOnlyRemovesTheEditorsOwnScene() {
        var editor = new LightingEditorStore(_directory);
        var other = new LightingEditorStore(_directory);
        string path = Path.Combine(_directory, NativeWirelessConfiguration.PreviewName);
        editor.Preview(new LightingEditorStore.Scene(), DateTimeOffset.UtcNow);
        other.CancelPreview();
        Assert.True(File.Exists(path));
        editor.CancelPreview();
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void SavingWithADamagedOrReplacedPreviewKeepsTheProfileResultConsistent() {
        var store = new LightingEditorStore(_directory);
        var scene = new LightingEditorStore.Scene();
        string preview = Path.Combine(_directory, NativeWirelessConfiguration.PreviewName);
        store.SaveProfile("Original", scene);
        File.WriteAllText(preview, "{");
        Assert.Equal("First", store.SaveProfile("First", scene).Active);
        store.Preview(scene, DateTimeOffset.UtcNow);
        File.WriteAllText(preview, "{");
        store.SaveProfile("Second", scene);
        Assert.Equal("{", File.ReadAllText(preview));
        Assert.Equal("Second", store.ReadProfiles()!.Active);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var other = new LightingEditorStore(_directory);
        store.Preview(scene, now);
        other.Preview(scene, now);
        byte[] foreign = File.ReadAllBytes(preview);
        store.CancelPreview();
        Assert.Equal(foreign, File.ReadAllBytes(preview));
        other.CancelPreview();
        store.Preview(scene, now);
        File.Delete(preview);
        store.CancelPreview();
    }

    [Fact]
    public void AnInaccessibleOwnedPreviewCannotPartiallyActivateANewProfile() {
        var store = new LightingEditorStore(_directory);
        var scene = new LightingEditorStore.Scene();
        store.SaveProfile("Original", scene);
        store.Preview(scene, DateTimeOffset.UtcNow);
        string preview = Path.Combine(_directory, NativeWirelessConfiguration.PreviewName);
        using (File.Open(preview, FileMode.Open, FileAccess.Read, FileShare.None)) {
            Assert.Throws<IOException>(() => store.SaveProfile("New", scene));
            Assert.Equal("Original", store.ReadProfiles()!.Active);
            Assert.False(store.ReadProfiles()!.Entries.ContainsKey("New"));
        }
        store.SaveProfile("New", scene);
        Assert.False(File.Exists(preview));
        Assert.Equal("New", store.ReadProfiles()!.Active);
    }

    [Fact]
    public void ImportCopiesTheSavedLookAndRoutingIntoThePluginsOwnDocuments() {
        const string id = "b0000000000b";
        var locations = new LConnectLocations(Path.Combine(_directory, "vendor"));
        Directory.CreateDirectory(locations.WirelessDirectory);
        string lockPath = Path.Combine(locations.WirelessDirectory, "savedDevices.config");
        File.WriteAllText(lockPath, "{\"$values\":[{\"MasterMacStr\":\"AA:BB:CC:DD:EE:FF\","
            + "\"mac_addr\":\"sAAAAAAL\",\"master_mac_addr\":\"qrvM3e7/\",\"channel\":6,\"_rx_type\":1,\"dev_type\":0,\"fan_num\":1,"
            + "\"effect_index\":\"AQIDBA==\",\"fans_type\":\"GwAAAA==\",\"fans_pwm\":\"KAAA AA==\",\"target_fans_pwm\":\"KAAAAA==\",\"_target_rx_type\":1}]}");
        File.WriteAllText(Path.Combine(locations.WirelessDirectory, id + ".effect"),
            "{\"data\":\"AQID\",\"effect_index\":\"AQIDBA==\",\"total_frame\":1,\"led_num\":26,\"interval\":30}");
        string settings = Path.Combine(_directory, "plugin");
        var editor = new LightingEditorStore(settings);
        var log = new FakeLogger();
        editor.SaveSwatch("#CAFEBE");

        Assert.Equal(1, LightingEditorImport.Import(locations, editor, log));
        Assert.Equal("#CAFEBE", Assert.Single(editor.ReadProfiles()!.Palette!));
        Assert.NotNull(editor.ReadInventory()!.Groups[0].Original);
        Assert.Throws<InvalidOperationException>(() => LightingEditorImport.Import(locations, editor, log));
        Directory.Delete(locations.DataDirectory, recursive: true);
        var reopened = NativeWirelessConfiguration.Open(settings, log);
        reopened.Refresh(DateTime.UtcNow);
        Assert.Equal(new byte[] { 1, 2, 3 }, reopened.FindEffect(id)!.Data);
        Assert.Single(reopened.FindLockedDevices("aabbccddeeff")!);
    }

    [Fact]
    public void DiscoveredGroupsNeedNoVendorFilesAndKeepLightingUntilAnExplicitChoice() {
        const string master = "102030405060";
        const string id = "010203040506";
        var editor = new LightingEditorStore(_directory);
        var log = new FakeLogger();
        WirelessDeviceOverview Group(byte type) {
            var device = new WirelessDevice(new WirelessDeviceRecord(new byte[] { 1, 2, 3, 4, 5, 6 }, new byte[] { 16, 32, 48, 64, 80, 96 },
                8, 2, 0, 0, 1, new byte[4], new byte[] { type, 0, 0, 0 }, new int[4], new byte[4], 0, false, 0, false)) { EverHeard = true };
            device.TakeAsBound();
            return new WirelessDeviceOverview(device, master, verifiedRoute: true);
        }

        Assert.Throws<FormatException>(() => editor.SaveDiscoveredInventory(Array.Empty<WirelessDeviceOverview>(), log));
        Assert.Throws<FormatException>(() => editor.SaveDiscoveredInventory(new[] { Group(1) }, log));
        Assert.Null(editor.ReadInventory());

        editor.SaveDiscoveredInventory(new[] { Group(27) }, log);
        var groups = new[] { Group(27) };
        Assert.False(editor.SaveRadio(master, 8, false, groups, log));
        Assert.Throws<FormatException>(() => editor.SaveRadio(master, 40, false, groups, log));
        Assert.Throws<FormatException>(() => editor.SaveRadio(master, 20, true, Array.Empty<WirelessDeviceOverview>(), log));
        Assert.True(editor.SaveRadio(master, 39, true, groups, log));
        var changed = NativeWirelessConfiguration.Open(_directory, log);
        Assert.True(changed.UsePreferredChannel);
        Assert.Equal(39, changed.FindChannel(master));
        Assert.NotNull(changed.FindLockedDevices(master));
        Assert.True(editor.SaveRadio(master, 39, false, groups, log));
        editor.SaveDeviceLabel(id, "", "", 7);
        Assert.Equal(7, editor.ReadDeviceLabels()[id].Order);
        Assert.Throws<FormatException>(() => editor.SaveDeviceLabel(id, "", "", 0));
        Assert.Throws<FormatException>(() => editor.SaveDeviceLabel(id, "", "", 1000));
        var configuration = NativeWirelessConfiguration.Open(_directory, log);
        configuration.Refresh(DateTime.UtcNow);
        Assert.Null(configuration.FindLockedDevices(master));
        Assert.True(configuration.HasGroup(id, 1));
        Assert.Null(configuration.FindEffect(id));
        Assert.False(configuration.FindMotherboardArgbSync(id));

        var profiles = Assert.IsType<LightingEditorStore.Profiles>(editor.ReadProfiles());
        var scene = profiles.Entries[profiles.Active];
        Assert.Equal("keep", scene.Groups[id].Effect);
        scene.Groups[id].Effect = "gradient";
        scene.Groups[id].Secondary = "#123456";
        Assert.Throws<InvalidOperationException>(() => editor.Preview(scene, DateTimeOffset.UtcNow));
        Assert.False(File.Exists(Path.Combine(_directory, NativeWirelessConfiguration.PreviewName)));
        editor.SaveProfile("First custom profile", scene);
        configuration.Refresh(DateTime.UtcNow);
        Assert.NotNull(configuration.FindEffect(id));
    }

    [Fact]
    public void AdoptingAGroupPreservesStoredScenesAndAnExistingSynchronizedLook() {
        const string master = "102030405060";
        WirelessDeviceOverview Group(byte slot, byte receiver) {
            var device = new WirelessDevice(new WirelessDeviceRecord(new byte[] { 1, 2, 3, 4, 5, slot },
                new byte[] { 16, 32, 48, 64, 80, 96 }, 8, receiver, 0, 0, 1, new byte[4], new byte[] { 27, 0, 0, 0 },
                new int[4], new byte[] { 30, 30, 30, 30 }, 0, false, 0, false)) { EverHeard = true };
            device.TakeAsBound();
            return new WirelessDeviceOverview(device, master, verifiedRoute: true);
        }
        var original = Group(1, 1);
        var added = Group(2, 2);
        var store = new LightingEditorStore(_directory);
        var log = new FakeLogger();
        store.AdoptGroups(master, new[] { original }, log);
        var scene = store.ReadProfiles()!.Entries["Detected TL Wireless"];
        scene.Synchronized = true;
        scene.Leader = original.Address;
        scene.Groups[original.Address].Effect = "solid";
        store.SaveProfile("Synchronized", scene);
        string path = Path.Combine(_directory, NativeWirelessConfiguration.ProfilesName);
        byte[] profiles = File.ReadAllBytes(path);
        Assert.Throws<FormatException>(() => store.AdoptGroups(master, new[] { original, Group(2, 1) }, log));
        store.AdoptGroups(master, new[] { original, added }, log);
        var configuration = NativeWirelessConfiguration.Open(_directory, log);
        configuration.Refresh(DateTime.UtcNow);
        Assert.True(configuration.HasGroup(added.Address, 1));
        Assert.Null(configuration.FindEffect(added.Address));
        Assert.NotNull(configuration.FindEffect(original.Address));
        Assert.Equal(profiles, File.ReadAllBytes(path));
        Assert.False(store.CanIdentify(added));
        Assert.True(store.CanIdentify(original));
        scene.Groups[added.Address] = scene.Groups[original.Address].Copy();
        store.SaveProfile("Both groups", scene);
        profiles = File.ReadAllBytes(path);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        configuration = NativeWirelessConfiguration.Open(_directory, log);
        configuration.Refresh(now.UtcDateTime);
        byte[] first = configuration.FindEffect(original.Address)!.Data;
        byte[] second = configuration.FindEffect(added.Address)!.Data;
        Assert.True(store.Identify(original, now));
        Assert.False(store.Identify(added, now));
        configuration.Refresh(now.UtcDateTime);
        Assert.True(configuration.IsPreview);
        Assert.NotEqual(first, configuration.FindEffect(original.Address)!.Data);
        Assert.Equal(second, configuration.FindEffect(added.Address)!.Data);
        configuration.Refresh(now.AddSeconds(6).UtcDateTime);
        Assert.False(configuration.IsPreview);
        Assert.Equal(first, configuration.FindEffect(original.Address)!.Data);
        Assert.Equal(profiles, File.ReadAllBytes(path));
    }

    [Fact]
    public void OpeningAndSavingLegacyLcdDefaultsDoesNotRewriteTheFile() {
        Directory.CreateDirectory(_directory);
        const string legacy = "test/temperature/0\r\n#FFFFFF\r\n";
        string path = Path.Combine(_directory, "tl-wireless-lcd.txt");
        File.WriteAllText(path, legacy);
        var editor = new LightingEditorStore(_directory);
        var original = Assert.IsType<WirelessLcdSettings>(editor.ReadLcd());
        Assert.False(editor.SaveLcd(original));
        Assert.Equal(legacy, File.ReadAllText(path));

        Assert.True(editor.SaveLcd(new WirelessLcdSettings(original.SensorId, original.Argb, new WirelessLcdAppearance(48, 270, false, "GPU"))));
        var appearance = editor.ReadLcd()!.Appearance;
        Assert.Equal(48, appearance.Brightness);
        Assert.Equal(270, appearance.Rotation);
        Assert.False(appearance.ShowGauge);
        Assert.Equal("GPU", appearance.Label);
    }

    [Fact]
    public void AnExplicitLcdSaveRepairsMalformedSettings() {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "tl-wireless-lcd.txt"), "old-sensor\n#001122\nrotation=abc");
        var editor = new LightingEditorStore(_directory);
        Assert.Throws<InvalidDataException>(() => editor.ReadLcd());

        var corrected = new WirelessLcdSettings("new-sensor", null, WirelessLcdAppearance.Default);
        Assert.True(editor.SaveLcd(corrected));
        Assert.Equal("new-sensor", editor.ReadLcd()!.SensorId);
    }

    public void Dispose() {
        if (Directory.Exists(_directory)) {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
#endif
