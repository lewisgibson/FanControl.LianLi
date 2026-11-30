#if ENABLE_LIGHTING && WINDOWS
using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public sealed partial class LightingEditorWindowTests {
    private static void CheckPluginMenuComposition(Application application) {
        using var directory = new LConnectDirectory();
        var clock = new FakeClock();
        var runtime = new PluginRuntime(clock, new FakeRememberedControllerStore());
        var log = new FakeLogger();
        var enumerator = new FakeEnumerator(new LocatedDevice(WirelessLcdProtocol.VendorId, WirelessLcdProtocol.ProductId, "panel", null));
        var owner = new Window { ShowInTaskbar = false, ShowActivated = false, Width = 10, Height = 10, Left = -12000, Top = -12000 };
        owner.Show();
        var desktop = new global::FanControl.App(new object()) { Dispatcher = owner.Dispatcher, MainWindow = owner };
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), clock, new FakeDelay(), log, directory.Locations,
            runtime, CopyGuardFixture.Alone(), directory.Locations.DataDirectory, () => desktop);
        try {
            plugin.Initialize();
            plugin.Initialize();
            owner.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var shortcut = Assert.Single(owner.InputBindings.OfType<KeyBinding>());
            shortcut.Command.Execute(null);
            var editor = Assert.Single(application.Windows.OfType<Window>(), window => window != owner);
            Assert.Same(owner, editor.Owner);
            Find<TabControl>(editor, "EditorTabs").SelectedIndex = 2;
            Assert.Empty(Find<ComboBox>(editor, "WirelessDevice").Items);
            Find<TabControl>(editor, "EditorTabs").SelectedIndex = 1;
            Assert.Equal(2, Find<ComboBox>(editor, "LcdPanel").Items.Count);
            Find<ComboBox>(editor, "LcdPanel").SelectedIndex = 1;
            Find<ComboBox>(editor, "Sensor").Text = "test/cpu";
            Click(editor, "SaveLcd");
            Assert.Contains(log.Messages, line => line.Contains("Lighting settings saved", StringComparison.Ordinal));
            editor.Close();
            plugin.Initialize();
            owner.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Single(owner.InputBindings.OfType<KeyBinding>()).Command.Execute(null);
            var reopened = Assert.Single(application.Windows.OfType<Window>(), window => window != owner);
            Find<TabControl>(reopened, "EditorTabs").SelectedIndex = 1;
            Find<ComboBox>(reopened, "LcdPanel").SelectedIndex = 1;
            plugin.Close();
            owner.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Find<TabControl>(reopened, "EditorTabs").SelectedIndex = 2;
            Assert.Empty(Find<ComboBox>(reopened, "WirelessDevice").Items);
            Find<TabControl>(reopened, "EditorTabs").SelectedIndex = 1;
            Assert.Contains("No display confirmation", Find<TextBlock>(reopened, "LcdDeviceStatus").Text, StringComparison.Ordinal);
            reopened.Close();
            Assert.Empty(owner.InputBindings);
        } finally {
            owner.Close();
        }
    }
}
#endif
