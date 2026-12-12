using System;

namespace FanControl.LianLi.Logging;

/// <summary>
/// The two numbers operational-awareness.md ("Log Volume") fixes, defined once for every layer: a line
/// that can come again is logged in full for its first three runs in any hour, and what is summed up
/// after that is written at most once an hour. The Transport layer counts on its monotonic
/// millisecond clock and the layers above on the wall clock, so the hour is given both ways.
/// </summary>
internal static class LogVolume {
    /// <summary>How many runs of a line in any hour are logged in full.</summary>
    public const int RunsLoggedPerHour = 3;

    /// <summary>An hour in milliseconds, for the Transport layer's monotonic clock.</summary>
    public const long HourMilliseconds = 60L * 60 * 1000;

    /// <summary>
    /// An hour: the span <see cref="RunsLoggedPerHour"/> is counted over and the interval of every
    /// summary line.
    /// </summary>
    public static readonly TimeSpan Hour = TimeSpan.FromTicks(HourMilliseconds * TimeSpan.TicksPerMillisecond);
}
