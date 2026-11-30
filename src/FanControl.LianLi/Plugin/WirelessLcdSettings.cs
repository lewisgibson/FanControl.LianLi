#if ENABLE_LIGHTING
using System;
using System.Globalization;
using System.IO;
using FanControl.LianLi.Devices;

namespace FanControl.LianLi.Plugin;

/// <summary>Opt-in LCD settings: a FanControl sensor ID and an optional RGB color.</summary>
internal sealed class WirelessLcdSettings {
    public WirelessLcdSettings(string sensorId, int? argb, WirelessLcdAppearance appearance,
        WirelessLcdMetric metric = WirelessLcdMetric.Temperature, string? secondSensor = null, WirelessLcdMetric secondMetric = WirelessLcdMetric.Temperature,
        string secondLabel = "GPU", int? backlight = null, string? pictureId = null) {
        Appearance = appearance ?? throw new ArgumentNullException(nameof(appearance));
        ValidateSensor(sensorId);
        if (secondSensor != null) {
            ValidateSensor(secondSensor);
        }
        if (backlight < 0 || backlight > 100 || string.IsNullOrWhiteSpace(secondLabel) || secondLabel.Length > 16
            || secondLabel.IndexOf('\r') >= 0 || secondLabel.IndexOf('\n') >= 0) {
            throw new FormatException("Invalid second label or panel backlight.");
        }
        if (appearance.Design == WirelessLcdDesign.Pair && secondSensor is null) {
            throw new FormatException("Choose the second sensor for the two-reading layout.");
        }
        if (metric != WirelessLcdMetric.Temperature && appearance.ShowGauge) {
            throw new FormatException("Select the numeric or two-reading layout for this sensor.");
        }
        if (appearance.Design == WirelessLcdDesign.Picture && (pictureId is null || !WirelessLcdPanelId.IsValid(pictureId))) {
            throw new FormatException("Choose a picture for the LCD.");
        }
        PictureId = pictureId;
        Metric = metric;
        SecondSensor = secondSensor;
        SecondMetric = secondMetric;
        SecondLabel = secondLabel;
        Backlight = backlight;
        SensorId = sensorId;
        Argb = argb;
    }

    private static void ValidateSensor(string id) {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 200 || id.IndexOf('\r') >= 0 || id.IndexOf('\n') >= 0) {
            throw new FormatException("Enter a one-line FanControl sensor ID.");
        }
    }

    public string SensorId { get; }
    public WirelessLcdMetric Metric { get; }
    public string? SecondSensor { get; }
    public WirelessLcdMetric SecondMetric { get; }
    public string SecondLabel { get; }
    public int? Backlight { get; }
    public string? PictureId { get; }

    /// <summary>Opaque custom color for the arc and labels, or null for the built-in colors.</summary>
    public int? Argb { get; }
    public WirelessLcdAppearance Appearance { get; }

    public static WirelessLcdSettings Parse(string text) {
        using var lines = new StringReader(text);
        string? id = lines.ReadLine()?.Trim();
        if (id is null || id.Length == 0) {
            throw new InvalidDataException("The LCD settings must start with a temperature sensor ID.");
        }

        int? color = null;
        string? hex = lines.ReadLine()?.Trim();
        if (hex != null && hex.Length > 0) {
            if (hex.Length != 7 || hex[0] != '#'
                || !int.TryParse(hex.Substring(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rgb)) {
                throw new InvalidDataException("The optional LCD color must be written as #RRGGBB.");
            }

            color = unchecked((int)0xFF000000) | rgb;
        }

        int brightness = 100;
        int rotation = 0;
        WirelessLcdDesign design = WirelessLcdDesign.Gauge;
        string label = "CPU";
        WirelessLcdMetric metric = WirelessLcdMetric.Temperature;
        WirelessLcdMetric secondMetric = WirelessLcdMetric.Temperature;
        string? secondSensor = null;
        string? pictureId = null;
        string secondLabel = "GPU";
        int? backlight = null;
        string? item;
        while ((item = lines.ReadLine()) != null) {
            int separator = item.IndexOf('=');
            if (separator <= 0) {
                throw new InvalidDataException("Invalid LCD option.");
            }
            string value = item.Substring(separator + 1).Trim();
            switch (item.Substring(0, separator)) {
                case "brightness": brightness = ReadInt(value); break;
                case "rotation": rotation = ReadInt(value); break;
                case "design": design = ReadDesign(value); break;
                case "label": label = value; break;
                case "metric": metric = ReadMetric(value); break;
                case "second": secondSensor = value; break;
                case "secondMetric": secondMetric = ReadMetric(value); break;
                case "secondLabel": secondLabel = value; break;
                case "backlight": backlight = ReadInt(value); break;
                case "picture": pictureId = value; break;
                default: throw new InvalidDataException("Unknown LCD option.");
            }
        }

        try {
            return new WirelessLcdSettings(id, color, new WirelessLcdAppearance(brightness, rotation, design, label),
                metric, secondSensor, secondMetric, secondLabel, backlight, pictureId);
        } catch (ArgumentException ex) {
            throw new InvalidDataException("Invalid LCD appearance.", ex);
        }
    }

    public string Serialize() {
        string color = Argb.HasValue ? LightingColor.Format(Argb.Value) : string.Empty;
        string text = string.Format(CultureInfo.InvariantCulture, "{0}\n{1}\nbrightness={2}\nrotation={3}\ndesign={4}\nlabel={5}\n",
            SensorId, color, Appearance.Brightness, Appearance.Rotation, Appearance.Design.ToString().ToLowerInvariant(), Appearance.Label);
        if (Metric != WirelessLcdMetric.Temperature) {
            text += "metric=" + Metric + "\n";
        }
        if (SecondSensor != null) {
            text += "second=" + SecondSensor + "\nsecondMetric=" + SecondMetric + "\nsecondLabel=" + SecondLabel + "\n";
        }
        if (Appearance.Design == WirelessLcdDesign.Picture) {
            text += "picture=" + PictureId + "\n";
        }
        return Backlight is int level ? text + "backlight=" + level.ToString(CultureInfo.InvariantCulture) + "\n" : text;
    }

    private static WirelessLcdDesign ReadDesign(string text) {
        if (Enum.TryParse(text, true, out WirelessLcdDesign design) && Enum.IsDefined(typeof(WirelessLcdDesign), design) && string.Equals(text, design.ToString(), StringComparison.OrdinalIgnoreCase)) {
            return design;
        }
        throw new InvalidDataException("Invalid LCD design.");
    }

    private static WirelessLcdMetric ReadMetric(string text) => WirelessLcdReading.TryMetric(text, out WirelessLcdMetric result)
        ? result : throw new InvalidDataException("Invalid LCD sensor type.");

    private static int ReadInt(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
        ? parsed : throw new InvalidDataException("Invalid numeric LCD option.");
}
#endif
