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
/// hour). Worker-thread only, like the handles it guards, apart from <see cref="IsFaulted"/>, which is
/// read across threads.
/// </summary>
internal sealed class ReopenSchedule {
    /// <summary>
    /// How many reopens in any <see cref="RepeatWindowMilliseconds"/> are logged: the same count as the
    /// controller's own lines (Devices.RepeatWindow.LoggedPerHour), so a device's first three failures
    /// in an hour are logged in full, reopen included.
    /// </summary>
    public const int LoggedPerHour = 3;

    /// <summary>
    /// The span over which <see cref="LoggedPerHour"/> is counted: an hour, the interval at which the
    /// controller's loop sums up a device that keeps failing.
    /// </summary>
    public const long RepeatWindowMilliseconds = 60L * 60 * 1000;

    private readonly string _devicePath;
    private readonly IDeviceCallClock _clock;
    private readonly ILog _log;
    private readonly DoublingBackoff _backoff;

    private volatile bool _faulted;
    private int _generation;

    // Transfers refused or retried since the handle faulted, for the reopen line.
    private int _faultedTransfers;

    // When the last reopens happened, up to LoggedPerHour of them, oldest at _oldestReopen once all
    // are filled, and how many have gone unlogged since the last line.
    private readonly long[] _recentReopens = new long[LoggedPerHour];
    private int _reopens;
    private int _oldestReopen;
    private int _unloggedReopens;

    public ReopenSchedule(string devicePath, IDeviceCallClock clock, ILog log) {
        _devicePath = devicePath ?? throw new ArgumentNullException(nameof(devicePath));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _backoff = new DoublingBackoff(DoublingBackoff.DeviceFirstGapMilliseconds, DoublingBackoff.DeviceMaximumGapMilliseconds, clock);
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

        long now = _clock.NowMilliseconds;
        bool repeat = false;
        if (_reopens < LoggedPerHour) {
            _recentReopens[_reopens++] = now;
        } else {
            repeat = now - _recentReopens[_oldestReopen] < RepeatWindowMilliseconds;
            _recentReopens[_oldestReopen] = now;
            _oldestReopen = (_oldestReopen + 1) % LoggedPerHour;
        }

        if (repeat) {
            _unloggedReopens++;
        } else {
            string unlogged = _unloggedReopens > 0
                ? string.Format(CultureInfo.InvariantCulture, "; {0} reopen(s) since the last one logged", _unloggedReopens)
                : string.Empty;
            _log.Write(string.Format(
                CultureInfo.InvariantCulture, "  reopened {0} after {1} faulted transfer(s){2}", _devicePath, _faultedTransfers, unlogged));
            _unloggedReopens = 0;
        }

        _faultedTransfers = 0;
    }
}
