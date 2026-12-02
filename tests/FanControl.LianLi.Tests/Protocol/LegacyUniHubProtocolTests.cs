using System;
using FanControl.LianLi.Protocol;
using Xunit;

namespace FanControl.LianLi.Tests.Protocol;

/// <summary>
/// The original Uni Hub's register map and encodings, as confirmed on hardware: a channel's speed is
/// a target rpm, two bytes little-endian, at 0xE8A0 + 2*ch, committed at 0xE890 + ch; its rpm reads
/// back from 0xE800 + 2*ch; the fan mode [31 F0] goes to 0xE021 and commits at 0xE02F.
/// </summary>
public class LegacyUniHubProtocolTests {
    [Theory]
    [InlineData(0, 0xE8A0, 0xE890, 0xE800)]
    [InlineData(1, 0xE8A2, 0xE891, 0xE802)]
    [InlineData(2, 0xE8A4, 0xE892, 0xE804)]
    [InlineData(3, 0xE8A6, 0xE893, 0xE806)]
    public void Registers_FollowOpenRgbsMap(int channel, int speed, int commit, int rpm) {
        Assert.Equal(speed, LegacyUniHubProtocol.SpeedRegister(channel));
        Assert.Equal(commit, LegacyUniHubProtocol.SpeedCommitRegister(channel));
        Assert.Equal(rpm, LegacyUniHubProtocol.RpmRegister(channel));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    public void Registers_RefuseAChannelThatDoesNotExist(int channel)
        => Assert.Throws<ArgumentOutOfRangeException>(() => LegacyUniHubProtocol.SpeedRegister(channel));

    [Theory]
    [InlineData(0, 800)]
    [InlineData(50, 1350)]
    [InlineData(100, 1900)]
    [InlineData(-5, 800)]
    [InlineData(150, 1900)]
    public void RpmFromDuty_SpansEightHundredToNineteenHundred(int duty, int rpm)
        => Assert.Equal(rpm, LegacyUniHubProtocol.RpmFromDuty(duty));

    [Theory]
    [InlineData(800, 0x20, 0x03)]   // OpenRGB's "quiet" 0x2003
    [InlineData(1570, 0x22, 0x06)]  // OpenRGB's "high speed" 0x2206
    [InlineData(1900, 0x6C, 0x07)]  // OpenRGB's "full speed" 0x6c07
    [InlineData(500, 0x20, 0x03)]   // clamped to the minimum
    public void EncodeSpeed_IsLittleEndianRpm(int rpm, byte low, byte high)
        => Assert.Equal(new[] { low, high }, LegacyUniHubProtocol.EncodeSpeed(rpm));

    [Fact]
    public void ModeAndCommit_AreOpenRgbsBytes() {
        Assert.Equal(new byte[] { 0x31, 0xF0 }, LegacyUniHubProtocol.EncodeAllChannelsUnderHub());
        Assert.Equal(new byte[] { 0x01 }, LegacyUniHubProtocol.EncodeCommit());
    }

    [Fact]
    public void DecodeRpm_ReadsLittleEndian_AndRejectsAShortReply() {
        Assert.Equal(855, LegacyUniHubProtocol.DecodeRpm(new byte[] { 0x57, 0x03 }));
        Assert.Equal(0, LegacyUniHubProtocol.DecodeRpm(new byte[] { 0x00, 0x00 }));
        Assert.Null(LegacyUniHubProtocol.DecodeRpm(new byte[] { 0x57 }));
        Assert.Null(LegacyUniHubProtocol.DecodeRpm(null!));
    }

    [Fact]
    public void IsHub_MatchesOnlyTheOriginalHub() {
        Assert.True(LegacyUniHubProtocol.IsHub(0x0CF2, 0x7750));
        Assert.False(LegacyUniHubProtocol.IsHub(0x0CF2, 0xA100));
        Assert.False(LegacyUniHubProtocol.IsHub(0x0416, 0x7750));
    }
}
