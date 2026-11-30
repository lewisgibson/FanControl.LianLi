#if ENABLE_LIGHTING
using System;

namespace FanControl.LianLi.Devices;

internal enum WirelessLcdDesign { Gauge, Numeric, DualRing, Dial, Halo, Segments, Clock, Pair, Picture }

/// <summary>Software artwork options for the wireless LCD. Brightness scales pixels in the image.</summary>
internal sealed class WirelessLcdAppearance {
    public static WirelessLcdAppearance Default { get; } = new WirelessLcdAppearance(100, 0, true, "CPU");

    public WirelessLcdAppearance(int brightness, int rotation, bool showGauge, string label) {
        Validate(brightness, rotation, label);
        Brightness = brightness;
        Rotation = rotation;
        Design = showGauge ? WirelessLcdDesign.Gauge : WirelessLcdDesign.Numeric;
        Label = label;
    }

    public WirelessLcdAppearance(int brightness, int rotation, WirelessLcdDesign design, string label) {
        Validate(brightness, rotation, label);
        if (!Enum.IsDefined(typeof(WirelessLcdDesign), design)) {
            throw new ArgumentOutOfRangeException(nameof(design));
        }
        Brightness = brightness;
        Rotation = rotation;
        Design = design;
        Label = label;
    }

    private static void Validate(int brightness, int rotation, string label) {
        if (brightness < 0 || brightness > 100) {
            throw new ArgumentOutOfRangeException(nameof(brightness));
        }
        if (rotation < 0 || rotation >= 360 || rotation % 90 != 0) {
            throw new ArgumentOutOfRangeException(nameof(rotation));
        }
        if (string.IsNullOrWhiteSpace(label) || label.Length > 16 || label.IndexOf('\r') >= 0 || label.IndexOf('\n') >= 0) {
            throw new ArgumentException("Use a one-line LCD label of 1–16 characters.", nameof(label));
        }
    }

    public int Brightness { get; }
    public int Rotation { get; }
    public WirelessLcdDesign Design { get; }
    public bool ShowGauge => Design != WirelessLcdDesign.Numeric && Design != WirelessLcdDesign.Clock && Design != WirelessLcdDesign.Pair && Design != WirelessLcdDesign.Picture;
    public string Label { get; }

    public int Scale(int argb) {
        int red = ScaleChannel(argb >> 16);
        int green = ScaleChannel(argb >> 8);
        return (argb & unchecked((int)0xFF000000)) | (red << 16) | (green << 8) | ScaleChannel(argb);
    }

    private int ScaleChannel(int value) => ((value & 255) * Brightness + 50) / 100;
}
#endif
