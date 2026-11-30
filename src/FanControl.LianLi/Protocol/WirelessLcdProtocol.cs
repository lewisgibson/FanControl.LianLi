#if ENABLE_LIGHTING
using System;
using System.Security.Cryptography;
using System.Text;

namespace FanControl.LianLi.Protocol;

/// <summary>Volatile JPEG streaming commands for the TL Wireless LCD's separate USB device.</summary>
internal static class WirelessLcdProtocol {
    public const int VendorId = 0x1CBE;
    public const int ProductId = 0x0006;
    public const int ScreenSize = 400;
    public const int HeaderLength = 512;
    public const int FrameLength = 102400;

    // Vendor wire constant used as the DES-CBC key and IV, not as a security boundary.
    private static readonly byte[] Key = Encoding.ASCII.GetBytes("slv3tuzx");

    public static bool IsPanel(int vendorId, int productId) => vendorId == VendorId && productId == ProductId;

    // The legacy stream uses 120 at startup even when the host sends far fewer frames.
    public static byte[] FrameRate(uint timestamp) => Header(0x0F, timestamp, 0, 120);

    // The LCD expects strictly increasing 32-bit timestamps within one connection.
    public static uint NextTimestamp(long elapsedMilliseconds, uint previous) {
        if (elapsedMilliseconds > uint.MaxValue || previous == uint.MaxValue) {
            throw new InvalidOperationException("The LCD session timestamp expired; reconnect the panel.");
        }
        return Math.Max((uint)Math.Max(0, elapsedMilliseconds), previous + 1);
    }

    // The legacy panel's perceived-brightness calibration at 0, 25, 50, 75 and 100 percent.
    private static readonly byte[] BacklightLevels = { 0, 10, 30, 40, 100 };

    public static byte[] Backlight(int percent, uint timestamp) {
        if (percent < 0 || percent > 100) {
            throw new ArgumentOutOfRangeException(nameof(percent));
        }
        int segment = Math.Min(percent / 25, 3);
        int low = BacklightLevels[segment];
        int delta = BacklightLevels[segment + 1] - low;
        return Header(0x0E, timestamp, 0, (byte)(low + ((percent - segment * 25) * delta + 12) / 25));
    }

    public static byte[] FirmwareVersion(uint timestamp) => Header(0x0A, timestamp, 0, 0);

    public static string? ReadFirmwareVersion(byte[]? reply) {
        if (reply is null || reply.Length <= 8 || reply[0] != 0x0A) {
            return null;
        }
        // The optional reply puts a zero-terminated version string at byte eight.
        int end = 8;
        while (end < Math.Min(reply.Length, 40) && reply[end] != 0) {
            if (reply[end] < 32 || reply[end] > 126) { return null; }
            end++;
        }
        string value = Encoding.ASCII.GetString(reply, 8, end - 8).Trim();
        return value.Length == 0 ? null : value;
    }

    /// <summary>Fill a reusable transfer buffer with the legacy header, JPEG, and zero padding.</summary>
    public static void EncodeFrame(byte[] transfer, byte[] jpeg, uint timestamp) {
        if (transfer.Length != FrameLength) {
            throw new ArgumentException("Invalid LCD transfer buffer size.", nameof(transfer));
        }

        if (jpeg.Length == 0 || jpeg.Length > FrameLength - HeaderLength) {
            throw new ArgumentException("JPEG is outside the LCD payload size limit.", nameof(jpeg));
        }

        byte[] header = Header(0x65, timestamp, jpeg.Length, 0);
        Array.Copy(header, transfer, HeaderLength);
        Array.Copy(jpeg, 0, transfer, HeaderLength, jpeg.Length);
        Array.Clear(transfer, HeaderLength + jpeg.Length, FrameLength - HeaderLength - jpeg.Length);
    }

    // Wire format documented independently by lian-li-linux, crates/lianli-devices/src/crypto.rs.
    private static byte[] Header(byte command, uint timestamp, int jpegLength, byte parameter) {
        byte[] plain = new byte[504]; // PKCS#7 adds a full block to form the 512-byte header.
        plain[0] = command;
        plain[2] = 0x1A;
        plain[3] = 0x6D;
        for (int i = 0; i < 4; i++) {
            plain[4 + i] = (byte)(timestamp >> (8 * i)); // Milliseconds, little endian.
            plain[11 - i] = (byte)(jpegLength >> (8 * i)); // JPEG byte count, big endian.
        }

        if (jpegLength == 0) {
            plain[8] = parameter;
        }

#pragma warning disable CA5351 // The panel firmware requires DES on the wire; the header carries no secrets.
        using DES cipher = DES.Create();
#pragma warning restore CA5351
        using ICryptoTransform transform = cipher.CreateEncryptor(Key, Key);
        return transform.TransformFinalBlock(plain, 0, plain.Length);
    }
}
#endif
