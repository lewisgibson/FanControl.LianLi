using System;
using System.Globalization;
using FanControl.LianLi.Logging;

namespace FanControl.LianLi.Transport;

/// <summary>
/// The fault state every transport keeps for its handle: whether the handle is faulted, the
/// generation the controller above watches to know the device came back, and when the next reopen
/// may be tried. The timing is the <see cref="DoublingBackoff"/> schedule, started afresh by every
/// reopen, so the next fault is retried on the next transfer however soon it comes. What is logged
/// is separate from that timing: a reopen is logged only when fewer than <see cref="LoggedPerHour"/>
/// have been in the <see cref="RepeatWindowMilliseconds"/> before it, so a device that keeps failing
/// again soon after each reopen writes its first three reopen lines, not one per reopen, and the next
/// one logged says how many went unlogged in between (the controller's loop sums such a run up once an
/// hour). What is logged is counted in a <see cref="ReopenLog"/> the process keeps per device
/// (<see cref="DeviceCallGate.ReopenLogOf"/>), so a refresh, which opens every transport again, does not
/// start the count afresh. Worker-thread only, like the handles it guards, apart from
/// <see cref="IsFaulted"/> and <see cref="Generation"/>, which are read across threads.
/// </summary>
internal sealed class ReopenSchedule {
    /// <summary>
    /// How many reopens in any <see cref="RepeatWindowMilliseconds"/> are logged: the same count as the
    /// controller's own lines (<see cref="LogVolume.RunsLoggedPerHour"/>), so a device's first three
    /// failures in an hour are logged in full, reopen included.
    /// </summary>
    public const int LoggedPerHour = LogVolume.RunsLoggedPerHour;

    /// <summary>
    /// The span over which <see cref="LoggedPerHour"/> is counted: an hour, the interval at which the
    /// controller's loop sums up a device that keeps failing.
    /// </summary>
    public const long RepeatWindowMilliseconds = LogVolume.HourMilliseconds;

    private readonly string _devicePath;
    private readonly IDeviceCallClock _clock;
    private readonly ILog _log;
    private readonly DoublingBackoff _backoff;

    private volatile bool _faulted;

    // Written only by the worker thread (Fault), but read by others too: a stand-in's rebuild thread
    // raising its adoption asks a FLEX receiver which sensors it drives, which reads it. Volatile, as
    // the fault flag is, so that reader sees the worker's latest fault.
    private volatile int _generation;

    // Transfers refused or retried since the handle faulted, for the reopen line.
    private int _faultedTransfers;

    private readonly ReopenLog _reopenLog;

    // reopens: the device's, from the process's gate, or null for one of its own.
    public ReopenSchedule(string devicePath, IDeviceCallClock clock, ILog log, ReopenLog? reopens = null) {
        _devicePath = devicePath ?? throw new ArgumentNullException(nameof(devicePath));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _backoff = new DoublingBackoff(DoublingBackoff.DeviceFirstGapMilliseconds, DoublingBackoff.DeviceMaximumGapMilliseconds, clock);
        _reopenLog = reopens ?? new ReopenLog();
    }

    /// <summary>Whether the handle no longer reaches the device and waits for a reopen.</summary>
    public bool IsFaulted => _faulted;

    /// <summary>
    /// Moved on by every fault - when the handle is lost, not when it is reopened - so the controller
    /// above sees it before its next transfer reopens the device inside its own call, and sets the
    /// device up again on the first tick after the reopen.
    /// </summary>
    public int Generation => _generation;

    /// <summary>The handle no longer reaches the device: latch the fault and move the generation on.</summary>
    public void Fault() {
        _faulted = true;
        _generation++;
    }

    /// <summary>
    /// A transfer has come to a faulted handle: count it, and say whether the schedule lets this one
    /// try a reopen now.
    /// </summary>
    public bool ShouldReopen() {
        _faultedTransfers++;
        return _backoff.ShouldAttempt();
    }

    /// <summary>
    /// The handle was reopened: the schedule starts afresh, so the next fault is retried at once. The
    /// reopen is logged when fewer than <see cref="LoggedPerHour"/> were in the
    /// <see cref="RepeatWindowMilliseconds"/> before it; otherwise it is counted for the next line that is.
    /// </summary>
    public void Reopened() {
        _faulted = false;
        _backoff.Reset();

        int unlogged = _reopenLog.Record(_clock.NowMilliseconds);
        if (unlogged >= 0) {
            string since = unlogged > 0
                ? string.Format(CultureInfo.InvariantCulture, "; {0} reopen(s) since the last one logged", unlogged)
                : string.Empty;
            _log.Write(string.Format(
                CultureInfo.InvariantCulture, "  reopened {0} after {1} faulted transfer(s){2}", _devicePath, _faultedTransfers, since));
        }

        _faultedTransfers = 0;
    }

    /// <summary>
    /// When one device's last reopens happened, up to <see cref="LoggedPerHour"/> of them, and how many
    /// have gone unlogged since the last line. Shared by the transports a process opens on the device,
    /// one after another, so it is locked.
    /// </summary>
    internal sealed class ReopenLog {
        private readonly object _gate = new object();

        // Oldest at _oldest once all are filled.
        private readonly long[] _recent = new long[LoggedPerHour];
        private int _count;
        private int _oldest;
        private int _unlogged;

        /// <summary>
        /// Record a reopen at <paramref name="nowMilliseconds"/>: -1 when it is not to be logged, or
        /// how many went unlogged since the last one that was.
        /// </summary>
        public int Record(long nowMilliseconds) {
            lock (_gate) {
                bool repeat = false;
                if (_count < LoggedPerHour) {
                    _recent[_count++] = nowMilliseconds;
                } else {
                    repeat = nowMilliseconds - _recent[_oldest] < RepeatWindowMilliseconds;
                    _recent[_oldest] = nowMilliseconds;
                    _oldest = (_oldest + 1) % LoggedPerHour;
                }

                if (repeat) {
                    _unlogged++;
                    return -1;
                }

                int unlogged = _unlogged;
                _unlogged = 0;
                return unlogged;
            }
        }
    }
}
