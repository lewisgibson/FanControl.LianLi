using System;

namespace FanControl.LianLi.Devices;

/// <summary>
/// Whether something that can keep happening - a device coming back after a fault, a look replayed to
/// it - is among the first <see cref="LoggedPerHour"/> times in any hour, so a controller logs a device
/// that came back, and the next couple of times it does, but not one that comes back again and again
/// because it keeps failing soon after each reconnect: the controller's loop sums that up once an hour
/// instead (operational-awareness.md, "Log Volume"). Worker-thread only, like the controller that owns it.
/// </summary>
internal sealed class RepeatWindow {
    /// <summary>
    /// How many times in any hour it is logged in full: the fourth inside an hour, and every one after
    /// it while they keep coming that often, is not.
    /// </summary>
    public const int LoggedPerHour = 3;

    /// <summary>The span over which <see cref="LoggedPerHour"/> is counted.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    private readonly IClock _clock;

    // When it last happened, up to LoggedPerHour times, oldest at _oldest once all are filled.
    private readonly DateTime[] _recent = new DateTime[LoggedPerHour];
    private int _count;
    private int _oldest;

    public RepeatWindow(IClock clock) {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>
    /// Record that it happened now, and say whether it is to be logged in full: true unless it has
    /// already happened <see cref="LoggedPerHour"/> times in the hour before. A clock that stepped back
    /// makes it logged again.
    /// </summary>
    public bool IsLogged() {
        DateTime now = _clock.UtcNow;
        if (_count < LoggedPerHour) {
            _recent[_count++] = now;
            return true;
        }

        bool logged = ClockSpan.Since(now, _recent[_oldest]) >= Window;
        _recent[_oldest] = now;
        _oldest = (_oldest + 1) % LoggedPerHour;
        return logged;
    }
}
