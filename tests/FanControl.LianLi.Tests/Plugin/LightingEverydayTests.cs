#if ENABLE_LIGHTING && WINDOWS
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public sealed partial class LightingEditorWindowTests {
    private static void CheckEverydayLightingEdits(Application application) {
        using var directory = new TemporaryDirectory();
        var locations = new LConnectLocations(directory.Path);
        var store = new LightingEditorStore(directory.Path);
        var log = new FakeLogger();
        const string master = "102030405060";
        WirelessDeviceOverview Report(int fans, bool active = false, bool noReply = false, byte type = 27, bool online = true,
            bool verified = true, bool preview = false, bool motherboard = false, bool effect = true, string paired = master,
            string controller = master, byte receiver = 1) {
            byte[] index = { 1, 2, 3, 4 };
            var record = new WirelessDeviceRecord(new byte[] { 1, 2, 3, 4, 5, (byte)(5 + receiver) }, Convert.FromHexString(paired), 8, receiver,
                0, 0, fans, active ? index : new byte[4], new byte[] { type, type, 0, 0 }, new int[4], new byte[4], 0, false, 0, motherboard);
            var device = new WirelessDevice(record) {
                EverHeard = online,
                EffectAbandoned = noReply,
                Effect = effect ? new WirelessSavedEffect(new byte[] { 1 }, index, 1, 0, 26, 30, 0) : null,
            };
            device.TakeAsBound();
            return new WirelessDeviceOverview(device, controller, verifiedRoute: verified, profileRevision: store.ProfileRevision, preview: preview);
        }
        WirelessDeviceOverview first = Report(1);
        store.SaveDiscoveredInventory(new[] { first }, log);
        store.SaveDeviceLabel(first.Address, "Upper front", "", null);
        var profile = store.ReadProfiles()!.Entries["Detected TL Wireless"];
        profile.Groups[first.Address].Effect = "solid";
        profile.Groups[first.Address].Color = "#123456";
        store.SaveProfile("Desk", profile);
        store.SaveSwatch("#554433");
        Assert.True(store.SaveRadio(master, 8, true, new[] { first }, log));

        WirelessDeviceOverview live = Report(2);
        WirelessDeviceOverview? otherGroup = null;
        Assert.Equal(WirelessDeviceOverview.LightingState.Waiting, live.Lighting);
        bool allowClose = false;
        int prompted = 0;
        DateTime? frame = DateTime.UtcNow;
        DateTime? sample = frame.Value.AddSeconds(-5);
        bool off = false;
        int refreshes = 0;
        LightingEditorWindow.Open(null, directory.Path, locations, Array.Empty<FanControlLcdSensor.TemperatureChoice>(), () => refreshes++,
            log, () => otherGroup is null ? new[] { live } : new[] { otherGroup, live },
            lcdStatus: _ => (frame, sample, off), confirmDiscard: () => { prompted++; return allowClose; });
        var window = Assert.Single(application.Windows.Cast<Window>());
        Assert.Equal("Upper front", Assert.Single(Find<ComboBox>(window, "Group").Items));
        Assert.Equal("Upper front", Assert.Single(Find<ComboBox>(window, "SyncSource").Items));
        Assert.Contains("Detected fans: 2", Find<TextBlock>(window, "RgbTopologyMessage").Text, StringComparison.Ordinal);
        Assert.True(Find<Button>(window, "ApplyRgbTopology").IsEnabled);
        Assert.Contains("Waiting", Find<TextBlock>(window, "RgbDeviceStatus").Text, StringComparison.Ordinal);
        var tabs = Find<TabControl>(window, "EditorTabs");
        tabs.SelectedIndex = 2;
        Find<CheckBox>(window, "RadioLock").IsChecked = false;
        Click(window, "SaveRadio");
        Click(window, "SaveDeviceLabel");
        tabs.SelectedIndex = 0;
        otherGroup = Report(2, receiver: 2);
        Click(window, "ApplyRgbTopology");
        Assert.Equal(2, refreshes);
        Assert.Equal(2, Assert.Single(store.ReadInventory()!.Groups).Fans);
        Assert.Equal(Visibility.Collapsed, Find<StackPanel>(window, "RgbTopology").Visibility);
        tabs.SelectedIndex = 1;
        Assert.Contains("Last valid sensor value", Find<TextBlock>(window, "LcdDeviceStatus").Text, StringComparison.Ordinal);
        live = Report(2, active: true);
        tabs.SelectedIndex = 0;
        Assert.Contains("confirmed by receiver", Find<TextBlock>(window, "RgbDeviceStatus").Text, StringComparison.Ordinal);
        tabs.SelectedIndex = 1;
        live = Report(2, noReply: true);
        tabs.SelectedIndex = 0;
        Assert.Contains("did not confirm", Find<TextBlock>(window, "RgbDeviceStatus").Text, StringComparison.Ordinal);
        void Show(WirelessDeviceOverview device, string status) {
            live = device;
            tabs.SelectedIndex = 1;
            tabs.SelectedIndex = 0;
            Assert.Contains(status, Find<TextBlock>(window, "RgbDeviceStatus").Text, StringComparison.Ordinal);
        }
        Show(Report(2, effect: false), "No effect");
        Show(Report(2, motherboard: true), "motherboard");
        Show(Report(2, active: true, preview: true), "Preview confirmed");
        Show(Report(2, online: false), "unavailable");
        Click(window, "ApplyRgbTopology");
        Show(Report(2, paired: "102030405061"), "unavailable");
        Show(Report(2, paired: "102030405061", controller: "102030405061"), "unavailable");
        Click(window, "ApplyRgbTopology");
        Show(Report(2, verified: false), "Waiting");
        Click(window, "ApplyRgbTopology");
        Show(Report(2, type: 0), "Waiting");
        Click(window, "ApplyRgbTopology");
        Show(Report(2, type: 30), "Waiting");
        Assert.Contains("types changed", Find<TextBlock>(window, "RgbTopologyMessage").Text, StringComparison.Ordinal);
        Show(Report(3, receiver: 2), "unavailable");
        live = Report(2, active: true);
        Click(window, "UndoSwatch");

        Find<ComboBox>(window, "Palette").SelectedIndex = 0;
        Click(window, "RemoveSwatch");
        Assert.Empty(store.ReadProfiles()!.Palette!);
        Click(window, "UndoSwatch");
        Assert.Equal("#554433", Assert.Single(store.ReadProfiles()!.Palette!));
        Assert.Equal("#123456", store.ReadProfiles()!.Entries["Desk"].Groups[first.Address].Color);
        Find<TextBox>(window, "RgbHex").Text = "invalid";
        window.Close();
        Assert.Equal(1, prompted);
        Assert.Same(window, Assert.Single(application.Windows.Cast<Window>()));
        Find<TextBox>(window, "RgbHex").Text = "#554433";
        Click(window, "SaveRgb");
        Assert.Contains("Waiting", Find<TextBlock>(window, "RgbDeviceStatus").Text, StringComparison.Ordinal);
        tabs.SelectedIndex = 1;
        frame = null;
        sample = null;
        Find<ComboBox>(window, "Sensor").Text = "cpu";
        Click(window, "SaveLcd");
        Assert.Contains("Waiting", Find<TextBlock>(window, "LcdDeviceStatus").Text, StringComparison.Ordinal);
        frame = DateTime.UtcNow.AddSeconds(-1);
        tabs.SelectedIndex = 0;
        tabs.SelectedIndex = 1;
        Assert.Contains("Waiting", Find<TextBlock>(window, "LcdDeviceStatus").Text, StringComparison.Ordinal);
        frame = DateTime.UtcNow.AddSeconds(1);
        off = true;
        tabs.SelectedIndex = 0;
        tabs.SelectedIndex = 1;
        Assert.Contains("Display off", Find<TextBlock>(window, "LcdDeviceStatus").Text, StringComparison.Ordinal);
        Find<TextBox>(window, "LcdLabel").Text = "Test";
        window.Close();
        Assert.Equal(2, prompted);
        allowClose = true;
        window.Close();
        Assert.Equal(3, prompted);
        Assert.Empty(application.Windows.Cast<Window>());

        LightingEditorWindow.Open(null, directory.Path, locations, Array.Empty<FanControlLcdSensor.TemperatureChoice>(), () => { }, log);
        var native = Assert.Single(application.Windows.Cast<Window>());
        Find<TextBox>(native, "RgbHex").Text = "#121314";
        using var dialogCloser = new NativeMessageBoxResponse(7);
        native.Close();
        Assert.Same(native, Assert.Single(application.Windows.Cast<Window>()));
        dialogCloser.Response = 6;
        native.Close();
        Assert.Empty(application.Windows.Cast<Window>());
    }

    private static void CheckOfflineGroupControls(Application application) {
        using var directory = new TemporaryDirectory();
        const string master = "102030405060";
        WirelessDeviceOverview Report(byte address, byte slot, bool online, byte channel = 8, int fans = 1) {
            var record = new WirelessDeviceRecord(new byte[] { 1, 2, 3, 4, 5, address }, Convert.FromHexString(master), channel, slot,
                0, 0, fans, new byte[4], Enumerable.Repeat((byte)27, 4).ToArray(), new int[4], new byte[4], 0, false, 0, false);
            var device = new WirelessDevice(record) { EverHeard = online };
            device.TakeAsBound();
            return new WirelessDeviceOverview(device, master, verifiedRoute: true);
        }
        var store = new LightingEditorStore(directory.Path);
        var log = new FakeLogger();
        var active = Report(1, 1, true);
        var saved = Report(2, 2, true);
        var stale = Report(2, 2, false);
        var third = Report(3, 3, true);
        store.SaveDiscoveredInventory(new[] { active, saved, third }, log);
        store.SaveDeviceLabel(saved.Address, "Former exhaust", "");
        Assert.True(store.SaveRadio(master, 8, true, new[] { active, saved, third }, log));
        var devices = new[] { active, stale, third };
        int refreshes = 0;
        LightingEditorWindow.Open(null, directory.Path, new LConnectLocations(directory.Path), Array.Empty<FanControlLcdSensor.TemperatureChoice>(),
            () => refreshes++, log, () => devices);
        var window = Assert.Single(application.Windows.Cast<Window>());
        var tabs = Find<TabControl>(window, "EditorTabs");
        devices = new[] { Report(1, 1, true, channel: 9, fans: 2), stale };
        tabs.SelectedIndex = 1;
        tabs.SelectedIndex = 0;
        Assert.Contains("slot or channel", Find<TextBlock>(window, "RgbTopologyMessage").Text, StringComparison.Ordinal);
        Assert.False(Find<Button>(window, "ApplyRgbTopology").IsEnabled);
        devices = new[] { active, stale, third };
        tabs.SelectedIndex = 2;
        var list = Find<ComboBox>(window, "OfflineGroup");
        Assert.Equal("Former exhaust", Assert.Single(list.Items));
        Click(window, "RemoveOfflineGroup");
        list.SelectedIndex = 0;
        Assert.False(Find<Button>(window, "RemoveOfflineGroup").IsEnabled);
        Assert.Contains("Unlock", Find<TextBlock>(window, "OfflineGroupHint").Text, StringComparison.Ordinal);
        Find<CheckBox>(window, "RadioLock").IsChecked = false;
        Click(window, "SaveRadio");
        Assert.True(Find<Button>(window, "RemoveOfflineGroup").IsEnabled);
        using var dialogCloser = new NativeMessageBoxResponse(7, "Remove offline group");
        Click(window, "RemoveOfflineGroup");
        Assert.Equal(3, store.ReadInventory()!.Groups.Count);
        dialogCloser.Response = 6;
        Click(window, "RemoveOfflineGroup");
        Assert.Equal(2, store.ReadInventory()!.Groups.Count);
        Assert.Equal(2, refreshes);
        Assert.Empty(list.Items);
        Assert.Equal(2, Find<ComboBox>(window, "WirelessDevice").Items.Count);
        devices = new[] { active, stale, Report(3, 3, false) };
        Click(window, "RefreshDevices");
        list.SelectedIndex = 0;
        Find<ComboBox>(window, "Group").SelectedIndex = -1;
        Click(window, "RemoveOfflineGroup");
        Assert.Single(store.ReadInventory()!.Groups);
        Assert.Single(Find<ComboBox>(window, "WirelessDevice").Items);
        tabs.SelectedIndex = 0;
        Assert.Single(Find<ComboBox>(window, "Group").Items);
        window.Close();
        Assert.Empty(application.Windows.Cast<Window>());
    }

    private sealed class NativeMessageBoxResponse : IDisposable {
        private readonly DispatcherTimer _timer;
        private readonly string _title;

        internal NativeMessageBoxResponse(int response, string title = "Unsaved changes") {
            Response = response;
            _title = title;
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            _timer.Tick += Respond;
            _timer.Start();
        }

        internal int Response { get; set; }
        private void Respond(object? sender, EventArgs args) {
            IntPtr dialog = FindWindow("#32770", _title);
            if (dialog != IntPtr.Zero && GetWindowThreadProcessId(dialog, out uint process) != 0 && process == Environment.ProcessId) {
                _ = PostMessage(dialog, 0x0111, new IntPtr(Response), IntPtr.Zero);
            }
        }

        public void Dispose() => _timer.Stop();

        [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr FindWindow(string className, string title);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

        [DllImport("user32.dll", EntryPoint = "PostMessageW", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    }
}
#endif
