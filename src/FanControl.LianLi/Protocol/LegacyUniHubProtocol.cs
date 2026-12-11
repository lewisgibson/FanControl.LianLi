using System;

namespace FanControl.LianLi.Protocol;

/// <summary>
/// The original Uni Hub (0x0CF2:0x7750), the controller sold with the first UNI FAN SL120s. Unlike
/// every later Uni controller it takes no HID reports - its HID interface refuses both feature and
/// output reports - and is driven instead with USB vendor control transfers on its WinUSB interface
/// (interface 0, bound to WinUSB by the device's own WCID descriptor): a register write is bRequest
/// 0x80 with wIndex the register, a register read bRequest 0x81. The register map is the one Lian
/// Li's own software for this hub uses, L-Connect 1 (its <c>LianLi.dll</c>, ENE's EC library for the
/// hub, and the <c>deviceFan.js</c> that drives it), which OpenRGB's LianLiUniHubController follows
/// too: a channel the hub drives gets a target in rpm, two bytes little-endian, written to its speed
/// register, then its rpm/duty switch set to rpm; a channel handed to the motherboard's PWM header
/// gets L-Connect 1's SetFanDuty(channel, 0) instead, its switch set to duty and a duty of 0; the fan
/// control mode, naming which channels the header drives, is written to the global action register
/// and committed; each channel's measured rpm reads back the same way. Pure: no I/O, no state.
/// </summary>
internal static class LegacyUniHubProtocol {
    /// <summary>The Uni family's vendor id.</summary>
    public const int VendorId = 0x0CF2;

    /// <summary>The original Uni Hub's product id.</summary>
    public const int ProductId = 0x7750;

    /// <summary>The hub's four fan channels.</summary>
    public const int ChannelCount = 4;

    /// <summary>bRequest of a register write (L-Connect 1's WriteRegs).</summary>
    public const byte WriteRequest = 0x80;

    /// <summary>bRequest of a register read (L-Connect 1's ReadRegs).</summary>
    public const byte ReadRequest = 0x81;

    /// <summary>The global action register, where the fan control mode and the lighting source are written.</summary>
    public const ushort ActionRegister = 0xE021;

    /// <summary>The global commit register, which applies what was written to <see cref="ActionRegister"/>.</summary>
    public const ushort CommitRegister = 0xE02F;

    /// <summary>The firmware version register (five bytes), which L-Connect 1 reads first, to identify the hub.</summary>
    public const ushort VersionRegister = 0xB500;

    /// <summary>The length of the firmware version.</summary>
    public const int VersionLength = 5;

    /// <summary>The length of a channel's rpm reading and of its speed target.</summary>
    public const int RpmLength = 2;

    /// <summary>
    /// The slowest target the plugin sends, and what 0% sends: the bottom of L-Connect 1's speed
    /// slider and its "quiet" preset, and an SL120's rated minimum. L-Connect 1 offers no stop, so
    /// neither does the plugin; whether the hub's duty registers would go lower is not known.
    /// </summary>
    public const int MinimumRpm = 800;

    /// <summary>The fastest target: the top of L-Connect 1's slider, its "full speed", an SL120's rated maximum.</summary>
    public const int MaximumRpm = 1900;

    // L-Connect 1 takes a hub only when the version's first byte is 0xE0 (its EC's chip id).
    private const byte VersionChipId = 0xE0;

    // The low nibble of the version's fourth byte, which L-Connect 1 also checks, is 1 or 2 on the
    // hubs it knew.
    private const int VersionKindByte = 3;
    private const int FirstKnownKind = 1;
    private const int LastKnownKind = 2;

    // The fan control mode command (L-Connect 1's SwitchFan with its all-channels mask, Ec_SwitchFan):
    // 0x31, then a byte whose high nibble selects the channels the command covers - all four, as
    // L-Connect 1 always sends it - and whose low nibble has bit n set for each channel handed to
    // the motherboard's PWM header. 0xF0 puts all four under the hub.
    private const byte FanModeCommand = 0x31;
    private const byte FanModeAllChannels = 0xF0;

    // The lighting source command (L-Connect 1's SwitchARGB): 0x30, then 1 to hand the fans'
    // lighting to the motherboard's ARGB header or 0 to keep it on the hub.
    private const byte LightingSourceCommand = 0x30;
    private const byte LightingFromMotherboard = 0x01;
    private const byte LightingFromHub = 0x00;

    // The value the global commit register is written with after a mode or a lighting source.
    private const byte CommitValue = 0x01;

    // A channel's rpm/duty switch: 1 after an rpm target (Ec_SetFanRPM), 0 before a duty
    // (Ec_SetFanDuty), which runs the channel from its duty register instead.
    private const byte RpmModeValue = 0x01;
    private const byte DutyModeValue = 0x00;

    // The duty L-Connect 1 writes to a channel it hands to the motherboard header (deviceFan.js,
    // SetFan: SetFanDuty(i, 0)). One byte, as Ec_SetFanDuty writes it.
    private const byte HandedOverDuty = 0x00;

    // Per channel: the speed register (two bytes, stride 2), the rpm/duty switch (stride 1), the duty
    // register (one byte written, stride 2) and the rpm read register (two bytes, stride 2).
    private const ushort SpeedRegisterBase = 0xE8A0;
    private const ushort RpmModeRegisterBase = 0xE890;
    private const ushort DutyRegisterBase = 0xE818;
    private const ushort RpmRegisterBase = 0xE800;

    /// <summary>Whether a vendor/product pair is the original Uni Hub.</summary>
    public static bool IsHub(int vendorId, int productId) => vendorId == VendorId && productId == ProductId;

    /// <summary>The register a channel's speed target is written to.</summary>
    public static ushort SpeedRegister(int channel) => (ushort)(SpeedRegisterBase + (2 * Checked(channel)));

    /// <summary>
    /// A channel's rpm/duty switch: whether it runs to the rpm target in <see cref="SpeedRegister"/>
    /// or to the duty in <see cref="DutyRegister"/>.
    /// </summary>
    public static ushort RpmModeRegister(int channel) => (ushort)(RpmModeRegisterBase + Checked(channel));

    /// <summary>The register a channel's duty is written to, read when its switch is set to duty.</summary>
    public static ushort DutyRegister(int channel) => (ushort)(DutyRegisterBase + (2 * Checked(channel)));

    /// <summary>The register a channel's measured rpm is read from.</summary>
    public static ushort RpmRegister(int channel) => (ushort)(RpmRegisterBase + (2 * Checked(channel)));

    /// <summary>
    /// The rpm target for a FanControl duty: 0% to 100% across <see cref="MinimumRpm"/> to
    /// <see cref="MaximumRpm"/>, the range of L-Connect 1's speed slider. Out-of-range duties are
    /// clamped.
    /// </summary>
    public static int RpmFromDuty(int dutyPercent) {
        int duty = Math.Max(0, Math.Min(100, dutyPercent));
        return MinimumRpm + (((MaximumRpm - MinimumRpm) * duty) / 100);
    }

    /// <summary>A speed target as the hub takes it: two bytes, little-endian.</summary>
    public static byte[] EncodeSpeed(int rpm) {
        int clamped = Math.Max(MinimumRpm, Math.Min(MaximumRpm, rpm));
        return new[] { (byte)(clamped & 0xFF), (byte)(clamped >> 8) };
    }

    /// <summary>The commit written to <see cref="CommitRegister"/> after a mode or a lighting source.</summary>
    public static byte[] EncodeCommit() => new[] { CommitValue };

    /// <summary>The rpm/duty switch set to rpm, written after a speed target.</summary>
    public static byte[] EncodeRpmMode() => new[] { RpmModeValue };

    /// <summary>The rpm/duty switch set to duty, written before a duty.</summary>
    public static byte[] EncodeDutyMode() => new[] { DutyModeValue };

    /// <summary>The duty a channel handed to the motherboard header is given, as L-Connect 1 gives it.</summary>
    public static byte[] EncodeHandedOverDuty() => new[] { HandedOverDuty };

    /// <summary>
    /// The fan control mode: every channel under the hub, except each one
    /// <paramref name="onMotherboardHeader"/> marks, which follows the motherboard's PWM header.
    /// </summary>
    public static byte[] EncodeFanMode(bool[] onMotherboardHeader) {
        if (onMotherboardHeader is null || onMotherboardHeader.Length != ChannelCount) {
            throw new ArgumentException("The fan mode names each of the four channels.", nameof(onMotherboardHeader));
        }

        int bits = 0;
        for (int channel = 0; channel < ChannelCount; channel++) {
            if (onMotherboardHeader[channel]) {
                bits |= 1 << channel;
            }
        }

        return new[] { FanModeCommand, (byte)(FanModeAllChannels | bits) };
    }

    /// <summary>
    /// The lighting source: the motherboard's ARGB header when <paramref name="fromMotherboard"/>,
    /// otherwise the hub's own effects.
    /// </summary>
    public static byte[] EncodeLightingSource(bool fromMotherboard)
        => new[] { LightingSourceCommand, fromMotherboard ? LightingFromMotherboard : LightingFromHub };

    /// <summary>A channel's rpm reading, or null for a reply that is not two bytes.</summary>
    public static int? DecodeRpm(byte[] reply) {
        if (reply is null || reply.Length != RpmLength) {
            return null;
        }

        return reply[0] | (reply[1] << 8);
    }

    /// <summary>
    /// Whether a firmware version reply identifies the hub as L-Connect 1 identifies it: five bytes,
    /// the first 0xE0.
    /// </summary>
    public static bool IsHubVersion(byte[] version)
        => version != null && version.Length == VersionLength && version[0] == VersionChipId;

    /// <summary>
    /// Whether a hub's version carries a kind L-Connect 1 knew (the low nibble of its fourth byte 1 or
    /// 2). L-Connect 1 refuses any other, and so does the plugin.
    /// </summary>
    public static bool IsKnownVersionKind(byte[] version) {
        if (!IsHubVersion(version)) {
            return false;
        }

        int kind = version[VersionKindByte] & 0x0F;
        return kind >= FirstKnownKind && kind <= LastKnownKind;
    }

    private static int Checked(int channel) {
        if (channel < 0 || channel >= ChannelCount) {
            throw new ArgumentOutOfRangeException(nameof(channel), "The Uni Hub has channels 0 to 3.");
        }

        return channel;
    }
}
