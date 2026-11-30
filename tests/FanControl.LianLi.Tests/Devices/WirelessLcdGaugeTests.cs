#if ENABLE_LIGHTING
using FanControl.LianLi.Devices;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

public sealed class WirelessLcdGaugeTests {
    [Theory]
    [InlineData(52.4f, 52)]
    [InlineData(52.5f, 53)]
    [InlineData(null, null)]
    [InlineData(float.NaN, null)]
    [InlineData(float.PositiveInfinity, null)]
    [InlineData(-1f, null)]
    [InlineData(151f, null)]
    public void RoundsOnlyPlausibleCelsiusSamples(float? sample, int? expected)
        => Assert.Equal(expected, WirelessLcdGauge.DisplayTemperature(sample));

    [Fact]
    public void ReferenceAndErrorStateHaveDifferentGaugeLabelsAndSweeps() {
        Assert.Equal("52°C", WirelessLcdGauge.Label(52));
        Assert.Equal("—", WirelessLcdGauge.Label(null));
        Assert.Equal(187.2, WirelessLcdGauge.Sweep(52), 2);
        Assert.Equal(360, WirelessLcdGauge.Sweep(120), 2);
        Assert.Equal(0, WirelessLcdGauge.Sweep(null), 2);
    }

    [Theory]
    [InlineData(null, 52, 1)]
    [InlineData(52, null, 1)]
    [InlineData(52, 53, 1)]
    [InlineData(52, 50, 2)]
    [InlineData(52, 56, 4)]
    [InlineData(110, 105, 1)]
    public void FrameCountIsBoundedByTheSizeOfTheArcChange(int? previous, int? temperature, int count)
        => Assert.Equal(count, WirelessLcdGauge.FrameCount(previous, temperature));
}
#endif
