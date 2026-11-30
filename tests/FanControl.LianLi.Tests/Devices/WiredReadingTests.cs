using System;
using FanControl.LianLi.Devices;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

public class WiredReadingTests {
    [Fact]
    public void ExpiryCannotReviveAnOldSampleAfterAClockCorrection() {
        DateTime observed = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var reading = new WiredReading(0f, observed);

        Assert.Equal(0f, reading.Read(observed.AddSeconds(29)));
        Assert.Null(reading.Read(observed.AddSeconds(30)));
        Assert.Null(reading.Read(observed));

        reading = new WiredReading(35f, observed);
        Assert.Null(reading.Read(observed.AddHours(-1)));
        Assert.Null(reading.Read(observed));
    }
}
