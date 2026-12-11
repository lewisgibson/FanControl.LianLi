using System;
using System.Collections.Generic;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

/// <summary>A remembered controller as it is saved, or only the index kept for one let go.</summary>
public sealed class StoredControllerTests {
    private static readonly DateTime Seen = new DateTime(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc);

    private static RememberedController Controller()
        => RememberedFixture.Of(
            new ControllerPlan(DeviceKind.UniFan, new LocatedDevice(0x0CF2, 0xA102, "p", null)),
            3,
            new[] { new ChannelDescriptor("LianLi/3/ch0/ctl", "n", "LianLi/3/ch0/fan", "n") },
            new[] { new FanSpeedDescriptor("LianLi/3/ch0/fan", "n") },
            Array.Empty<TemperatureDescriptor>(),
            Seen);

    [Fact]
    public void AController_KeepsEverySensor() {
        var stored = new StoredController("p", Controller(), Seen);

        Assert.False(stored.IsReservation);
        Assert.Equal(new[] { "LianLi/3/ch0/ctl", "LianLi/3/ch0/fan" }, stored.Controller.Ids);
    }

    [Fact]
    public void AsReservation_KeepsThePlanIndexAndTime_AndNoSensor() {
        StoredController kept = new StoredController("p", Controller(), Seen).AsReservation();

        Assert.True(kept.IsReservation);
        Assert.Equal(("p", 3, Seen), (kept.Key, kept.Controller.Index, kept.LastSeenUtc));
        Assert.Equal("p", kept.Controller.Plan.Key);
        Assert.Empty(kept.Controller.Ids);
    }

    [Fact]
    public void Shifted_MovesItsOwnTimeAndEverySensorsOn() {
        StoredController shifted = new StoredController("p", Controller(), Seen).Shifted(Seen.AddDays(1), Seen.AddDays(41));

        Assert.Equal(Seen.AddDays(40), shifted.LastSeenUtc);
        Assert.Equal(Seen.AddDays(40), shifted.Controller.LastSeenUtc("LianLi/3/ch0/ctl"));
        Assert.False(shifted.IsReservation);
    }

    // A last-seen time at the end of the calendar (a damaged file) moved on by the time not running
    // would throw out of the plugin's Initialize; it is taken as now instead.
    [Fact]
    public void Shifted_OfAControllerSeenAtTheEndOfTheCalendar_IsNow() {
        StoredController shifted = new StoredController("p", Controller(), DateTime.MaxValue).Shifted(Seen.AddDays(1), Seen.AddDays(41));

        Assert.Equal(Seen.AddDays(41), shifted.LastSeenUtc);
        Assert.Equal(Seen.AddDays(40), shifted.Controller.LastSeenUtc("LianLi/3/ch0/ctl"));
    }

    [Fact]
    public void RejectsMissingArguments() {
        Assert.Throws<ArgumentNullException>(() => new StoredController(null!, Controller(), Seen, isReservation: true));
        Assert.Throws<ArgumentNullException>(() => new StoredController("p", null!, Seen, isReservation: true));
    }
}
