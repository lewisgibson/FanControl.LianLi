using System;
using System.Threading;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Transport;

/// <summary>
/// The production bound: a real thread and deadline, with a failure that lands after the caller gave
/// up written to the log with the operation it belongs to, the first time it is seen, and a repeat of
/// it summed up at most once an hour.
/// </summary>
public class BoundedDeviceCallRunnerTests {
    [Fact]
    public void TryRun_CompletesInTime_ReturnsTrue_AndLogsNothing() {
        var log = new FakeLogger();
        bool ran = false;
        int returns = 0;

        bool completed = new BoundedDeviceCallRunner(log, new FakeDeviceCallClock()).TryRun("open of fake/0", _ => ran = true, TestWait.EventuallyMilliseconds, () => { }, () => returns++);

        Assert.True(completed);
        Assert.True(ran);
        Assert.Equal(1, returns);
        Assert.Empty(log.Messages);
    }

    [Fact]
    public void TryRun_FailureAfterTheDeadline_IsLoggedWithTheOperationAndTheBound() {
        AbandonedCallScenario.Run(() => {
            var log = new FakeLogger();
            if (!FailsLate(new BoundedDeviceCallRunner(log, new FakeDeviceCallClock()), "reopen on fake/0", "the open finally failed")) {
                return false;
            }

            Assert.Equal(
                "  reopen on fake/0 failed after its 50 ms bound had already given up on it: InvalidOperationException: the open finally failed",
                Assert.Single(log.Messages));
            return true;
        });
    }

    // A device whose open keeps hanging is retried on every backoff slot for as long as it stays
    // wedged; the same late failure must not write a line on every retry.
    [Fact]
    public void TryRun_TheSameLateFailureOnEveryRetry_IsWrittenOnce_ThenSummedUpOnceAnHour() {
        var log = new FakeLogger();
        var clock = new FakeDeviceCallClock();
        var runner = new BoundedDeviceCallRunner(log, clock);

        for (int retry = 0; retry < 4; retry++) {
            FailLate(runner, "reopen on fake/0", "the open failed");
            clock.NowMilliseconds += 30_000;
        }

        Assert.Single(log.Messages);
        clock.NowMilliseconds = BoundedDeviceCallRunner.SummaryIntervalMilliseconds;
        FailLate(runner, "reopen on fake/0", "the open failed");
        FailLate(runner, "reopen on fake/0", "the open failed");

        Assert.Equal(2, log.Messages.Count);
        Assert.Equal(
            "  reopen on fake/0 failed after its 50 ms bound had already given up on it 4 more time(s) since its last line, the last: InvalidOperationException: the open failed",
            log.Messages[1]);
    }

    // A failure that changes is new information, and another operation's failure is its own.
    [Fact]
    public void TryRun_ANewLateFailure_OrAnotherOperations_IsWrittenAtOnce() {
        var log = new FakeLogger();
        var runner = new BoundedDeviceCallRunner(log, new FakeDeviceCallClock());

        FailLate(runner, "reopen on fake/0", "the open failed");
        FailLate(runner, "reopen on fake/0", "access denied");
        FailLate(runner, "reopen on fake/0", "the open failed");
        FailLate(runner, "reopen on fake/1", "the open failed");

        Assert.Equal(
            new[] {
                "  reopen on fake/0 failed after its 50 ms bound had already given up on it: InvalidOperationException: the open failed",
                "  reopen on fake/0 failed after its 50 ms bound had already given up on it: InvalidOperationException: access denied",
                "  reopen on fake/1 failed after its 50 ms bound had already given up on it: InvalidOperationException: the open failed",
            },
            log.Messages);
    }

    // A failure whose text carries a count is new at every retry: only the first texts of an operation
    // are written, and the rest are counted with the repeats and summed up once an hour.
    [Fact]
    public void TryRun_ALateFailureWhoseTextChangesEveryRetry_IsWrittenForTheFirstTextsOnly_ThenSummedUpOnceAnHour() {
        var log = new FakeLogger();
        var clock = new FakeDeviceCallClock();
        var runner = new BoundedDeviceCallRunner(log, clock);

        for (int retry = 0; retry < BoundedDeviceCallRunner.MaximumTextsWritten + 4; retry++) {
            FailLate(runner, "reopen on fake/0", "attempt " + retry.ToString(System.Globalization.CultureInfo.InvariantCulture) + " failed");
            clock.NowMilliseconds += 30_000;
        }

        Assert.Equal(BoundedDeviceCallRunner.MaximumTextsWritten, log.Messages.Count);
        clock.NowMilliseconds = 2 * BoundedDeviceCallRunner.SummaryIntervalMilliseconds;
        FailLate(runner, "reopen on fake/0", "attempt 20 failed");

        Assert.Equal(BoundedDeviceCallRunner.MaximumTextsWritten + 1, log.Messages.Count);
        Assert.Equal(
            "  reopen on fake/0 failed after its 50 ms bound had already given up on it 5 more time(s) since its last line, the last: InvalidOperationException: attempt 20 failed",
            log.Messages[^1]);
    }

    [Fact]
    public void Constructor_NullDependencies_Throw() {
        Assert.Throws<ArgumentNullException>(() => new BoundedDeviceCallRunner(null!, new FakeDeviceCallClock()));
        Assert.Throws<ArgumentNullException>(() => new BoundedDeviceCallRunner(new FakeLogger(), null!));
    }

    [Fact]
    public void TryRun_NullOperation_Throws()
        => Assert.Throws<ArgumentNullException>(
            () => new BoundedDeviceCallRunner(new FakeLogger(), new FakeDeviceCallClock()).TryRun(null!, _ => { }, 100, () => { }, () => { }));

    // One call that the bound gives up on and that then fails with message, repeated until the call
    // was under way when it did (see AbandonedCallScenario).
    private static void FailLate(BoundedDeviceCallRunner runner, string operation, string message)
        => AbandonedCallScenario.Run(() => FailsLate(runner, operation, message));

    // Whether the call was under way when the bound gave up on it; it has returned either way.
    private static bool FailsLate(BoundedDeviceCallRunner runner, string operation, string message) {
        using var release = new ManualResetEventSlim(false);
        using var running = new ManualResetEventSlim(false);
        using var returned = new ManualResetEventSlim(false);

        bool completed = runner.TryRun(
            operation,
            _ => { running.Set(); release.Wait(CancellationToken.None); throw new InvalidOperationException(message); },
            50,
            () => { },
            returned.Set);

        Assert.False(completed);
        release.Set();
        Assert.True(returned.Wait(TestWait.EventuallyMilliseconds, TestContext.Current.CancellationToken));
        return running.IsSet;
    }
}
