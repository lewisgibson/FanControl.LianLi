#if ENABLE_LIGHTING
using System.IO;
using System.Security.Cryptography;

namespace FanControl.LianLi.Devices;

/// <summary>Accept only bounded JPEG and PNG input before handing a file to Windows for decoding.</summary>
internal static class WirelessLcdPicture {
    public const int MaxInputBytes = 8 * 1024 * 1024;

    public static byte[] Read(string path, int limit) {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return Read(stream, limit);
    }

    internal static byte[] Read(Stream stream, int limit) {
        if (stream.Length < 4 || stream.Length > limit) {
            throw new InvalidDataException("Picture exceeds the supported file size or is empty.");
        }
        var bytes = new byte[(int)stream.Length];
        int offset = 0;
        while (offset < bytes.Length) {
            int count = stream.Read(bytes, offset, bytes.Length - offset);
            if (count == 0) { throw new EndOfStreamException(); }
            offset += count;
        }
        return bytes;
    }

    public static string Id(byte[] pixels) {
        using SHA256 hash = SHA256.Create();
        return System.BitConverter.ToString(hash.ComputeHash(pixels)).Replace("-", "");
    }

    public static void CheckInput(byte[] bytes) {
        if (bytes.Length <= MaxInputBytes && bytes.Length >= 24 && bytes[0] == 137 && bytes[1] == 80 && bytes[2] == 78 && bytes[3] == 71
            && bytes[4] == 13 && bytes[5] == 10 && bytes[6] == 26 && bytes[7] == 10
            && bytes[12] == 73 && bytes[13] == 72 && bytes[14] == 68 && bytes[15] == 82) {
            CheckDimensions(U32(16), U32(20));
            return;
        }
        if (bytes.Length <= MaxInputBytes && bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8) {
            int offset = 2;
            while (offset + 3 < bytes.Length && bytes[offset++] == 0xFF) {
                int marker = bytes[offset++];
                if (marker == 0xFF) { offset--; continue; }
                int length = U16(offset);
                if (length < 2 || length > bytes.Length - offset || marker == 0xDA || marker == 0xD9) { break; }
                if (marker == 0xC0 || marker == 0xC1 || marker == 0xC2) {
                    if (length < 8) { break; }
                    CheckDimensions(U16(offset + 5), U16(offset + 3));
                    return;
                }
                offset += length;
            }
        }
        throw new InvalidDataException("Choose a JPEG or PNG picture (up to 8 MiB and 16 megapixels).");

        int U16(int index) => bytes[index] * 256 + bytes[index + 1];
        long U32(int index) => (long)U16(index) * 65536 + U16(index + 2);
    }

    internal static void CheckDimensions(long width, long height) {
        if (width <= 0 || height <= 0 || width > 8192 || height > 8192 || width * height > 16 * 1024 * 1024) {
            throw new InvalidDataException("Picture dimensions exceed the supported limit.");
        }
    }
}
#endif
