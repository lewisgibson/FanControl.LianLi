using System;
using System.Collections.Generic;

namespace FanControl.LianLi.Devices;

/// <summary>
/// The different failure texts already written in one run of failures, so a run writes each text
/// once however the texts take turns: a faulted transport gives one text on the tick that tries its
/// reopen and another on every tick between, and a device can put a byte that changes on every reply
/// into its refusal. At most <see cref="MaximumWritten"/> different texts are written in a run; a
/// text past them is not, so a text that changes every tick writes a few lines a run, never one a
/// tick (operational-awareness.md, "Log Volume"). Not thread-safe: its owner guards it.
/// </summary>
internal sealed class FailureTexts {
    /// <summary>How many different texts one run writes, at most.</summary>
    public const int MaximumWritten = 4;

    private readonly HashSet<string> _written = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Whether <paramref name="text"/> is to be written: true the first time it is seen in the run,
    /// while fewer than <see cref="MaximumWritten"/> texts have been.
    /// </summary>
    public bool IsNew(string text) => _written.Count < MaximumWritten && _written.Add(text);

    /// <summary>A new run begins: every text is new again.</summary>
    public void Clear() => _written.Clear();
}
