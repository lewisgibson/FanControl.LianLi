using System;
using FanControl.LianLi.Logging;

namespace FanControl.LianLi.Devices;

/// <summary>
/// Whether something that can keep happening - a device coming back after a fault, a look replayed to
/// it - is among the first <see cref="LoggedPerHour"/> times in any hour, so a controller logs a device
/// that came back, and the next couple of times it does, but not one that comes back again and again
/// because it keeps failing soon after each reconnect: the controller's loop sums that up once an hour
/// instead (operational-awareness.md, "Log Volume"). Locked, since one kept in the process's
/// <see cref="LogBudgets"/> can be taken by a new controller while the one it replaces is stopping.
/// </summary>
internal sealed class RepeatWindow {
    /// <summary>
    /// How many times in any hour it is logged in full: the fourth inside an hour, and every one after
    /// it while they keep coming that often, is not.
    /// </summary>
    public const int LoggedPerHour = LogVolume.RunsLoggedPerHour;

    /// <summary>The span over which <see cref="LoggedPerHour"/> is counted.</summary>
    public static readonly TimeSpan Window = LogVolume.Hour;

    private readonly IClock _clock;
    private readonly object _gate = new object();

    // When it last happened, up to as many times as are logged in an hour (LoggedPerHour unless
    // given), oldest at _oldest once all are filled.
    private readonly DateTime[] _recent;
    private int _count;
    private int _oldest;

    public RepeatWindow(IClock clock)
        : this(clock, LoggedPerHour) {
    }

    /// <summary>
    /// A window logging the first <paramref name="loggedPerHour"/> times in any hour instead of
    /// <see cref="LoggedPerHour"/>: one, for a line that is final for its run but can come again at the
    /// next (a device's look given up on, which a device on a weak link is at every return).
    /// </summary>
    public RepeatWindow(IClock clock, int loggedPerHour) {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        if (loggedPerHour <= 0) {
            throw new ArgumentOutOfRangeException(nameof(loggedPerHour));
        }

        _recent = new DateTime[loggedPerHour];
    }

    /// <summary>
    /// Record that it happened now, and say whether it is to be logged in full: true unless it has
    /// already happened <see cref="LoggedPerHour"/> times in the hour before. A clock that stepped back
    /// makes it logged again.
    /// </summary>
    public bool IsLogged() {
        DateTime now = _clock.UtcNow;
        lock (_gate) {
            if (_count < _recent.Length) {
                _recent[_count++] = now;
                return true;
            }

            bool logged = ClockSpan.Since(now, _recent[_oldest]) >= Window;
            _recent[_oldest] = now;
            _oldest = (_oldest + 1) % _recent.Length;
            return logged;
        }
    }
}
