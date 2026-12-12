using System;
using System.Globalization;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;

namespace FanControl.LianLi.Plugin;

/// <summary>
/// The log of one step the plugin retries until it goes through - a device's saved look, the ARGB
/// handover - which the reconnect replay tries again every fifteen seconds for as long as the device
/// refuses it, and again after every reconnect. A run of failures is logged when it starts and again
/// only for a reason not yet seen in the run (up to <see cref="FailureTexts.MaximumWritten"/> of them),
/// so two reasons that take turns are logged once each, and one carrying a changing number a few times,
/// and the success that ends it says how many attempts failed. Never one line per retry. Runs follow
/// the rule a controller's own failures follow (operational-awareness.md, "Log Volume"): the first
/// <see cref="RepeatWindow.LoggedPerHour"/> runs in any hour are logged in full, and from the next
/// one in that hour nothing is written per run while they keep coming that often; instead
/// <see cref="SumUpIfDue"/> writes one line an hour with how many there were and the last reason,
/// the first an hour after that run began, until an hour passes with nothing to sum up, and
/// <see cref="Flush"/> writes what is left when the plugin stops its controllers. The controller's
/// worker retries the step while FanControl's thread sums it up, so every member takes the lock.
/// </summary>
internal sealed class AttemptLog {
    // How often what is summed up is written.
    private static readonly TimeSpan SummaryInterval = LogVolume.Hour;

    private readonly object _gate = new object();
    private readonly string _subject;
    private readonly ILog _log;
    private readonly IClock _clock;
    private readonly RepeatWindow _runs;
    private readonly FailureTexts _seen = new FailureTexts();

    // The run of failures going on: how many attempts have failed in it, and whether it is logged
    // in full rather than summed up. Under _gate.
    private int _failures;
    private bool _logged;

    // While summing up: when the hour being summed up began, and what it holds so far. Under _gate.
    private bool _summing;
    private DateTime _summaryStartUtc;
    private int _summedRuns;
    private int _summedRecoveries;
    private string _lastReason = string.Empty;

    // subject: what the summary is about, as the step's own lines name it ("lighting for <path>"),
    // and what the count of its runs in the hour is kept under in budgets: the process's, so it
    // outlives the build a refresh replaces, or null for a count of its own.
    public AttemptLog(string subject, ILog log, IClock clock, LogBudgets? budgets = null) {
        _subject = subject ?? throw new ArgumentNullException(nameof(subject));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _runs = LogBudgets.WindowOf(budgets, "attempts " + subject, clock);
    }

    /// <summary>
    /// An attempt failed for <paramref name="reason"/>: write <paramref name="line"/> if the run is
    /// logged in full and no attempt of it has failed for that reason yet; count it otherwise.
    /// </summary>
    public void Failed(string reason, string line) {
        lock (_gate) {
            SumUpIfDueLocked();
            if (_failures++ == 0) {
                _seen.Clear();
                _logged = _runs.IsLogged();
                if (!_logged) {
                    if (!_summing) {
                        _summing = true;
                        _summaryStartUtc = _clock.UtcNow;
                    }

                    _summedRuns++;
                }
            }

            if (!_logged) {
                _lastReason = reason;
                return;
            }

            if (_seen.IsNew(reason)) {
                _log.Write(line);
            }
        }
    }

    /// <summary>
    /// An attempt went through: the run of failures, if any, is over. Returns how many attempts
    /// failed in it when it was logged in full, for the success line to say; 0 when there was none,
    /// or when it was summed up.
    /// </summary>
    public int Succeeded() {
        lock (_gate) {
            SumUpIfDueLocked();
            int failed = _logged ? _failures : 0;
            if (_failures > 0 && !_logged) {
                _summedRecoveries++;
            }

            _failures = 0;
            _logged = false;
            return failed;
        }
    }

    /// <summary>
    /// Write the last hour's summary once an hour has passed since it began; one whose hour held
    /// nothing to sum up ends the summing up, and the next run is counted afresh. Called from
    /// FanControl's update, once a second.
    /// </summary>
    public void SumUpIfDue() {
        lock (_gate) {
            SumUpIfDueLocked();
        }
    }

    /// <summary>Write what is still to be summed up, when the plugin stops its controllers; it ends the summing up.</summary>
    public void Flush() {
        lock (_gate) {
            if (_summing && HasSomethingToSumUp) {
                WriteSummary("before the plugin stopped");
            }

            _summing = false;
        }
    }

    private bool StillFailingSummedUp => _failures > 0 && !_logged;

    private bool HasSomethingToSumUp => _summedRuns > 0 || _summedRecoveries > 0 || StillFailingSummedUp;

    private void SumUpIfDueLocked() {
        if (!_summing || ClockSpan.Since(_clock.UtcNow, _summaryStartUtc) < SummaryInterval) {
            return;
        }

        if (!HasSomethingToSumUp) {
            _summing = false;
            return;
        }

        WriteSummary("in the last hour");
        _summaryStartUtc = _clock.UtcNow;
    }

    private void WriteSummary(string period) {
        _log.Write(string.Format(
            CultureInfo.InvariantCulture,
            "  {0} is failing on and off: {1} more failure(s) and {2} recovery(ies) {3}, the last {4}{5}",
            _subject,
            _summedRuns,
            _summedRecoveries,
            period,
            _lastReason,
            StillFailingSummedUp ? "; still failing" : string.Empty));
        _summedRuns = 0;
        _summedRecoveries = 0;
    }
}
