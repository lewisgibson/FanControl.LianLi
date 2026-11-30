#if ENABLE_LIGHTING && WINDOWS
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public sealed partial class LightingEditorWindowTests {
    private static void CheckDesktopDialogs(Application application) {
        using var directory = new TemporaryDirectory();
        var store = new LightingEditorStore(directory.Path);
        var log = new FakeLogger();
        var locations = new LConnectLocations(directory.Path);
        string originalPicture = Path.Combine(directory.Path, "example.jpg");
        File.WriteAllBytes(originalPicture, WindowsLcdGaugeRenderer.RenderAppearance(53, null, null, WirelessLcdAppearance.Default, DateTime.Now));
        string profile = Path.Combine(directory.Path, "look.lianli-lighting");
        bool accept = false;
        int calls = 0;
        object? Modal(object dialog, object? owner) {
            calls++;
            if (dialog.GetType().Name == "ColorDialog") {
                var color = dialog.GetType().GetProperty("Color")!;
                color.SetValue(dialog, color.PropertyType.GetProperty("Coral")!.GetValue(null));
                return accept ? "OK" : null;
            }
            Assert.IsType<Window>(owner);
            WpfLightingView.Set(dialog, "FileName", ((string)WpfLightingView.Get(dialog, "Filter")!).Contains("JPEG", StringComparison.Ordinal) ? originalPicture : profile);
            return accept;
        }
        var choices = new[] { new FanControlLcdSensor.TemperatureChoice("cpu", "CPU") };
        void Open() => LightingEditorWindow.Open(null, directory.Path, locations, choices, () => { }, log, showDialog: Modal, confirmDiscard: () => true);
        Open();
        var window = Assert.Single(application.Windows.Cast<Window>());
        Open();
        Click(window, "LoadProfile");
        Assert.Contains("Choose", Find<TextBlock>(window, "Status").Text, StringComparison.Ordinal);
        Click(window, "ImportCombined");
        Assert.Equal(1, calls);
        Click(window, "DrawRgbFrame");
        Click(window, "PasteGroup");
        Click(window, "ClearPixel");
        Find<ComboBox>(window, "Pixel").ItemsSource = new[] { "removed group" };
        Find<ComboBox>(window, "Pixel").SelectedIndex = 0;
        Find<TextBox>(window, "RgbHex").Text = "#FFFFFF";
        Click(window, "PickColor");
        Assert.Equal(2, calls);
        Assert.Null(store.ReadProfiles());
        var tabs = Find<TabControl>(window, "EditorTabs");
        tabs.SelectedIndex = 1;
        var design = Find<ComboBox>(window, "Design");
        design.SelectedIndex = (int)WirelessLcdDesign.Clock;
        Click(window, "PreviewLcd");
        Click(window, "ExportCombined");
        Assert.False(File.Exists(profile));
        Click(window, "SaveLcd");
        Assert.Equal("clock", store.ReadLcd()!.SensorId);
        design.SelectedIndex = (int)WirelessLcdDesign.Picture;
        Click(window, "PickLcdPicture");
        Assert.Equal(4, calls);
        accept = true;
        Click(window, "PickLcdPicture");
        Click(window, "SaveLcd");
        var saved = Assert.IsType<WirelessLcdSettings>(store.ReadLcd());
        Assert.Equal(WirelessLcdDesign.Picture, saved.Appearance.Design);
        Assert.NotNull(saved.PictureId);
        tabs.SelectedIndex = 0;
        Find<TextBox>(window, "LcdHex").Text = "#123456";
        Click(window, "ExportCombined");
        Assert.True(File.Exists(profile), string.Join(Environment.NewLine, log.Messages));
        Click(window, "ImportCombined");
        tabs.SelectedIndex = 1;
        Assert.Equal((int)WirelessLcdDesign.Picture, design.SelectedIndex);
        design.SelectedIndex = (int)WirelessLcdDesign.Pair;
        Find<TextBox>(window, "LcdSecondLabel").Text = "Secondary";
        Click(window, "PreviewLcd");
        Click(window, "ExportCombined");
        Find<TextBox>(window, "LcdSecondLabel").Text = "Changed";
        Click(window, "ImportCombined");
        Assert.Equal("Secondary", Find<TextBox>(window, "LcdSecondLabel").Text);
        Find<TextBox>(window, "LcdBrightness").Text = "101";
        WaitForPreview();
        Find<TextBox>(window, "LcdBrightness").Text = "abc";
        WaitForPreview();
        Find<TextBox>(window, "LcdBrightness").Text = "50";
        Find<TextBox>(window, "LcdLabel").Text = "";
        WaitForPreview();
        Find<TextBox>(window, "LcdLabel").Text = "CPU";
        WaitForPreview();
        window.Close();

        // Reopen the persisted image from the plugin cache after the selected source has disappeared.
        File.Delete(originalPicture);
        Open();
        window = Assert.Single(application.Windows.Cast<Window>());
        Click(window, "SaveLcd");
        Click(window, "PreviewLcd");
        Assert.NotNull(Find<Image>(window, "LcdImage").Source);
        window.Close();

        Directory.CreateDirectory(locations.WirelessDirectory);
        File.WriteAllText(Path.Combine(locations.WirelessDirectory, LConnectWirelessConfiguration.LockedDevicesFileName), """
            [{"MasterMacStr":"AA:BB:CC:DD:EE:FF","mac_addr":"AQIDBAUG","master_mac_addr":"qrvM3e7/","channel":6,"_rx_type":1,"dev_type":0,"fan_num":1,
              "effect_index":"AQIDBA==","fans_type":"GwAAAA==","fans_pwm":"KAAAAA==","target_fans_pwm":"KAAAAA==","_target_rx_type":1}]
            """);
        File.WriteAllText(Path.Combine(locations.WirelessDirectory, "010203040506.effect"), """{"data":"AQID","effect_index":"AQIDBA==","total_frame":1,"led_num":26,"interval":30}""");
        string folder = Directory.CreateDirectory(Path.Combine(locations.DeviceDirectory, "hub")).FullName;
        using (var file = File.Create(Path.Combine(folder, "p.0")))
        using (var compressed = new GZipStream(file, CompressionMode.Compress))
        using (var writer = new StreamWriter(compressed)) {
            writer.Write("""{"DeviceID":"mi_01#a&abcde77&0#{","Type":"LightingPort2","Data":{"Port":2,"Mode":46}}""");
        }
        Open();
        window = Assert.Single(application.Windows.Cast<Window>());
        Click(window, "ImportWired");
        Assert.Single(store.ReadWiredLooks()!);
        // A duplicate queued click after the first import cannot replace the local snapshot.
        Click(window, "ImportWired");
        Assert.Contains("already been imported", Find<TextBlock>(window, "Status").Text, StringComparison.Ordinal);
        Assert.Single(store.ReadWiredLooks()!);
        Click(window, "ImportRgb");
        Assert.Single(store.ReadInventory()!.Groups);
        Find<CheckBox>(window, "Synchronize").IsChecked = true;
        Click(window, "CopyGroup");
        Click(window, "Preview");
        Assert.False(File.Exists(Path.Combine(directory.Path, NativeWirelessConfiguration.PreviewName)));
        var effects = Find<ComboBox>(window, "Effect");
        effects.SelectedItem = "Keep device lighting";
        Click(window, "CopyGroup");
        Click(window, "SaveRgb");
        var hex = Find<TextBox>(window, "RgbHex");
        hex.Text = "#ZZZZZZ";
        hex.Text = "ABCDEF";
        Assert.Equal("Solid", effects.SelectedItem);
        Click(window, "PickColor");
        Assert.Equal("#FF7F50", hex.Text);
        accept = false;
        Click(window, "PickColor");
        accept = true;
        effects.SelectedItem = "Meteor";
        Find<Slider>(window, "FramePosition").Value = 4;
        Assert.NotNull(Find<Image>(window, "RgbImage").Source);
        Click(window, "ExportCombined");
        Click(window, "ImportCombined");
        Assert.True(Find<CheckBox>(window, "Synchronize").IsChecked);
        store.SaveProfile("Empty", new LightingEditorStore.Scene());
        Find<ComboBox>(window, "Profile").Text = "Unknown";
        Click(window, "LoadProfile");
        Find<ComboBox>(window, "Profile").Text = "Empty";
        Click(window, "LoadProfile");
        Assert.Equal("Imported look", effects.SelectedItem);
        window.Close();
        Open();
        window = Assert.Single(application.Windows.Cast<Window>());
        Assert.False(Find<Button>(window, "ImportWired").IsEnabled);
        window.Close();
        store.SaveProfiles(new LightingEditorStore.Profiles { Active = "missing" });
        Open();
        window = Assert.Single(application.Windows.Cast<Window>());
        Assert.Equal("Imported look", Find<ComboBox>(window, "Effect").SelectedItem);
        window.Close();
    }

    private static void WaitForPreview() {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void CheckWirelessDevices(Application application) {
        using var directory = new TemporaryDirectory();
        const string master = "102030405060";
        var record = new WirelessDeviceRecord(new byte[] { 1, 2, 3, 4, 5, 6 }, new byte[] { 16, 32, 48, 64, 80, 96 },
            8, 1, 0, 0, 1, new byte[4], new byte[] { 27, 0, 0, 0 }, new int[4], new byte[4], 0, false, 0, false);
        var device = new WirelessDevice(record) { EverHeard = true };
        device.TakeAsBound();
        var sightings = new List<WirelessDeviceOverview> { new WirelessDeviceOverview(device, master, verifiedRoute: true) };
        var store = new LightingEditorStore(directory.Path);
        var log = new FakeLogger();
        int refreshed = 0;
        LightingEditorWindow.Open(null, directory.Path, new LConnectLocations(directory.Path), Array.Empty<FanControlLcdSensor.TemperatureChoice>(),
            () => refreshed++, log, () => sightings, confirmDiscard: () => true);
        var window = Assert.Single(application.Windows.Cast<Window>());
        Find<TabControl>(window, "EditorTabs").SelectedIndex = 2;
        // The saved inventory can disappear between rendering the controls and using them.
        Find<TextBox>(window, "RadioChannel").Text = "8";
        Find<CheckBox>(window, "RadioLock").IsChecked = true;
        Click(window, "SaveRadio");
        Assert.False(Find<CheckBox>(window, "RadioLock").IsChecked);
        Click(window, "SetupDiscovered");
        Assert.Equal(1, refreshed);
        Assert.NotNull(store.ReadInventory());
        var scene = store.ReadProfiles()!.Entries["Detected TL Wireless"];
        scene.Groups[record.MacText].Effect = "solid";
        scene.Groups[record.MacText].Color = "#00D1B2";
        store.SaveProfile("Desk", scene);
        Click(window, "RefreshDevices");
        Assert.Equal(Visibility.Visible, Find<Button>(window, "IdentifyWireless").Visibility);
        Click(window, "IdentifyWireless");
        Assert.Contains("five seconds", Find<TextBlock>(window, "Status").Text, StringComparison.Ordinal);
        Click(window, "IdentifyWireless");
        Assert.Contains("active preview", Find<TextBlock>(window, "Status").Text, StringComparison.Ordinal);
        Click(window, "SaveRadio");
        Assert.Equal(1, refreshed);
        Find<TextBox>(window, "RadioChannel").Text = "0";
        Find<CheckBox>(window, "RadioLock").IsChecked = true;
        Click(window, "SaveRadio");
        Assert.False(Find<CheckBox>(window, "RadioLock").IsChecked);
        Find<TextBox>(window, "RadioChannel").Text = "8";
        Find<CheckBox>(window, "RadioLock").IsChecked = true;
        Click(window, "SaveRadio");
        Click(window, "RefreshDevices");
        Assert.False(Find<Button>(window, "SetupDiscovered").IsEnabled);
        Find<CheckBox>(window, "RadioLock").IsChecked = false;
        Click(window, "SaveRadio");
        Find<TextBox>(window, "RadioChannel").Text = "9";
        Click(window, "SaveRadio");
        Assert.Equal(9, store.ReadInventory()!.Channel);
        Assert.Equal(4, refreshed);
        var selection = Find<ComboBox>(window, "WirelessDevice");
        foreach (var result in Enum.GetValues<WirelessBinding.Result>()) {
            sightings[0] = new WirelessDeviceOverview(device, master, (_, _) => false, result, verifiedRoute: true);
            Click(window, "RefreshDevices");
            Assert.Contains("\n", Find<TextBlock>(window, "WirelessDeviceDetails").Text, StringComparison.Ordinal);
        }
        Find<TextBox>(window, "WirelessConfirmAddress").Text = record.MacText;
        Click(window, "ChangePairing");
        Assert.Contains("busy", Find<TextBlock>(window, "Status").Text, StringComparison.Ordinal);
        sightings.Add(new WirelessDeviceOverview(device, "862001020304"));
        sightings.Add(new WirelessDeviceOverview(device, null));
        var other = new WirelessDevice(new WirelessDeviceRecord(new byte[] { 6, 5, 4, 3, 2, 1 }, new byte[] { 0x86, 0x20, 1, 2, 3, 4 },
            8, 2, 0, 0, 1, new byte[4], new byte[] { 27, 0, 0, 0 }, new int[4], new byte[4], 0, false, 0, false)) { EverHeard = true };
        other.TakeAsBound();
        sightings.Add(new WirelessDeviceOverview(other, "862001020304", verifiedRoute: true));
        Click(window, "RefreshDevices");
        Assert.Contains(master, selection.Items[0]!.ToString(), StringComparison.Ordinal);
        selection.SelectedIndex = 1;
        Assert.Contains("Other controller", Find<TextBlock>(window, "WirelessDeviceDetails").Text, StringComparison.Ordinal);
        selection.SelectedIndex = 2;
        Click(window, "ChangePairing");
        Click(window, "SaveRadio");
        Click(window, "SetupDiscovered");
        Find<TextBox>(window, "WirelessGroup").Text = "Desk";
        Click(window, "SaveDeviceLabel");
        Assert.Equal("Desk", store.ReadDeviceLabels()[record.MacText].Group);
        sightings.Clear();
        Click(window, "RefreshDevices");
        // A queued click can arrive after refresh removed its selection.
        Click(window, "IdentifyWireless");
        Click(window, "SetupDiscovered");
        Click(window, "SaveDeviceLabel");
        Click(window, "SaveRadio");
        Click(window, "ChangePairing");
        Find<TabControl>(window, "EditorTabs").SelectedIndex = 0;
        var effects = Find<ComboBox>(window, "Effect");
        effects.SelectedIndex = -1;
        Find<TextBox>(window, "RgbHex").Text = "#010203";
        Click(window, "SaveRgb");
        Assert.Contains("Choose an RGB effect", Find<TextBlock>(window, "Status").Text, StringComparison.Ordinal);
        effects.SelectedItem = "Imported look";
        Click(window, "SaveRgb");
        Assert.Contains("no imported", Find<TextBlock>(window, "Status").Text, StringComparison.Ordinal);
        effects.SelectedItem = "Keep device lighting";
        Find<TextBox>(window, "RgbHex").Text = "#739589";
        effects.SelectedItem = "Individual LEDs";
        Find<ComboBox>(window, "Pixel").SelectedIndex = 1;
        Find<TextBox>(window, "PixelHex").Text = "#810020";
        Click(window, "SetPixel");
        Find<ComboBox>(window, "Pixel").SelectedIndex = 4;
        Click(window, "DrawRgbFrame");
        Find<ComboBox>(window, "Pixel").SelectedIndex = -1;
        Click(window, "SetPixel");
        Click(window, "PasteGroup");
        var noGroup = new LightingEditorStore.Scene();
        store.SaveProfile("Blank", noGroup);
        Find<ComboBox>(window, "Profile").Text = "Blank";
        Click(window, "LoadProfile");
        Assert.Equal("Keep device lighting", effects.SelectedItem);
        var legacy = new LightingEditorStore.Scene();
        legacy.Groups[record.MacText] = new LightingEditorStore.Lamp { Effect = "keep" };
        store.SaveProfile("Legacy", legacy);
        Find<ComboBox>(window, "Profile").Text = "Legacy";
        Click(window, "LoadProfile");
        Assert.Equal("#FFFFFF", Find<TextBox>(window, "RgbHex").Text);
        Click(window, "SaveSwatch");
        Find<ComboBox>(window, "Palette").SelectedIndex = -1;
        Find<ComboBox>(window, "Group").SelectedIndex = -1;
        Click(window, "DrawRgbFrame");
        window.Close();
    }

    private static void CheckPanelChanges(Application application) {
        using var directory = new TemporaryDirectory();
        string a = WirelessLcdPanelId.FromPath("temporary panel one");
        string b = WirelessLcdPanelId.FromPath("temporary panel two");
        var panels = new List<string> { a };
        var store = new LightingEditorStore(directory.Path);
        store.SaveLcd(new WirelessLcdSettings("stale-id", null, WirelessLcdAppearance.Default, backlight: 61));
        bool allowDiscard = false;
        LightingEditorWindow.Open(null, directory.Path, new LConnectLocations(directory.Path), Array.Empty<FanControlLcdSensor.TemperatureChoice>(),
            () => { }, new FakeLogger(), lcdPanels: () => panels, confirmDiscard: () => allowDiscard);
        var window = Assert.Single(application.Windows.Cast<Window>());
        var tabs = Find<TabControl>(window, "EditorTabs");
        var list = Find<ComboBox>(window, "LcdPanel");
        tabs.SelectedIndex = 1;
        Assert.Equal("61", Find<TextBox>(window, "LcdBacklight").Text);
        Click(window, "ResetLcdPanel");
        Find<TextBox>(window, "LcdLabel").Text = "Pending";
        list.SelectedIndex = 1;
        Assert.Equal(0, list.SelectedIndex);
        Assert.Equal("Pending", Find<TextBox>(window, "LcdLabel").Text);
        allowDiscard = true;
        list.SelectedIndex = 1;
        Assert.Equal(1, list.SelectedIndex);
        Assert.NotEqual("Pending", Find<TextBox>(window, "LcdLabel").Text);
        Assert.Equal("", Find<TextBlock>(window, "LcdFirmware").Text);
        var design = Find<ComboBox>(window, "Design");
        design.SelectedIndex = (int)WirelessLcdDesign.Pair;
        var second = Find<ComboBox>(window, "SecondSensor");
        second.Text = "";
        Click(window, "PreviewLcd");
        Click(window, "SaveLcd");
        Assert.Null(store.ReadLcd(a));
        second.Text = "second-id";
        Click(window, "PreviewLcd");
        panels.Add(b);
        tabs.SelectedIndex = 0;
        tabs.SelectedIndex = 1;
        Assert.Contains(a[..8], list.Text, StringComparison.Ordinal);
        panels.Remove(a);
        allowDiscard = false;
        tabs.SelectedIndex = 0;
        tabs.SelectedIndex = 1;
        Assert.Contains(a[..8], list.Text, StringComparison.Ordinal);
        Assert.Equal("second-id", second.Text);
        allowDiscard = true;
        tabs.SelectedIndex = 0;
        tabs.SelectedIndex = 1;
        Assert.Equal(0, list.SelectedIndex);
        window.Close();
    }

    private static void CheckSyncAcrossEdits(Application application) {
        using var directory = new TemporaryDirectory();
        const string first = "010203040506";
        const string second = "020304050607";
        File.WriteAllText(Path.Combine(directory.Path, NativeWirelessConfiguration.InventoryName), """
            {"version":1,"master":"102030405060","channel":6,"locked":false,"groups":[
              {"id":"010203040506","fans":1,"receiver":1,"targetReceiver":1,"fanTypes":"GwAAAA==","pwm":"KAAAAA==","targetPwm":"KAAAAA=="},
              {"id":"020304050607","fans":1,"receiver":2,"targetReceiver":2,"fanTypes":"GwAAAA==","pwm":"KAAAAA==","targetPwm":"KAAAAA=="}]}
            """);
        var scene = new LightingEditorStore.Scene { Synchronized = true, Leader = second };
        scene.Groups[first] = new LightingEditorStore.Lamp { Effect = "solid", Color = "#AABBCC" };
        scene.Groups[second] = new LightingEditorStore.Lamp { Effect = "breathe", Color = "#654321" };
        var log = new FakeLogger();
        var store = new LightingEditorStore(directory.Path);
        store.SaveProfile("Desk", scene);
        void Open() => LightingEditorWindow.Open(null, directory.Path, new LConnectLocations(directory.Path), Array.Empty<FanControlLcdSensor.TemperatureChoice>(), () => { }, log, confirmDiscard: () => true);
        Open();
        var window = Assert.Single(application.Windows.Cast<Window>());
        var source = Find<ComboBox>(window, "SyncSource");
        var group = Find<ComboBox>(window, "Group");
        Assert.Equal(0, group.SelectedIndex);
        Assert.Equal(1, source.SelectedIndex);
        Find<CheckBox>(window, "Synchronize").IsChecked = false;
        Click(window, "LoadProfile");
        Assert.Equal(1, source.SelectedIndex);
        group.SelectedIndex = 1;
        group.SelectedIndex = 0;
        Click(window, "SaveRgb");
        Assert.Equal(second, store.ReadProfiles()!.Entries["Desk"].Leader);
        var reopened = NativeWirelessConfiguration.Open(directory.Path, log);
        reopened.Refresh(DateTime.UtcNow);
        Assert.Equal(24, reopened.FindEffect(first)!.TotalFrame);
        byte[] saved = reopened.FindEffect(second)!.Data;
        source.SelectedIndex = 0;
        Click(window, "Preview");
        reopened.Refresh(DateTime.UtcNow);
        Assert.True(reopened.IsPreview);
        Assert.Equal(1, reopened.FindEffect(second)!.TotalFrame);
        Click(window, "CancelPreview");
        reopened.Refresh(DateTime.UtcNow);
        Assert.Equal(saved, reopened.FindEffect(second)!.Data);
        source.SelectedIndex = -1;
        Click(window, "SaveRgb");
        Assert.Contains("synchronization", Find<TextBlock>(window, "Status").Text, StringComparison.Ordinal);
        source.SelectedIndex = 0;
        Click(window, "SaveRgb");
        window.Close();
        Open();
        window = Assert.Single(application.Windows.Cast<Window>());
        Assert.Equal(0, Find<ComboBox>(window, "SyncSource").SelectedIndex);
        Assert.Equal(first, store.ReadProfiles()!.Entries["Desk"].Leader);
        Find<CheckBox>(window, "Synchronize").IsChecked = false;
        Click(window, "SaveRgb");
        window.Close();
        reopened = NativeWirelessConfiguration.Open(directory.Path, log);
        reopened.Refresh(DateTime.UtcNow);
        Assert.Equal(1, reopened.FindEffect(first)!.TotalFrame);
        Assert.Equal(24, reopened.FindEffect(second)!.TotalFrame);

        File.Delete(Path.Combine(directory.Path, NativeWirelessConfiguration.InventoryName));
        store.SaveProfile("Orphaned source", new LightingEditorStore.Scene { Synchronized = true, Leader = second });
        Open();
        window = Assert.Single(application.Windows.Cast<Window>());
        Click(window, "ExportCombined");
        Assert.Contains("synchronization", Find<TextBlock>(window, "Status").Text, StringComparison.Ordinal);
        window.Close();
    }

    private static void CheckWpfContracts() {
        var owner = new Window();
        owner.Resources["MaterialDesign.Brush.Background"] = Brushes.Black;
        owner.Resources["MaterialDesign.Brush.Foreground"] = Brushes.White;
        owner.Resources["MaterialDesign.Brush.Primary"] = Brushes.Coral;
        owner.Show();
        foreach (var background in new object[] { Brushes.Black, Brushes.White, new LinearGradientBrush(), new { Color = "?" } }) {
            owner.Resources["MaterialDesign.Brush.Background"] = background;
            var view = new WpfLightingView(owner);
            view.Show();
            var child = Assert.Single(owner.OwnedWindows.Cast<Window>());
            Assert.Same(Brushes.Coral, child.Resources["EditorAccent"]);
            Assert.Throws<InvalidOperationException>(() => view.Element("DeletedControl"));
            Assert.Equal("", view.Text("Preview"));
            Assert.Equal(-1, view.Index("Preview"));
            child.Close();
        }
        var shim = new DialogShim();
        Assert.Equal("OK", WpfLightingView.ShowModal(shim, null));
        Assert.Equal(true, WpfLightingView.ShowModal(shim, owner));
        Assert.Throws<MissingMethodException>(() => WpfLightingView.Method(typeof(DialogShim), "Missing"));
        Assert.Throws<MissingMemberException>(() => WpfLightingView.Require<int>("invalid", "Value"));
        Assert.Throws<MissingMemberException>(() => WpfLightingView.Set(shim, "Missing", null));
        Assert.Throws<MissingMemberException>(() => WpfLightingView.Listen(shim, "Missing", (_, _) => { }));
        Assert.False(WpfLightingView.SystemDark(null, typeof(DialogShim).Assembly));
        Assert.False(WpfLightingView.SystemDark(typeof(DialogShim), typeof(DialogShim).Assembly));
        Assert.True(WpfLightingView.SystemDark(typeof(DarkRegistry), typeof(DialogShim).Assembly));
        const string forms = "System.Windows.Forms.ColorDialog, System.Windows.Forms";
        Assert.Equal(typeof(DialogShim), WpfLightingView.FindDesktopType(forms, Array.Empty<Assembly>(),
            name => name.Contains("Version=4.0.0.0", StringComparison.Ordinal) ? typeof(DialogShim) : null));
        Assert.Equal(typeof(DialogShim), WpfLightingView.FindDesktopType(forms, Array.Empty<Assembly>(), _ => typeof(DialogShim)));
        owner.Close();
    }

    private sealed class DialogShim {
        public static string ShowDialog() => "OK";
        public static bool ShowDialog(Window owner) => owner != null;
    }

    private sealed class DarkRegistry {
        public static int GetValue(string key, string name, object fallback) => 0;
    }
}
#endif
