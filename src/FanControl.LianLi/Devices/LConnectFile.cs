using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace FanControl.LianLi.Devices;

/// <summary>
/// Reads one of L-Connect's saved documents. Everything L-Connect writes under its ProgramData
/// directory - the per-controller lighting configs, the start/stop profiles, the wireless device
/// settings - is gzipped UTF-8 JSON, so the decompress-and-parse step is here once instead of
/// in each reader. The decompressed size is capped: these documents are kilobytes, and a file that
/// claims otherwise is either corrupt or hostile, and either way is not worth expanding.
/// </summary>
internal static class LConnectFile {
    // Generous next to any real L-Connect document (the largest setting on a real install is 292
    // bytes) and small enough that a zip bomb cannot hurt: L-Connect's folder is writable by every
    // local account, and 8 MiB of JSON, from a 36 KB file, makes a reader allocate over 400 MB.
    internal const int MaxDecompressedBytes = 1024 * 1024;

    // A plain document is read whole, so an oversized or damaged one could exhaust memory, which no
    // settings guard can catch. The largest real one is a wireless effect, at most 55,880 bytes of
    // frames written as JSON, far below this.
    private const int MaxPlainTextBytes = 1024 * 1024;

    /// <summary>Parse a gzipped JSON document. Throws <see cref="FormatException"/> on a file that is neither.</summary>
    public static JsonValue Read(string path) => JsonValue.Parse(ReadText(path));

    /// <summary>The decompressed text of a gzipped document, capped at a size no real one reaches.</summary>
    public static string ReadText(string path) {
        if (path is null) {
            throw new ArgumentNullException(nameof(path));
        }

        using FileStream file = OpenDiskFile(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var buffer = new MemoryStream();

        byte[] chunk = new byte[8192];
        int read;
        while ((read = gzip.Read(chunk, 0, chunk.Length)) > 0) {
            if (buffer.Length + read > MaxDecompressedBytes) {
                throw new FormatException(string.Format(
                    CultureInfo.InvariantCulture,
                    "L-Connect file {0} decompresses to more than {1} bytes.",
                    Path.GetFileName(path),
                    MaxDecompressedBytes));
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// The text of one of L-Connect's plain (not gzipped) documents - a wireless effect, the locked
    /// device list, a saved RF channel - refused with <see cref="InvalidDataException"/> before any of
    /// it is read when the file is larger than <see cref="MaxPlainTextBytes"/>.
    /// </summary>
    public static string ReadPlainText(string path) {
        if (path is null) {
            throw new ArgumentNullException(nameof(path));
        }

        using FileStream file = OpenDiskFile(path);
        if (file.Length > MaxPlainTextBytes) {
            throw new InvalidDataException(string.Format(
                CultureInfo.InvariantCulture,
                "L-Connect file {0} is {1} bytes, more than the {2} any real one comes near.",
                Path.GetFileName(path),
                file.Length,
                MaxPlainTextBytes));
        }

        using var reader = new StreamReader(file, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    // Opened for reading, and refused with an IOException unless it is a file on a disk. A name in
    // L-Connect's folder can be made to resolve to a named pipe or a device, which .NET 8 and later
    // open without complaint; a read from a pipe then waits for as long as its server likes. Only a
    // disk file can seek, so the check refuses anything else before a byte is read.
    private static FileStream OpenDiskFile(string path) {
        FileStream file = File.OpenRead(path);
        if (!file.CanSeek) {
            file.Dispose();
            throw new IOException(string.Format(
                CultureInfo.InvariantCulture, "L-Connect file {0} is not a file on a disk.", Path.GetFileName(path)));
        }

        return file;
    }

    /// <summary>
    /// The text of one of the plain documents L-Connect 2.2.1 saves with a <c>.bak</c> mirror (a
    /// wireless effect, the locked device list), read as <see cref="ReadPlainText"/> reads it and
    /// refused with <see cref="InvalidDataException"/> when <c>ConfigFile.LoadText</c> would call
    /// it damaged and read the mirror instead: empty, only whitespace, or holding a NUL byte, which
    /// a file of zeros does.
    /// </summary>
    public static string ReadMirroredText(string path) => CheckMirroredText(path, ReadPlainText(path));

    /// <summary>
    /// <paramref name="text"/>, read from <paramref name="path"/>, refused as <see cref="ReadMirroredText"/> refuses it.
    /// </summary>
    public static string CheckMirroredText(string path, string text) {
        if (text.IndexOf('\0') >= 0 || text.Trim().Length == 0) {
            throw new InvalidDataException(string.Format(
                CultureInfo.InvariantCulture, "L-Connect file {0} is empty, blank or holds NUL bytes.", Path.GetFileName(path)));
        }

        return text;
    }

    /// <summary>
    /// The lowercase hex MD5 of a string, which is how L-Connect names the directories and files
    /// under its <c>device</c> folder and its start/stop profiles. This reproduces L-Connect's own
    /// naming scheme, not a security context, so MD5 is the required algorithm.
    /// </summary>
#pragma warning disable CA5351 // MD5 is used to match L-Connect's filenames, not for security
    public static string HashName(string value) {
        if (value is null) {
            throw new ArgumentNullException(nameof(value));
        }

        using MD5 md5 = MD5.Create();
        byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(value.ToLowerInvariant()));
        var name = new StringBuilder(hash.Length * 2);
        foreach (byte b in hash) {
            name.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }

        return name.ToString();
    }
#pragma warning restore CA5351

    /// <summary>
    /// The path of one of L-Connect's device settings: a directory named for the device key and a
    /// file named for the setting key, both hashed, with L-Connect's fixed <c>0</c> extension.
    /// </summary>
    public static string DeviceSettingPath(string deviceSettingDirectory, string deviceKey, string settingKey) {
        if (deviceSettingDirectory is null) {
            throw new ArgumentNullException(nameof(deviceSettingDirectory));
        }

        return Path.Combine(deviceSettingDirectory, HashName(deviceKey), HashName(settingKey) + ".0");
    }
}
