#if ENABLE_LIGHTING
using System;
using System.IO;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public sealed class WirelessLcdConfigurationTests : IDisposable {
    private readonly string _directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    public void Dispose() {
        if (Directory.Exists(_directory)) { Directory.Delete(_directory, true); }
    }

    [Fact]
    public void ACorruptPanelIsIsolatedFromOtherReadingsAndTheLegacyDefault() {
        var store = new LightingEditorStore(_directory);
        var clock = new FakeClock();
        var log = new FakeLogger();
        var app = new FakeHostSensors();
        app.Sensors.Add(new FakeHostSensor("cpu", SensorType.Temperature, 64));
        var rpm = new FakeHostSensor("fan", SensorType.Rpm, 780);
        app.Sensors.Add(rpm);
        string front = WirelessLcdPanelId.FromPath("front");
        string rear = WirelessLcdPanelId.FromPath("rear");
        Assert.False(new WirelessLcdConfiguration(store, () => null, clock, log).Configured);
        var pair = new WirelessLcdSettings("cpu", null, new WirelessLcdAppearance(70, 180, WirelessLcdDesign.Pair, "CPU"),
            secondSensor: "fan", secondMetric: WirelessLcdMetric.RPM, secondLabel: "REAR", backlight: 42);
        Assert.True(store.SaveLcd(pair, rear));
        Assert.False(store.SaveLcd(pair, rear));
        Assert.Equal(pair.Serialize(), store.ReadLcd(rear)!.Serialize());
        File.WriteAllText(Path.Combine(_directory, "tl-wireless-lcd-" + front + ".txt"), "bad\ninvalid");
        Assert.True(store.SaveLcd(WirelessLcdSettings.Parse("cpu")));
        int reads = 0;
        var settings = new WirelessLcdConfiguration(store, () => { reads++; return new global::FanControl.App(app); }, clock, log);
        Assert.True(settings.Configured);
        Assert.Null(settings.Select(front));
        var feed = settings.Select(rear)!;
        Assert.Equal(42, feed.Backlight);
        settings.Publish(clock.UtcNow);
        Assert.Equal(2, reads);
        feed.Read(clock.UtcNow, out int? first, out int? second);
        Assert.Equal(64, first);
        Assert.Equal(780, second);
        rpm.Value = null;
        settings.Publish(clock.UtcNow);
        feed.Read(clock.UtcNow, out first, out second);
        Assert.Equal(64, first);
        Assert.Null(second);
        settings.Select("new panel")!.Read(clock.UtcNow, out first, out second);
        Assert.Equal(64, first);
        Assert.Null(second);
        Assert.Single(log.Messages);
        Assert.Throws<FormatException>(() => store.ReadLcd("../escape"));
        Assert.Throws<FormatException>(() => store.ResetLcdPanel("../escape"));
    }

    [FanControl.LianLi.Tests.Transport.WindowsFact]
    public void PictureReferencesReuseACachedFrameAndRejectAChangedOrMissingAsset() {
        var store = new LightingEditorStore(_directory);
        byte[] image = WindowsLcdGaugeRenderer.Render(31);
        string id = store.SavePicture(image);
        Assert.Equal(image, store.ReadPicture(id));
        Assert.Throws<InvalidDataException>(() => store.ReadPicture("../other"));
        var settings = new WirelessLcdSettings("picture", null, new WirelessLcdAppearance(80, 90, WirelessLcdDesign.Picture, "Art"), pictureId: id);
        Assert.True(store.SaveLcd(settings));
        Assert.Equal(id, store.ReadLcd()!.PictureId);
        var config = new WirelessLcdConfiguration(store, () => null, new FakeClock(), new FakeLogger());
        byte[] frame = config.Select("any")!.Render(null, null, 0);
        string path = Path.Combine(_directory, "lcd-picture-" + id + ".jpg");
        File.WriteAllBytes(path, WindowsLcdGaugeRenderer.Render(42));
        Assert.Throws<InvalidDataException>(() => store.ReadPicture(id));
        Assert.Same(frame, config.Select("any")!.Render(null, null, 0));
        File.Delete(path);
        Assert.Throws<FileNotFoundException>(() => store.ReadPicture(id));
        Assert.Throws<FormatException>(() => new WirelessLcdSettings("picture", null, settings.Appearance));
    }

    [Fact]
    public void ServiceDisplaysExistingFanCachesAndClearsThemWhenTheSensorIsUnbound() {
        var store = new LightingEditorStore(_directory);
        var clock = new FakeClock();
        using var device = new FakeFanDevice("pump");
        var sensor = new FanSensor(device, 0);
        var group = new GroupFan();
        var fan = new FanSpeedSensor(group, 0);
        var pair = new WirelessLcdSettings("Plugin/" + sensor.Id, null, new WirelessLcdAppearance(90, 90, WirelessLcdDesign.Pair, "PUMP"),
            WirelessLcdMetric.RPM, "Plugin/" + fan.Id, WirelessLcdMetric.RPM, "FAN");
        Assert.True(store.SaveLcd(pair));
        var config = new WirelessLcdConfiguration(store, () => null, clock, new FakeLogger());
        config.BindLocal(new FanControl.Plugins.IPluginSensor[] { fan, sensor }, "Plugin");
        device.SetRpm(0, 630);
        config.Publish(clock.UtcNow);
        var feed = config.Select("any")!;
        feed.Read(clock.UtcNow, out int? pumpSpeed, out int? fanSpeed);
        Assert.Equal(630, pumpSpeed);
        Assert.Equal(790, fanSpeed);
        group.Rpm = null;
        config.Publish(clock.UtcNow);
        feed.Read(clock.UtcNow, out _, out fanSpeed);
        Assert.Null(fanSpeed);
        config.BindLocal(new FanControl.Plugins.IPluginSensor[] { fan }, "Plugin");
        config.Publish(clock.UtcNow);
        feed.Read(clock.UtcNow, out pumpSpeed, out _);
        Assert.Null(pumpSpeed);
    }

    private sealed class GroupFan : IFanSpeedSource {
        public float? Rpm { get; set; } = 790;
        public int FanSpeedCount => 1;
        public FanSpeedDescriptor DescribeFanSpeed(int index) => new FanSpeedDescriptor("group/1", "Rear");
        public float? GetFanSpeed(int index) => Rpm;
    }

    [FanControl.LianLi.Tests.Transport.WindowsFact]
    public void APartialOrInvalidLegacyFontCacheKeepsTheWindowsFallbackUsable() {
        var store = new LightingEditorStore(_directory);
        var log = new FakeLogger();
        Assert.Empty(store.ReadLcdFonts(log));
        string directory = Path.Combine(_directory, "lcd-fonts");
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "NotoSans-Bold-test.ttf"), new byte[] { 0xFF });
        Assert.Empty(store.ReadLcdFonts(log));
        File.WriteAllBytes(Path.Combine(directory, "NotoSans-Regular-test.ttf"), new byte[] { 0xFF });
        string[] files = store.ReadLcdFonts(log);
        Assert.Equal(2, files.Length);
        byte[] defaultFace = WindowsLcdGaugeRenderer.Render(52);
        Assert.Equal(defaultFace, WindowsLcdGaugeRenderer.RenderAppearance(52, null, null, WirelessLcdAppearance.Default, privateFonts: files));
        File.Delete(files[0]);
        Assert.Equal(defaultFace, WindowsLcdGaugeRenderer.RenderAppearance(52, null, null, WirelessLcdAppearance.Default, privateFonts: files));
        var clock = new FakeClock();
        Assert.True(store.SaveLcd(WirelessLcdSettings.Parse("cpu")));
        var config = new WirelessLcdConfiguration(store, () => null, clock, log);
        Assert.Equal(defaultFace, config.Select("test")!.Render(52, null, WirelessLcdGauge.Sweep(52)));
    }

    [Fact]
    public void AFileBlockingTheFontCacheDirectoryDoesNotPreventFallback() {
        var store = new LightingEditorStore(_directory);
        var log = new FakeLogger();
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "lcd-fonts"), "damaged cache");
        Assert.Empty(store.ReadLcdFonts(log));
        Assert.Contains("using the system typeface", Assert.Single(log.Messages), StringComparison.Ordinal);
    }

    [FanControl.LianLi.Tests.Transport.WindowsFact]
    public void AClockOrDamagedDefaultNeedsNoHostSensor() {
        Directory.CreateDirectory(_directory);
        var store = new LightingEditorStore(_directory);
        var clock = new FakeClock();
        var log = new FakeLogger();
        string path = Path.Combine(_directory, "tl-wireless-lcd.txt");
        File.WriteAllText(path, "clock\n\ninvalid-option");
        var damaged = new WirelessLcdConfiguration(store, () => throw new InvalidOperationException(), clock, log);
        Assert.False(damaged.Configured);
        Assert.Contains("(default)", Assert.Single(log.Messages), StringComparison.Ordinal);
        Assert.True(store.SaveLcd(WirelessLcdSettings.Parse("clock\n\ndesign=clock")));
        var config = new WirelessLcdConfiguration(store, () => throw new InvalidOperationException(), clock, log);
        config.Publish(clock.UtcNow);
        var feed = config.Select("local")!;
        Assert.True(feed.ClockLayout);
        byte[] first = feed.Render(null, null, 0);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.NotEqual(first, feed.Render(null, null, 0));
    }

    [Theory]
    [InlineData("design=12345")]
    [InlineData("design=7.5")]
    [InlineData("design=unknown")]
    [InlineData("rotation=30")]
    [InlineData("rotation=360")]
    [InlineData("label=1234567890abcdefx")]
    [InlineData("brightness=101")]
    [InlineData("brightness=no")]
    [InlineData("backlight=-1")]
    [InlineData("unknown=x")]
    [InlineData("design=picture")]
    [InlineData("design=picture\npicture=../file")]
    [InlineData("design=pair")]
    [InlineData("backlight=101")]
    [InlineData("second= ")]
    [InlineData("secondLabel= ")]
    [InlineData("metric=Unknown")]
    [InlineData("metric=RPM")]
    [InlineData("secondMetric=Unknown")]
    public void InvalidTypedSettingsDoNotFallBackToMisleadingUnits(string option) =>
        Assert.ThrowsAny<Exception>(() => WirelessLcdSettings.Parse("cpu\n\n" + option));
}
#endif
