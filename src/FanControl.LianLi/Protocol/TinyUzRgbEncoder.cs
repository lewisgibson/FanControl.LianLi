#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;

namespace FanControl.LianLi.Protocol;

/// <summary>Encodes RGB literals and runs of repeated bytes or RGB triples in the firmware's TinyUZ format.</summary>
internal sealed class TinyUzRgbEncoder {
    // The four-byte little-endian dictionary size covers the longest distance used here (one RGB triple).
    private readonly List<byte> _output = new List<byte> { 3, 0, 0, 0 };
    private int _bitmap;
    private int _bitCount;
    private bool _afterLiteral;

    public static byte[] Encode(byte[] pixels) {
        if (pixels is null) {
            throw new ArgumentNullException(nameof(pixels));
        }

        var encoder = new TinyUzRgbEncoder();
        for (int at = 0; at < pixels.Length;) {
            int mono = Match(pixels, at, 1);
            int rgb = Match(pixels, at, 3);
            int length = Math.Max(mono, rgb);
            if (length >= 4) {
                encoder.Dictionary(length - 2, mono >= rgb ? (byte)1 : (byte)3);
                at += length;
            } else {
                encoder.Bit(1); // Literal byte.
                encoder._output.Add(pixels[at++]);
                encoder._afterLiteral = true;
            }
        }

        encoder.Dictionary(3, 0); // Distance zero reserves the stream-end control.
        return encoder._output.ToArray();
    }

    private static int Match(byte[] data, int at, int distance) {
        if (at < distance) {
            return 0;
        }

        int next = at;
        while (next < data.Length && data[next] == data[next - distance]) {
            next++;
        }

        return next - at;
    }

    private void Dictionary(int value, byte distance) {
        Bit(0); // Dictionary copy or control. The length uses one payload bit per group.
        int digits = 1;
        for (int limit = 2; value >= limit; limit <<= 1) {
            value -= limit;
            digits++;
        }

        while (digits > 0) {
            digits--;
            Bit((value >> digits) & 1);
            Bit(digits == 0 ? 0 : 1);
        }

        if (_afterLiteral) {
            Bit(0); // Always provide the distance explicitly.
        }

        _output.Add(distance);
        _afterLiteral = false;
    }

    private void Bit(int bit) {
        if (_bitCount == 0) {
            _bitmap = _output.Count;
            _output.Add(0);
        }

        _output[_bitmap] |= (byte)(bit << _bitCount);
        _bitCount = (_bitCount + 1) % 8;
    }
}
#endif
