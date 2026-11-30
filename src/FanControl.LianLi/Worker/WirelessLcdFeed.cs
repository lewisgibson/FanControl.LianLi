#if ENABLE_LIGHTING
using System;
using FanControl.LianLi.Devices;

namespace FanControl.LianLi.Worker;

/// <summary>Host publishes a pair of already sampled values atomically; the USB loop renders from the cache.</summary>
internal sealed class WirelessLcdFeed {
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(3);
    private readonly object _gate = new object();
    private readonly WirelessLcdMetric _primary;
    private readonly WirelessLcdMetric _secondary;
    private DateTime _updated;
    private DateTime? _lastValid;
    private int? _first;
    private int? _second;

    public WirelessLcdFeed(Func<int?, int?, float, byte[]> render, bool clockLayout, bool animate, int? backlight,
        WirelessLcdMetric primary = WirelessLcdMetric.Temperature, WirelessLcdMetric secondary = WirelessLcdMetric.Temperature) {
        Render = render ?? throw new ArgumentNullException(nameof(render));
        ClockLayout = clockLayout;
        Animate = animate;
        Backlight = backlight;
        _primary = primary;
        _secondary = secondary;
    }

    public Func<int?, int?, float, byte[]> Render { get; }
    public bool ClockLayout { get; }
    public bool Animate { get; }
    public int? Backlight { get; }

    public void Publish(DateTime now, float? first, float? second) {
        lock (_gate) {
            _first = WirelessLcdReading.Display(first, _primary);
            _second = WirelessLcdReading.Display(second, _secondary);
            _updated = now;
            if (_first.HasValue || _second.HasValue) { _lastValid = now; }
        }
    }

    internal DateTime? LastValidSample {
        get { lock (_gate) { return _lastValid; } }
    }

    public void Read(DateTime now, out int? first, out int? second) {
        lock (_gate) {
            // Sampling can complete just after a render tick captures its comparison time.
            bool fresh = !ClockLayout && (now - _updated).Duration() <= Lifetime;
            first = fresh ? _first : null;
            second = fresh ? _second : null;
        }
    }
}
#endif
