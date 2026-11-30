#if ENABLE_LIGHTING
using System;
using System.IO;
using System.Linq;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public sealed partial class LightingEditorStoreTests {
    private const string Controller = "102030405060";
    private const string Neighbor = "102030405061";

    private static WirelessDeviceOverview Sighting(byte address = 1, byte slot = 1, byte channel = 8, byte fans = 1,
        byte type = 27, string paired = Controller, string observer = Controller, bool verified = true, bool online = true) {
        var record = new WirelessDeviceRecord(new byte[] { 1, 2, 3, 4, 5, address }, Convert.FromHexString(paired), channel, slot,
            0, 0, fans, new byte[4], Enumerable.Range(0, 4).Select(i => i < fans ? type : (byte)0).ToArray(),
            new int[4], new byte[] { 40, 40, 0, 0 }, 0, false, 0, false);
        var device = new WirelessDevice(record) { EverHeard = online };
        device.TakeAsBound();
        return new WirelessDeviceOverview(device, observer, verifiedRoute: verified);
    }

    [Fact]
    public void RemovingASwatchFromAnEmptyOrDifferentPaletteLeavesTheSavedColorsAlone() {
        var store = new LightingEditorStore(_directory);
        Assert.Empty(store.RemoveSwatch("#AABBCC"));
        var scene = new LightingEditorStore.Scene();
        store.SaveProfile("Empty palette", scene);
        Assert.Empty(store.RemoveSwatch("#AABBCC"));
        store.SaveSwatch("#000001");
        Assert.Equal("#000001", Assert.Single(store.RemoveSwatch("#AABBCC")));
    }

    [Fact]
    public void ResizingAKnownGroupPreservesTheSceneAndRendersAllThreeFans() {
        var store = new LightingEditorStore(_directory);
        var log = new FakeLogger();
        var first = Sighting();
        var second = Sighting(2, 2, fans: 2);
        var expanded = Sighting(2, 2, fans: 3);
        store.SaveDiscoveredInventory(new[] { first, second }, log);
        var inventory = store.ReadInventory()!;
        inventory.Groups[1].Original = new LightingEditorStore.OriginalEffect {
            Data = "AQID",
            Index = "AQIDBA==",
            Frames = 1,
        };
        string inventoryPath = Path.Combine(_directory, NativeWirelessConfiguration.InventoryName);
        File.WriteAllBytes(inventoryPath, LightingEditorStore.Serialize(inventory));
        var scene = store.ReadProfiles()!.Entries["Detected TL Wireless"];
        scene.Groups[first.Address].Effect = "solid";
        scene.Groups[second.Address].Effect = "imported";
        store.SaveProfile("Imported", scene);
        scene.Synchronized = true;
        scene.Leader = first.Address;
        store.SaveProfile("Sync", scene);
        string profilePath = Path.Combine(_directory, NativeWirelessConfiguration.ProfilesName);
        var originalProfiles = File.ReadAllBytes(profilePath);
        Assert.True(LightingEditorStore.NeedsInventoryUpdate(inventory, expanded));
        Assert.False(LightingEditorStore.NeedsInventoryUpdate(inventory, Sighting(2, 2, fans: 3, paired: Neighbor, observer: Neighbor)));
        Assert.Throws<FormatException>(() => store.AdoptGroups(Controller, new[] { first, Sighting(2, 3, fans: 3) }, log));
        store.AdoptGroups(Controller, new[] { first, expanded }, log);
        Assert.Equal(originalProfiles, File.ReadAllBytes(profilePath));
        Assert.Equal(2, store.ReadInventory()!.Groups[1].Original!.Fans);
        var native = NativeWirelessConfiguration.Open(_directory, log);
        native.Refresh(DateTime.UtcNow);
        Assert.Equal(78, native.FindEffect(expanded.Address)!.LedNum);
        Assert.Equal(26, native.FindEffect(first.Address)!.LedNum);
        Assert.Throws<FormatException>(() => store.AdoptGroups(Controller, new[] { first, Sighting(2, 2, channel: 9, fans: 1) }, log));

        store.SaveProfile("Imported", store.ReadProfiles()!.Entries["Imported"]);
        native.Refresh(DateTime.UtcNow);
        Assert.Null(native.FindEffect(expanded.Address));
        Assert.NotNull(native.FindEffect(first.Address));
        store.AdoptGroups(Controller, new[] { first, second }, log);
        native = NativeWirelessConfiguration.Open(_directory, log);
        native.Refresh(DateTime.UtcNow);
        Assert.Equal(52, native.FindEffect(second.Address)!.LedNum);
    }

    [Fact]
    public void AVerifiedGroupCanResizeWithMembershipLockedAndAnotherGroupOffline() {
        var store = new LightingEditorStore(_directory);
        var log = new FakeLogger();
        var original = Sighting();
        var second = Sighting(2, 2);
        Assert.Throws<InvalidOperationException>(() => store.AdoptGroups(Controller, new[] { original }, log, original.Address));
        store.SaveDiscoveredInventory(new[] { original, second }, log);
        var scene = store.ReadProfiles()!.Entries["Detected TL Wireless"];
        scene.Groups[original.Address].Effect = "solid";
        scene.Synchronized = true;
        scene.Leader = original.Address;
        store.SaveProfile("Sync", scene);
        Assert.True(store.SaveRadio(Controller, 8, true, new[] { original, second }, log));
        var enlarged = Sighting(fans: 3);
        var offline = Sighting(2, 2, online: false);
        var unknown = Sighting(3, 3);
        Assert.Throws<FormatException>(() => store.AdoptGroups(Controller, new[] { Sighting(slot: 3, fans: 3), offline }, log, original.Address));
        Assert.Throws<FormatException>(() => store.AdoptGroups(Controller, new[] { Sighting(channel: 9, fans: 3), offline }, log, original.Address));
        Assert.DoesNotContain(store.AdoptGroups(Controller, new[] { original, unknown }, log, unknown.Address).Groups, group => group.Id == unknown.Address);
        var saved = store.ReadInventory()!;
        saved.Groups[0].TargetReceiver = 3;
        string inventoryPath = Path.Combine(_directory, NativeWirelessConfiguration.InventoryName);
        File.WriteAllBytes(inventoryPath, LightingEditorStore.Serialize(saved));
        Assert.Throws<FormatException>(() => store.AdoptGroups(Controller, new[] { enlarged, offline }, log, enlarged.Address));
        saved.Groups[0].TargetReceiver = 1;
        File.WriteAllBytes(inventoryPath, LightingEditorStore.Serialize(saved));
        Assert.True(store.AdoptGroups(Controller, new[] { enlarged, offline }, log, enlarged.Address).Locked);
        var native = NativeWirelessConfiguration.Open(_directory, log);
        native.Refresh(DateTime.UtcNow);
        Assert.Equal(78, native.FindEffect(original.Address)!.LedNum);
        Assert.Equal(26, native.FindEffect(second.Address)!.LedNum);
        Assert.Throws<FormatException>(() => store.SaveRadio(Controller, 9, false, new[] { enlarged, offline }, log));
        Assert.True(store.SaveRadio(Controller, 8, false, new[] { enlarged, offline }, log));
        Assert.False(store.ReadInventory()!.Locked);
    }

    [Fact]
    public void OfflineRemovalNeedsVerifiedControllerAndPreservesSavedSettingsForReadoption() {
        var store = new LightingEditorStore(_directory);
        var log = new FakeLogger();
        var first = Sighting();
        var second = Sighting(2, 2);
        var stale = Sighting(2, 2, online: false);
        void Remove(params WirelessDeviceOverview[] reports) => store.RemoveOfflineGroup(second.Address, reports, log);
        Assert.Empty(LightingEditorStore.OfflineGroups(null, new[] { first }));
        Assert.Throws<InvalidOperationException>(() => Remove(first));
        store.SaveDiscoveredInventory(new[] { first, second }, log);
        store.SaveDeviceLabel(second.Address, "Former exhaust", "");
        var profiles = store.ReadProfiles()!;
        var scene = profiles.Entries[profiles.Active];
        scene.Groups[second.Address].Effect = "solid";
        scene.Groups[second.Address].Color = "#123456";
        scene.Leader = second.Address;
        scene.Synchronized = true;
        store.SaveProfile(profiles.Active, scene);
        Assert.True(store.SaveRadio(Controller, 8, true, new[] { first, second }, log));
        Assert.Throws<InvalidOperationException>(() => Remove(first, stale));
        Assert.True(store.SaveRadio(Controller, 8, false, new[] { first, stale }, log));
        Assert.Equal(second.Address, Assert.Single(LightingEditorStore.OfflineGroups(store.ReadInventory(), new[] { first, stale })).Id);
        Assert.Throws<InvalidOperationException>(() => Remove(first, second));
        Assert.Throws<InvalidOperationException>(() => Remove(stale));
        Assert.Throws<InvalidOperationException>(() => Remove(Sighting(verified: false), stale));
        Assert.Throws<InvalidOperationException>(() => Remove(Sighting(paired: Neighbor), stale));
        Assert.Throws<InvalidOperationException>(() => Remove(Sighting(paired: Neighbor, observer: Neighbor), stale));
        Assert.Throws<InvalidOperationException>(() => Remove(Sighting(online: false), stale));
        Assert.Contains("synchronization source", Assert.Throws<InvalidOperationException>(() => Remove(first, stale)).Message, StringComparison.Ordinal);
        scene.Synchronized = false;
        store.SaveProfile(profiles.Active, scene);
        string profilePath = Path.Combine(_directory, NativeWirelessConfiguration.ProfilesName);
        byte[] before = File.ReadAllBytes(profilePath);
        Remove(first, stale);
        var saved = store.ReadInventory()!;
        Assert.Equal(first.Address, Assert.Single(saved.Groups).Id);
        Assert.Equal(second.Address, Assert.Single(saved.Removed!).Id);
        Assert.Equal("Former exhaust", store.ReadDeviceLabels()[second.Address].Name);
        Assert.Equal(before, File.ReadAllBytes(profilePath));
        Assert.Throws<InvalidOperationException>(() => Remove(first, stale));
        Assert.False(LightingEditorStore.CanRemoveOfflineGroup(saved, saved.Groups[0], new[] { second }));
        Assert.False(LightingEditorStore.CanRemoveOfflineGroup(saved, null, new[] { first }));
        Assert.False(LightingEditorStore.CanRemoveOfflineGroup(null, null, new[] { first }));
        var restored = store.AdoptGroups(Controller, new[] { first, Sighting(2, 3) }, log);
        Assert.Empty(restored.Removed!);
        Assert.Equal(3, restored.Groups[1].Receiver);
        Assert.Equal(before, File.ReadAllBytes(profilePath));
        var native = NativeWirelessConfiguration.Open(_directory, log);
        native.Refresh(DateTime.UtcNow);
        Assert.Equal(26, native.FindEffect(second.Address)!.LedNum);
        File.Delete(profilePath);
        Remove(first, Sighting(2, 3, online: false));
        Assert.Equal(second.Address, Assert.Single(store.ReadInventory()!.Removed!).Id);
    }

    [Fact]
    public void InitialSetupCanRetryAfterEitherFileFailsAndPreservesExistingUserProfiles() {
        var store = new LightingEditorStore(_directory);
        var log = new FakeLogger();
        var group = new[] { Sighting() };
        string inventoryPath = Path.Combine(_directory, NativeWirelessConfiguration.InventoryName);
        string profilePath = Path.Combine(_directory, NativeWirelessConfiguration.ProfilesName);
        Directory.CreateDirectory(profilePath);
        Assert.IsAssignableFrom<IOException>(Record.Exception(() => store.SaveDiscoveredInventory(group, log)));
        Assert.False(File.Exists(inventoryPath));
        Directory.Delete(profilePath);

        const string reserved = "Detected TL Wireless";
        store.SaveSwatch("#1764AF");
        var existing = new LightingEditorStore.Scene();
        existing.Groups[group[0].Address] = new LightingEditorStore.Lamp { Effect = "solid", Color = "#123456" };
        store.SaveProfile(reserved, existing);
        byte[] original = File.ReadAllBytes(profilePath);
        Directory.CreateDirectory(inventoryPath);
        Assert.IsAssignableFrom<IOException>(Record.Exception(() => store.SaveDiscoveredInventory(group, log)));
        Assert.Equal(original, File.ReadAllBytes(profilePath));
        Directory.Delete(inventoryPath);
        store.SaveDiscoveredInventory(group, log);
        var saved = store.ReadProfiles()!;
        Assert.Equal(reserved + " (2)", saved.Active);
        Assert.Equal("keep", saved.Entries[saved.Active].Groups[group[0].Address].Effect);
        Assert.Equal("#123456", saved.Entries[reserved].Groups[group[0].Address].Color);
        Assert.Equal("#1764AF", Assert.Single(saved.Palette!));
        Assert.Single(store.ReadInventory()!.Groups);
    }

    [Fact]
    public void ChannelAndLockRequireCompleteVerifiedMembershipAndAFreeChannelAcrossDongles() {
        var store = new LightingEditorStore(_directory);
        var log = new FakeLogger();
        var first = Sighting();
        var second = Sighting(2, 2);
        Assert.Throws<FormatException>(() => store.SaveRadio(Controller, 9, true, new[] { first }, log));
        store.SaveDiscoveredInventory(new[] { first, second }, log);
        var path = Path.Combine(_directory, NativeWirelessConfiguration.InventoryName);
        byte[] original = File.ReadAllBytes(path);
        void Reject(int channel, bool locked, params WirelessDeviceOverview[] visible) =>
            Assert.Throws<FormatException>(() => store.SaveRadio(Controller, channel, locked, visible, log));

        Assert.Throws<FormatException>(() => store.SaveRadio(Neighbor, 9, true, new[] { first, second }, log));
        Reject(0, false, first, second);
        Reject(9, true, first);
        Reject(9, true, first, Sighting(2, 2, online: false));
        Reject(9, true, first, Sighting(2, 2, verified: false));
        Reject(9, true, first, Sighting(3, 2));
        Reject(9, true, first, Sighting(2, 3));
        Reject(9, true, first, Sighting(2, 2, fans: 2));
        Reject(9, false, first);
        Reject(9, false, first, Sighting(2, 2, channel: 12));
        Reject(9, false, first, second, Sighting(3, 1, 9, paired: Neighbor));
        Reject(9, false, first, second, Sighting(3, 1, 9, paired: Neighbor, observer: Neighbor));
        Assert.Equal(original, File.ReadAllBytes(path));

        Assert.True(store.SaveRadio(Controller, 9, false, new[] { first, second,
            Sighting(3, 3, 9, paired: "000000000000"), Sighting(4, 4, 9, paired: Neighbor, online: false) }, log));
        Assert.Equal(9, store.ReadInventory()!.Channel);
    }

    [Fact]
    public void DiscoveryAndAdoptionRejectConflictingIdentityAndKeepOfflineOrUnsupportedGroupsOut() {
        var store = new LightingEditorStore(_directory);
        var log = new FakeLogger();
        var first = Sighting();
        Assert.Throws<FormatException>(() => store.SaveDiscoveredInventory(new[] { first, Sighting(2, 2, paired: Neighbor, observer: Neighbor) }, log));
        Assert.Throws<FormatException>(() => store.SaveDiscoveredInventory(new[] { first, Sighting(2, 2, channel: 11) }, log));
        Assert.Throws<FormatException>(() => store.SaveDiscoveredInventory(new[] { first, Sighting(2, 1) }, log));
        store.SaveDiscoveredInventory(new[] { first, Sighting(3, 3, paired: Neighbor), Sighting(4, 4, online: false), Sighting(5, 5, type: 1) }, log);
        var path = Path.Combine(_directory, NativeWirelessConfiguration.InventoryName);
        var inventory = store.ReadInventory()!;
        Assert.Single(inventory.Groups);
        var native = NativeWirelessConfiguration.Open(_directory, log);
        Assert.Same(native, native.ForMaster(Neighbor));
        Assert.Empty(native.InventoryRoutes(Neighbor));
        Assert.Single(native.InventoryRoutes(Controller));
        var original = File.ReadAllBytes(path);
        store.AdoptGroups(Controller, new[] { first, Sighting(2, 2, online: false), Sighting(3, 3, verified: false), Sighting(4, 4, type: 1),
            Sighting(5, 5, paired: Neighbor, observer: Neighbor), Sighting(6, 6, paired: Neighbor) }, log);
        Assert.Throws<FormatException>(() => store.AdoptGroups(Neighbor, new[] { Sighting(2, 2, paired: Neighbor, observer: Neighbor) }, log));
        Assert.Throws<FormatException>(() => store.AdoptGroups(Controller, new[] { Sighting(2, 2, channel: 11) }, log));
        Assert.Throws<FormatException>(() => store.AdoptGroups(Controller, new[] { Sighting(2, 1) }, log));
        Assert.Equal(original, File.ReadAllBytes(path));
        inventory.Groups[0].TargetReceiver = 3;
        File.WriteAllBytes(path, LightingEditorStore.Serialize(inventory));
        Assert.Throws<FormatException>(() => store.AdoptGroups(Controller, new[] { Sighting(2, 3) }, log));
        inventory.Groups[0].TargetReceiver = 1;
        File.WriteAllBytes(path, LightingEditorStore.Serialize(inventory));
        Assert.True(store.SaveRadio(Controller, 8, true, new[] { first }, log));
        Assert.Throws<FormatException>(() => store.AdoptGroups(Controller, new[] { first, Sighting(2, 2) }, log));
    }

    [Fact]
    public void IdentificationNeedsARestorableSceneAndWillNotClobberAnActivePreview() {
        var store = new LightingEditorStore(_directory);
        var log = new FakeLogger();
        var first = Sighting();
        Assert.False(store.CanIdentify(first));
        store.SaveDiscoveredInventory(new[] { first }, log);
        Assert.False(store.CanIdentify(null));
        Assert.False(store.CanIdentify(Sighting(online: false)));
        Assert.False(store.CanIdentify(Sighting(paired: Neighbor)));
        Assert.False(store.CanIdentify(Sighting(verified: false)));
        Assert.False(store.CanIdentify(Sighting(type: 1)));
        Assert.False(store.CanIdentify(Sighting(paired: Neighbor, observer: Neighbor)));
        Assert.False(store.CanIdentify(Sighting(address: 2)));
        Assert.False(store.CanIdentify(Sighting(fans: 2)));
        Assert.False(store.Identify(first, DateTimeOffset.UtcNow));
        var profiles = store.ReadProfiles()!;
        var scene = profiles.Entries[profiles.Active];
        scene.Groups[first.Address].Effect = "solid";
        scene.Groups[first.Address].Color = "#00D1B2";
        File.Delete(Path.Combine(_directory, NativeWirelessConfiguration.ProfilesName));
        Assert.False(store.CanIdentify(first));
        store.SaveProfiles(new LightingEditorStore.Profiles { Active = "missing" });
        Assert.False(store.CanIdentify(first));
        scene.Synchronized = true;
        store.SaveProfile("Sync", scene);
        Assert.False(store.CanIdentify(first));
        scene.Leader = Sighting(2, 2).Address;
        store.SaveProfile("Sync", scene);
        Assert.False(store.CanIdentify(first));
        scene.Synchronized = false;
        store.SaveProfile("Individual", scene);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        store.Preview(scene, now.AddMinutes(-16));
        Assert.True(store.Identify(first, now));
        string preview = File.ReadAllText(Path.Combine(_directory, NativeWirelessConfiguration.PreviewName));
        Assert.Contains("#FF4D94", preview, StringComparison.Ordinal);
        Assert.False(store.Identify(first, now));
        Assert.Equal(preview, File.ReadAllText(Path.Combine(_directory, NativeWirelessConfiguration.PreviewName)));
    }
}
#endif
