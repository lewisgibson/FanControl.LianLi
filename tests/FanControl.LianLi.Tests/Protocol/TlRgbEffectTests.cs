#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.Linq;
using FanControl.LianLi.Protocol;
using Xunit;

namespace FanControl.LianLi.Tests.Protocol;

public sealed class TlRgbEffectTests {
    public static IEnumerable<object[]> NativeAnimations() => TlRgbMode.All.Where(mode => mode.Native && mode.Animated)
        .Select(mode => new object[] { mode.Id });

    [Theory]
    [MemberData(nameof(NativeAnimations))]
    public void EveryListedAnimationFitsOneHardwareLoopAndHonorsItsAdvertisedControls(string name) {
        var mode = Assert.IsType<TlRgbMode>(TlRgbMode.Find(name));
        WirelessSavedEffect Render(bool reverse, int speed, int accent) => TlRgbEffect.Render(name, 0x248ACE, 75, speed, reverse, 4, accent);
        var effect = Render(false, 80, 0xE63802);
        byte[] frames = TinyUzRgbEncoderTests.Decode(effect.Data);
        int frameSize = 104 * 3;
        Assert.Equal(24 * frameSize, frames.Length);
        Assert.InRange(effect.Data.Length, 1, 254 * 220);
        Assert.Contains(Enumerable.Range(1, 23), i => !frames.AsSpan(i * frameSize, frameSize).SequenceEqual(frames.AsSpan(0, frameSize)));
        Assert.Equal(effect.Data, Render(false, 10, 0xE63802).Data);
        Assert.NotEqual(effect.Interval, Render(false, 10, 0xE63802).Interval);
        Assert.Equal(mode.Direction, !effect.Data.SequenceEqual(Render(true, 80, 0xE63802).Data));
        Assert.Equal(mode.SecondColor, !effect.Data.SequenceEqual(Render(false, 80, 0x00FF99).Data));
    }

    [Fact]
    public void EachCatalogueEntryHasADistinctLoopAndReadableLabels() {
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (TlRgbMode mode in TlRgbMode.All.Where(mode => mode.Animated)) {
            var encoded = TlRgbEffect.Render(mode.Id, 0xFF1100, 100, 50, false, 2, 0x0088FF);
            Assert.True(hashes.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(encoded.Data))), mode.Id);
            Assert.False(string.IsNullOrWhiteSpace(mode.English));
            Assert.False(string.IsNullOrWhiteSpace(mode.German));
        }
        Assert.Throws<ArgumentException>(() => TlRgbEffect.Render("keep", 0, 100, 10, false, 1));
    }

    [Fact]
    public void RunwayPaintAndShuttersAddressBothThirteenPixelStripsInThePublishedOrder() {
        foreach (string name in new[] { "runway", "paint", "door" }) {
            byte[] frame = TinyUzRgbEncoderTests.Decode(TlRgbEffect.Render(name, 0x2468AC, 100, 50, false, 1, 0xDF9B57).Data);
            var expected = new List<byte>();
            for (int phase = 0; phase < 24; phase++) {
                double time = phase / 24d;
                for (int led = 0; led < 26; led++) {
                    double x = (led % 13) / 12d;
                    double runway = 4 * x - time;
                    bool first = name switch {
                        "runway" => runway - Math.Floor(runway) < 0.4,
                        "paint" => x <= time,
                        _ => Math.Abs(2 * x - 1) < (1 + Math.Cos(2 * Math.PI * time)) / 2,
                    };
                    expected.AddRange(first ? new byte[] { 0x24, 0x68, 0xAC } : new byte[] { 0xDF, 0x9B, 0x57 });
                }
            }
            Assert.Equal(expected, frame);
        }
    }

    [Theory]
    [InlineData("split", 0)]
    [InlineData("meteor", 13)]
    [InlineData("prism", 23)]
    public void OffscreenPreviewUsesTheSameRowsAsTheCompressedReceiverPayload(string id, int frame) {
        var mode = Assert.IsType<TlRgbMode>(TlRgbMode.Find(id));
        var wire = TinyUzRgbEncoderTests.Decode(TlRgbEffect.Render(id, 0x802060, 80, 20, true, 2, 0x6070FF).Data);
        int start = frame * 156;
        byte[] expected = wire[start..(start + 39)].Concat(wire[(start + 78)..(start + 117)])
            .Concat(wire[(start + 39)..(start + 78)]).Concat(wire[(start + 117)..(start + 156)]).ToArray();
        Assert.Equal(expected, TlRgbEffect.Preview(mode, 0x802060, 0x6070FF, 80, true, 2, null, frame));
        Assert.Throws<ArgumentException>(() => TlRgbEffect.Preview(mode, 0, 0, 20, false, 1, null, 24));
        Assert.Throws<ArgumentException>(() => TlRgbEffect.Preview(mode, 0, 0, 20, false, 0, null, 0));
        Assert.Throws<ArgumentException>(() => TlRgbEffect.Preview(mode, 0, 0, 20, false, 5, null, 0));
        Assert.Throws<ArgumentException>(() => TlRgbEffect.Preview(mode, 0, 0, 20, false, 1, null, -1));
        Assert.Throws<ArgumentException>(() => TlRgbEffect.Preview(TlRgbMode.Find("keep")!, 0, 0, 20, false, 1, null, 0));
        Assert.Equal(1, TlRgbEffect.Render("meteor", 0xFF00FF, 0, 50, true, 1).TotalFrame);
    }

    [Fact]
    public void StaticUsesTlLedCountAndScalesColor() {
        WirelessSavedEffect effect = TlRgbEffect.Render("solid", 0xA08040, 50, 50, false, 3);
        Assert.Equal(78, effect.LedNum);
        Assert.Equal(1, effect.TotalFrame);
        Assert.Equal(0x80, effect.EffectIndex[0] & 0x80);
        byte[] pixels = TinyUzRgbEncoderTests.Decode(effect.Data);
        Assert.Equal(234, pixels.Length);
        for (int i = 0; i < pixels.Length; i += 3) {
            Assert.Equal(new byte[] { 80, 64, 32 }, pixels[i..(i + 3)]);
        }
    }

    [Theory]
    [InlineData("wave")]
    [InlineData("chase")]
    public void DirectionChangesTheSpatialPatternAndSpeedChangesTiming(string mode) {
        WirelessSavedEffect forward = TlRgbEffect.Render(mode, 0xFFFFFF, 100, 25, false, 4);
        WirelessSavedEffect backward = TlRgbEffect.Render(mode, 0xFFFFFF, 100, 25, true, 4);
        WirelessSavedEffect faster = TlRgbEffect.Render(mode, 0xFFFFFF, 100, 100, false, 4);
        Assert.NotEqual(forward.Data, backward.Data);
        Assert.Equal(forward.Data, faster.Data);
        Assert.NotEqual(forward.EffectIndex, faster.EffectIndex);
        Assert.True(faster.Interval < forward.Interval);
        Assert.InRange(forward.Data.Length, 1, 12_288);
        Assert.Equal(24 * 104 * 3, TinyUzRgbEncoderTests.Decode(forward.Data).Length);
    }

    [Fact]
    public void BreatheDimsUniformlyAndOffUsesOneBlackFrame() {
        WirelessSavedEffect breathe = TlRgbEffect.Render("breathe", 0xFF0000, 100, 25, false, 1);
        byte[] pixels = TinyUzRgbEncoderTests.Decode(breathe.Data);
        Assert.True(pixels[0] > pixels[12 * 78]);
        Assert.Equal(pixels[0], pixels[75]);
        WirelessSavedEffect off = TlRgbEffect.Render("off", 0xFFFFFF, 100, 100, false, 1);
        Assert.Equal(1, off.TotalFrame);
        Assert.All(TinyUzRgbEncoderTests.Decode(off.Data), value => Assert.Equal(0, value));
        Assert.Throws<ArgumentOutOfRangeException>(() => TlRgbEffect.Render("solid", 0, 50, 25, false, 0));
        Assert.Throws<ArgumentException>(() => TlRgbEffect.Render("unrecognised", 0, 100, 25, false, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoSidesUseThirteenPixelsEachAndKeepTheExistingColorScale(bool reverse) {
        WirelessSavedEffect effect = TlRgbEffect.Render("split", 0xFE0000, 50, 50, reverse, 2, 0x0000FE);
        var expected = new byte[2 * TlRgbEffect.LedsPerFan * 3];
        for (int led = 0; led < 2 * TlRgbEffect.LedsPerFan; led++) {
            bool red = (led % TlRgbEffect.LedsPerFan < 13) != reverse;
            expected[led * 3 + (red ? 0 : 2)] = 127;
        }
        Assert.Equal(1, effect.TotalFrame);
        Assert.Equal(expected, TinyUzRgbEncoderTests.Decode(effect.Data));
    }

    [Fact]
    public void IndividualLedsKeepBothSidesAndEachFanIndependent() {
        var colors = new int?[28];
        colors[0] = 0xFE0000;
        colors[13] = 0x0000FE;
        colors[26] = 0x00FE00;
        var effect = TlRgbEffect.Render("pixels", 0x040608, 50, 90, false, 2, pixels: colors);
        byte[] expected = new byte[2 * 26 * 3];
        for (int led = 0; led < 52; led++) {
            byte[] rgb = led switch {
                0 => new byte[] { 127, 0, 0 },
                13 => new byte[] { 0, 0, 127 },
                26 => new byte[] { 0, 127, 0 },
                _ => new byte[] { 2, 3, 4 }
            };
            rgb.CopyTo(expected, led * 3);
        }
        Assert.Equal(1, effect.TotalFrame);
        Assert.Equal(expected, TinyUzRgbEncoderTests.Decode(effect.Data));
        Assert.Equal(expected[..78], TinyUzRgbEncoderTests.Decode(TlRgbEffect.Render("pixels", 0x040608, 50, 10, true, 1, pixels: colors).Data));
        Assert.Equal(TlRgbEffect.Render("solid", 256, 90, 50, false, 1).Data, TlRgbEffect.Render("pixels", 256, 90, 50, false, 1).Data);
    }

    [Fact]
    public void GradientMatchesOnBothSidesAndReversesEndpoints() {
        byte[] Pixels(bool reverse) => TinyUzRgbEncoderTests.Decode(TlRgbEffect.Render("gradient", 0xFF0000, 100, 50, reverse, 1, 0x0000FF).Data);
        byte[] forward = Pixels(false);
        Assert.Equal(new byte[] { 255, 0, 0 }, forward[..3]);
        Assert.Equal(new byte[] { 128, 0, 128 }, forward[18..21]);
        Assert.Equal(new byte[] { 0, 0, 255 }, forward[36..39]);
        Assert.Equal(forward[..39], forward[39..]);
        Assert.Equal(forward[36..39], Pixels(true)[..3]);
        Assert.Equal(forward[..3], Pixels(true)[36..39]);
    }

    [Fact]
    public void SpectrumRunsAsAChangingHardwareLoopWithinTheExistingBudget() {
        WirelessSavedEffect spectrum = TlRgbEffect.Render("rainbow", 0, 100, 100, false, 4);
        byte[] frames = TinyUzRgbEncoderTests.Decode(spectrum.Data);
        Assert.Equal(24, spectrum.TotalFrame);
        Assert.Equal(24 * 104 * 3, frames.Length);
        Assert.Equal(new byte[] { 255, 0, 0 }, frames[..3]);
        Assert.NotEqual(frames[..3], frames[312..315]);
        Assert.InRange(spectrum.Data.Length, 1, 12_288);
    }
}
#endif
