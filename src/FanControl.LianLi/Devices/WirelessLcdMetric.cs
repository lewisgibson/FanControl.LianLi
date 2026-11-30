#if ENABLE_LIGHTING
using System;
using System.Globalization;

namespace FanControl.LianLi.Devices;

internal enum WirelessLcdMetric { Temperature, RPM, Control, UsagePercent, Frequency, Voltage, Power, Data }

internal static class WirelessLcdReading {
    public static bool TryMetric(string? name, out WirelessLcdMetric metric) =>
        Enum.TryParse(name, true, out metric) && string.Equals(metric.ToString(), name, StringComparison.OrdinalIgnoreCase)
        && Enum.IsDefined(typeof(WirelessLcdMetric), metric);

    // Keep whole wire-visible values for comparisons, including the precision shown for volts and watts.
    public static int? Display(float? sample, WirelessLcdMetric metric) {
        if (metric == WirelessLcdMetric.Temperature) {
            return WirelessLcdGauge.DisplayTemperature(sample);
        }
        if (sample is not float value || float.IsNaN(value) || float.IsInfinity(value)
            || ((metric == WirelessLcdMetric.Control || metric == WirelessLcdMetric.UsagePercent) && (value < 0 || value > 100))
            || (metric == WirelessLcdMetric.RPM && value < 0)) {
            return null;
        }
        double rounded = Math.Round((double)value * Precision(metric), MidpointRounding.AwayFromZero);
        return rounded >= int.MinValue && rounded <= int.MaxValue ? (int)rounded : (int?)null;
    }

    private static int Precision(WirelessLcdMetric metric) => metric == WirelessLcdMetric.Voltage ? 1000
        : metric == WirelessLcdMetric.Power || metric == WirelessLcdMetric.Data ? 10 : 1;

    public static string Label(int? reading, WirelessLcdMetric metric) {
        if (!reading.HasValue) {
            return "—";
        }
        string unit;
        switch (metric) {
            case WirelessLcdMetric.Temperature: return WirelessLcdGauge.Label(reading);
            case WirelessLcdMetric.Control:
            case WirelessLcdMetric.UsagePercent: unit = "%"; break;
            case WirelessLcdMetric.RPM: unit = " RPM"; break;
            case WirelessLcdMetric.Voltage: unit = " V"; break;
            case WirelessLcdMetric.Power: unit = " W"; break;
            case WirelessLcdMetric.Frequency: unit = " MHz"; break;
            default: unit = string.Empty; break; // Data providers can use different units.
        }
        return ((double)reading.Value / Precision(metric)).ToString("0.###", CultureInfo.InvariantCulture) + unit;
    }
}
#endif
