#if ENABLE_LIGHTING && WINDOWS
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public sealed partial class LightingEditorWindowTests {
    private static WirelessDeviceOverview OnlineTlGroup(byte slot) {
        const string master = "102030405060";
        var record = new WirelessDeviceRecord(new byte[] { 1, 2, 3, 4, 5, slot }, Convert.FromHexString(master), 8, slot,
            0, 0, 1, new byte[4], new byte[] { 27, 0, 0, 0 }, new int[4], new byte[] { 40, 0, 0, 0 }, 0, false, 0, false);
        var device = new WirelessDevice(record) { EverHeard = true };
        device.TakeAsBound();
        return new WirelessDeviceOverview(device, master, verifiedRoute: true);
    }

    private static void CheckIndependentLcdAfterRgbReadFailure(Application app) {
        foreach (string file in new[] { "rgb-inventory.json", "rgb-profiles.json", "wireless-device-labels.json" }) {
            using var directory = new TemporaryDirectory();
            var log = new FakeLogger();
            string path = Path.Combine(directory.Path, file);
            File.WriteAllText(path, "{");
            var group = OnlineTlGroup(1);
            LightingEditorWindow.Open(null, directory.Path, new LConnectLocations(directory.Path),
                Array.Empty<FanControlLcdSensor.TemperatureChoice>(), () => { }, log, () => new[] { group }, confirmDiscard: () => false);
            var window = Assert.Single(app.Windows.Cast<Window>());
            Assert.False(Find<Border>(window, "RgbPage").IsEnabled);
            Assert.Contains(log.Messages, item => item.Contains("Lighting editor:", StringComparison.Ordinal));
            var tabs = Find<TabControl>(window, "EditorTabs");
            tabs.SelectedIndex = 2;
            Assert.Contains(group.Address, Find<TextBlock>(window, "WirelessDeviceDetails").Text, StringComparison.Ordinal);
            Assert.False(Find<Button>(window, "SetupDiscovered").IsEnabled);
            tabs.SelectedIndex = 1;
            Find<ComboBox>(window, "Sensor").Text = "test-temperature";
            Find<TextBox>(window, "LcdLabel").Text = "Bench";
            Click(window, "SaveLcd");
            Assert.Equal("Bench", new LightingEditorStore(directory.Path).ReadLcd()!.Appearance.Label);
            Assert.Equal("{", File.ReadAllText(path));
            window.Close();
            Assert.Empty(app.Windows.Cast<Window>());
        }
    }

    private static void CheckRgbDraftDuringAdoption(Application app) {
        using var directory = new TemporaryDirectory();
        var store = new LightingEditorStore(directory.Path);
        var log = new FakeLogger();
        var sightings = new List<WirelessDeviceOverview> { OnlineTlGroup(1), OnlineTlGroup(2) };
        store.SaveDiscoveredInventory(sightings, log);
        LightingEditorWindow.Open(null, directory.Path, new LConnectLocations(directory.Path),
            Array.Empty<FanControlLcdSensor.TemperatureChoice>(), () => { }, log, () => sightings, confirmDiscard: () => true);
        var window = Assert.Single(app.Windows.Cast<Window>());
        var groups = Find<ComboBox>(window, "Group");
        groups.SelectedIndex = 1;
        Find<ComboBox>(window, "Profile").Text = "Pending";
        Find<TextBox>(window, "RgbHex").Text = "#234567";
        sightings.Add(OnlineTlGroup(3));
        Find<TabControl>(window, "EditorTabs").SelectedIndex = 2;
        Click(window, "SetupDiscovered");
        Assert.Equal(3, groups.Items.Count);
        Assert.Equal(1, groups.SelectedIndex);
        Assert.Equal("Pending", Find<ComboBox>(window, "Profile").Text);
        Assert.Equal("#234567", Find<TextBox>(window, "RgbHex").Text);
        Assert.False(store.ReadProfiles()!.Entries.ContainsKey("Pending"));
        groups.SelectedIndex = 2;
        Assert.Equal("Keep device lighting", Find<ComboBox>(window, "Effect").SelectedItem);
        Click(window, "SaveRgb");
        Assert.Equal("#234567", store.ReadProfiles()!.Entries["Pending"].Groups[sightings[1].Address].Color);
        window.Close();
    }
}
#endif
