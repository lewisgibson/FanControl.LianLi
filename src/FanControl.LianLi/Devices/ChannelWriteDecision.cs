using System;

namespace FanControl.LianLi.Devices;

/// <summary>
/// The pure keepalive core. A channel is written when its target changed since
/// the last write OR when the last write is stale (older than the refresh
/// interval). Re-asserting on staleness is what stops the controller silently
/// reverting a channel to maximum speed.
/// </summary>
internal static class ChannelWriteDecision {
    /// <summary>
    /// How often a channel is re-asserted even when its target has not changed.
    /// Without this the controller reverts to PWM/max after a short time.
    /// </summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The last-written duty a controller records for a channel to re-send after a reconnect without
    /// logging it as the channel's first speed: a duty no target ever equals, so the next write goes
    /// out, and not negative, which is what marks a write as the first since the controller was set
    /// up. Used when the reconnect itself was not logged (<see cref="RepeatWindow"/>).
    /// </summary>
    public const int ResendQuietly = int.MaxValue;

    /// <summary>
    /// The target a controller holds for a channel FanControl gives no speed - never given one, or
    /// released: negative, so <see cref="ShouldWrite"/> writes nothing for it.
    /// </summary>
    public const int Unassigned = -1;

    /// <summary>
    /// The last-written duty a controller holds for a channel written nothing since it was set up, at
    /// start or after a reconnect: negative, so the channel's next write is logged as its first speed.
    /// </summary>
    public const int NotWritten = -2;

    /// <summary>
    /// The last-written duty a controller records for a channel when the device comes back: a channel
    /// with a speed is re-sent at once, quietly when the reconnect itself was not logged
    /// (<paramref name="logged"/>), and a channel with none keeps its first speed logged, however
    /// much later FanControl gives it one.
    /// </summary>
    public static int LastWrittenAfterReconnect(bool logged, int target)
        => logged || target < 0 ? NotWritten : ResendQuietly;

    /// <summary>
    /// Decide whether a channel should be written now.
    /// </summary>
    /// <param name="target">Commanded duty percent; negative means unassigned.</param>
    /// <param name="lastWritten">The duty last written.</param>
    /// <param name="lastWriteUtc">When the last write happened.</param>
    /// <param name="now">The current time.</param>
    /// <param name="refreshInterval">The staleness threshold.</param>
    public static bool ShouldWrite(
        int target,
        int lastWritten,
        DateTime lastWriteUtc,
        DateTime now,
        TimeSpan refreshInterval) {
        if (target < 0) {
            return false; // nothing assigned to this channel yet
        }

        bool changed = target != lastWritten;
        bool stale = ClockSpan.Since(now, lastWriteUtc) >= refreshInterval;
        return changed || stale;
    }
}
