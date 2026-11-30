#if ENABLE_LIGHTING
using System;
using System.Security.Cryptography;
using System.Text;
using FanControl.LianLi.Protocol;
using Xunit;

namespace FanControl.LianLi.Tests.Protocol;

public sealed class WirelessLcdProtocolTests {
    [Fact]
    public void CommandsUseExpectedLcdOpcodesAndPadding() {
        Assert.Equal(Expected(0x0F, 120, 0), PlainHeader(WirelessLcdProtocol.FrameRate(0x12345678)));
        Assert.Equal(Expected(0x0A, 0, 0), PlainHeader(WirelessLcdProtocol.FirmwareVersion(0x12345678)));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(25, 10)]
    [InlineData(37, 20)]
    [InlineData(50, 30)]
    [InlineData(62, 35)]
    [InlineData(75, 40)]
    [InlineData(100, 100)]
    public void BacklightUsesTheLegacyPanelCalibration(int percent, byte expected) =>
        Assert.Equal(Expected(0x0E, expected, 0), PlainHeader(WirelessLcdProtocol.Backlight(percent, 0x12345678)));

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public void BacklightRejectsInvalidPercentage(int percent) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => WirelessLcdProtocol.Backlight(percent, 0));

    [Fact]
    public void FirmwareTextMustComeFromAMatchingReplyAndStayPrintableAndBounded() {
        Assert.Null(WirelessLcdProtocol.ReadFirmwareVersion(null));
        Assert.Null(WirelessLcdProtocol.ReadFirmwareVersion(new byte[8]));
        var reply = new byte[512];
        Assert.Null(WirelessLcdProtocol.ReadFirmwareVersion(reply));
        reply[0] = 0x0A;
        Assert.Null(WirelessLcdProtocol.ReadFirmwareVersion(reply));
        byte[] version = Encoding.ASCII.GetBytes(" 1.02 ");
        Array.Copy(version, 0, reply, 8, version.Length);
        Assert.Equal("1.02", WirelessLcdProtocol.ReadFirmwareVersion(reply));
        reply[8] = 31;
        Assert.Null(WirelessLcdProtocol.ReadFirmwareVersion(reply));
        reply[8] = 127;
        Assert.Null(WirelessLcdProtocol.ReadFirmwareVersion(reply));
        Array.Fill(reply, (byte)'V', 8, reply.Length - 8);
        Assert.Equal(new string('V', 32), WirelessLcdProtocol.ReadFirmwareVersion(reply));
        Assert.Equal("V", WirelessLcdProtocol.ReadFirmwareVersion(reply[..9]));
    }

    [Fact]
    public void TimestampAdvancesForSameMillisecondCommandsAndForcesRenewalAfterLongUptime() {
        Assert.Equal(1U, WirelessLcdProtocol.NextTimestamp(-1, 0));
        Assert.Equal(505U, WirelessLcdProtocol.NextTimestamp(505, 410));
        Assert.Equal(506U, WirelessLcdProtocol.NextTimestamp(505, 505));
        Assert.Equal(uint.MaxValue, WirelessLcdProtocol.NextTimestamp(uint.MaxValue, uint.MaxValue - 1));
        Assert.Throws<InvalidOperationException>(() => WirelessLcdProtocol.NextTimestamp(uint.MaxValue + 1L, 25));
        Assert.Throws<InvalidOperationException>(() => WirelessLcdProtocol.NextTimestamp(700, uint.MaxValue));
        Assert.False(WirelessLcdProtocol.IsPanel(0x1CBE, 0x777));
        Assert.False(WirelessLcdProtocol.IsPanel(0x0416, 6));
        Assert.True(WirelessLcdProtocol.IsPanel(0x1CBE, 6));
    }

    [Fact]
    public void FrameHasBigEndianPayloadSizeAndClearsTheOldPayload() {
        var transfer = new byte[WirelessLcdProtocol.FrameLength];
        Array.Fill(transfer, (byte)0xFF);
        var jpeg = new byte[257];
        Array.Fill(jpeg, (byte)0x12);
        WirelessLcdProtocol.EncodeFrame(transfer, jpeg, 0x12345678);
        byte[] expected = Expected(0x65, 0, 1);
        expected[10] = 1;
        Assert.Equal(expected, PlainHeader(transfer));
        Assert.Equal(jpeg, transfer[512..769]);
        Assert.All(transfer[769..], value => Assert.Equal(0, value));
    }

    [Fact]
    public void InvalidTransferAndPayloadSizesAreRejected() {
        Assert.Throws<ArgumentException>(() => WirelessLcdProtocol.EncodeFrame(new byte[1], new byte[1], 1));
        var transfer = new byte[WirelessLcdProtocol.FrameLength];
        Assert.Throws<ArgumentException>(() => WirelessLcdProtocol.EncodeFrame(transfer, Array.Empty<byte>(), 1));
        Assert.Throws<ArgumentException>(() => WirelessLcdProtocol.EncodeFrame(transfer, transfer, 1));
    }

    private static byte[] Expected(byte command, byte firstParameter, byte lastParameter) {
        var expected = new byte[512];
        byte[] prefix = { command, 0, 0x1A, 0x6D, 0x78, 0x56, 0x34, 0x12, firstParameter, 0, 0, lastParameter };
        Array.Copy(prefix, expected, prefix.Length);
        Array.Fill(expected, (byte)8, 504, 8);
        return expected;
    }

    private static byte[] PlainHeader(byte[] transfer) {
        byte[] key = Encoding.ASCII.GetBytes("slv3tuzx");
#pragma warning disable CA5351 // The decrypted bytes are only a vendor protocol test vector.
        using DES cipher = DES.Create();
#pragma warning restore CA5351
        cipher.Padding = PaddingMode.None;
        using ICryptoTransform decoder = cipher.CreateDecryptor(key, key);
        return decoder.TransformFinalBlock(transfer, 0, 512);
    }
}
#endif
