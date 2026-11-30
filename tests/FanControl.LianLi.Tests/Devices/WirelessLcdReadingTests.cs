#if ENABLE_LIGHTING
using FanControl.LianLi.Devices;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

public sealed class WirelessLcdReadingTests {
    [Theory]
    [InlineData("Temperature", 35.7f, "36°C")]
    [InlineData("RPM", 620.5f, "621 RPM")]
    [InlineData("RPM", -1f, "—")]
    [InlineData("Control", 30f, "30%")]
    [InlineData("Control", 110f, "—")]
    [InlineData("UsagePercent", -1f, "—")]
    [InlineData("UsagePercent", 84f, "84%")]
    [InlineData("Frequency", 4200f, "4200 MHz")]
    [InlineData("Voltage", 1.324f, "1.324 V")]
    [InlineData("Power", 87.42f, "87.4 W")]
    [InlineData("Data", 80.27f, "80.3")]
    [InlineData("Data", float.MaxValue, "—")]
    [InlineData("Data", float.MinValue, "—")]
    [InlineData("Voltage", float.NaN, "—")]
    [InlineData("RPM", float.PositiveInfinity, "—")]
    [InlineData("Frequency", null, "—")]
    public void DisplaysHostUnitsAtTheirOwnPrecision(string name, float? value, string expected) {
        Assert.True(WirelessLcdReading.TryMetric(name, out WirelessLcdMetric metric));
        Assert.Equal(expected, WirelessLcdReading.Label(WirelessLcdReading.Display(value, metric), metric));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("Light")]
    public void UnknownSensorTypeIsExcluded(string? name) => Assert.False(WirelessLcdReading.TryMetric(name, out _));
}
#endif
