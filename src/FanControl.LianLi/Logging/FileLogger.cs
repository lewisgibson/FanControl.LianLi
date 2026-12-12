using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace FanControl.LianLi.Logging;

/// <summary>
/// Crash-safe file logger. Writes timestamped lines to
/// <c>%LOCALAPPDATA%\FanControl.LianLi\plugin.log</c>, falling back to the
/// system temp directory if that location cannot be created. Every operation
/// is guarded so that logging can never throw into the caller. The file is kept to
/// a bounded size: once it passes the limit it becomes <c>plugin.log.1</c>
/// (replacing the one before) and a fresh file starts, so a machine that runs for
/// months holds at most two files' worth. A rotation that cannot be made (a reader
/// holding the file without delete sharing, a previous file that cannot be replaced)
/// leaves both files as they were, and the current one grows to twice the limit at
/// most: there it is emptied in place, or, if even that is refused, written no more
/// until a rotation succeeds.
/// </summary>
internal sealed class FileLogger : ILog {
    // Several of these can write the same file at once: FanControl creates a new plugin object
    // (and so a new logger) on every refresh, while the last one's threads may still be logging.
    // One process-wide gate keeps their lines whole and the rotation single.
    private static readonly object Gate = new object();

    // Big enough to hold weeks of an ordinary run, and every line around a fault; small enough to
    // attach to an issue.
    private const long DefaultMaximumBytes = 4 * 1024 * 1024;

    // The most of one message a line carries. A real line is a few hundred characters and an
    // exception with its stack a few thousand; text from a file in L-Connect's folder, which any
    // local account can write, can be anything.
    internal const int MaximumMessageLength = 8 * 1024;

    // What a line break inside a message becomes: a break and this indent, so every line of the
    // file that starts at its first column is one this logger started, with its timestamp.
    private const string ContinuationIndent = "    ";

    private readonly string _filePath;
    private readonly long _maximumBytes;

    // Under Gate: whether the last rotation failed, so the failure is noted once, not on every line.
    private bool _rotationFailed;

    public FileLogger()
        : this(PluginDataFolder.Current) {
    }

    /// <summary>Log to <c>plugin.log</c> in <paramref name="directory"/>, or in TEMP if it cannot be created.</summary>
    internal FileLogger(string directory)
        : this(directory, DefaultMaximumBytes) {
    }

    /// <summary>As <see cref="FileLogger(string)"/>, rotating once the file passes <paramref name="maximumBytes"/>.</summary>
    internal FileLogger(string directory, long maximumBytes) {
        if (maximumBytes <= 0) {
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        }

        _maximumBytes = maximumBytes;
        string dir = directory;
        try {
            Directory.CreateDirectory(dir);
        }
#pragma warning disable CA1031 // logging must never throw: any failure falls back to TEMP
        catch (Exception) {
            dir = Path.GetTempPath();
        }
#pragma warning restore CA1031
        _filePath = Path.Combine(dir, "plugin.log");
    }

    /// <summary>The resolved path the logger appends to (for diagnostics/tests).</summary>
    public string FilePath => _filePath;

    /// <summary>Where the previous file goes when the current one is rotated.</summary>
    public string PreviousFilePath => _filePath + ".1";

    public void Write(string message) {
        try {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                + "  " + Contained(message) + Environment.NewLine;
            lock (Gate) {
                // A rotation that fails (the file held open without delete sharing, say) must not
                // cost the line: it is written to the current file, which keeps growing until a later
                // write's rotation succeeds, and the failure is noted in it once. The growth is
                // capped all the same: at twice the limit the file is emptied in place and says so,
                // and when even that is refused the line is dropped rather than grow the file further.
                try {
                    RotateIfFull();
                    _rotationFailed = false;
                } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                    string? note = null;
                    if (!_rotationFailed) {
                        _rotationFailed = true;
                        note = "log rotation failed, this file keeps growing to twice its limit until it succeeds: " + ex.Message;
                    }

                    // A failed rotation may have left no current file (its put-back refused, or another
                    // copy of the plugin rotating at once): the line then starts a new one.
                    if (LengthOf(_filePath) >= HardLimitBytes) {
                        new FileStream(_filePath, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose();

                        note = "log rotation failed and this file reached twice its limit, so it was emptied: " + ex.Message;
                    }

                    if (note != null) {
                        line = line + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                            + "  " + note + Environment.NewLine;
                    }
                }

                Append(line);
            }
        }
#pragma warning disable CA1031 // logging must never throw
        catch (Exception) {
            // Swallowed here: a logging failure must never disrupt fan control.
        }
#pragma warning restore CA1031
    }

    // The message as one entry of the log: cut at MaximumMessageLength with a note of how much was
    // cut, each line break in it followed by an indent, and every other control character but a tab
    // written as its code, so nothing a message carries can pass for a line of its own.
    internal static string Contained(string message) {
        int length = Math.Min(message.Length, MaximumMessageLength);
        var contained = new StringBuilder(length + 64);
        for (int i = 0; i < length; i++) {
            char c = message[i];
            if (c == '\r' && i + 1 < length && message[i + 1] == '\n') {
                continue;
            }

            if (c == '\r' || c == '\n') {
                contained.Append(Environment.NewLine).Append(ContinuationIndent);
            } else if (char.IsControl(c) && c != '\t') {
                contained.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            } else {
                contained.Append(c);
            }
        }

        if (message.Length > MaximumMessageLength) {
            contained.Append(string.Format(
                CultureInfo.InvariantCulture, " ... ({0} more characters cut)", message.Length - MaximumMessageLength));
        }

        return contained.ToString();
    }

    // Where the full file waits while the previous one is replaced.
    internal string RotatingFilePath => _filePath + ".rotating";

    // Past this the file is not let grow while its rotation keeps failing.
    private long HardLimitBytes => _maximumBytes * 2;

    // Caller holds Gate. Throws when the full file cannot be moved aside; Write keeps the line. The
    // full file is moved aside first, since that is the step a reader holding it open refuses, and
    // the previous file is removed only once it has been, so a failure at either step leaves both
    // files as they were (a full file the step after cannot place is put back).
    private void RotateIfFull() {
        if (LengthOf(_filePath) < _maximumBytes) {
            return;
        }

        // Left by a rotation that ended with the process; it has nowhere to go.
        if (File.Exists(RotatingFilePath)) {
            File.Delete(RotatingFilePath);
        }

        File.Move(_filePath, RotatingFilePath);
        try {
            if (File.Exists(PreviousFilePath)) {
                File.Delete(PreviousFilePath);
            }

            File.Move(RotatingFilePath, PreviousFilePath);
        } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
            File.Move(RotatingFilePath, _filePath);
            throw;
        }
    }

    // The length of the file at path, or 0 when there is none.
    internal static long LengthOf(string path) {
        var file = new FileInfo(path);
        return file.Exists ? file.Length : 0;
    }

    // Shared for reading, writing and deleting, so a reader following the file, or another copy of
    // the plugin appending to it, neither blocks a rotation nor costs this line a sharing violation.
    private void Append(string line) {
        byte[] bytes = Encoding.UTF8.GetBytes(line);
        using var stream = new FileStream(_filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        stream.Write(bytes, 0, bytes.Length);
    }
}
