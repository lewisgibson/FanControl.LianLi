using System;
using System.Collections.Generic;
using System.Linq;
using FanControl.LianLi.Worker;

namespace FanControl.LianLi.Tests.Fakes;

/// <summary>
/// Drives a controller through hours of worker ticks on the fake clock, one a second as the worker
/// runs them, for the log-volume tests: every controller kind has one for a long steady state, which
/// must write nothing, and one for a long outage and its recovery, which must write an exact, small
/// number of lines (operational-awareness.md, "Log Volume"). The ticks go through a real
/// <see cref="ControllerLoop"/>, so its own fault lines are counted too.
/// </summary>
internal static class LongRun {
    /// <summary>A day of ticks, one a second.</summary>
    public const int Day = 24 * 60 * 60;

    /// <summary>An hour of ticks, one a second.</summary>
    public const int Hour = 60 * 60;

    /// <summary>How often the steady-state runs move a duty: every five minutes.</summary>
    public const int DutyMoveTicks = 5 * 60;

    /// <summary>How often a flapping day takes the device down, for one tick: every ten.</summary>
    public const int FlapEveryTicks = 10;

    /// <summary>
    /// Run <paramref name="ticks"/> ticks of <paramref name="loop"/>, advancing <paramref name="clock"/>
    /// (and <paramref name="callClock"/>, when given) a second before each, and calling
    /// <paramref name="beforeTick"/> with the tick's number first.
    /// </summary>
    public static void Run(
        ControllerLoop loop,
        FakeClock clock,
        int ticks,
        Action<int>? beforeTick = null,
        FakeDeviceCallClock? callClock = null) {
        for (int tick = 0; tick < ticks; tick++) {
            clock.Advance(TimeSpan.FromSeconds(1));
            if (callClock != null) {
                callClock.NowMilliseconds += 1000;
            }

            beforeTick?.Invoke(tick);
            loop.Tick();
        }
    }

    /// <summary>
    /// A day of a device that goes down for one tick in every <see cref="FlapEveryTicks"/> and works
    /// between, as one on a marginal cable faults again soon after each reconnect, then two quiet
    /// hours: <paramref name="setDown"/> is called before every tick with whether the device is down.
    /// </summary>
    public static void RunFlappingDay(ControllerLoop loop, FakeClock clock, Action<bool> setDown, FakeDeviceCallClock? callClock = null) {
        Run(loop, clock, Day, tick => setDown(tick % FlapEveryTicks == 0), callClock);
        setDown(false);
        Run(loop, clock, 2 * Hour, callClock: callClock);
    }

    /// <summary>
    /// The <see cref="RunFlappingDay"/> callback for a controller on a <see cref="FakeDeviceTransport"/>:
    /// down, every transfer fails and the handle is faulted, and each time it goes down the generation
    /// moves on, as a real transport's does at a fault, so the controller sets the device up again
    /// when it is back.
    /// </summary>
    public static Action<bool> Flaps(FakeDeviceTransport transport) => down => {
        if (down && !transport.IsFaulted) {
            transport.Generation++;
        }

        transport.IsFaulted = down;
        transport.FailWrites = down;
        transport.FailReads = down;
        transport.FailFeatures = down;
    };

    /// <summary>
    /// What a flapping day (<see cref="RunFlappingDay"/>) writes for controller
    /// <paramref name="index"/>: <paramref name="firstRuns"/>, the lines of its first three runs of
    /// failures, logged in full; then from the fourth run, at 30 s, one line an hour summing up the
    /// 360 runs in it (one failed tick each, recovered on the next), the last at 86,390 s; then the
    /// hour after the day's last summary, with the 357 runs left; then nothing, once an hour has gone
    /// by with nothing to sum up.
    /// </summary>
    public static List<string> FlappingDayLines(IEnumerable<string> firstRuns, string lastFailure, int index = 0) {
        string Summary(int runs) => string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "C{0} is failing on and off: {1} more failure(s), {1} recovery(ies) and {1} failed tick(s) in the last hour, the last {2}",
            index,
            runs,
            lastFailure);
        var lines = new List<string>(firstRuns);
        lines.AddRange(Enumerable.Repeat(Summary(360), 23));
        lines.Add(Summary(357));
        return lines;
    }

    /// <summary>
    /// What a flapping day (<see cref="RunFlappingDay"/>) writes for something a controller keeps a
    /// run log of (Devices.RunLog) for <paramref name="owner"/>: <paramref name="firstRuns"/>, the lines
    /// of its first three runs, then the same hours as <see cref="FlappingDayLines"/>, each summing up
    /// its runs with <paramref name="lastFailure"/> the last.
    /// </summary>
    public static List<string> RunLogDayLines(IEnumerable<string> firstRuns, string owner, string lastFailure) {
        string Summary(int runs) => string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "{0} is failing on and off: {1} more failure(s) and {1} recovery(ies) in the last hour, the last {2}",
            owner,
            runs,
            lastFailure);
        var lines = new List<string>(firstRuns);
        lines.AddRange(Enumerable.Repeat(Summary(360), 23));
        lines.Add(Summary(357));
        return lines;
    }

    /// <summary>
    /// A duty that moves every <see cref="DutyMoveTicks"/>, through 30% to 79%, as a curve following
    /// load moves it; null between moves.
    /// </summary>
    public static int? MovingDuty(int tick)
        => tick % DutyMoveTicks == 0 ? 30 + ((tick / DutyMoveTicks) % 50) : (int?)null;

    /// <summary>The lines <paramref name="log"/> has written since it held <paramref name="from"/> lines.</summary>
    public static IReadOnlyList<string> Since(FakeLogger log, int from) => log.Messages.Skip(from).ToList();

    /// <summary>
    /// Assert <paramref name="actual"/> is exactly <paramref name="expected"/>, line for line, where an
    /// expected line ending in "*" matches any line that starts with the rest; on a mismatch every
    /// line written is shown, so a run that wrote too much says what it wrote.
    /// </summary>
    public static void AssertLines(IReadOnlyList<string> expected, IReadOnlyList<string> actual) {
        bool same = expected.Count == actual.Count;
        for (int i = 0; same && i < expected.Count; i++) {
            same = expected[i].EndsWith('*')
                ? actual[i].StartsWith(expected[i].Substring(0, expected[i].Length - 1), StringComparison.Ordinal)
                : expected[i] == actual[i];
        }

        Xunit.Assert.True(
            same,
            "Expected " + expected.Count + " line(s), got " + actual.Count + ":" + Environment.NewLine
                + string.Join(Environment.NewLine, actual));
    }
}
