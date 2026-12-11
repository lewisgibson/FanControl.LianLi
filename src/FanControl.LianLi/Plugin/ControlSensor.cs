using System;
using FanControl.LianLi.Devices;
using FanControl.Plugins;

namespace FanControl.LianLi.Plugin;

/// <summary>
/// Writable control for one channel. <see cref="Set"/> only passes the target to
/// the controller's in-memory state and, when it changed, wakes the worker so the
/// USB write happens at once instead of at the next tick; <see cref="Reset"/>
/// releases the channel so the keepalive stops asserting it. Its id is distinct
/// from the matching fan sensor's to avoid a registry collision. The control of a
/// fan group keyed on an RF address also keeps its target in the shared state
/// (<see cref="WirelessProcessState.ChainTarget"/>): the group may be a FLEX chain
/// with two possible drivers, and this control, the one FanControl has for it, may
/// be on a stand-in for a receiver that cannot be reached, which is when the other
/// driver has to be told this way. It names the fan sensor whose reading stands for it,
/// which FanControl reads once, when the control is registered.
/// </summary>
internal sealed class ControlSensor : IPluginControlSensor2 {
    private readonly IFanDevice _controller;
    private readonly int _channel;
    private readonly Action _changed;
    private readonly WirelessProcessState _chains;
    private readonly string? _chain;
    private float? _commanded;

    public ControlSensor(IFanDevice controller, int channel, Action changed, WirelessProcessState chains, string? pairedFanSensorId) {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _channel = channel;
        _changed = changed ?? throw new ArgumentNullException(nameof(changed));
        _chains = chains ?? throw new ArgumentNullException(nameof(chains));
        ChannelDescriptor descriptor = controller.Describe(channel);
        Id = descriptor.ControlId;
        Name = descriptor.ControlName;
        _chain = WirelessSensorIds.TryChainAddress(Id);
        PairedFanSensorId = pairedFanSensorId;
    }

    public string Id { get; }

    public string Name { get; }

    public float? Value { get; private set; }

    // FanControl's own identifier of the fan sensor whose reading stands for this control: the
    // plugin's name, a slash and that sensor's id, which is how FanControl identifies a plugin's
    // sensor. FanControl reads it once, when the control is registered, and pairs the two unless the
    // user has paired the control themselves. Null when no such reading is registered, which
    // FanControl takes as no pairing.
    public string? PairedFanSensorId { get; }

    public void Update() => Value = _commanded;

    // FanControl calls Set every update with whatever its curve says, usually the same value, so
    // the worker is only woken for a duty that differs from the last one. The duty is the whole
    // percent sent to the device, rounded to the nearest (half away from zero), since every device
    // takes a whole percent: a curve asking for 0.6% means a turning fan, not a stopped one. A curve
    // moving from 43.6 to 44.2 changes nothing to send, and waking for it would only poll every
    // controller early. A value outside 0-100 is held to it, so no fraction below zero reads as the
    // "released" duty (-1); a NaN says nothing about what to send, so it is ignored and the last
    // target stays.
    public void Set(float val) {
        if (float.IsNaN(val)) {
            return;
        }

        int duty = ToDuty(val);
        _controller.SetTarget(_channel, duty);
        if (_chain != null) {
            _chains.SetChainTarget(_chain, duty);
        }

        bool changed = _commanded is not float previous || ToDuty(previous) != duty;
        _commanded = val;
        if (changed) {
            _changed();
        }
    }

    private static int ToDuty(float value)
        => value <= 0 ? 0 : value >= 100 ? 100 : (int)Math.Round(value, MidpointRounding.AwayFromZero);

    public void Reset() {
        _controller.ReleaseChannel(_channel);
        if (_chain != null) {
            _chains.ReleaseChainTarget(_chain);
        }

        _commanded = null;
    }
}
