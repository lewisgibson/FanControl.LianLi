using System;
using FanControl.LianLi.Devices;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>
/// One wired channel's cached RPM: a plausible reading is kept with the poll that took it, a garbage
/// one keeps the last good value, and the start and end of a run of garbage are each handed back
/// once, with the line its controller writes, the reading named in its own number type.
/// </summary>
public sealed class RpmReadingTests {
    private static (string? Failure, string Line)? Change(string? failure, string line) => (failure, line);

    [Fact]
    public void Constructor_RejectsAMissingLabel()
        => Assert.Throws<ArgumentNullException>(() => new RpmReading(null!));

    [Fact]
    public void NothingIsRead_UntilAPlausibleReading_WhichAgesOutAfterItsLifetime() {
        var rpm = new RpmReading("C0:1");
        Assert.Null(rpm.ValueAt(0));

        Assert.Null(rpm.Take(1200f, 5));

        Assert.Equal(1200f, rpm.ValueAt(5 + PolledReading.LifetimePolls));
        Assert.Null(rpm.ValueAt(6 + PolledReading.LifetimePolls));
    }

    [Fact]
    public void AGarbageRun_IsHandedBackWhenItStartsAndWhenItEnds_KeepingTheLastGoodValue() {
        var rpm = new RpmReading("C0:1");
        rpm.Take(1200.5f, 1);

        Assert.Equal(Change("implausible rpm 50000", "C0:1 implausible rpm 50000 ignored, keeping 1200.5"), rpm.Take(50000f, 2));
        Assert.Null(rpm.Take(51000f, 3));
        Assert.Equal(1200.5f, rpm.ValueAt(3));

        Assert.Equal(Change(null, "C0:1 rpm recovered (1300)"), rpm.Take(1300f, 4));
        Assert.Null(rpm.Take(1300f, 5));
        Assert.Equal(1300f, rpm.ValueAt(5));
    }

    [Fact]
    public void GarbageBeforeAnyReading_SaysThereIsNoReadingToKeep()
        => Assert.Equal(Change("implausible rpm -1", "T0:1/2 implausible rpm -1 ignored, keeping no reading"), new RpmReading("T0:1/2").Take(-1, 1));

    // A whole-number reading is written as the integer in the lines, and converted to a float in the
    // failure text, as each controller always wrote them: the two differ for a large value.
    [Fact]
    public void AWholeNumberReading_IsNamedAsAnIntegerInTheLines_AndAsAFloatInTheFailure() {
        var rpm = new RpmReading("G0:1");
        Assert.Equal(
            Change(ChannelReadDecision.DescribeImplausible(123456789), "G0:1 implausible rpm 123456789 ignored, keeping no reading"),
            rpm.Take(123456789, 1));
        Assert.Equal(Change(null, "G0:1 rpm recovered (2000)"), rpm.Take(2000, 2));
        Assert.Equal("implausible rpm 123456790", ChannelReadDecision.DescribeImplausible(123456789));
    }

    // The original Uni Hub's reading is null for a reply too short to hold one, and is an integer in
    // both the lines and the failure text.
    [Fact]
    public void TheHubsReading_IsNamedAsAnIntegerThroughout_AndAShortReplyIsSaidToBeOne() {
        var rpm = new RpmReading("U0:1");
        Assert.Equal(Change("implausible rpm (short reply)", "U0:1 implausible rpm (short reply) ignored, keeping no reading"), rpm.Take((int?)null, 1));
        Assert.Null(rpm.Take((int?)123456789, 2));
        Assert.Equal(Change(null, "U0:1 rpm recovered (900)"), rpm.Take((int?)900, 3));
        Assert.Equal(Change("implausible rpm 123456789", "U0:1 implausible rpm 123456789 ignored, keeping 900"), rpm.Take((int?)123456789, 4));
    }

    // Forgetting drops the reading but not the run: a garbage run in progress is still the same run.
    [Fact]
    public void Forget_DropsTheReading_ButNotTheRunInProgress() {
        var rpm = new RpmReading("H0:pump");
        rpm.Take(1800, 1);
        rpm.Take(9000, 2);

        rpm.Forget();

        Assert.Null(rpm.ValueAt(2));
        Assert.Null(rpm.Take(9000, 3));
        Assert.Equal(Change(null, "H0:pump rpm recovered (1800)"), rpm.Take(1800, 4));
    }
}
