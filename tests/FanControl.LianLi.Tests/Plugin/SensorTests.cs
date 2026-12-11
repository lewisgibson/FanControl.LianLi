using System;
using System.Collections.Generic;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using FanControl.Plugins;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public class SensorTests {
    private static (FanController controller, FakeDeviceTransport transport) NewController() {
        var transport = new FakeDeviceTransport();
        var controller = new FanController(0, transport, new SlProtocol(), new bool[4], new FakeClock(), new FakeLogger());
        return (controller, transport);
    }

    [Fact]
    public void ControlSensor_Set_DrivesTargetAndPublishesValue() {
        var (controller, transport) = NewController();
        var control = new ControlSensor(controller, 0, () => { }, new WirelessProcessState(), null);

        control.Set(50);
        transport.Clear();
        controller.ApplyPending();

        // SL is a v1 family: duty 50 is sent raw as byte 50, as a feature report.
        Assert.Equal(new byte[] { 224, 32, 0, 50 }, transport.Features[1]);

        control.Update();
        Assert.Equal(50f, control.Value);
    }

    [Fact]
    public void ControlSensor_Reset_ReleasesChannelAndClearsValue() {
        var (controller, transport) = NewController();
        var control = new ControlSensor(controller, 0, () => { }, new WirelessProcessState(), null);
        control.Set(50);
        controller.ApplyPending();

        control.Reset();
        control.Update();
        Assert.Null(control.Value);

        transport.Clear();
        controller.ApplyPending();
        Assert.Empty(transport.Features); // released channel is no longer asserted
    }

    [Fact]
    public void FanSensor_Update_PublishesDecodedRpm() {
        var (controller, transport) = NewController();
        var buffer = new byte[65];
        buffer[1] = 0x0A; // ch0 high
        buffer[2] = 0x28; // ch0 low -> 2600
        transport.InputReport = buffer;
        controller.PollRpm();

        var fan = new FanSensor(controller, 0);
        fan.Update();

        Assert.Equal(2600f, fan.Value);
    }

    [Fact]
    public void ControlAndFanSensor_HaveDistinctIds() {
        var (controller, _) = NewController();
        var control = new ControlSensor(controller, 0, () => { }, new WirelessProcessState(), null);
        var fan = new FanSensor(controller, 0);

        Assert.NotEqual(control.Id, fan.Id);
    }

    [Fact]
    public void TemperatureSensor_PublishesTheCachedReading() {
        var device = new FakeFanDevice(new[] { "ctl/0" }, new[] { "LianLi/w0/coolant/temp" });
        var sensor = new TemperatureSensor(device, 0);

        Assert.Equal("LianLi/w0/coolant/temp", sensor.Id);
        Assert.Equal("LianLi/w0/coolant/temp", sensor.Name);
        Assert.Null(sensor.Value); // nothing read yet

        device.SetTemperature(0, 31.5f);
        sensor.Update();

        Assert.Equal(31.5f, sensor.Value);
    }

    [Fact]
    public void TemperatureSensor_NullSource_Throws()
        => Assert.Throws<ArgumentNullException>(() => new TemperatureSensor(null!, 0));

    [Fact]
    public void ControlAndFanSensor_CarryTheControllersNames() {
        var (controller, _) = NewController();
        ChannelDescriptor descriptor = controller.Describe(0);

        Assert.Equal(descriptor.ControlName, new ControlSensor(controller, 0, () => { }, new WirelessProcessState(), null).Name);
        Assert.Equal(descriptor.RpmName, new FanSensor(controller, 0).Name);
    }

    [Fact]
    public void ControlSensor_WakesTheWorkerOnlyWhenTheTargetChanges() {
        var (controller, _) = NewController();
        int wakes = 0;
        var control = new ControlSensor(controller, 0, () => wakes++, new WirelessProcessState(), null);

        control.Set(40);
        control.Set(40); // FanControl re-sends the same value every update
        control.Set(55);

        Assert.Equal(2, wakes);
    }

    [Fact]
    public void ControlSensor_DoesNotWakeTheWorker_ForAFractionThatLeavesTheDutyTheSame() {
        var (controller, _) = NewController();
        int wakes = 0;
        var control = new ControlSensor(controller, 0, () => wakes++, new WirelessProcessState(), null);

        control.Set(43.6f);
        control.Set(44.2f); // both 44% to the device
        Assert.Equal(1, wakes);
        control.Update();
        Assert.Equal(44.2f, control.Value);

        control.Set(44.6f);
        Assert.Equal(2, wakes);

        control.Reset();
        control.Set(44.6f); // driven again after a release
        Assert.Equal(3, wakes);
    }

    // Every device takes a whole percent, so a curve's fraction is rounded to the nearest, half away
    // from zero: 0.6% keeps a start/stop fan turning, where cutting it off would stop it.
    [Theory]
    [InlineData(0.4f, 0)]
    [InlineData(0.5f, 1)]
    [InlineData(0.6f, 1)]
    [InlineData(49.5f, 50)]
    [InlineData(99.4f, 99)]
    [InlineData(99.6f, 100)]
    [InlineData(-0.6f, 0)] // held at 0, not the "released" -1
    [InlineData(-1.2f, 0)]
    [InlineData(100.5f, 100)]
    [InlineData(float.PositiveInfinity, 100)]
    [InlineData(float.NegativeInfinity, 0)]
    public void ControlSensor_Set_SendsTheDutyRoundedToTheNearestPercent(float requested, byte sent) {
        var (controller, transport) = NewController();
        var control = new ControlSensor(controller, 0, () => { }, new WirelessProcessState(), null);

        control.Set(requested);
        transport.Clear();
        controller.ApplyPending();

        Assert.Equal(new byte[] { 224, 32, 0, sent }, transport.Features[1]);
    }

    // A NaN says nothing about what to send: it is ignored, so the last target stays, nothing is
    // woken and the value shown is still the last one given.
    [Fact]
    public void ControlSensor_SetNaN_KeepsTheLastTarget() {
        var (controller, transport) = NewController();
        int wakes = 0;
        var control = new ControlSensor(controller, 0, () => wakes++, new WirelessProcessState(), null);
        control.Set(40f);

        control.Set(float.NaN);
        control.Update();
        transport.Clear();
        controller.ApplyPending();

        Assert.Equal(new byte[] { 224, 32, 0, 40 }, transport.Features[1]);
        Assert.Equal(1, wakes);
        Assert.Equal(40f, control.Value);
    }

    [Fact]
    public void ControlSensor_NullWake_Throws() {
        var (controller, _) = NewController();

        Assert.Throws<ArgumentNullException>(() => new ControlSensor(controller, 0, null!, new WirelessProcessState(), null));
    }

    // The control of a fan group keyed on an RF address keeps its target in the shared state as
    // well, for the chain's other driver; a wired channel's control does not.
    [Fact]
    public void ControlSensor_OfAFanGroup_KeepsItsTargetInTheSharedState_AndReleasesIt() {
        var state = new WirelessProcessState();
        var group = new FakeFanGroupDevice("LianLi/wa00000000001/ctl", "LianLi/wa00000000001/f0/fan");
        var control = new ControlSensor(group, 0, () => { }, state, null);

        control.Set(45);
        Assert.Equal(45, state.ChainTarget("a00000000001"));
        Assert.Equal(new[] { new KeyValuePair<int, int>(0, 45) }, group.Targets);

        control.Reset();
        Assert.Equal(-1, state.ChainTarget("a00000000001"));

        var (controller, _) = NewController();
        new ControlSensor(controller, 0, () => { }, state, null).Set(30);
        Assert.Equal(-1, state.ChainTarget("a00000000001"));
    }

    [Fact]
    public void ControlSensor_IsFanControlsPairingControl_AndPublishesThePairingItWasGiven() {
        var (controller, _) = NewController();

        var control = new ControlSensor(controller, 0, () => { }, new WirelessProcessState(), "Lian Li Uni/LianLi/0/ch0/fan");

        Assert.Equal("Lian Li Uni/LianLi/0/ch0/fan", Assert.IsAssignableFrom<IPluginControlSensor2>(control).PairedFanSensorId);
    }

    [Fact]
    public void ControlSensor_WithNoReadingRegistered_HasNoPairing() {
        var (controller, _) = NewController();

        var control = new ControlSensor(controller, 0, () => { }, new WirelessProcessState(), null);

        Assert.Null(Assert.IsAssignableFrom<IPluginControlSensor2>(control).PairedFanSensorId);
    }

    [Fact]
    public void ControlSensor_NullSharedState_Throws() {
        var (controller, _) = NewController();

        Assert.Throws<ArgumentNullException>(() => new ControlSensor(controller, 0, () => { }, null!, null));
    }

    [Fact]
    public void FanSensor_NullController_Throws()
        => Assert.Throws<ArgumentNullException>(() => new FanSensor(null!, 0));

    [Fact]
    public void ControlSensor_NullController_Throws()
        => Assert.Throws<ArgumentNullException>(() => new ControlSensor(null!, 0, () => { }, new WirelessProcessState(), null));
}
