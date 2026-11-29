using FanControl.LianLi.Protocol;
using Xunit;

namespace FanControl.LianLi.Tests.Protocol;

/// <summary>
/// Byte-level tests for the Galahad II AIO protocol: the set-fan and set-pump packets, the pump
/// safety floor that prevents a stopped pump, the motherboard-sync flag, the HydroShift LCD RGB's
/// rescaled fan duty, the big-endian fan/pump RPM handshake decode, and the LCD coolers' coolant
/// temperature in the same reply.
/// </summary>
public sealed class Galahad2ProtocolTests {
    private const int TrinityProductId = 0x7371;
    private const int HydroShiftLcdRgbProductId = 0x7399;

    // A handshake reply padded to the 64-byte frame from the bytes a real cooler sent.
    private static byte[] Captured(params byte[] head) {
        byte[] reply = new byte[CommandPacket.Length];
        head.CopyTo(reply, 0);
        return reply;
    }

    [Theory]
    [InlineData(false, 50, 0x00, 50)]
    [InlineData(true, 50, 0x01, 50)]   // motherboard sync flag
    [InlineData(false, 150, 0x00, 100)] // clamped to 100
    [InlineData(false, 0, 0x00, 0)]    // a fan may idle at 0
    public void EncodeSetFan_FramesSyncFlagAndClampedDuty(bool sync, int duty, int expectedFlag, int expectedDuty) {
        byte[] packet = Galahad2Protocol.EncodeSetFan(TrinityProductId, sync, duty);

        Assert.Equal(0x01, packet[0]);
        Assert.Equal(0x8B, packet[1]);
        Assert.Equal(0x02, packet[5]);
        Assert.Equal((byte)expectedFlag, packet[6]);
        Assert.Equal((byte)expectedDuty, packet[7]);
    }

    // Every cooler but the HydroShift LCD RGB takes the percent 1:1.
    [Theory]
    [InlineData(0x7371)]
    [InlineData(0x7373)]
    [InlineData(0x7391)]
    [InlineData(0x7395)]
    [InlineData(0x7398)]
    [InlineData(0x739A)]
    public void EncodeSetFan_WritesThePercentOneToOne_OnEveryCoolerButTheHydroShiftLcdRgb(int productId) {
        byte[] expected = new byte[CommandPacket.Length];
        expected[0] = 0x01;
        expected[1] = 0x8B;
        expected[5] = 0x02;
        expected[7] = 37;

        Assert.Equal(expected, Galahad2Protocol.EncodeSetFan(productId, motherboardSync: false, dutyPercent: 37));
    }

    // L-Connect maps the HydroShift LCD RGB's 10-100 onto 12-95 and rounds halves to even, and never
    // sends below 12: the floor, the ends of the range, the one exact half (55 is 53.5) and values
    // either side of a rounding boundary.
    [Theory]
    [InlineData(0, 12)]
    [InlineData(1, 12)]
    [InlineData(9, 12)]
    [InlineData(10, 12)]
    [InlineData(11, 13)]
    [InlineData(50, 49)]
    [InlineData(55, 54)]
    [InlineData(56, 54)]
    [InlineData(99, 94)]
    [InlineData(100, 95)]
    [InlineData(150, 95)] // clamped to 100 first
    [InlineData(-5, 12)]  // clamped to 10 first
    public void EncodeSetFan_OnTheHydroShiftLcdRgb_WritesTheRescaledDuty(int duty, int expectedDuty) {
        byte[] expected = new byte[CommandPacket.Length];
        expected[0] = 0x01;
        expected[1] = 0x8B;
        expected[5] = 0x02;
        expected[6] = 0x01;
        expected[7] = (byte)expectedDuty;

        Assert.Equal(expected, Galahad2Protocol.EncodeSetFan(HydroShiftLcdRgbProductId, motherboardSync: true, dutyPercent: duty));
        Assert.Equal(expectedDuty, Galahad2Protocol.FanDuty(HydroShiftLcdRgbProductId, duty));
    }

    [Theory]
    [InlineData(0x7391, true)]  // Galahad II Vision LCD
    [InlineData(0x7395, true)]  // Galahad II Vision LCD (second pid)
    [InlineData(0x7398, true)]  // HydroShift LCD
    [InlineData(0x7399, true)]  // HydroShift LCD RGB
    [InlineData(0x739A, true)]  // HydroShift LCD TL
    [InlineData(0x7371, false)] // Galahad II Trinity (performance)
    [InlineData(0x7373, false)] // Galahad II Trinity (regular)
    [InlineData(0x7372, false)] // Uni Fan TL
    public void IsLcdCooler_OnlyTheFiveLcdCoolers(int productId, bool expected)
        => Assert.Equal(expected, Galahad2Protocol.IsLcdCooler(productId));

    [Theory]
    [InlineData(0, 50)]    // 0% floored to the pump-duty floor (never stop the pump)
    [InlineData(30, 50)]   // below the floor -> floor
    [InlineData(80, 80)]   // in range -> as-is
    [InlineData(150, 100)] // above 100 -> 100
    public void EncodeSetPump_NeverDrivesBelowTheSafetyFloor(int duty, int expectedDuty) {
        byte[] packet = Galahad2Protocol.EncodeSetPump(motherboardSync: false, dutyPercent: duty);

        Assert.Equal(0x8A, packet[1]);
        Assert.Equal((byte)expectedDuty, packet[7]);
        Assert.True(packet[7] >= Galahad2Protocol.PumpDutyFloor);
    }

    [Fact]
    public void EncodeHandshakeRequest_IsTheBareCommand() {
        byte[] packet = Galahad2Protocol.EncodeHandshakeRequest();

        Assert.Equal(0x81, packet[1]);
        Assert.Equal(0x00, packet[5]);
    }

    [Fact]
    public void DecodeHandshake_ReadsBigEndianFanThenPumpRpm() {
        // payload: fan 1200 (0x04B0), pump 2800 (0x0AF0).
        byte[] reply = CommandPacket.Build(0x81, 0x04, 0xB0, 0x0A, 0xF0);

        Galahad2Reading reading = Galahad2Protocol.DecodeHandshake(reply);

        Assert.Equal(1200, reading.FanRpm);
        Assert.Equal(2800, reading.PumpRpm);
        Assert.Null(reading.CoolantTemperature); // a 4-byte payload carries no coolant fields
    }

    // Two answers captured from a real Galahad II Vision (0x7395): no fan RPM, the pump, the valid
    // flag, then whole degrees and tenths, matching what the cooler's own screen showed.
    [Theory]
    [InlineData(new byte[] { 0x01, 0x81, 0x00, 0x00, 0x00, 0x07, 0x00, 0x00, 0x0B, 0x5E, 0x01, 0x15, 0x06 }, 2910, 21.6f)]
    [InlineData(new byte[] { 0x01, 0x81, 0x00, 0x00, 0x00, 0x07, 0x00, 0x00, 0x0D, 0xD4, 0x01, 0x19, 0x01 }, 3540, 25.1f)]
    public void DecodeHandshake_ACapturedLcdCoolerReply_ReadsThePumpAndTheCoolant(byte[] head, int pumpRpm, float coolant) {
        Galahad2Reading reading = Galahad2Protocol.DecodeHandshake(Captured(head));

        Assert.Equal(0, reading.FanRpm);
        Assert.Equal(pumpRpm, reading.PumpRpm);
        Assert.Equal(coolant, reading.CoolantTemperature);
    }

    [Fact]
    public void DecodeHandshake_TheValidFlagClear_HasNoCoolantTemperature() {
        byte[] reply = CommandPacket.Build(0x81, 0x05, 0xA0, 0x0A, 0x6E, 0x00, 0x25, 0x08);

        Galahad2Reading reading = Galahad2Protocol.DecodeHandshake(reply);

        Assert.Null(reading.CoolantTemperature);
        Assert.Equal(1440, reading.FanRpm);
        Assert.Equal(2670, reading.PumpRpm);
    }

    // A payload declared shorter than seven bytes has no coolant fields, whatever the bytes after it hold.
    [Fact]
    public void DecodeHandshake_APayloadShorterThanSevenBytes_HasNoCoolantTemperature() {
        byte[] reply = CommandPacket.Build(0x81, 0x05, 0xA0, 0x0A, 0x6E, 0x01, 0x25);
        reply[12] = 0x08;

        Galahad2Reading reading = Galahad2Protocol.DecodeHandshake(reply);

        Assert.Null(reading.CoolantTemperature);
        Assert.Equal(1440, reading.FanRpm);
        Assert.Equal(2670, reading.PumpRpm);
    }

    // L-Connect's HandshakeInfo keeps the tenths byte modulo 10, so 10 adds nothing and 0xFF adds 0.5.
    [Theory]
    [InlineData(0x25, 0x00, 37.0f)]
    [InlineData(0x25, 0x09, 37.9f)]
    [InlineData(0x25, 0x0A, 37.0f)]
    [InlineData(0x25, 0x0C, 37.2f)]
    [InlineData(0x25, 0xFF, 37.5f)]
    [InlineData(0x00, 0x05, 0.5f)]
    [InlineData(0xFF, 0x09, 255.9f)]
    public void DecodeHandshake_TheTenthsByte_IsTakenModuloTen(byte whole, byte tenths, float expected) {
        byte[] reply = CommandPacket.Build(0x81, 0x05, 0xA0, 0x0A, 0x6E, 0x01, whole, tenths);

        Assert.Equal(expected, Galahad2Protocol.DecodeHandshake(reply).CoolantTemperature);
    }

    // Galahad2TrinityDevice.GetHandshakeInfo and Galahad2VisionDevice.ReadACommandPacket take a packet
    // as RPM only when it is a frame echoing 0x81.
    [Fact]
    public void IsHandshakeReply_NeedsTheReportIdAndTheHandshakeCommand() {
        byte[] reply = CommandPacket.Build(0x81, 0x04, 0xB0, 0x0A, 0xF0);

        Assert.True(Galahad2Protocol.IsHandshakeReply(reply));
        Assert.False(Galahad2Protocol.IsHandshakeReply(CommandPacket.Build(0x8A, 0x00, 0x50)));
        reply[0] = 0x02;
        Assert.False(Galahad2Protocol.IsHandshakeReply(reply));
    }

    [Fact]
    public void DecodeHandshake_TheEchoOfASetCommand_IsNeverReadAsRpm() {
        byte[] pumpEcho = CommandPacket.Build(0x8A, 0x04, 0xB0, 0x0A, 0xF0);

        System.ArgumentException failure = Assert.Throws<System.ArgumentException>(() => Galahad2Protocol.DecodeHandshake(pumpEcho));
        Assert.Equal("reply", failure.ParamName);
    }

    [Fact]
    public void DecodeHandshake_NullReply_Throws()
        => Assert.Throws<System.ArgumentNullException>(() => Galahad2Protocol.DecodeHandshake(null!));
}
