using System;

namespace FanControl.LianLi.Protocol;

/// <summary>
/// The original Uni Hub (0x0CF2:0x7750), the controller sold with the first UNI FAN SL120s. Unlike
/// every later Uni controller it takes no HID reports - its HID interface refuses both feature and
/// output reports - and is driven instead with USB vendor control transfers on its WinUSB interface
/// (interface 0, bound to WinUSB by the device's own WCID descriptor): a write is bmRequestType 0x40,
/// bRequest 0x80, wIndex the register; a read is bmRequestType 0xC0, bRequest 0x81. The register map
/// is OpenRGB's (LianLiUniHubController, whose fan control is written but left switched off there),
/// confirmed on hardware: a channel's speed is a target in rpm, two bytes little-endian, written to
/// its speed register and committed; the fan control mode is written to the global action register
/// and committed; each channel's measured rpm reads back the same way. Pure: no I/O, no state.
/// </summary>
internal static class LegacyUniHubProtocol {
    /// <summary>The Uni family's vendor id.</summary>
    public const int VendorId = 0x0CF2;

    /// <summary>The original Uni Hub's product id.</summary>
    public const int ProductId = 0x7750;

    /// <summary>The hub's four fan channels.</summary>
    public const int ChannelCount = 4;

    /// <summary>bmRequestType of a register write: host to device, vendor, device recipient.</summary>
    public const byte WriteRequestType = 0x40;

    /// <summary>bRequest of a register write.</summary>
    public const byte WriteRequest = 0x80;

    /// <summary>bmRequestType of a register read: device to host, vendor, device recipient.</summary>
    public const byte ReadRequestType = 0xC0;

    /// <summary>bRequest of a register read.</summary>
    public const byte ReadRequest = 0x81;

    /// <summary>The global action register, where the fan control mode is written.</summary>
    public const ushort ActionRegister = 0xE021;

    /// <summary>The global commit register, which applies what was written to <see cref="ActionRegister"/>.</summary>
    public const ushort CommitRegister = 0xE02F;

    /// <summary>The firmware version register (five bytes).</summary>
    public const ushort VersionRegister = 0xB500;

    /// <summary>The length of the firmware version.</summary>
    public const int VersionLength = 5;

    /// <summary>The length of a channel's rpm reading and of its speed target.</summary>
    public const int RpmLength = 2;

    /// <summary>
    /// The slowest target the plugin sends, and what 0% sends: the "quiet" speed OpenRGB lists for this
    /// hub, and where an SL120 on it idles. The hub has no stop.
    /// </summary>
    public const int MinimumRpm = 800;

    /// <summary>The fastest target: OpenRGB's "full speed", an SL120's rated maximum.</summary>
    public const int MaximumRpm = 1900;

    // The fan control mode command: 0x31, then 0xF0 with bit n set for each channel left on the
    // motherboard's PWM header. The plugin drives all four, so it sends no low bits.
    private const byte FanModeCommand = 0x31;
    private const byte FanModeAllUnderHub = 0xF0;

    // The commit value every register write is applied with.
    private const byte CommitValue = 0x01;

    // Per channel: the speed register (two bytes, stride 2), its commit register (stride 1) and the
    // rpm read register (two bytes, stride 2).
    private const ushort SpeedRegisterBase = 0xE8A0;
    private const ushort SpeedCommitRegisterBase = 0xE890;
    private const ushort RpmRegisterBase = 0xE800;

    /// <summary>Whether a vendor/product pair is the original Uni Hub.</summary>
    public static bool IsHub(int vendorId, int productId) => vendorId == VendorId && productId == ProductId;

    /// <summary>The register a channel's speed target is written to.</summary>
    public static ushort SpeedRegister(int channel) => (ushort)(SpeedRegisterBase + (2 * Checked(channel)));

    /// <summary>The register that commits a channel's speed target.</summary>
    public static ushort SpeedCommitRegister(int channel) => (ushort)(SpeedCommitRegisterBase + Checked(channel));

    /// <summary>The register a channel's measured rpm is read from.</summary>
    public static ushort RpmRegister(int channel) => (ushort)(RpmRegisterBase + (2 * Checked(channel)));

    /// <summary>
    /// The rpm target for a FanControl duty: 0% to 100% across <see cref="MinimumRpm"/> to
    /// <see cref="MaximumRpm"/>, the mapping uni-sync and the original FanControl plugin use for an
    /// SL fan. Out-of-range duties are clamped.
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

    /// <summary>The commit written after a speed target or a mode.</summary>
    public static byte[] EncodeCommit() => new[] { CommitValue };

    /// <summary>The fan control mode that puts every channel under the hub's (the plugin's) control.</summary>
    public static byte[] EncodeAllChannelsUnderHub() => new[] { FanModeCommand, FanModeAllUnderHub };

    /// <summary>A channel's rpm reading, or null for a reply that is not two bytes.</summary>
    public static int? DecodeRpm(byte[] reply) {
        if (reply is null || reply.Length != RpmLength) {
            return null;
        }

        return reply[0] | (reply[1] << 8);
    }

    private static int Checked(int channel) {
        if (channel < 0 || channel >= ChannelCount) {
            throw new ArgumentOutOfRangeException(nameof(channel), "The Uni Hub has channels 0 to 3.");
        }

        return channel;
    }
}
