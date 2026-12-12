using System;
using System.Globalization;
using System.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;

namespace FanControl.LianLi.Worker;

/// <summary>
/// Drives one controller on a thread of its own: applies pending targets and polls RPM once a
/// second, and at once when woken. One thread per controller, because a device call can take
/// seconds on a controller that came back from sleep wedged (a bounded reopen, a transfer running
/// out its timeout) and on a shared thread every healthy controller would wait out that stall too.
/// Stopping is split in two so a caller stopping several loops pays one deadline, not one each:
/// <see cref="SignalStop"/> tells the loop to finish, <see cref="WaitForStop"/> waits a bounded
/// time. The loop's own thread disposes the controller as its last act, so that wait covers the
/// disposal too - closing a device can itself take seconds after a wake - and a caller that runs out
/// of time stops waiting while the thread finishes the job.
/// </summary>
internal sealed class ControllerLoop : IDisposable {
    // How long Dispose waits for the loop on its own.
    private const int DisposeTimeoutMs = 2000;

    // How many polls in a row must fail before the controller's readings are forgotten, so FanControl
    // shows nothing rather than the last speeds and temperature it was given: about half a minute at
    // one poll a second, the same count after which a wireless device that is not heard reads nothing
    // (WirelessDevice.MaximumMissedReads). A blip, or the reopen after a wake, stays well inside it.
    // It is the count a reading stays current for (PolledReading.LifetimePolls), defined there.
    internal const int ForgetReadingsAfterFailedPolls = (int)PolledReading.LifetimePolls;

    private readonly int _index;
    private readonly IFanDevice _controller;
    private readonly ILog _log;
    private readonly int _tickIntervalMs;
    private readonly Thread _thread;

    // Set to end the wait between ticks early: by SignalStop to stop, by Wake to tick now. An
    // auto-reset event, so a wake that lands while a tick runs is kept for the next wait.
    private readonly AutoResetEvent _signal = new AutoResetEvent(false);

    // Guards setting and disposing _signal: the loop's thread disposes it as its last act, which can
    // land between a caller seeing the loop still running and that caller setting the event.
    private readonly object _signalGate = new object();
    private readonly object _tickGate = new object();

    // Under _tickGate.
    private readonly FailureLog _failures;

    // What the loop has caught that a tick let out, each different message written once for the
    // loop's life (at most FailureTexts.MaximumWritten), so a fault that repeats every tick writes a
    // few lines, not one a second. The loop's thread only.
    private readonly FailureTexts _loopFaults = new FailureTexts();

    // Polls that have failed in a row, for ForgetReadingsAfterFailedPolls; every poll that goes
    // through resets it, whatever the apply does. Under _tickGate.
    private int _failedPollsInARow;

    // Whether the last poll went through: false until one has, and after one that failed.
    private volatile bool _answering;

    private volatile bool _stop;
    private bool _started;
    private int _stopSignalled;
    private int _waited;
    private bool _signalDisposed;

    // budgets: the process's, where the count of this controller's outages in the hour outlives the
    // loop a refresh replaces; null for budgets of its own.
    public ControllerLoop(int index, IFanDevice controller, ILog log, int tickIntervalMs, IClock clock, LogBudgets? budgets = null) {
        _index = index;
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        if (tickIntervalMs <= 0) {
            throw new ArgumentOutOfRangeException(nameof(tickIntervalMs));
        }

        if (clock is null) {
            throw new ArgumentNullException(nameof(clock));
        }

        _tickIntervalMs = tickIntervalMs;
        _failures = new FailureLog(index, log, clock, budgets);
        _thread = new Thread(Loop) { IsBackground = true, Name = "LianLiController" + index.ToString(CultureInfo.InvariantCulture) };
    }

    /// <summary>Start the loop's thread.</summary>
    public void Start() {
        _started = true;
        _thread.Start();
    }

    /// <summary>
    /// Tick now instead of at the next interval. Safe from any thread at any time; a loop that is
    /// stopping or has stopped ignores it.
    /// </summary>
    public void Wake() {
        if (Volatile.Read(ref _stopSignalled) == 0) {
            Signal();
        }
    }

    /// <summary>
    /// Apply pending targets, then poll RPM, isolating a fault in either and logging it (see
    /// <see cref="FailureLog"/> for what is logged). Readings are forgotten once
    /// <see cref="ForgetReadingsAfterFailedPolls"/> polls in a row have failed, whatever the apply does.
    /// </summary>
    public void Tick() {
        lock (_tickGate) {
            string? applyFailure = null;
            try {
                _controller.ApplyPending();
            }
#pragma warning disable CA1031 // resilience: a failed transfer on one device must not stall the others
            catch (Exception ex) {
                applyFailure = ex.Message;
            }
#pragma warning restore CA1031

            string? pollFailure = null;
            try {
                _controller.PollRpm();
                _failedPollsInARow = 0;
                _answering = true;
            }
#pragma warning disable CA1031 // resilience: see above
            catch (Exception ex) {
                pollFailure = ex.Message;
                _answering = false;
                if (++_failedPollsInARow == ForgetReadingsAfterFailedPolls) {
                    _controller.ForgetReadings();
                }
            }
#pragma warning restore CA1031

            _failures.Record(applyFailure, pollFailure);
        }
    }

    /// <summary>
    /// Whether the controller's last poll went through, so its device is there and answering; false
    /// before the first poll. Safe from any thread.
    /// </summary>
    public bool IsAnswering => _answering;

    /// <summary>Tell the loop to finish after its current tick. Never waits on a device call; idempotent.</summary>
    public void SignalStop() {
        if (Interlocked.Exchange(ref _stopSignalled, 1) == 1) {
            return;
        }

        _stop = true;
        Signal();
    }

    /// <summary>
    /// Wait up to <paramref name="timeoutMilliseconds"/> for the loop to finish and release the
    /// controller; if it has not by then, it still will when its device call returns. Call after
    /// <see cref="SignalStop"/>; later calls do nothing.
    /// </summary>
    public void WaitForStop(int timeoutMilliseconds) {
        if (!Join(timeoutMilliseconds)) {
            LogStillRunning();
        }
    }

    /// <summary>
    /// Wait up to <paramref name="timeoutMilliseconds"/> (<see cref="Timeout.Infinite"/> for as long
    /// as it takes) for the loop to finish and release the controller; true when it has. A loop that
    /// was never started releases the controller here instead. Only the first call waits.
    /// </summary>
    public bool Join(int timeoutMilliseconds) {
        if (Interlocked.Exchange(ref _waited, 1) == 1) {
            return HasStopped;
        }

        if (!_started) {
            Release();
            return true;
        }

        return _thread.Join(timeoutMilliseconds);
    }

    /// <summary>Whether the loop has finished (or never ran).</summary>
    public bool HasStopped => !_started || !_thread.IsAlive;

    /// <summary>Log that the loop is still in a device call; it releases the controller when the call returns.</summary>
    public void LogStillRunning()
        => _log.Write(string.Format(
            CultureInfo.InvariantCulture,
            "C{0} still inside a device call at shutdown; it is released when the call returns",
            _index));

    /// <summary>Stop the loop and wait for it, as <see cref="SignalStop"/> then <see cref="WaitForStop"/>.</summary>
    public void Dispose() {
        SignalStop();
        WaitForStop(DisposeTimeoutMs);
    }

    private void Signal() {
        lock (_signalGate) {
            if (!_signalDisposed) {
                _ = _signal.Set();
            }
        }
    }

    private void Release() {
        // The summary goes first, so it lands before anything the controller writes as it closes, and
        // the controller is disposed whatever the log does.
        try {
            try {
                lock (_tickGate) {
                    _failures.Flush();
                }
            } finally {
                _controller.Dispose();
            }
        }
#pragma warning disable CA1031 // resilience: this runs on a thread of the plugin's own, where an escaping exception ends FanControl's process
        catch (Exception ex) {
            _log.Write(string.Format(CultureInfo.InvariantCulture, "release err C{0}: {1}", _index, ex.Message));
        }
#pragma warning restore CA1031

        lock (_signalGate) {
            _signalDisposed = true;
            _signal.Dispose();
        }
    }

    private void Loop() {
        try {
            while (!_stop) {
                try {
                    Tick();
                }
#pragma warning disable CA1031 // resilience: this runs on a thread of the plugin's own, where an escaping exception ends FanControl's process; Tick isolates the device's apply and poll, so this is the last resort for its own bookkeeping
                catch (Exception ex) {
                    // Anything caught here is a bug in the plugin, which only the stack trace can
                    // place: written in full, still once per text and at most FailureTexts' cap.
                    if (_loopFaults.IsNew(ex.Message)) {
                        _log.Write(string.Format(CultureInfo.InvariantCulture, "loop err C{0}: {1}", _index, ex));
                    }
                }
#pragma warning restore CA1031

                if (_stop) {
                    break;
                }

                _ = _signal.WaitOne(_tickIntervalMs);
            }
        } finally {
            Release();
        }
    }

    // A controller that stops answering fails every tick, once a second, until it comes back, and one
    // that keeps faulting again soon after each reconnect fails and recovers all day. The apply and
    // the poll each have their own run of failures. A run ends on a tick where both went through, or
    // once its own side has gone through for RunEndsAfter while the other keeps failing: longer than
    // the keepalive re-send, so an apply that only fails when a re-send lands on a device still gone
    // (and goes through on the ticks between, with nothing to send) stays in its run while the poll
    // fails. One outage is one run however its two sides interleave: runs that start on the same tick
    // count as one, and a side that starts failing while the other is in its run, for the first time
    // in that outage, joins that run. The first RepeatWindow.LoggedPerHour
    // outages in any hour are logged in full: each different failure the first time it happens in the
    // run (up to FailureTexts.MaximumWritten of them, so a message carrying a byte that changes every
    // tick writes a few lines, not one a tick), and the end of the run once, with how many ticks failed, so a controller that is gone for
    // an hour writes a few lines, not one a second. The next outage inside that hour is not logged at
    // all when it starts: from it the controller is failing on and off, nothing is logged per failure
    // or recovery while its outages keep coming that often, and one line an hour, the first an hour
    // after that outage began, says how many there were and what failed last, until an hour passes
    // with nothing to sum up. Whatever is still to be summed up when the loop stops is written then.
    private sealed class FailureLog {
        // How often a controller failing on and off is summed up.
        private static readonly TimeSpan SummaryInterval = LogVolume.Hour;

        // Twice the keepalive re-send interval (ChannelWriteDecision.RefreshInterval).
        private static readonly TimeSpan RunEndsAfter = TimeSpan.FromSeconds(30);

        private static readonly string[] Names = { "apply", "poll" };

        private readonly int _index;
        private readonly ILog _log;
        private readonly IClock _clock;
        private readonly RepeatWindow _runs;

        // Each side's run of failures: whether it is in one, whether it is summed up rather than
        // logged in full, how many ticks it has failed, when it last failed, and the failures already
        // logged in it.
        private readonly bool[] _failing = new bool[2];
        private readonly bool[] _summedUp = new bool[2];
        private readonly int[] _failedTicks = new int[2];
        private readonly DateTime[] _sideFailedUtc = new DateTime[2];
        private readonly FailureTexts[] _seen = { new FailureTexts(), new FailureTexts() };

        // Which outage is going on, or went on last: a new one begins on a tick where a side starts
        // failing with neither in its run. Each side's is the outage it last failed in.
        private int _outage;
        private readonly int[] _sideOutage = new int[2];

        // How many sides are in a run that is summed up: the controller is still failing on and off
        // while any is, and has recovered once none is.
        private int _summedUpRuns;

        // While failing on and off: when the hour being summed up began, and what it holds so far.
        private bool _onAndOff;
        private DateTime _summaryStartUtc;
        private int _failures;
        private int _recoveries;
        private int _failedTickCount;
        private string _lastFailure = string.Empty;

        public FailureLog(int index, ILog log, IClock clock, LogBudgets? budgets) {
            _index = index;
            _log = log;
            _clock = clock;
            _runs = LogBudgets.WindowOf(budgets, "C" + index.ToString(CultureInfo.InvariantCulture) + " outages", clock);
        }

        // One tick's outcome: each side's failure, or null where it went through. An hour that is due
        // to be summed up is closed first, so a failure on the first tick after a long gap - a sleep,
        // with no ticks - is not folded into an hour long gone.
        public void Record(string? applyFailure, string? pollFailure) {
            DateTime now = _clock.UtcNow;
            SumUpIfDue(now);

            // One outage is one run however its two sides interleave: a side that starts failing while
            // the other is in its run, and has not failed yet in that outage, joins the run as it is,
            // logged in full or summed up. Runs that start on the same tick count as one; a side that
            // fails again in an outage it already recovered from starts a run of its own.
            string?[] failures = { applyFailure, pollFailure };
            bool newOutage = !_failing[0] && !_failing[1] && (applyFailure != null || pollFailure != null);
            if (newOutage) {
                _outage++;
            }

            bool[] summedUp = new bool[2];
            bool? windowSaysSummedUp = null;
            for (int side = 0; side < 2; side++) {
                if (failures[side] is null || _failing[side]) {
                    continue;
                }

                if (!newOutage && _sideOutage[side] != _outage) {
                    summedUp[side] = _summedUp[1 - side];
                } else {
                    windowSaysSummedUp ??= !_runs.IsLogged();
                    summedUp[side] = windowSaysSummedUp.Value;
                }

                _sideOutage[side] = _outage;
            }

            if (windowSaysSummedUp == true) {
                if (!_onAndOff) {
                    _onAndOff = true;
                    _summaryStartUtc = now;
                }

                _failures++;
            }

            int summedUpBefore = _summedUpRuns;

            bool wholeTick = applyFailure is null && pollFailure is null;
            for (int side = 0; side < 2; side++) {
                Side(side, failures[side], wholeTick, summedUp[side], now);
            }

            if (_summedUpRuns > 0) {
                _failedTickCount++;
            } else if (summedUpBefore > 0) {
                _recoveries++;
            }
        }

        // Write what is still to be summed up, when the loop stops.
        public void Flush() {
            if (_onAndOff && HasSomethingToSumUp) {
                WriteSummary("before the loop stopped");
            }
        }

        private bool HasSomethingToSumUp => _failures > 0 || _recoveries > 0 || _failedTickCount > 0;

        private void Side(int side, string? failure, bool wholeTick, bool summedUp, DateTime now) {
            if (failure is null) {
                if (_failing[side] && (wholeTick || ClockSpan.Since(now, _sideFailedUtc[side]) >= RunEndsAfter)) {
                    EndRun(side);
                }

                return;
            }

            if (!_failing[side]) {
                _failing[side] = true;
                _summedUp[side] = summedUp;
                _failedTicks[side] = 0;
                _seen[side].Clear();
                if (summedUp) {
                    _summedUpRuns++;
                }
            }

            _failedTicks[side]++;
            _sideFailedUtc[side] = now;
            if (_summedUp[side]) {
                _lastFailure = Names[side] + ": " + failure;
                return;
            }

            if (_seen[side].IsNew(failure)) {
                _log.Write(string.Format(CultureInfo.InvariantCulture, "{0} err C{1}: {2}", Names[side], _index, failure));
            }
        }

        private void EndRun(int side) {
            _failing[side] = false;
            if (_summedUp[side]) {
                _summedUpRuns--;
                return;
            }

            _log.Write(string.Format(
                CultureInfo.InvariantCulture, "{0} C{1} recovered after {2} failed tick(s)", Names[side], _index, _failedTicks[side]));
        }

        // Sum up the last hour of a controller failing on and off; one whose last hour held nothing
        // to sum up is no longer failing on and off, and its next problem is counted afresh.
        private void SumUpIfDue(DateTime now) {
            if (!_onAndOff || ClockSpan.Since(now, _summaryStartUtc) < SummaryInterval) {
                return;
            }

            if (!HasSomethingToSumUp) {
                _onAndOff = false;
                return;
            }

            WriteSummary("in the last hour");
            _summaryStartUtc = now;
        }

        private void WriteSummary(string period) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "C{0} is failing on and off: {1} more failure(s), {2} recovery(ies) and {3} failed tick(s) {4}, the last {5}{6}",
                _index,
                _failures,
                _recoveries,
                _failedTickCount,
                period,
                _lastFailure,
                _summedUpRuns > 0 ? "; still failing" : string.Empty));
            _failures = 0;
            _recoveries = 0;
            _failedTickCount = 0;
        }
    }
}
