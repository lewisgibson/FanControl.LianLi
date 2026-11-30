#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using FanControl.LianLi.Protocol;
using Xunit;

namespace FanControl.LianLi.Tests.Protocol;

public sealed class TinyUzRgbEncoderTests {
    [Fact]
    public void EncodesLiteralsAndTheEndMarkerExactly() {
        Assert.Throws<ArgumentNullException>(() => TinyUzRgbEncoder.Encode(null!));
        Assert.Equal(new byte[] { 3, 0, 0, 0, 0x33, 0x11, 0x22, 0 }, TinyUzRgbEncoder.Encode(new byte[] { 0x11, 0x22 }));
    }

    [Fact]
    public void MonochromeAndColorRunsRoundTrip() {
        byte[] expected = new byte[1500];
        for (int i = 150; i < 1200; i += 3) {
            expected[i] = 0xFA;
            expected[i + 1] = 0x11;
            expected[i + 2] = 0xFE;
        }

        byte[] encoded = TinyUzRgbEncoder.Encode(expected);
        Assert.True(encoded.Length < 30);
        Assert.Equal(expected, Decode(encoded));
    }

    internal static byte[] Decode(byte[] encoded) {
        Assert.Equal(new byte[] { 3, 0, 0, 0 }, encoded[..4]);
        int next = 4;
        int bits = 0;
        int remaining = 0;
        bool followsLiteral = false;
        var output = new List<byte>();
        int ReadBit() {
            if (remaining == 0) {
                bits = encoded[next++];
                remaining = 8;
            }

            int bit = bits & 1;
            bits >>= 1;
            remaining--;
            return bit;
        }

        while (true) {
            if (ReadBit() == 1) {
                followsLiteral = true;
                output.Add(encoded[next++]);
                continue;
            }

            int length = 0;
            while (true) {
                length = length * 2 + ReadBit();
                if (ReadBit() == 0) {
                    break;
                }

                length++;
            }

            if (followsLiteral) {
                Assert.Equal(0, ReadBit());
            }

            followsLiteral = false;
            int distance = encoded[next++];
            if (distance == 0) {
                Assert.Equal(3, length);
                Assert.Equal(encoded.Length, next);
                return output.ToArray();
            }

            for (int i = 0; i < length + 2; i++) {
                output.Add(output[output.Count - distance]);
            }
        }
    }
}
#endif
