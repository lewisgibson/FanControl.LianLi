using System;
using System.Collections.Generic;
using FanControl.LianLi.Logging;

namespace FanControl.LianLi.Plugin;

/// <summary>
/// The plugin's log, holding back the lines a scan writes while they are the lines the last scan
/// wrote, so that a scan that finds just what the last one did is not written again. FanControl calls
/// Initialize again on every refresh, and a scan writes a line for every controller it builds, so a
/// FanControl refreshing every 30 s would otherwise write the same twenty-odd lines 2,880 times a day
/// with every device healthy (operational-awareness.md, "Log Volume"). Between <see cref="Begin"/>
/// and <see cref="End"/> a line the last scan also wrote is held; the first line it did not write
/// sends every held line on, in order, and the rest of the scan goes straight through, so a scan that
/// differs is written whole and as it happens. One that wrote fewer lines is written whole at its end.
/// Outside a scan a line goes straight through. Safe from any thread: a scan's builds run side by side.
/// </summary>
internal sealed class ScanLog : ILog {
    private readonly object _gate = new object();
    private readonly ILog _inner;

    // While a scan runs (null outside one): every line it wrote, and what it holds while its lines
    // are the last scan's (null once one is not). Under _gate.
    private List<string>? _lines;
    private Holding? _holding;

    public ScanLog(ILog inner) {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    /// <summary>A scan begins: hold its lines while they are among <paramref name="lastScan"/>'s.</summary>
    public void Begin(IReadOnlyList<string> lastScan) {
        if (lastScan is null) {
            throw new ArgumentNullException(nameof(lastScan));
        }

        var unmatched = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string line in lastScan) {
            unmatched[line] = unmatched.TryGetValue(line, out int count) ? count + 1 : 1;
        }

        lock (_gate) {
            _lines = new List<string>();
            _holding = new Holding(unmatched);
        }
    }

    /// <summary>
    /// The scan is over: its lines, and whether they were the last scan's lines exactly (in any
    /// order), in which case none was written. Lines go straight through again.
    /// </summary>
    public IReadOnlyList<string> End(out bool same) {
        lock (_gate) {
            IReadOnlyList<string> lines = (IReadOnlyList<string>?)_lines ?? Array.Empty<string>();
            same = _holding != null && _holding.Unmatched.Count == 0;
            if (!same) {
                SendHeldOn();
            }

            _lines = null;
            _holding = null;
            return lines;
        }
    }

    /// <summary>Write <paramref name="message"/> now, whether or not a scan is holding lines.</summary>
    public void WriteThrough(string message) => _inner.Write(message);

    public void Write(string message) {
        lock (_gate) {
            if (_lines is null) {
                _inner.Write(message);
                return;
            }

            _lines.Add(message);
            if (_holding != null && _holding.Unmatched.TryGetValue(message, out int count)) {
                if (count == 1) {
                    _ = _holding.Unmatched.Remove(message);
                } else {
                    _holding.Unmatched[message] = count - 1;
                }

                _holding.Held.Add(message);
                return;
            }

            SendHeldOn();
            _inner.Write(message);
        }
    }

    // Caller holds _gate. The scan differs from the last: what it held is written, and from now on it
    // holds nothing.
    private void SendHeldOn() {
        if (_holding is null) {
            return;
        }

        foreach (string line in _holding.Held) {
            _inner.Write(line);
        }

        _holding = null;
    }

    // The lines held, in order, and how many of each line of the last scan are still to be matched.
    private sealed class Holding {
        public Holding(Dictionary<string, int> unmatched) {
            Unmatched = unmatched;
        }

        public List<string> Held { get; } = new List<string>();

        public Dictionary<string, int> Unmatched { get; }
    }
}
