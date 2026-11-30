#if ENABLE_LIGHTING
using System;
using System.Globalization;

namespace FanControl.LianLi.Devices;

/// <summary>Normalizes editable RGB hexadecimal colors for profiles and the LCD.</summary>
internal static class LightingColor {
    public static int Parse(string value) {
        if (!TryParse(value, out int color)) {
            throw new FormatException("Enter a hexadecimal color such as #A1C4FF.");
        }
        return color;
    }

    public static bool TryParse(string value, out int color) {
        string hex = value.Trim();
        if (hex.StartsWith("#", StringComparison.Ordinal)) {
            hex = hex.Substring(1);
        }
        color = 0;
        return hex.Length == 6 && int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out color);
    }

    public static string Format(int rgb) => "#" + (rgb & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture);
}
#endif
