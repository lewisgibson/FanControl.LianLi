#if ENABLE_LIGHTING
using System;
using System.Globalization;

namespace FanControl.LianLi.Devices;

/// <summary>The display value and its geometry, independent of the Windows JPEG encoder.</summary>
internal static class WirelessLcdGauge {
    /// <summary>Convert the host's Celsius sample into a whole-degree display, or show it as unavailable.</summary>
    public static int? DisplayTemperature(float? sample)
        => sample is float value && value >= 0 && value <= 150
            ? (int)Math.Round(value, MidpointRounding.AwayFromZero)
            : (int?)null;

    /// <summary>The value at the center of the gauge.</summary>
    public static string Label(int? temperature)
        => temperature is int degrees ? degrees.ToString(CultureInfo.InvariantCulture) + "°C" : "—";

    /// <summary>Clockwise degrees from twelve o'clock, scaling 0–100 °C over one revolution.</summary>
    public static float Sweep(int? temperature) => Math.Min(temperature.GetValueOrDefault(), 100) * 3.6f;

    /// <summary>Use intermediate frames only when a valid arc moves by more than one degree Celsius.</summary>
    public static int FrameCount(int? previous, int? temperature) {
        if (!previous.HasValue || !temperature.HasValue) {
            return 1;
        }

        int change = Math.Abs(Math.Min(previous.Value, 100) - Math.Min(temperature.Value, 100));
        return Math.Max(1, Math.Min(change, 4));
    }

    /// <summary>Ease the arc between two readings while the text already shows the new reading.</summary>
    public static float ArcBetween(int? previous, int? temperature, float progress) {
        float start = Sweep(previous);
        float eased = progress * progress * (3 - 2 * progress);
        return start + ((Sweep(temperature) - start) * eased);
    }
}
#endif
