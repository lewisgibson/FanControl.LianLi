using System;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Transport;
using FanControl.LianLi.Worker;
using Xunit;

namespace FanControl.LianLi.Tests.Logging;

/// <summary>
/// The log-volume numbers of operational-awareness.md: three runs an hour and one hour, the same in
/// every layer that counts them.
/// </summary>
public sealed class LogVolumeTests {
    [Fact]
    public void Hour_IsOneHour_OnBothClocks() {
        Assert.Equal(TimeSpan.FromHours(1), LogVolume.Hour);
        Assert.Equal(3_600_000L, LogVolume.HourMilliseconds);
        Assert.Equal(3, LogVolume.RunsLoggedPerHour);
    }

    [Fact]
    public void EveryLayer_CountsTheSameNumbers() {
        Assert.Equal(LogVolume.RunsLoggedPerHour, RepeatWindow.LoggedPerHour);
        Assert.Equal(LogVolume.RunsLoggedPerHour, ReopenSchedule.LoggedPerHour);
        Assert.Equal(LogVolume.Hour, RepeatWindow.Window);
        Assert.Equal(LogVolume.HourMilliseconds, ReopenSchedule.RepeatWindowMilliseconds);
        Assert.Equal(LogVolume.HourMilliseconds, BoundedDeviceCallRunner.SummaryIntervalMilliseconds);
        Assert.Equal(PolledReading.LifetimePolls, ControllerLoop.ForgetReadingsAfterFailedPolls);
    }
}
