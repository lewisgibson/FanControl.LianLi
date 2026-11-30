#if ENABLE_LIGHTING && WINDOWS
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Tests.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

[Collection("WPF desktop")]
public sealed partial class LightingEditorWindowTests {
    [WindowsFact]
    public void TheEmbeddedEditorEditsProfilesAndLcdSettingsOnTheDesktopDispatcher() {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() => {
            try {
                UseEditor();
            } catch (Exception ex) {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "The editor did not complete its desktop actions.");
        failure?.Throw();
    }

    private static void UseEditor() {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, NativeWirelessConfiguration.InventoryName),
            """{"groups":[{"id":"first","fans":2,"name":"Front"},{"id":"second","fans":1}]}""");
        var store = new LightingEditorStore(directory.Path);
        var log = new FakeLogger();
        int refreshed = 0;
        var choices = new[] { new FanControlLcdSensor.TemperatureChoice("cpu", "CPU temperature"),
            new FanControlLcdSensor.TemperatureChoice("rpm", "Rear fan", WirelessLcdMetric.RPM),
            new FanControlLcdSensor.TemperatureChoice("shared", "Shared · Temperature", WirelessLcdMetric.Temperature),
            new FanControlLcdSensor.TemperatureChoice("shared", "Shared · RPM", WirelessLcdMetric.RPM) };
        string panelId = WirelessLcdPanelId.FromPath("mock LCD interface");
        var device = new WirelessDevice(new WirelessDeviceRecord(new byte[] { 1, 2, 3, 4, 5, 6 }, new byte[6],
            8, 0, 0, 0, 1, new byte[4], new byte[4], new int[4], new byte[4], 0, false, 0, false));
        int pairRequests = 0;
        var devices = new[] { new WirelessDeviceOverview(device, "102030405060", (_, pair) => {
            Assert.True(pair);
            pairRequests++;
            return true;
        }, transmitterFirmware: 0x1234, receiverFirmware: 0x0456, verifiedRoute: true) };
        void Open() => LightingEditorWindow.Open(null, directory.Path, new LConnectLocations(directory.Path), choices, () => refreshed++, log, () => devices, lcdPanels: () => new[] { panelId }, lcdFirmware: _ => "1.02", confirmDiscard: () => true);

        try {
            Open();
            Open();
            Window window = Assert.Single(application.Windows.Cast<Window>());
            ComboBox group = Find<ComboBox>(window, "Group");
            Assert.Equal(2, group.Items.Count);
            Assert.Equal("Front", group.Items[0]);
            Assert.False(Find<ComboBox>(window, "Palette").IsEnabled);
            Click(window, "RemoveSwatch");

            TextBox hex = Find<TextBox>(window, "RgbHex");
            hex.Text = "bad";
            group.SelectedIndex = 1;
            Assert.Equal(0, group.SelectedIndex);
            Assert.NotEmpty(log.Messages);

            hex.Text = "#073B4C";
            Click(window, "SaveSwatch");
            var palette = Find<ComboBox>(window, "Palette");
            Assert.Equal("#073B4C", palette.SelectedItem.ToString());
            window.UpdateLayout();
            var paletteItem = Assert.IsType<ContentPresenter>(palette.Template.FindName("Selection", palette));
            paletteItem.ApplyTemplate();
            var swatch = Assert.IsType<Border>(palette.ItemTemplate.FindName("PaletteColorChip", paletteItem));
            Assert.Equal(Color.FromRgb(0x07, 0x3B, 0x4C), Assert.IsType<SolidColorBrush>(swatch.Background).Color);
            Find<ComboBox>(window, "Profile").Text = "Desk";
            Click(window, "SaveRgb");
            Assert.Equal("#073B4C", store.ReadProfiles()!.Entries["Desk"].Groups["first"].Color);
            Assert.True(Find<Button>(window, "RemoveSwatch").IsEnabled);
            Click(window, "RemoveSwatch");
            Assert.Empty(store.ReadProfiles()!.Palette!);
            Assert.Equal("#073B4C", store.ReadProfiles()!.Entries["Desk"].Groups["first"].Color);
            Assert.False(Find<Button>(window, "RemoveSwatch").IsEnabled);

            hex.Text = "#444444";
            Click(window, "Preview");
            Assert.True(File.Exists(Path.Combine(directory.Path, NativeWirelessConfiguration.PreviewName)));
            Click(window, "CancelPreview");
            Assert.False(File.Exists(Path.Combine(directory.Path, NativeWirelessConfiguration.PreviewName)));
            Click(window, "LoadProfile");
            Assert.Equal("#073B4C", hex.Text);

            Find<ComboBox>(window, "Effect").SelectedIndex = 6;
            Find<TextBox>(window, "RgbSecondaryHex").Text = "#FFC857";
            Click(window, "CopyGroup");
            group.SelectedIndex = 1;
            Click(window, "PasteGroup");
            Assert.Equal("#073B4C", hex.Text);
            Assert.Equal("#FFC857", Find<TextBox>(window, "RgbSecondaryHex").Text);
            Find<ComboBox>(window, "Profile").Text = "Gradient";
            Click(window, "SaveRgb");
            Assert.Equal("gradient", store.ReadProfiles()!.Entries["Gradient"].Groups["second"].Effect);

            Find<ComboBox>(window, "Effect").SelectedItem = "Individual LEDs";
            ComboBox pixel = Find<ComboBox>(window, "Pixel");
            Assert.Equal(26, pixel.Items.Count);
            pixel.SelectedIndex = 13;
            Find<TextBox>(window, "PixelHex").Text = "#774411";
            Click(window, "SetPixel");
            Click(window, "DrawRgbFrame");
            Assert.NotNull(Find<Image>(window, "RgbImage").Source);
            Click(window, "SaveRgb");
            Assert.Equal("#774411", store.ReadProfiles()!.Entries["Gradient"].Groups["second"].Pixels![13]);
            Click(window, "ClearPixel");
            Click(window, "ClearPixel");
            Click(window, "SaveRgb");
            Assert.Null(store.ReadProfiles()!.Entries["Gradient"].Groups["second"].Pixels);

            Find<TabControl>(window, "EditorTabs").SelectedIndex = 1;
            Find<ComboBox>(window, "Sensor").SelectedIndex = 0;
            Find<TextBox>(window, "LcdBrightness").Text = "70";
            Find<TextBox>(window, "LcdHex").Text = "#12ABFF";
            Click(window, "PreviewLcd");
            Assert.NotNull(Find<Image>(window, "LcdImage").Source);
            Click(window, "SaveLcd");
            Assert.Equal("cpu", store.ReadLcd()?.SensorId);
            Assert.Equal(70, store.ReadLcd()?.Appearance.Brightness);
            Assert.Equal(1, refreshed);
            Click(window, "SaveLcd");
            Assert.Equal(1, refreshed);
            var panel = Find<ComboBox>(window, "LcdPanel");
            Assert.Equal(2, panel.Items.Count);
            panel.SelectedIndex = 1;
            Assert.Equal("Firmware · 1.02", Find<TextBlock>(window, "LcdFirmware").Text);
            Find<ComboBox>(window, "Sensor").SelectedIndex = 1;
            Assert.Equal((int)WirelessLcdDesign.Numeric, Find<ComboBox>(window, "Design").SelectedIndex);
            Find<ComboBox>(window, "Design").SelectedIndex = (int)WirelessLcdDesign.Pair;
            Find<ComboBox>(window, "SecondSensor").SelectedIndex = 0;
            Find<TextBox>(window, "LcdSecondLabel").Text = "Processor";
            Find<TextBox>(window, "LcdBacklight").Text = "40";
            Click(window, "SaveLcd");
            var overrideSettings = Assert.IsType<WirelessLcdSettings>(store.ReadLcd(panelId));
            Assert.Equal("rpm", overrideSettings.SensorId);
            Assert.Equal("cpu", overrideSettings.SecondSensor);
            Assert.Equal(WirelessLcdMetric.RPM, overrideSettings.Metric);
            Assert.Equal("Processor", overrideSettings.SecondLabel);
            Assert.Equal(40, overrideSettings.Backlight);
            Assert.Equal("cpu", store.ReadLcd()!.SensorId);
            Find<ComboBox>(window, "Sensor").SelectedIndex = 3;
            Click(window, "SaveLcd");
            Assert.Equal("shared", store.ReadLcd(panelId)!.SensorId);
            panel.SelectedIndex = 0;
            panel.SelectedIndex = 1;
            Assert.Equal("Shared · RPM", Find<ComboBox>(window, "Sensor").Text);
            Find<ComboBox>(window, "Sensor").Text = "rpm";
            Click(window, "SaveLcd");
            Assert.Equal("rpm", store.ReadLcd(panelId)!.SensorId);
            Assert.Equal(WirelessLcdMetric.RPM, store.ReadLcd(panelId)!.Metric);
            Find<ComboBox>(window, "Sensor").Text = "shared";
            Click(window, "SaveLcd");
            Assert.Contains("Several types", Find<TextBlock>(window, "Status").Text, StringComparison.Ordinal);
            Click(window, "ResetLcdPanel");
            Assert.Null(store.ReadLcd(panelId));
            Assert.Equal("CPU temperature", Find<ComboBox>(window, "Sensor").Text);
            Find<TabControl>(window, "EditorTabs").SelectedIndex = 2;
            Assert.Contains("Unpaired", Find<TextBlock>(window, "WirelessDeviceDetails").Text, StringComparison.Ordinal);
            Assert.Contains("Firmware TX 1234 · RX 0456", Find<TextBlock>(window, "WirelessDeviceDetails").Text, StringComparison.Ordinal);
            Click(window, "ChangePairing");
            Assert.Equal(0, pairRequests);
            Find<TextBox>(window, "WirelessConfirmAddress").Text = "010203040506";
            Click(window, "ChangePairing");
            Assert.Equal(1, pairRequests);
            Find<TextBox>(window, "WirelessAlias").Text = "Rear exhaust";
            Find<TextBox>(window, "WirelessGroup").Text = "Case";
            Find<TextBox>(window, "WirelessOrder").Text = "5";
            Click(window, "SaveDeviceLabel");
            Assert.Equal("Rear exhaust", Find<ComboBox>(window, "WirelessDevice").SelectedItem?.ToString());
            Assert.Equal("Case", store.ReadDeviceLabels()["010203040506"].Group);
            Assert.Equal(5, store.ReadDeviceLabels()["010203040506"].Order);
            window.Close();
            Assert.Empty(application.Windows.Cast<Window>());
            CheckDesktopDialogs(application);
            CheckWirelessDevices(application);
            CheckPanelChanges(application);
            CheckSyncAcrossEdits(application);
            CheckWpfContracts();
            CheckPluginMenuComposition(application);
            CheckEverydayLightingEdits(application);
            CheckOfflineGroupControls(application);
            CheckIndependentLcdAfterRgbReadFailure(application);
            CheckRgbDraftDuringAdoption(application);

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("de-DE");
            using var newSetup = new TemporaryDirectory();
            File.WriteAllText(Path.Combine(newSetup.Path, "tl-wireless-lcd.txt"), "cpu\n#invalid");
            LightingEditorWindow.Open(null, newSetup.Path, new LConnectLocations(newSetup.Path), choices, () => refreshed++, log, confirmDiscard: () => true);
            Window german = Assert.Single(application.Windows.Cast<Window>());
            Assert.Equal("Gespeicherte Farben", Find<TextBlock>(german, "PaletteLabel").Text);
            Assert.Equal("Inoffizielles Community-Plugin", Find<TextBlock>(german, "CommunityNotice").Text);
            Assert.Contains("ungültig", Find<TextBlock>(german, "Status").Text, StringComparison.Ordinal);
            Assert.True(Find<Button>(german, "ImportRgb").IsEnabled);
            Assert.False(Find<ComboBox>(german, "Effect").IsEnabled);
            Find<TabControl>(german, "EditorTabs").SelectedIndex = 2;
            Assert.Contains("keine Funkgeräte", Find<TextBlock>(german, "WirelessDeviceDetails").Text, StringComparison.Ordinal);
            Assert.False(Find<Button>(german, "SaveDeviceLabel").IsEnabled);
        } finally {
            foreach (Window window in application.Windows.Cast<Window>().ToArray()) {
                window.Close();
            }
            application.Shutdown();
        }
    }

    private static T Find<T>(Window window, string name) => Assert.IsType<T>(window.FindName(name));

    private static void Click(Window window, string name)
        => Find<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private sealed class TemporaryDirectory : IDisposable {
        public string Path { get; } = Directory.CreateTempSubdirectory("lianli-editor-").FullName;

        public void Dispose() => Directory.Delete(Path, true);
    }
}
#endif
