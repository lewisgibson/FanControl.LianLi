using System;
using System.Collections.Generic;
using System.Globalization;
using FanControl.LianLi.Logging;

namespace FanControl.LianLi.Devices;

/// <summary>
/// The log of things a controller keeps track of that fail and recover inside it, without the
/// failure reaching the controller's loop - one wireless device's work, a handshake the device stops
/// answering, a pump that falls back to its header - under the rule the loop applies to a controller's
/// own failures (operational-awareness.md, "Log Volume"). Each key has its own runs: the first
/// <see cref="RepeatWindow.LoggedPerHour"/> runs of a key in any hour are logged in full, its failure
/// when the run starts and again only when the failure changes, and its recovery once. From the next
/// run of that key in the hour nothing is written per failure or recovery while its runs keep coming
/// that often, and <see cref="SumUpIfDue"/> writes one line an hour with how many there were and what
/// failed last, until an hour passes with nothing to sum up. Whatever is still to be summed up when
/// the owner is disposed is written by <see cref="Flush"/>. Worker-thread only, like the controller
/// that owns it.
/// </summary>
internal sealed class RunLog {
    // How often what is summed up is written.
    private static readonly TimeSpan SummaryInterval = TimeSpan.FromHours(1);

    private readonly string _owner;
    private readonly ILog _log;
    private readonly IClock _clock;
    private readonly Dictionary<string, Run> _runs = new Dictionary<string, Run>(StringComparer.Ordinal);

    // While summing up: when the hour being summed up began, and what it holds so far.
    private bool _summing;
    private DateTime _summaryStartUtc;
    private int _failures;
    private int _recoveries;
    private string _lastFailure = string.Empty;

    // owner: the controller the lines are about, as its lines name it ("W0").
    public RunLog(string owner, ILog log, IClock clock) {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>
    /// <paramref name="key"/> failed with <paramref name="failure"/>: write <paramref name="line"/> when
    /// this starts a run that is logged in full, or changes the failure of one; count it otherwise.
    /// </summary>
    public void Failed(string key, string failure, string line) {
        if (!_runs.TryGetValue(key, out Run? run)) {
            run = new Run(new RepeatWindow(_clock));
            _runs[key] = run;
        }

        if (!run.Failing) {
            run.Failing = true;
            run.Logged = run.Window.IsLogged();
            run.Failure = null;
            if (!run.Logged) {
                if (!_summing) {
                    _summing = true;
                    _summaryStartUtc = _clock.UtcNow;
                }

                _failures++;
            }
        }

        if (!run.Logged) {
            _lastFailure = key + ": " + failure;
            return;
        }

        if (run.Failure != failure) {
            run.Failure = failure;
            _log.Write(line);
        }
    }

    /// <summary>
    /// <paramref name="key"/> went through: write <paramref name="line"/> when it ends a run that was
    /// logged in full, count it when it ends one that is summed up, and do nothing when it was not failing.
    /// </summary>
    public void Recovered(string key, string line) {
        if (!_runs.TryGetValue(key, out Run? run) || !run.Failing) {
            return;
        }

        run.Failing = false;
        if (run.Logged) {
            _log.Write(line);
        } else {
            _recoveries++;
        }
    }

    /// <summary>
    /// <paramref name="key"/> changed state: <see cref="Failed"/> with <paramref name="failure"/>, or
    /// <see cref="Recovered"/> when it is null. For an owner that works out its changes under a lock
    /// and writes them after it.
    /// </summary>
    public void Record(string key, string? failure, string line) {
        if (failure is null) {
            Recovered(key, line);
        } else {
            Failed(key, failure, line);
        }
    }

    /// <summary>Whether <paramref name="key"/> is in a run of failures.</summary>
    public bool IsFailing(string key) => _runs.TryGetValue(key, out Run? run) && run.Failing;

    /// <summary>
    /// Write the last hour's summary once an hour has passed since it began; one whose hour held
    /// nothing to sum up ends the summing up, and the next run is counted afresh. Call on every tick.
    /// </summary>
    public void SumUpIfDue() {
        if (!_summing || ClockSpan.Since(_clock.UtcNow, _summaryStartUtc) < SummaryInterval) {
            return;
        }

        if (_failures == 0 && _recoveries == 0 && !FailingSummedUp()) {
            _summing = false;
            return;
        }

        WriteSummary("in the last hour");
        _summaryStartUtc = _clock.UtcNow;
    }

    /// <summary>
    /// Write what is still to be summed up, when the owner is disposed. It ends the summing up, so an
    /// owner disposed twice writes it once.
    /// </summary>
    public void Flush() {
        if (_summing && (_failures > 0 || _recoveries > 0 || FailingSummedUp())) {
            WriteSummary("before it was closed");
        }

        _summing = false;
    }

    private bool FailingSummedUp() {
        foreach (Run run in _runs.Values) {
            if (run.Failing && !run.Logged) {
                return true;
            }
        }

        return false;
    }

    private void WriteSummary(string period) {
        _log.Write(string.Format(
            CultureInfo.InvariantCulture,
            "{0} is failing on and off: {1} more failure(s) and {2} recovery(ies) {3}, the last {4}{5}",
            _owner,
            _failures,
            _recoveries,
            period,
            _lastFailure,
            FailingSummedUp() ? "; still failing" : string.Empty));
        _failures = 0;
        _recoveries = 0;
    }

    private sealed class Run {
        public Run(RepeatWindow window) {
            Window = window;
        }

        public RepeatWindow Window { get; }

        public bool Failing { get; set; }

        public bool Logged { get; set; }

        public string? Failure { get; set; }
    }
}
