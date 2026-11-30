#if ENABLE_LIGHTING
using System;
using System.IO;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public sealed class WirelessLcdSettingsTests {
    [Fact]
    public void OneLineUsesTheBuiltInColors() {
        WirelessLcdSettings settings = WirelessLcdSettings.Parse("example/cpu-package\n");
        Assert.Equal("example/cpu-package", settings.SensorId);
        Assert.Null(settings.Argb);
    }

    [Theory]
    [InlineData("#FFFFFF", unchecked((int)0xFFFFFFFF))]
    [InlineData("#bce4ff", unchecked((int)0xFFBCE4FF))]
    public void SecondLineSetsAnOpaqueColor(string hex, int expected) {
        WirelessLcdSettings settings = WirelessLcdSettings.Parse("example/cpu-package\r\n" + hex + "\r\n");
        Assert.Equal(expected, settings.Argb);
    }

    [Fact]
    public void RejectsUnsafeLineBreaksAndNonexistentDesignsBeforeSaving() {
        var appearance = WirelessLcdAppearance.Default;
        Assert.Equal(WirelessLcdDesign.Numeric, new WirelessLcdAppearance(50, 0, false, "Sensor").Design);
        Assert.Throws<ArgumentException>(() => new WirelessLcdAppearance(100, 0, true, "  "));
        foreach (string id in new[] { "x\ry", "x\ny", new string('x', 201) }) {
            Assert.Throws<FormatException>(() => new WirelessLcdSettings(id, null, appearance));
            Assert.Throws<FormatException>(() => new WirelessLcdSettings("sensor", null, appearance, secondSensor: id));
        }
        foreach (string label in new[] { "A\rB", "A\nB", new string('x', 17) }) {
            Assert.Throws<FormatException>(() => new WirelessLcdSettings("sensor", null, appearance, secondLabel: label));
            Assert.Throws<ArgumentException>(() => new WirelessLcdAppearance(50, 0, true, label));
        }
        Assert.Throws<FormatException>(() => new WirelessLcdSettings("sensor", null, appearance, backlight: -1));
        Assert.Throws<ArgumentNullException>(() => new WirelessLcdSettings("sensor", null, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WirelessLcdAppearance(-1, 0, false, "Art"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WirelessLcdAppearance(50, -90, true, "Art"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WirelessLcdAppearance(20, 0, (WirelessLcdDesign)999, "Art"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n#FFFFFF")]
    [InlineData("cpu\nblue")]
    [InlineData("cpu\n#FFZZFF")]
    [InlineData("cpu\n#FFFFFF\nextra")]
    public void InvalidSettingsAreRejected(string text)
        => Assert.Throws<InvalidDataException>(() => WirelessLcdSettings.Parse(text));
}
#endif
