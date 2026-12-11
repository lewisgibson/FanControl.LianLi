using System;
using System.Linq;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Protocol;

/// <summary>
/// Byte-level tests for the FLEX and P28 V2 USB receivers: the status request and its record
/// decode (the wireless record one byte in, flag nibbles masked, a short reply or a zero address
/// refused, the echo told apart), each family's duty rule as of L-Connect 2.2.1 and its rounding, the speed packet with its motherboard-sync scrub, and the
/// reply check.
/// </summary>
public sealed class FlexReceiverProtocolTests {
    private static readonly byte[] Mac = { 0xA1, 0xB2, 0xC3, 0xD4, 0xE5, 0xF6 };
    private static readonly byte[] Master = { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66 };

    /// <summary>A 64-byte status reply: the command echo, then the record as the wireless list carries it.</summary>
    internal static byte[] StatusReply(FakeWirelessRecord record, byte echo = 0x12) {
        var reply = new byte[64];
        reply[0] = echo;
        Array.Copy(record.ToBytes(), 0, reply, 1, 42);
        return reply;
    }

    private static byte[] Packet(byte command, params int[] payload) {
        var packet = new byte[64];
        packet[0] = command;
        for (int i = 0; i < payload.Length; i++) {
            packet[1 + i] = (byte)payload[i];
        }

        return packet;
    }

    [Theory]
    [InlineData(0x43A8, 0x0101, true)]  // TL FLEX
    [InlineData(0x43A8, 0x0102, true)]  // TL FLEX LCD receiver
    [InlineData(0x43A8, 0x0104, true)]  // SL-INF FLEX LCD receiver
    [InlineData(0x43A8, 0x0105, true)]  // P28 V2
    [InlineData(0x43A8, 0x0103, false)] // SL-INF FLEX: no wired fan control in L-Connect
    [InlineData(0x43A8, 0x0106, false)] // SL FLEX: none either
    [InlineData(0x43A8, 0x0107, false)] // CL FLEX: none either
    [InlineData(0x43A8, 0x0108, false)] // unnamed, never used
    [InlineData(0x0416, 0x0101, false)] // right pid, wrong vendor
    [InlineData(0x1CBE, 0xA018, false)] // the TL FLEX LCD screen, a separate device
    public void IsReceiver_RecognisesOnlyTheReceiversLConnectDrivesOverUsb(int vendor, int product, bool expected)
        => Assert.Equal(expected, FlexReceiverProtocol.IsReceiver(vendor, product));

    // The family is passed by name because the enum is internal.
    [Theory]
    [InlineData(0x0101, "TlFlex")]
    [InlineData(0x0102, "TlFlexLcd")]
    [InlineData(0x0104, "SlInfinityFlexLcd")]
    [InlineData(0x0105, "P28V2")]
    public void FamilyOf_MapsEachProductId(int product, string expected)
        => Assert.Equal(expected, FlexReceiverProtocol.FamilyOf(product).ToString());

    [Theory]
    [InlineData(0x0103)]
    [InlineData(0x0106)]
    [InlineData(0x7372)]
    public void FamilyOf_RejectsAnyOtherProductId(int product)
        => Assert.Throws<ArgumentException>(() => FlexReceiverProtocol.FamilyOf(product));

    // TLFLEXController 0 -> 5, floor 11; TLFLEXLCDController 0 -> 1, floor 10 (2.1.29: 5 and 11);
    // SLINFFlexLCDController 0 -> 1 for a screen fan's slot and 5 for any other, floor 10;
    // P28V2Controller 0 -> 1, floor 8.
    [Theory]
    [InlineData("TlFlex", "UNI FAN TL FLEX", 11, 5, 5)]
    [InlineData("TlFlexLcd", "UNI FAN TL FLEX LCD", 10, 1, 1)]
    [InlineData("SlInfinityFlexLcd", "UNI FAN SL-INF FLEX LCD", 10, 1, 5)]
    [InlineData("P28V2", "UNI FAN P28 V2", 8, 1, 1)]
    public void EachFamily_HasItsNameFloorAndIdleDuty(string familyName, string name, int floor, int lcdIdle, int plainIdle) {
        var family = Enum.Parse<FlexReceiverFamily>(familyName);

        Assert.Equal(name, FlexReceiverProtocol.ProductName(family));
        Assert.Equal(floor, FlexReceiverProtocol.DutyFloor(family));
        Assert.Equal(lcdIdle, FlexReceiverProtocol.IdleDuty(family, lcdFan: true));
        Assert.Equal(plainIdle, FlexReceiverProtocol.IdleDuty(family, lcdFan: false));
    }

    // The service's rule per family, then Math.Round(q / 100.0 * 255.0) with halves to even, as
    // checked in IEEE double: 1% is 3, 5% is 13, 10% is 26, 30% is 76, 50% is 128, 70% is 178,
    // 90% is 230.
    [Theory]
    [InlineData("TlFlex", 0, true, 13)]    // 0 is sent as 5%, screen or not
    [InlineData("TlFlex", -5, false, 13)]
    [InlineData("TlFlex", 1, false, 28)]   // floored at 11%
    [InlineData("TlFlex", 11, false, 28)]
    [InlineData("TlFlex", 12, false, 31)]
    [InlineData("TlFlex", 20, false, 51)]
    [InlineData("TlFlex", 30, false, 76)]
    [InlineData("TlFlex", 50, false, 128)]
    [InlineData("TlFlex", 70, false, 178)]
    [InlineData("TlFlex", 90, false, 230)]
    [InlineData("TlFlex", 100, false, 255)]
    [InlineData("TlFlex", 150, false, 255)] // capped, as the app caps before the service
    [InlineData("TlFlexLcd", 0, true, 3)]  // 0 is sent as 1%
    [InlineData("TlFlexLcd", 0, false, 3)]
    [InlineData("TlFlexLcd", 5, false, 26)] // floored at 10%
    [InlineData("TlFlexLcd", 10, false, 26)]
    [InlineData("TlFlexLcd", 11, false, 28)]
    [InlineData("SlInfinityFlexLcd", 0, true, 3)]   // a screen fan's slot: 1%
    [InlineData("SlInfinityFlexLcd", 0, false, 13)] // a plain fan's slot: 5%
    [InlineData("SlInfinityFlexLcd", 1, true, 26)]  // floored at 10%
    [InlineData("SlInfinityFlexLcd", 10, false, 26)]
    [InlineData("SlInfinityFlexLcd", 11, true, 28)]
    [InlineData("P28V2", 0, false, 3)]     // 0 is sent as 1%
    [InlineData("P28V2", 1, false, 20)]    // floored at 8%
    [InlineData("P28V2", 8, false, 20)]
    [InlineData("P28V2", 9, false, 23)]
    [InlineData("P28V2", 100, false, 255)]
    public void FanPwm_AppliesEachFamilysRule_ThenRoundsHalvesToEven(string familyName, int duty, bool lcdFan, int expected) {
        var family = Enum.Parse<FlexReceiverFamily>(familyName);
        Assert.Equal((byte)expected, FlexReceiverProtocol.FanPwm(family, duty, lcdFan));
    }

    [Fact]
    public void FanPwm_NeverProducesTheMotherboardSyncValue() {
        foreach (FlexReceiverFamily family in Enum.GetValues<FlexReceiverFamily>()) {
            for (int duty = -1; duty <= 101; duty++) {
                Assert.NotEqual(FlexReceiverProtocol.MotherboardSyncPwm, FlexReceiverProtocol.FanPwm(family, duty, lcdFan: true));
                Assert.NotEqual(FlexReceiverProtocol.MotherboardSyncPwm, FlexReceiverProtocol.FanPwm(family, duty, lcdFan: false));
            }
        }

        Assert.Equal((byte)6, FlexReceiverProtocol.MotherboardSyncPwm);
    }

    [Fact]
    public void EncodeStatusRequest_IsCommand0x12AloneIn64Bytes()
        => Assert.Equal(Packet(0x12), FlexReceiverProtocol.EncodeStatusRequest());

    [Fact]
    public void DecodeStatus_ReadsTheRecordOneByteIn_MaskingTheFlagNibbles() {
        // Right-attached (count byte 12 = 2 fans), flags in slot 0's high nibble, the wireless theme
        // bits in slot 1's and the firmware version in slots 2 and 3's, all masked off the RPMs.
        var record = new FakeWirelessRecord(Mac, Master) {
            Channel = 9,
            Receiver = 3,
            FanCountByte = 12,
            FanTypes = new byte[] { 51, 52, 0, 0 },
            Rpm = new[] { 1200, 1150, 0, 0 },
            RpmHighNibbles = new byte[] { 0xA, 0x3, 0x2, 0x6 },
            Pwm = new byte[] { 128, 128, 0, 0 },
            Sequence = 7,
        };

        WirelessDeviceRecord status = FlexReceiverProtocol.DecodeStatus(StatusReply(record))!;

        Assert.Equal("a1b2c3d4e5f6", status.MacText);
        Assert.True(status.IsBoundTo(Master));
        Assert.Equal((byte)9, status.Channel);
        Assert.Equal((byte)3, status.ReceiverType);
        Assert.Equal(2, status.FanCount);
        Assert.True(status.RightAttached);
        Assert.Equal(new byte[] { 51, 52, 0, 0 }, status.FanTypes);
        Assert.Equal(new[] { 1200, 1150, 0, 0 }, status.Rpm);
        Assert.Equal(new byte[] { 128, 128, 0, 0 }, status.Pwm);
        Assert.Equal((byte)7, status.CommandSequence);
    }

    [Fact]
    public void DecodeStatus_KeepsAnAllZeroPwm_AsTheWiredParseDoes() {
        // RefreshList rewrites an all-zero PWM to 100 while the first fan spins; SetStatus does not.
        var record = new FakeWirelessRecord(Mac, Master) { FanCountByte = 1, FanTypes = new byte[] { 63, 0, 0, 0 }, Rpm = new[] { 900, 0, 0, 0 } };

        Assert.Equal(new byte[4], FlexReceiverProtocol.DecodeStatus(StatusReply(record))!.Pwm);
    }

    // UsbRecevierController.StatusFailReason: a reply too short for the record or naming an
    // all-zero address is no status; one whose first byte is not the echo is still decoded, as
    // SetStatus takes it, and IsStatusEcho tells it apart.
    [Fact]
    public void DecodeStatus_RefusesAReplyTooShortOrWithNoAddress_AndLeavesTheEchoToIsStatusEcho() {
        var record = new FakeWirelessRecord(Mac, Master) { FanCountByte = 2 };

        Assert.Equal("a1b2c3d4e5f6", FlexReceiverProtocol.DecodeStatus(StatusReply(record, echo: 0x13))!.MacText);
        Assert.False(FlexReceiverProtocol.IsStatusEcho(StatusReply(record, echo: 0x13)));
        Assert.True(FlexReceiverProtocol.IsStatusEcho(StatusReply(record)));
        Assert.False(FlexReceiverProtocol.IsStatusEcho(Array.Empty<byte>()));
        Assert.Null(FlexReceiverProtocol.DecodeStatus(new byte[64])); // a read that timed out, as L-Connect would parse it
        Assert.Null(FlexReceiverProtocol.DecodeStatus(StatusReply(new FakeWirelessRecord(new byte[6], Master) { FanCountByte = 2 })));
        Assert.NotNull(FlexReceiverProtocol.DecodeStatus(StatusReply(new FakeWirelessRecord(new byte[] { 0, 0, 0, 0, 0, 1 }, Master))));
        Assert.Null(FlexReceiverProtocol.DecodeStatus(StatusReply(record).Take(42).ToArray()));
        Assert.NotNull(FlexReceiverProtocol.DecodeStatus(StatusReply(record).Take(43).ToArray()));
        Assert.Throws<ArgumentNullException>(() => FlexReceiverProtocol.DecodeStatus(null!));
        Assert.Throws<ArgumentNullException>(() => FlexReceiverProtocol.IsStatusEcho(null!));
    }

    [Fact]
    public void EncodeSpeed_PutsOneByteASlotAfterTheCommand_SendingTheSyncValueAsZero()
        => Assert.Equal(Packet(0x13, 20, 0, 255, 13), FlexReceiverProtocol.EncodeSpeed(new byte[] { 20, 6, 255, 13 }));

    [Fact]
    public void EncodeSpeed_RejectsMoreSlotsThanThePacketHolds_AndNull() {
        Assert.Equal(64, FlexReceiverProtocol.EncodeSpeed(new byte[63]).Length);
        Assert.Throws<ArgumentException>(() => FlexReceiverProtocol.EncodeSpeed(new byte[64]));
        Assert.Throws<ArgumentNullException>(() => FlexReceiverProtocol.EncodeSpeed(null!));
    }

    // The whole 64-byte packet: one byte per fan, the rest zero. Fan types 43 and 48 are SL-INF FLEX
    // LCD fans (BindLcd), 45 and 46 plain SL-INF FLEX, 51 a TL FLEX LCD fan, 63 a P28 V2.
    [Theory]
    [InlineData("TlFlex", 50, 3, new byte[] { 51, 51, 51, 0 }, new[] { 128, 128, 128 })]
    [InlineData("TlFlex", 0, 0, new byte[] { 0, 0, 0, 0 }, new[] { 13 })]   // no fan reported: one slot, as Math.Max(1, fanNum)
    [InlineData("TlFlexLcd", 0, 2, new byte[] { 51, 53, 0, 0 }, new[] { 3, 3 })]
    [InlineData("TlFlexLcd", 100, 2, new byte[] { 51, 53, 0, 0 }, new[] { 255, 255 })]
    [InlineData("SlInfinityFlexLcd", 5, 4, new byte[] { 43, 45, 46, 48 }, new[] { 26, 26, 26, 26 })]
    [InlineData("SlInfinityFlexLcd", 0, 4, new byte[] { 43, 45, 46, 48 }, new[] { 3, 13, 13, 3 })]
    [InlineData("SlInfinityFlexLcd", 0, 0, new byte[] { 0, 0, 0, 0 }, new[] { 13 })] // the one slot of no fan: no screen
    [InlineData("SlInfinityFlexLcd", 1, 2, new byte[] { 43, 45, 0, 0 }, new[] { 26, 26 })]
    [InlineData("P28V2", 0, 1, new byte[] { 63, 0, 0, 0 }, new[] { 3 })]
    [InlineData("P28V2", 11, 1, new byte[] { 63, 0, 0, 0 }, new[] { 28 })]
    public void EncodeSpeed_GivesEachFanTheFamilysPwm(string familyName, int duty, int fanCount, byte[] fanTypes, int[] expected) {
        var family = Enum.Parse<FlexReceiverFamily>(familyName);
        Assert.Equal(Packet(0x13, expected), FlexReceiverProtocol.EncodeSpeed(family, duty, fanCount, fanTypes));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    public void EncodeSpeed_RejectsAFanCountARecordCannotCarry(int fanCount)
        => Assert.Throws<ArgumentOutOfRangeException>(() => FlexReceiverProtocol.EncodeSpeed(FlexReceiverFamily.TlFlex, 50, fanCount, new byte[4]));

    [Fact]
    public void EncodeSpeed_RejectsFanTypesThatAreNotOnePerSlot() {
        Assert.Throws<ArgumentNullException>(() => FlexReceiverProtocol.EncodeSpeed(FlexReceiverFamily.TlFlex, 50, 1, null!));
        Assert.Throws<ArgumentException>(() => FlexReceiverProtocol.EncodeSpeed(FlexReceiverFamily.TlFlex, 50, 1, new byte[3]));
    }

    [Theory]
    [InlineData(new byte[] { 0x13, 0 }, true)]
    [InlineData(new byte[] { 0x13, 0, 9, 9 }, true)]
    [InlineData(new byte[] { 0x13, 1 }, false)]
    [InlineData(new byte[] { 0x12, 0 }, false)]
    [InlineData(new byte[] { 0x13 }, false)]
    public void IsSpeedAccepted_RequiresTheEchoAndAZeroStatus(byte[] reply, bool expected)
        => Assert.Equal(expected, FlexReceiverProtocol.IsSpeedAccepted(reply));

    [Fact]
    public void IsSpeedAccepted_RejectsNull()
        => Assert.Throws<ArgumentNullException>(() => FlexReceiverProtocol.IsSpeedAccepted(null!));

    // A status reply read for a speed command, or a speed reply read for a status request, was left in
    // the pipe by an earlier exchange; a reply echoing neither (a receiver that does not echo the
    // status request) is not one.
    [Fact]
    public void IsOtherCommandsReply_IsTheOtherCommandsEcho_Only() {
        byte[] status = FlexReceiverProtocol.EncodeStatusRequest();
        byte[] speed = FlexReceiverProtocol.EncodeSpeed(new byte[] { 50 });

        Assert.True(FlexReceiverProtocol.IsOtherCommandsReply(speed, new byte[] { 0x12, 0xA1 }));
        Assert.True(FlexReceiverProtocol.IsOtherCommandsReply(status, new byte[] { 0x13, 0 }));
        Assert.False(FlexReceiverProtocol.IsOtherCommandsReply(speed, new byte[] { 0x13, 1 }));
        Assert.False(FlexReceiverProtocol.IsOtherCommandsReply(status, new byte[] { 0x12 }));
        Assert.False(FlexReceiverProtocol.IsOtherCommandsReply(status, new byte[] { 0x00, 0xA1 }));
        Assert.False(FlexReceiverProtocol.IsOtherCommandsReply(status, Array.Empty<byte>()));
        Assert.False(FlexReceiverProtocol.IsOtherCommandsReply(Array.Empty<byte>(), new byte[] { 0x13 }));
        Assert.Throws<ArgumentNullException>(() => FlexReceiverProtocol.IsOtherCommandsReply(null!, status));
        Assert.Throws<ArgumentNullException>(() => FlexReceiverProtocol.IsOtherCommandsReply(status, null!));
    }
}
