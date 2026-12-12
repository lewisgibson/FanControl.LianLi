using System;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>Whether something that keeps happening is among the first three times in any hour, by the injected clock.</summary>
public sealed class RepeatWindowTests {
    private readonly FakeClock _clock = new FakeClock();

    [Fact]
    public void Constructor_RejectsAMissingClock()
        => Assert.Throws<ArgumentNullException>(() => new RepeatWindow(null!));

    [Fact]
    public void Constructor_RejectsACountThatLogsNothing() {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RepeatWindow(_clock, 0));
        Assert.Throws<ArgumentNullException>(() => new RepeatWindow(null!, 1));
    }

    // A line final for its run that can come again at the next (a wireless device's look given up on)
    // is logged once an hour.
    [Fact]
    public void OneAnHour_LogsTheFirst_ThenNothingUntilAnHourHasPassed() {
        var window = new RepeatWindow(_clock, 1);

        Assert.True(window.IsLogged());
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(window.IsLogged());
        _clock.Advance(TimeSpan.FromMinutes(59));
        Assert.False(window.IsLogged()); // an hour after the first, but a minute after the last
        _clock.Advance(RepeatWindow.Window);
        Assert.True(window.IsLogged());
    }

    [Fact]
    public void TheFirstThreeInAnHour_AreLogged_AndTheFourthIsNot() {
        var window = new RepeatWindow(_clock);

        Assert.True(window.IsLogged());
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(window.IsLogged());
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(window.IsLogged());
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(window.IsLogged());
    }

    [Fact]
    public void TheCountSlides_SoOneIsLoggedAgainOnceFewerThanThreeAreInTheHourBeforeIt() {
        var window = new RepeatWindow(_clock);
        Assert.True(window.IsLogged()); // 0:00
        _clock.Advance(TimeSpan.FromMinutes(20));
        Assert.True(window.IsLogged()); // 0:20
        _clock.Advance(TimeSpan.FromMinutes(20));
        Assert.True(window.IsLogged()); // 0:40
        _clock.Advance(TimeSpan.FromMinutes(19));
        Assert.False(window.IsLogged()); // 0:59: three in the hour before

        _clock.Advance(TimeSpan.FromMinutes(20));
        Assert.False(window.IsLogged()); // 1:19: 0:20, 0:40 and 0:59 are inside the hour before
        _clock.Advance(TimeSpan.FromMinutes(21));
        Assert.True(window.IsLogged()); // 1:40: only 0:59 and 1:19 are
    }

    [Fact]
    public void AClockThatSteppedBack_MakesItLoggedAgain() {
        var window = new RepeatWindow(_clock);
        Assert.True(window.IsLogged());
        Assert.True(window.IsLogged());
        Assert.True(window.IsLogged());

        _clock.Advance(TimeSpan.FromMinutes(-5));

        Assert.True(window.IsLogged());
    }
}
