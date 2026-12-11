#if ENABLE_LIGHTING
using System.Collections.Generic;

namespace FanControl.LianLi.Protocol;

/// <summary>
/// The per-family <see cref="UniFanLightingProfile"/> data that drives
/// <see cref="UniFanLightingEncoder"/>. Each profile captures one Uni fan family's apply order,
/// fan-quantity report layout, mode-to-wire table, frame-latch value, colour-expansion rule and
/// merge sequence, extracted from L-Connect. The default fan quantity is 3 per group for every
/// family, matching L-Connect's own controller default when no saved value is present.
/// </summary>
internal static class UniFanLightingProfiles
{
    // Every Uni fan family has four fan-speed groups and defaults each to three fans when the
    // saved quantity is absent or out of range (L-Connect's controller default).
    private const int QuantityGroups = 4;
    private static readonly int[] DefaultQuantity = { 3, 3, 3, 3 };

    // How each family enters merge mode, from its device class in L-Connect. The SL's StartMerge is
    // an 8-byte report on register 0x33 whose tail names the four groups in order and ends in 8; the
    // AL's merge command is register 0x43 written 1 (0 leaves merge mode). The v2 families have no
    // such report: their merge effects are distinct effect bytes, and they carry a merge-order
    // register (0x63) instead, written {group order, 8} on every start and resume.
    private static readonly byte[] SlStartMerge = { 0xE0, 0x10, 0x33, 0, 1, 2, 3, 8 };
    private static readonly byte[] AlMergeOn = { 0xE0, 0x10, 0x43, 1, 0, 0, 0 };
    private const byte MergeOrderRegister = 0x63;

    /// <summary>
    /// Uni SL (PID 0xA100) and the Redragon OEM SL variant (PID 0xA106): 4 ports applied
    /// low-to-high, fan-quantity register 0x32 with group and quantity packed into one byte,
    /// ARGB-sync register 48, a two-model colour expansion (full 4x16 for
    /// Breathing/StaticColor, else 4x4 fan-group), and a merge sequence of the StartMerge report
    /// then port 0.
    /// </summary>
    public static UniFanLightingProfile Sl { get; } = new UniFanLightingProfile(
        reverseApplyOrder: false,
        quantityGroupCount: QuantityGroups,
        quantityRegister: 0x32,
        packQuantityNibbles: true,
        maxQuantity: 4,
        defaultQuantity: DefaultQuantity,
        frameValue: 1,
        argbSyncRegister: 48,
        modeToWire: new Dictionary<int, byte>
        {
            { 1, 2 },    // Breathing
            { 3, 35 },   // ColorCycle
            { 12, 36 },  // Meteor
            { 13, 30 },  // Mixing
            { 15, 34 },  // Neon
            { 16, 5 },   // Rainbow
            { 17, 4 },   // RainbowMorph
            { 19, 28 },  // Runway
            { 23, 32 },  // Stack
            { 24, 33 },  // StackMulti
            { 25, 24 },  // Staggered
            { 26, 1 },   // StaticColor
            { 30, 26 },  // Tide
            { 104, 36 }, // Meteor_Merge
            { 107, 28 }, // Runway_Merge
        },
        expandColors: ExpandSl,
        mergeModes: new[] { 104, 107 }, // Meteor_Merge, Runway_Merge
        mergeCommand: SlStartMerge,
        blankOtherPortsInMerge: false,
        mergeOrderRegister: null);

    /// <summary>
    /// Uni AL (PID 0xA101): 8 ports applied high-to-low, fan-quantity register 0x40 with group+1
    /// and quantity in separate bytes, ARGB-sync register 65, a four-model colour expansion
    /// (16 fan-group, 32 inner, 48 outer, and a 48-LED outer-corner model for the colourful outer
    /// modes), and a merge sequence of the merge command written on then port 0.
    /// </summary>
    public static UniFanLightingProfile Al { get; } = new UniFanLightingProfile(
        reverseApplyOrder: true,
        quantityGroupCount: QuantityGroups,
        quantityRegister: 0x40,
        packQuantityNibbles: false,
        maxQuantity: 4,
        defaultQuantity: DefaultQuantity,
        frameValue: 1,
        argbSyncRegister: 65,
        modeToWire: new Dictionary<int, byte>
        {
            { 1, 2 },    // Breathing
            { 3, 43 },   // ColorCycle
            { 5, 51 },   // Contest
            { 12, 25 },  // Meteor
            { 13, 47 },  // Mixing
            { 16, 40 },  // Rainbow
            { 17, 53 },  // RainbowMorph
            { 19, 26 },  // Runway
            { 20, 50 },  // Scan
            { 21, 56 },  // SpanningTeacups
            { 23, 48 },  // Stack
            { 25, 55 },  // Staggered
            { 26, 1 },   // StaticColor
            { 27, 44 },  // Taichi
            { 29, 54 },  // Tornado
            { 30, 49 },  // Tide
            { 33, 46 },  // Voice
            { 34, 45 },  // Warning
            { 36, 2 },   // Breathing_Inner
            { 38, 24 },  // ColorCycle_Inner
            { 46, 29 },  // Lottery_Inner
            { 47, 25 },  // Meteor_Inner
            { 50, 8 },   // MeteorRainbow_Inner
            { 51, 35 },  // Mixing_Inner
            { 52, 27 },  // MopUp_Inner
            { 53, 39 },  // PacMan_Inner
            { 54, 5 },   // Rainbow_Inner
            { 58, 26 },  // Runway_Inner
            { 59, 38 },  // Scan_Inner
            { 60, 31 },  // Spring_Inner
            { 61, 36 },  // Stack_Inner
            { 62, 1 },   // StaticColor_Inner
            { 64, 32 },  // TailChasing_Inner
            { 65, 37 },  // Tide_Inner
            { 67, 34 },  // Voice_Inner
            { 68, 33 },  // Warning_Inner
            { 69, 30 },  // Wave_Inner
            { 70, 2 },   // Breathing_Outer
            { 71, 2 },   // BreathingColorful_Outer
            { 72, 6 },   // BreathingRainbow_Outer
            { 73, 24 },  // ColorCycle_Outer
            { 79, 29 },  // Lottery_Outer
            { 80, 25 },  // Meteor_Outer
            { 81, 8 },   // MeteorRainbow_Outer
            { 82, 35 },  // Mixing_Outer
            { 83, 27 },  // MopUp_Outer
            { 84, 5 },   // Rainbow_Outer
            { 88, 26 },  // Runway_Outer
            { 89, 38 },  // Scan_Outer
            { 90, 31 },  // Spring_Outer
            { 91, 36 },  // Stack_Outer
            { 92, 1 },   // StaticColor_Outer
            { 93, 1 },   // StaticColorful_Outer
            { 94, 32 },  // TailChasing_Outer
            { 95, 37 },  // Tide_Outer
            { 97, 34 },  // Voice_Outer
            { 98, 33 },  // Warning_Outer
            { 99, 30 },  // Wave_Outer
            { 100, 51 }, // Contest_Merge
            { 108, 50 }, // Scan_Merge
        },
        expandColors: ExpandAl,
        mergeModes: new[] { 100, 108 }, // Contest_Merge, Scan_Merge
        mergeCommand: AlMergeOn,
        blankOtherPortsInMerge: false,
        mergeOrderRegister: null);

    /// <summary>
    /// Uni SL v2 (PIDs 0xA103 and 0xA105): 4 ports applied low-to-high, fan-quantity register 0x60
    /// with group and quantity packed into one byte, a frame latch of 4 (not 1), ARGB-sync register
    /// 97, a two-model six-fan colour expansion (96-LED per-fan for Breathing/StaticColor, else
    /// 24-slot fan-group), a merge-order report, and a merge sequence of port 0 alone.
    /// </summary>
    public static UniFanLightingProfile SlV2 { get; } = new UniFanLightingProfile(
        reverseApplyOrder: false,
        quantityGroupCount: QuantityGroups,
        quantityRegister: 0x60,
        packQuantityNibbles: true,
        maxQuantity: 6,
        defaultQuantity: DefaultQuantity,
        frameValue: 4,
        argbSyncRegister: 97,
        modeToWire: new Dictionary<int, byte>
        {
            { 1, 2 },    // Breathing
            { 3, 35 },   // ColorCycle
            { 9, 39 },   // Groove
            { 12, 36 },  // Meteor
            { 13, 30 },  // Mixing
            { 15, 34 },  // Neon
            { 16, 5 },   // Rainbow
            { 17, 4 },   // RainbowMorph
            { 18, 40 },  // Render
            { 19, 28 },  // Runway
            { 23, 32 },  // Stack
            { 24, 33 },  // StackMulti
            { 25, 24 },  // Staggered
            { 26, 1 },   // StaticColor
            { 30, 26 },  // Tide
            { 31, 41 },  // Tunnel
            { 33, 38 },  // Voice
            { 104, 42 }, // Meteor_Merge
            { 105, 45 }, // Mixing_Merge
            { 107, 43 }, // Runway_Merge
            { 111, 46 }, // StackMulti_Merge
            { 113, 44 }, // Tide_Merge
        },
        expandColors: ExpandSlV2,
        mergeModes: new[] { 104, 105, 107, 111, 113 }, // Meteor, Mixing, Runway, StackMulti, Tide (_Merge)
        mergeCommand: null,
        blankOtherPortsInMerge: false,
        mergeOrderRegister: MergeOrderRegister);

    /// <summary>
    /// Uni AL v2 (PID 0xA104): 8 ports applied high-to-low, fan-quantity register 0x60 with group+1
    /// and quantity in separate bytes, ARGB-sync register 97, a six-fan colour expansion with
    /// five variants (36 fan-group, a cycle-fill fan-group for the Meteor modes, 48 inner, 72 outer,
    /// 72 outer-corner), a merge-order report, and a merge sequence of port 0 then ports 1 to 7
    /// blanked.
    /// </summary>
    public static UniFanLightingProfile AlV2 { get; } = new UniFanLightingProfile(
        reverseApplyOrder: true,
        quantityGroupCount: QuantityGroups,
        quantityRegister: 0x60,
        packQuantityNibbles: false,
        maxQuantity: 6,
        defaultQuantity: DefaultQuantity,
        frameValue: 1,
        argbSyncRegister: 97,
        modeToWire: new Dictionary<int, byte>
        {
            { 1, 2 },    // Breathing
            { 3, 46 },   // ColorCycle
            { 4, 56 },   // ColorfulCity
            { 5, 53 },   // Contest
            { 8, 66 },   // ElectricCurrent
            { 12, 25 },  // Meteor
            { 13, 50 },  // Mixing
            { 14, 62 },  // MopUp
            { 16, 43 },  // Rainbow
            { 17, 4 },   // RainbowMorph
            { 18, 57 },  // Render
            { 19, 26 },  // Runway
            { 20, 52 },  // Scan
            { 21, 65 },  // SpanningTeacups
            { 22, 60 },  // Spring
            { 23, 67 },  // Stack
            { 25, 64 },  // Staggered
            { 26, 1 },   // StaticColor
            { 27, 47 },  // Taichi
            { 28, 61 },  // TailChasing
            { 29, 63 },  // Tornado
            { 30, 51 },  // Tide
            { 32, 58 },  // Twinkle
            { 33, 49 },  // Voice
            { 34, 48 },  // Warning
            { 35, 59 },  // Wave
            { 36, 2 },   // Breathing_Inner
            { 38, 24 },  // ColorCycle_Inner
            { 39, 40 },  // ColorfulCity_Inner
            { 46, 29 },  // Lottery_Inner
            { 47, 25 },  // Meteor_Inner
            { 50, 8 },   // MeteorRainbow_Inner
            { 51, 35 },  // Mixing_Inner
            { 52, 27 },  // MopUp_Inner
            { 53, 39 },  // PacMan_Inner
            { 54, 5 },   // Rainbow_Inner
            { 55, 4 },   // RainbowMorph_Inner
            { 56, 41 },  // Render_Inner
            { 58, 26 },  // Runway_Inner
            { 59, 38 },  // Scan_Inner
            { 60, 31 },  // Spring_Inner
            { 61, 36 },  // Stack_Inner
            { 62, 1 },   // StaticColor_Inner
            { 64, 32 },  // TailChasing_Inner
            { 65, 37 },  // Tide_Inner
            { 66, 42 },  // Twinkle_Inner
            { 67, 34 },  // Voice_Inner
            { 68, 33 },  // Warning_Inner
            { 69, 30 },  // Wave_Inner
            { 70, 2 },   // Breathing_Outer
            { 71, 2 },   // BreathingColorful_Outer
            { 72, 6 },   // BreathingRainbow_Outer
            { 73, 28 },  // ColorCycle_Outer
            { 74, 40 },  // ColorfulCity_Outer
            { 79, 29 },  // Lottery_Outer
            { 80, 25 },  // Meteor_Outer
            { 81, 8 },   // MeteorRainbow_Outer
            { 82, 35 },  // Mixing_Outer
            { 83, 27 },  // MopUp_Outer
            { 84, 5 },   // Rainbow_Outer
            { 85, 4 },   // RainbowMorph_Outer
            // Reflect_Outer (86) is absent from L-Connect's lookup, so that port is skipped.
            { 87, 41 },  // Render_Outer
            { 88, 26 },  // Runway_Outer
            { 89, 38 },  // Scan_Outer
            { 90, 31 },  // Spring_Outer
            { 91, 36 },  // Stack_Outer
            { 92, 1 },   // StaticColor_Outer
            { 93, 1 },   // StaticColorful_Outer
            { 94, 32 },  // TailChasing_Outer
            { 95, 37 },  // Tide_Outer
            { 96, 42 },  // Twinkle_Outer
            { 97, 34 },  // Voice_Outer
            { 98, 33 },  // Warning_Outer
            { 99, 30 },  // Wave_Outer
            { 100, 69 }, // Contest_Merge
            { 102, 79 }, // ElectricCurrent_Merge
            { 105, 71 }, // Mixing_Merge
            { 106, 76 }, // MopUp_Merge
            { 107, 70 }, // Runway_Merge
            { 108, 68 }, // Scan_Merge
            { 109, 75 }, // Spring_Merge
            { 112, 74 }, // TailChasing_Merge
            { 113, 72 }, // Tide_Merge
            { 114, 73 }, // Wave_Merge
        },
        expandColors: ExpandAlV2,
        mergeModes: new[] { 100, 102, 105, 106, 107, 108, 109, 112, 113, 114 }, // every _Merge mode in the AL v2 table
        mergeCommand: null,
        blankOtherPortsInMerge: true,
        mergeOrderRegister: MergeOrderRegister);

    /// <summary>
    /// The profile of a Uni fan controller's product id: the SL's for the SL and its Redragon variant,
    /// the AL's, and the v2 families' (the SL v2 under both its product ids). The SL-Infinity has an
    /// encoder of its own, and any other id is not a Uni fan family, so it throws
    /// <see cref="System.ArgumentOutOfRangeException"/> rather than drive one with another family's bytes.
    /// </summary>
    public static UniFanLightingProfile ForProduct(int productId)
    {
        switch (productId)
        {
            case 0xA100: // Uni SL
            case 0xA106: // Uni SL, Redragon OEM variant
                return Sl;
            case 0xA101: // Uni AL
                return Al;
            case 0xA103: // Uni SL v2
            case 0xA105: // Uni SL v2, alternate product id
                return SlV2;
            case 0xA104: // Uni AL v2
                return AlV2;
            default:
                throw new System.ArgumentOutOfRangeException(
                    nameof(productId), productId, "Not a Uni fan family with a lighting profile.");
        }
    }

    // SL: Breathing (1) and StaticColor (26) fill 4 fans x 16 LEDs, one saved colour per fan;
    // every other mode uses the 16-slot fan-group palette (4 fans x 4 slots).
    private static RgbColor[] ExpandSl(int mode, IReadOnlyList<RgbColor> colors)
    {
        if (mode == 1 || mode == 26)
        {
            return UniFanLightingEncoder.ExpandPerFan(fanCount: 4, ledsPerFan: 16, colors);
        }

        return UniFanLightingEncoder.ExpandFanGroup(fanCount: 4, slots: 4, colors, cycleFill: false);
    }

    // AL: inner (32) and outer (48) rings fill one colour per fan; the colourful outer modes use
    // the outer-corner model (4 corners x 3 LEDs per fan); every other mode uses the 16-slot
    // fan-group palette.
    private static RgbColor[] ExpandAl(int mode, IReadOnlyList<RgbColor> colors)
    {
        switch (mode)
        {
            case 36: // Breathing_Inner
            case 62: // StaticColor_Inner
                return UniFanLightingEncoder.ExpandPerFan(fanCount: 4, ledsPerFan: 8, colors);
            case 70: // Breathing_Outer
            case 92: // StaticColor_Outer
                return UniFanLightingEncoder.ExpandPerFan(fanCount: 4, ledsPerFan: 12, colors);
            case 71: // BreathingColorful_Outer
            case 93: // StaticColorful_Outer
                return UniFanLightingEncoder.ExpandOuterCorner(fanCount: 4, colors);
            default:
                return UniFanLightingEncoder.ExpandFanGroup(fanCount: 4, slots: 4, colors, cycleFill: false);
        }
    }

    // SL v2: Breathing (1) and StaticColor (26) fill 6 fans x 16 LEDs, one saved colour per fan;
    // every other mode uses the 24-slot fan-group palette (6 fans x 4 slots).
    private static RgbColor[] ExpandSlV2(int mode, IReadOnlyList<RgbColor> colors)
    {
        if (mode == 1 || mode == 26)
        {
            return UniFanLightingEncoder.ExpandPerFan(fanCount: 6, ledsPerFan: 16, colors);
        }

        return UniFanLightingEncoder.ExpandFanGroup(fanCount: 6, slots: 4, colors, cycleFill: false);
    }

    // AL v2: the Meteor modes cycle-fill the 6 fans x 6 fan-group palette; inner (48) and outer
    // (72) rings fill one colour per fan; the colourful outer modes use the outer-corner model;
    // every other mode uses the 36-slot fan-group palette with black past the supplied colours.
    private static RgbColor[] ExpandAlV2(int mode, IReadOnlyList<RgbColor> colors)
    {
        switch (mode)
        {
            case 12: // Meteor
            case 47: // Meteor_Inner
            case 80: // Meteor_Outer
                return UniFanLightingEncoder.ExpandFanGroup(fanCount: 6, slots: 6, colors, cycleFill: true);
            case 36: // Breathing_Inner
            case 62: // StaticColor_Inner
                return UniFanLightingEncoder.ExpandPerFan(fanCount: 6, ledsPerFan: 8, colors);
            case 70: // Breathing_Outer
            case 92: // StaticColor_Outer
                return UniFanLightingEncoder.ExpandPerFan(fanCount: 6, ledsPerFan: 12, colors);
            case 71: // BreathingColorful_Outer
            case 93: // StaticColorful_Outer
                return UniFanLightingEncoder.ExpandOuterCorner(fanCount: 6, colors);
            default:
                return UniFanLightingEncoder.ExpandFanGroup(fanCount: 6, slots: 6, colors, cycleFill: false);
        }
    }
}
#endif
