#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;

namespace FanControl.LianLi.Protocol;

/// <summary>Renders on-device RGB loops for a TL Wireless LED or LCD group.</summary>
internal static class TlRgbEffect {
    public const int LedsPerFan = 26;
    private const int Side = LedsPerFan / 2;
    public const int AnimationFrames = 24;

    /// <summary>Encode a local scene into the receiver's compressed, repeatable frame payload.</summary>
    public static WirelessSavedEffect Render(string mode, int color, int brightness, int speed, bool reverse, int fans, int? secondary = null, IReadOnlyList<int?>? pixels = null) {
        if (fans < 1 || fans > WirelessProtocol.SlotsPerGroup) {
            throw new ArgumentOutOfRangeException(nameof(fans));
        }

        int leds = fans * LedsPerFan;
        var preset = TlRgbMode.Find(mode);
        if (preset is null || !preset.Native) {
            throw new ArgumentException("Unknown TL Wireless RGB effect.", nameof(mode));
        }
        reverse &= preset.Direction;
        int frames = preset.Animated && brightness != 0 ? AnimationFrames : 1;
        int interval = frames == 1 ? 1000 : 200 - speed * 175 / 100;
        var bytes = new byte[frames * leds * 3];
        for (int frame = 0; frame < frames; frame++) {
            WriteFrame(bytes, frame * leds * 3, frame / (double)frames, preset, color, secondary ?? color, brightness, reverse, fans, pixels);
        }

        byte[] data = TinyUzRgbEncoder.Encode(bytes);
        uint hash = 2166136261;
        foreach (byte item in data) {
            hash = unchecked((hash ^ item) * 16777619);
        }

        hash = unchecked((hash ^ (uint)interval) * 16777619);
        hash = unchecked((hash ^ (uint)(frames * 256 + leds)) * 16777619);
        // Reserve the high bit so a receiver cannot misread an ID byte as a receiver slot.
        byte[] index = { (byte)((hash >> 24) | 0x80), (byte)(hash >> 16), (byte)(hash >> 8), (byte)hash };
        return new WirelessSavedEffect(data, index, frames, 0, (byte)leds, interval, 0);
    }

    /// <summary>Render two rows of pixels in physical strip order for an editor frame, without compression or USB I/O.</summary>
    public static byte[] Preview(TlRgbMode mode, int color, int secondary, int brightness, bool reverse, int fans, IReadOnlyList<int?>? pixels, int frame) {
        if (fans < 1 || fans > WirelessProtocol.SlotsPerGroup || frame < 0 || frame >= AnimationFrames || !mode.Native) {
            throw new ArgumentException("Invalid TL preview.");
        }
        var wire = new byte[fans * LedsPerFan * 3];
        WriteFrame(wire, 0, mode.Animated ? frame / (double)AnimationFrames : 0, mode, color, secondary, brightness, reverse && mode.Direction, fans, pixels);
        var rows = new byte[wire.Length];
        for (int fan = 0; fan < fans; fan++) {
            Buffer.BlockCopy(wire, fan * LedsPerFan * 3, rows, fan * Side * 3, Side * 3);
            Buffer.BlockCopy(wire, (fan * LedsPerFan + Side) * 3, rows, (fans + fan) * Side * 3, Side * 3);
        }
        return rows;
    }

    private static void WriteFrame(byte[] bytes, int offset, double time, TlRgbMode mode, int color, int secondary, int brightness,
        bool reverse, int fans, IReadOnlyList<int?>? pixels) {
        for (int led = 0; led < fans * LedsPerFan; led++) {
            // Both sides of each TL fan share the same 13-position path.
            int position = (led / LedsPerFan * Side) + (led % Side);
            double phase = (reverse ? -position : position) / (double)(fans * Side) - time;
            double level = Level(mode.Id, phase, time) * brightness / 100;
            int pixel = Pixel(mode.Id, color, secondary, led, position, fans * Side, phase, time, reverse);
            if (mode.Id == "pixels" && pixels != null && led < pixels.Count) {
                pixel = pixels[led] ?? color;
            }
            int at = offset + led * 3;
            bytes[at] = Scale(pixel >> 16, level);
            bytes[at + 1] = Scale(pixel >> 8, level);
            bytes[at + 2] = Scale(pixel, level);
        }
    }

    private static double Level(string mode, double phase, double time) {
        switch (mode) {
            case "off":
                return 0;
            case "breathe":
                return 0.12 + 0.88 * Wave(time);
            case "wave":
                return Math.Round((0.12 + 0.88 * Wave(phase)) * 8) / 8;
            case "chase":
                double distance = Math.Abs(phase - Math.Round(phase));
                return distance < 0.09 ? 1 : distance < 0.19 ? 0.38 : 0.07;
            default:
                return 1;
        }
    }

    private static int Pixel(string mode, int color, int secondary, int led, int position, int width, double phase, double time, bool reverse) {
        double x = (reverse ? width - position - 1 : position) / (double)(width - 1);
        switch (mode) {
            case "split":
                bool firstSide = led % LedsPerFan < Side;
                return firstSide != reverse ? color : secondary;
            case "gradient":
                double fraction = position / (double)(width - 1);
                return Blend(color, secondary, reverse ? 1 - fraction : fraction);
            case "rainbow":
                return Spectrum(phase);
            case "morph":
                return Spectrum(time);
            case "runway":
                return Fraction(x * 4 - time) < 0.4 ? color : secondary;
            case "meteor":
                return Blend(secondary, color, Math.Pow(Fraction(x - time), 5));
            case "cycle":
                return Blend(color, secondary, Wave(time));
            case "stagger":
                return Fraction(x * 2 - time + (led % LedsPerFan < Side ? 0 : 0.5)) < 0.5 ? color : secondary;
            case "tide":
                return Blend(secondary, color, Math.Min(1, Math.Max(0, (Wave(time) - x) * 5 + 0.5)));
            case "mix":
                return Blend(color, secondary, Wave(x - time));
            case "bars":
                double height = Wave(time + (led / LedsPerFan) * 0.25);
                return Fraction(x * 3) <= height ? color : secondary;
            case "door":
                return Math.Abs(x - 0.5) * 2 < Wave(time) ? color : secondary;
            case "ribbon":
                return Blend(color, secondary, Fraction(x - time));
            case "ripple":
                return Blend(secondary, color, Wave(Math.Abs(2 * x - 1) * 2 - time));
            case "reflect":
                return Blend(secondary, color, Peak(Math.Abs(2 * x - 1), Wave(time), 0.25));
            case "tails":
                double tail = Fraction(x - time) * 2;
                return Blend(0, tail < 1 ? color : secondary, Math.Pow(Fraction(tail), 3));
            case "paint":
                return x <= time ? color : secondary;
            case "bounce":
                return Blend(secondary, color, Peak(x, Math.Abs(2 * time - 1), 0.22));
            case "stack":
                double tier = Math.Floor(time * 6) / 6;
                return x <= tier || Math.Abs(x - (1 - Fraction(time * 6) * (1 - tier))) < 0.065 ? color : secondary;
            case "cover":
                return Fraction(x * 2) <= time ? color : secondary;
            case "race":
                return Blend(Blend(0, color, Math.Pow(Fraction(x - time), 4)), secondary, Math.Pow(Fraction(x - 2 * time), 7));
            case "shuffle":
                return Noise(led, (int)(time * 6)) < 0.5 ? color : secondary;
            case "weave":
                double side = led % LedsPerFan < Side ? x : 1 - x;
                return Blend(color, secondary, Wave(side * 2 - time));
            case "shower":
                return Blend(0, Spectrum(x - time), Math.Pow(Fraction(x * 3 - time), 3));
            case "collide":
                return Blend(0, x < 0.5 ? color : secondary, Peak(Math.Abs(2 * x - 1), 1 - time, 0.35));
            case "spark":
                return Blend(secondary, color, Math.Pow(Wave(x - time), 8) * (0.25 + 0.75 * Wave(5 * x + 3 * time)));
            case "prism":
                return Spectrum(Math.Abs(2 * x - 1) + time + (led % LedsPerFan < Side ? 0 : 0.5));
            case "twinkle":
                return Blend(secondary, color, Math.Pow(Wave(Noise(led, 0) + time), 8));
            default:
                return color;
        }
    }

    private static readonly int[] Rainbow = { 0xFF0000, 0xFFFF00, 0x00FF00, 0x00FFFF, 0x0000FF, 0xFF00FF };

    private static double Fraction(double value) => value - Math.Floor(value);

    private static double Peak(double position, double center, double radius) => Math.Max(0, 1 - Math.Abs(position - center) / radius);

    private static int Spectrum(double phase) {
        double hue = Fraction(phase) * Rainbow.Length;
        int left = (int)hue % Rainbow.Length;
        return Blend(Rainbow[left], Rainbow[(left + 1) % Rainbow.Length], Fraction(hue));
    }

    // Integer mixing gives each pixel a repeatable phase without a random source or clock.
    private static double Noise(int led, int step) {
        uint seed = (uint)(led + 1 + step * 107);
        uint mixed = unchecked((seed ^ (seed >> 12)) * 0x9E3779B1u);
        return (mixed ^ (mixed >> 16)) / 4294967296d;
    }

    private static int Blend(int a, int b, double fraction) =>
        (BlendComponent(a >> 16, b >> 16, fraction) << 16) |
        (BlendComponent(a >> 8, b >> 8, fraction) << 8) |
        BlendComponent(a, b, fraction);

    private static int BlendComponent(int a, int b, double fraction) => (int)Math.Round((a & 255) * (1 - fraction) + (b & 255) * fraction);

    private static double Wave(double phase) => (1 + Math.Cos(phase * Math.PI * 2)) / 2;

    private static byte Scale(int component, double level) => (byte)Math.Round((component & 0xFF) * level);
}
#endif
