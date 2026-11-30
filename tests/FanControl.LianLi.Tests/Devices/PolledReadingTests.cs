using FanControl.LianLi.Devices;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

public class PolledReadingTests {
    [Fact]
    public void LifetimePolls_IsThirty_TheFailedPollsAfterWhichAControllerForgetsItsReadings()
        => Assert.Equal(30, PolledReading.LifetimePolls);

    [Fact]
    public void TheDefault_ReadsNothing() {
        Assert.Null(default(PolledReading).ValueAt(0));
        Assert.Null(default(PolledReading).Last);
    }

    [Fact]
    public void AReading_IsCurrentForThirtyPolls_InclusiveOfTheBound() {
        var reading = new PolledReading(1200f, 5);

        Assert.Equal(1200f, reading.ValueAt(5));
        Assert.Equal(1200f, reading.ValueAt(35));
    }

    [Fact]
    public void AReadingMoreThanThirtyPollsOld_ReadsNothing_ButKeepsItsLastValue() {
        var reading = new PolledReading(1200f, 5);

        Assert.Null(reading.ValueAt(36));
        Assert.Equal(1200f, reading.Last);
    }

    [Fact]
    public void AReadingTakenButNotMeasured_ReadsNothing()
        => Assert.Null(new PolledReading(null, 5).ValueAt(5));
}
