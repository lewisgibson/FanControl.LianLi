using System;

namespace FanControl.LianLi.Protocol;

/// <summary>
/// Pure encoder/decoder for the Galahad II Trinity AIO (vendor 0x0416, pids 0x7371/0x7373) and
/// the screen-less parts of its HydroShift siblings. Like the Uni Fan TL it speaks the 64-byte
/// <see cref="CommandPacket"/> protocol and reports RPM via a handshake reply, but it is a single
/// fan and a pump, not a multi-fan hub. The fan duty is the percent 1:1 except on the HydroShift
/// LCD RGB, whose duty L-Connect rescales (see <see cref="FanDuty"/>); the pump duty is floored for
/// safety (see <see cref="PumpDutyFloor"/>). The five LCD coolers' reply also carries the coolant
/// temperature (see <see cref="IsLcdCooler"/>). No I/O and no state.
/// </summary>
internal static class Galahad2Protocol {
    // Command bytes (LConnectCore.Products.Galahad2Trinity.Commands).
    private const byte HandshakeCommand = 0x81;
    private const byte SetPumpCommand = 0x8A;
    private const byte SetFanCommand = 0x8B;

    private const int DutyMax = 100;

    // The LCD coolers: Galahad II Vision (0x7391, 0x7395) and HydroShift LCD (0x7398, 0x7399 RGB,
    // 0x739A TL). L-Connect's device table (KnownDevices) lists them with no usage-page filter, and
    // its HandshakeInfo for both families reads the coolant temperature out of the handshake reply.
    // Their ids are defined here, the lowest layer that needs them, so the Transport layer (which
    // picks their HID interface), the device catalog and the plugin's lighting all share one copy.

    /// <summary>Galahad II Vision LCD product id.</summary>
    public const int VisionProductId = 0x7391;

    /// <summary>Galahad II Vision LCD second product id.</summary>
    public const int VisionV2ProductId = 0x7395;

    /// <summary>HydroShift LCD product id.</summary>
    public const int HydroShiftLcdProductId = 0x7398;

    /// <summary>HydroShift LCD RGB product id, the one whose fan duty L-Connect rescales.</summary>
    public const int HydroShiftLcdRgbProductId = 0x7399;

    /// <summary>HydroShift LCD TL product id.</summary>
    public const int HydroShiftLcdTlProductId = 0x739A;

    // L-Connect maps the HydroShift LCD RGB's fan duty from 10-100 onto 12-95 before it is written
    // (HydroShiftLCDController.SendFanConfigRequest: Math.Round(NumberHelper.Map(speed, 10, 100, 12,
    // 95))). Its fan profile for this cooler has MinSpeed 10 and no start/stop (HydroShiftLCDProfile),
    // so the lowest speed L-Connect's app ever sends is 12%, and the plugin clamps to 10 first so it never
    // goes below that either. No other cooler is rescaled.
    private const double RemapFromLow = 10.0;
    private const double RemapFromHigh = 100.0;
    private const double RemapToLow = 12.0;
    private const double RemapToHigh = 95.0;

    // The handshake payload past the two RPM pairs: a valid flag (non-zero when the cooler has a
    // reading), the whole degrees Celsius, then the tenths. L-Connect's HandshakeInfo.TryParse needs a
    // declared payload of at least seven bytes and keeps only the tenths byte modulo 10.
    private const int RpmPayloadLength = 4;
    private const int CoolantPayloadLength = 7;
    private const int CoolantValidIndex = 4;
    private const int CoolantWholeIndex = 5;
    private const int CoolantTenthsIndex = 6;

    /// <summary>
    /// Lowest pump duty this plugin will ever command. L-Connect clamps only the upper bound, so a
    /// raw 0% would stop the pump; on an AIO that risks overheating the CPU. Because the wire bytes
    /// are datamined and unverified on hardware, the pump is never driven below this floor - better
    /// a pump that runs too fast than one that stops. A bad FanControl curve cannot stall it.
    /// </summary>
    public const int PumpDutyFloor = 50;

    /// <summary>
    /// Whether a 0x0416 product id is one of the five LCD coolers (Galahad II Vision 0x7391/0x7395,
    /// HydroShift LCD 0x7398/0x7399/0x739A): a single HID collection with no usage-page filter, and a
    /// handshake reply that carries the coolant temperature. The Trinity (0x7371/0x7373) is not one.
    /// </summary>
    public static bool IsLcdCooler(int productId)
        => productId == VisionProductId
            || productId == VisionV2ProductId
            || productId == HydroShiftLcdProductId
            || productId == HydroShiftLcdRgbProductId
            || productId == HydroShiftLcdTlProductId;

    /// <summary>
    /// The duty byte L-Connect writes for a fan percent on <paramref name="productId"/>. The percent is
    /// clamped to 0-100 and written 1:1, except on the HydroShift LCD RGB (0x7399), where L-Connect maps
    /// 10-100 onto 12-95 and rounds to the nearest whole percent (halves to even, as Math.Round does).
    /// The lowest speed L-Connect's app sends it is 12%, so 0-10 all become 12, and 100 becomes 95.
    /// </summary>
    public static int FanDuty(int productId, int dutyPercent) {
        if (productId != HydroShiftLcdRgbProductId) {
            return Clamp(dutyPercent, 0, DutyMax);
        }

        int duty = Clamp(dutyPercent, (int)RemapFromLow, DutyMax);

        // The same arithmetic, in the same order, as NumberHelper.Map and Lerp, so every percent
        // rounds to the byte L-Connect sends.
        double position = (duty - RemapFromLow) / (RemapFromHigh - RemapFromLow);
        return (int)Math.Round(RemapToLow + ((RemapToHigh - RemapToLow) * position));
    }

    /// <summary>
    /// Encode a fan-duty command for <paramref name="productId"/>. <paramref name="dutyPercent"/> is
    /// written as <see cref="FanDuty"/> gives it.
    /// </summary>
    public static byte[] EncodeSetFan(int productId, bool motherboardSync, int dutyPercent) {
        byte duty = (byte)FanDuty(productId, dutyPercent);
        return CommandPacket.Build(SetFanCommand, Flag(motherboardSync), duty);
    }

    /// <summary>
    /// Encode a pump-duty command. <paramref name="dutyPercent"/> is clamped to the safe
    /// <see cref="PumpDutyFloor"/>-100 window so the pump can never be stopped.
    /// </summary>
    public static byte[] EncodeSetPump(bool motherboardSync, int dutyPercent) {
        byte duty = (byte)Clamp(dutyPercent, PumpDutyFloor, DutyMax);
        return CommandPacket.Build(SetPumpCommand, Flag(motherboardSync), duty);
    }

    /// <summary>Encode the handshake request whose reply carries the fan and pump RPM.</summary>
    public static byte[] EncodeHandshakeRequest() => CommandPacket.Build(HandshakeCommand);

    /// <summary>
    /// Whether a received packet answers a handshake: report id 0x01 and the command byte echoing 0x81,
    /// the checks <c>Galahad2TrinityDevice.GetHandshakeInfo</c> and
    /// <c>Galahad2VisionDevice.ReadACommandPacket</c> make before they take a packet as RPM.
    /// </summary>
    public static bool IsHandshakeReply(byte[] reply) => CommandPacket.IsReply(reply, HandshakeCommand);

    /// <summary>
    /// Decode a handshake reply into the fan and pump RPM and, when the reply has one, the coolant
    /// temperature. The reply forces a 4-byte payload: the fan RPM is the big-endian pair at payload
    /// bytes 0-1, the pump RPM the pair at bytes 2-3. A payload declared at least 7 bytes long whose
    /// byte 4 is non-zero carries the coolant temperature, whole degrees at byte 5 and tenths at byte
    /// 6; any other reply has none (null). Only an LCD cooler's reading is used for it
    /// (<see cref="IsLcdCooler"/>). Callers match the reply with <see cref="IsHandshakeReply"/> first; a packet that is not one
    /// throws <see cref="ArgumentException"/>, so the echo of a set command is never read as RPM.
    /// </summary>
    public static Galahad2Reading DecodeHandshake(byte[] reply) {
        if (reply is null) {
            throw new ArgumentNullException(nameof(reply));
        }

        if (!IsHandshakeReply(reply)) {
            throw new ArgumentException("The packet does not answer a handshake.", nameof(reply));
        }

        byte[] payload = CommandPacket.Payload(reply, RpmPayloadLength);
        int fanRpm = (payload[0] << 8) | payload[1];
        int pumpRpm = (payload[2] << 8) | payload[3];
        return new Galahad2Reading(fanRpm, pumpRpm, DecodeCoolant(reply));
    }

    // The coolant temperature in a handshake reply, or null when the payload is too short to carry it
    // or the valid flag says the cooler has no reading. The tenths byte is taken modulo 10, as
    // L-Connect's HandshakeInfo.Temperature does. Whole and tenths are divided once, so 21 and 6 are
    // 21.6 exactly as a float spells it.
    private static float? DecodeCoolant(byte[] reply) {
        if (CommandPacket.PayloadLengthOf(reply) < CoolantPayloadLength) {
            return null;
        }

        byte[] payload = CommandPacket.Payload(reply, CoolantPayloadLength);
        if (payload[CoolantValidIndex] == 0) {
            return null;
        }

        int whole = payload[CoolantWholeIndex];
        int tenths = payload[CoolantTenthsIndex] % 10;
        return ((whole * 10) + tenths) / 10f;
    }

    private static byte Flag(bool value) => value ? (byte)1 : (byte)0;

    // Math.Clamp is unavailable on netstandard2.0, so the clamp is hand-rolled.
    private static int Clamp(int value, int min, int max) {
        if (value < min) {
            return min;
        }

        return value > max ? max : value;
    }
}
