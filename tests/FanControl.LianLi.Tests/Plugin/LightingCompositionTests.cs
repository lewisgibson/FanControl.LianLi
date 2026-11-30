#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using FanControl.LianLi.Worker;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public sealed class LightingCompositionTests {
    [Fact]
    public void WirelessAliasesUseStableControlAndSlotKeysAndLeaveUnrelatedSensorsAlone() {
        const string address = "010203040506";
        var names = new Dictionary<string, LightingEditorStore.DeviceLabel> {
            ["101112131415"] = new LightingEditorStore.DeviceLabel { Name = " " },
            [address] = new LightingEditorStore.DeviceLabel { Name = "Upper front" },
        };
        Assert.Equal("Upper front", LianLiPlugin.LabelFor(names, WirelessSensorIds.GroupControlId(address), reading: false));
        var previous = CultureInfo.CurrentUICulture;
        try {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal("Upper front · Lüfter 2", LianLiPlugin.LabelFor(names, WirelessSensorIds.FanId(address, 1), reading: true));
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal("Upper front · Fan 4", LianLiPlugin.LabelFor(names, WirelessSensorIds.FanId(address, 3), reading: true));
        } finally { CultureInfo.CurrentUICulture = previous; }
        Assert.Null(LianLiPlugin.LabelFor(names, "some/wired/pump", reading: false));
        Assert.Null(LianLiPlugin.LabelFor(names, "some/wired/rpm", reading: true));
    }
    [Fact]
    public void AHeadlessInstanceRetiredDuringInitializationCannotTakeTheReplacementDisplay() {
        using var directory = new LConnectDirectory();
        string settings = directory.Locations.DataDirectory;
        File.WriteAllText(Path.Combine(settings, "tl-wireless-lcd.txt"), "clock\n#FFFFFF\ndesign=clock");
        var clock = new FakeClock();
        var log = new FakeLogger();
        var runtime = new PluginRuntime(clock, new FakeRememberedControllerStore());
        var owner = new object();
        using var plugin = new LianLiPlugin(new FakeEnumerator(), new DeviceCatalog(), clock, new FakeDelay(), log, directory.Locations,
            runtime, CopyGuardFixture.Alone(), settings, () => {
                runtime.Start(owner, Array.Empty<IFanDevice>(), log);
                return null;
            });
        plugin.Initialize();
        plugin.Update();
        plugin.Close();
        Assert.True(runtime.IsOwnedBy(owner));
        runtime.StopIfOwnedBy(owner);
    }

    [Fact]
    public void BrokenDesktopDiscoveryDoesNotStopTheHeadlessClockOrTheControllerWorker() {
        using var directory = new LConnectDirectory();
        string settings = directory.Locations.DataDirectory;
        File.WriteAllText(Path.Combine(settings, "tl-wireless-lcd.txt"), "clock\n#FFFFFF\ndesign=clock");
        var clock = new FakeClock();
        var log = new FakeLogger();
        var runtime = new PluginRuntime(clock, new FakeRememberedControllerStore());
        var enumerator = new FakeEnumerator(new LocatedDevice(WirelessLcdProtocol.VendorId, WirelessLcdProtocol.ProductId, "panel", null));
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), clock, new FakeDelay(), log,
            directory.Locations, runtime, CopyGuardFixture.Alone(), settings, () => throw new InvalidOperationException("no dispatcher"));
        plugin.Initialize();
        Assert.True(runtime.IsOwnedBy(plugin));
        Assert.Contains(log.Messages, line => line.Contains("menu unavailable: no dispatcher", StringComparison.Ordinal));
        Assert.True(SpinWait.SpinUntil(() => log.Messages.Any(line => line.Contains("frame sent (clock)", StringComparison.Ordinal)), TimeSpan.FromSeconds(5)));
        Assert.Single(plugin.LcdPanels);
    }

    [Fact]
    public void RuntimeOnlyStartsOneDisplayWorkerForItsCurrentOwner() {
        var clock = new FakeClock();
        var runtime = new PluginRuntime(clock, new FakeRememberedControllerStore());
        object owner = new object();
        var log = new FakeLogger();
        WirelessLcdWorker Make() => new WirelessLcdWorker(new FakeEnumerator(), clock, new FakeDelay(), log, _ => null);
        Assert.Throws<ArgumentNullException>(() => runtime.StartLcd(null!, Make));
        Assert.Throws<ArgumentNullException>(() => runtime.StartLcd(owner, null!));
        Assert.Null(runtime.StartLcd(owner, Make));
        runtime.Start(owner, Array.Empty<IFanDevice>(), log);
        Assert.Throws<IOException>(() => runtime.StartLcd(owner, () => throw new IOException("no display")));
        Assert.NotNull(runtime.StartLcd(owner, Make));
        Assert.Null(runtime.StartLcd(owner, Make));
        runtime.Start(owner, Array.Empty<IFanDevice>(), log);
        Assert.NotNull(runtime.StartLcd(owner, Make));
        runtime.StopIfOwnedBy(new object());
        Assert.Null(runtime.StartLcd(owner, Make));
        runtime.StopIfOwnedBy(owner);
        runtime.Start(owner, Array.Empty<IFanDevice>(), log);
        Assert.NotNull(runtime.StartLcd(owner, Make));
        runtime.Stop();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DesktopIndependentLcdAndNativeInventoryUseTheHostLifecycle(bool valid) {
        using var directory = new LConnectDirectory();
        var clock = new FakeClock();
        var log = new FakeLogger();
        string path = directory.Locations.DataDirectory;
        File.WriteAllText(Path.Combine(path, NativeWirelessConfiguration.InventoryName), valid ? Devices.NativeWirelessConfigurationTests.Inventory() : "{}");
        File.WriteAllText(Path.Combine(path, "tl-wireless-lcd.txt"), "clock\n#FFFFFF\ndesign=clock");
        var enumerator = new FakeEnumerator(
            new LocatedDevice(0x0416, 0x8040, "tx", null), new LocatedDevice(0x0416, 0x8041, "rx", null),
            new LocatedDevice(WirelessLcdProtocol.VendorId, WirelessLcdProtocol.ProductId, "test-screen", null));
        var runtime = new PluginRuntime(clock, new FakeRememberedControllerStore());
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), clock, new FakeDelay(), log,
            directory.Locations, runtime, CopyGuardFixture.Alone(), path);
        plugin.Initialize();
        plugin.Load(new FakeSensorsContainer());
        plugin.Update();
        Assert.True(SpinWait.SpinUntil(() => log.Messages.Any(message => message.Contains("frame sent (clock)", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(5)), string.Join(Environment.NewLine, log.Messages));
        plugin.Close();
        Assert.Contains(log.Messages, message => message.Contains(valid ? "Using the native" : "inventory could not open", StringComparison.Ordinal));
        Assert.False(runtime.IsOwnedBy(plugin));
    }
}
#endif
