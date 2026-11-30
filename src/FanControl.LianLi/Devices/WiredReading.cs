using System;

namespace FanControl.LianLi.Devices;

/// <summary>A single wired sensor sample, accessed under its controller's lock.</summary>
internal struct WiredReading {
    // Thirty seconds matches the grace period of the normal one-second cooling poll. A fresh
    // sibling on the same controller or extra wakes for PWM changes must not renew this sample.
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private readonly DateTime _observedUtc;
    private float? _value;

    internal WiredReading(float value, DateTime observedUtc) {
        _value = value;
        _observedUtc = observedUtc;
    }

    internal float? Read(DateTime nowUtc) {
        if (ClockSpan.Since(nowUtc, _observedUtc) >= Lifetime) {
            _value = null;
        }

        return _value;
    }
}
