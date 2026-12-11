using System;
using FanControl.LianLi.Protocol;
using Xunit;

namespace FanControl.LianLi.Tests.Protocol;

/// <summary>
/// The original Uni Hub's register map and encodings, as L-Connect 1's LianLi.dll writes them: a
/// channel's speed is a target rpm, two bytes little-endian, at 0xE8A0 + 2*ch; its rpm/duty switch
/// is 0xE890 + ch, 01 for rpm and 00 for duty; its duty (one byte) is at 0xE818 + 2*ch; its rpm reads
/// back from 0xE800 + 2*ch; the fan mode [31 F0|header bits] and the lighting source [30 01] go to
/// 0xE021 and commit at 0xE02F; the version at 0xB500 is five bytes, the first 0xE0.
/// </summary>
public class LegacyUniHubProtocolTests {
    [Theory]
    [InlineData(0, 0xE8A0, 0xE890, 0xE818, 0xE800)]
    [InlineData(1, 0xE8A2, 0xE891, 0xE81A, 0xE802)]
    [InlineData(2, 0xE8A4, 0xE892, 0xE81C, 0xE804)]
    [InlineData(3, 0xE8A6, 0xE893, 0xE81E, 0xE806)]
    public void Registers_FollowLConnectOnesMap(int channel, int speed, int rpmMode, int duty, int rpm) {
        Assert.Equal(speed, LegacyUniHubProtocol.SpeedRegister(channel));
        Assert.Equal(rpmMode, LegacyUniHubProtocol.RpmModeRegister(channel));
        Assert.Equal(duty, LegacyUniHubProtocol.DutyRegister(channel));
        Assert.Equal(rpm, LegacyUniHubProtocol.RpmRegister(channel));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    public void Registers_RefuseAChannelThatDoesNotExist(int channel) {
        Assert.Throws<ArgumentOutOfRangeException>(() => LegacyUniHubProtocol.SpeedRegister(channel));
        Assert.Throws<ArgumentOutOfRangeException>(() => LegacyUniHubProtocol.RpmModeRegister(channel));
        Assert.Throws<ArgumentOutOfRangeException>(() => LegacyUniHubProtocol.DutyRegister(channel));
        Assert.Throws<ArgumentOutOfRangeException>(() => LegacyUniHubProtocol.RpmRegister(channel));
    }

    [Fact]
    public void TheRequestsAndGlobalRegisters_AreLConnectOnes() {
        Assert.Equal(0x80, LegacyUniHubProtocol.WriteRequest);
        Assert.Equal(0x81, LegacyUniHubProtocol.ReadRequest);
        Assert.Equal(0xE021, LegacyUniHubProtocol.ActionRegister);
        Assert.Equal(0xE02F, LegacyUniHubProtocol.CommitRegister);
        Assert.Equal(0xB500, LegacyUniHubProtocol.VersionRegister);
    }

    [Theory]
    [InlineData(0, 800)]
    [InlineData(50, 1350)]
    [InlineData(100, 1900)]
    [InlineData(-5, 800)]
    [InlineData(150, 1900)]
    public void RpmFromDuty_SpansEightHundredToNineteenHundred(int duty, int rpm)
        => Assert.Equal(rpm, LegacyUniHubProtocol.RpmFromDuty(duty));

    [Theory]
    [InlineData(800, 0x20, 0x03)]   // L-Connect 1's "quiet"
    [InlineData(1570, 0x22, 0x06)]  // its "high speed"
    [InlineData(1900, 0x6C, 0x07)]  // its "full speed"
    [InlineData(500, 0x20, 0x03)]   // clamped to the minimum
    [InlineData(2500, 0x6C, 0x07)]  // clamped to the maximum
    public void EncodeSpeed_IsLittleEndianRpm(int rpm, byte low, byte high)
        => Assert.Equal(new[] { low, high }, LegacyUniHubProtocol.EncodeSpeed(rpm));

    [Fact]
    public void SwitchDutyLightingSourceAndCommit_AreLConnectOnesBytes() {
        Assert.Equal(new byte[] { 0x01 }, LegacyUniHubProtocol.EncodeRpmMode());
        Assert.Equal(new byte[] { 0x00 }, LegacyUniHubProtocol.EncodeDutyMode());
        Assert.Equal(new byte[] { 0x00 }, LegacyUniHubProtocol.EncodeHandedOverDuty());
        Assert.Equal(new byte[] { 0x30, 0x01 }, LegacyUniHubProtocol.EncodeLightingSource(fromMotherboard: true));
        Assert.Equal(new byte[] { 0x30, 0x00 }, LegacyUniHubProtocol.EncodeLightingSource(fromMotherboard: false));
        Assert.Equal(new byte[] { 0x01 }, LegacyUniHubProtocol.EncodeCommit());
    }

    // Ec_SwitchFan with the all-channels mask writes {0x31, value - 0x10}, value holding bit n for
    // each channel on the motherboard header: 0xF0 with those bits set.
    [Theory]
    [InlineData(false, false, false, false, 0xF0)]
    [InlineData(false, true, true, true, 0xFE)]
    [InlineData(true, false, true, false, 0xF5)]
    [InlineData(true, true, true, true, 0xFF)]
    public void EncodeFanMode_SetsTheBitOfEachChannelOnTheHeader(bool ch0, bool ch1, bool ch2, bool ch3, byte mode)
        => Assert.Equal(new byte[] { 0x31, mode }, LegacyUniHubProtocol.EncodeFanMode(new[] { ch0, ch1, ch2, ch3 }));

    [Fact]
    public void EncodeFanMode_RefusesAnythingButFourChannels() {
        Assert.Throws<ArgumentException>(() => LegacyUniHubProtocol.EncodeFanMode(null!));
        Assert.Throws<ArgumentException>(() => LegacyUniHubProtocol.EncodeFanMode(new bool[3]));
    }

    [Fact]
    public void DecodeRpm_ReadsLittleEndian_AndRejectsAShortReply() {
        Assert.Equal(855, LegacyUniHubProtocol.DecodeRpm(new byte[] { 0x57, 0x03 }));
        Assert.Equal(0, LegacyUniHubProtocol.DecodeRpm(new byte[] { 0x00, 0x00 }));
        Assert.Null(LegacyUniHubProtocol.DecodeRpm(new byte[] { 0x57 }));
        Assert.Null(LegacyUniHubProtocol.DecodeRpm(null!));
    }

    [Fact]
    public void IsHubVersion_WantsFiveBytes_TheFirst0xE0() {
        Assert.True(LegacyUniHubProtocol.IsHubVersion(new byte[] { 0xE0, 0x50, 0x16, 0x01, 0x03 }));
        Assert.False(LegacyUniHubProtocol.IsHubVersion(new byte[] { 0xE1, 0x50, 0x16, 0x01, 0x03 }));
        Assert.False(LegacyUniHubProtocol.IsHubVersion(new byte[] { 0xE0, 0x50, 0x16, 0x01 }));
        Assert.False(LegacyUniHubProtocol.IsHubVersion(null!));
    }

    [Theory]
    [InlineData(0x01, true)]
    [InlineData(0x12, true)]
    [InlineData(0x00, false)]
    [InlineData(0x03, false)]
    public void IsKnownVersionKind_IsTheFourthBytesLowNibbleOneOrTwo(byte fourth, bool known)
        => Assert.Equal(known, LegacyUniHubProtocol.IsKnownVersionKind(new byte[] { 0xE0, 0x50, 0x16, fourth, 0x03 }));

    [Fact]
    public void IsKnownVersionKind_IsFalse_ForAReplyThatIsNotAHubVersion()
        => Assert.False(LegacyUniHubProtocol.IsKnownVersionKind(new byte[] { 0xE0 }));

    [Fact]
    public void IsHub_MatchesOnlyTheOriginalHub() {
        Assert.True(LegacyUniHubProtocol.IsHub(0x0CF2, 0x7750));
        Assert.False(LegacyUniHubProtocol.IsHub(0x0CF2, 0xA100));
        Assert.False(LegacyUniHubProtocol.IsHub(0x0416, 0x7750));
    }
}
