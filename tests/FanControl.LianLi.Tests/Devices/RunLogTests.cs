using System;
using System.Linq;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>
/// The log of things that fail and recover inside a controller: each key's first three runs in any
/// hour logged in full, the rest summed up once an hour, and what is left written at the close.
/// </summary>
public sealed class RunLogTests {
    private readonly FakeClock _clock = new FakeClock();
    private readonly FakeLogger _log = new FakeLogger();

    private RunLog NewLog() => new RunLog("W0", _log, _clock);

    // One run of key: a failure, then a minute later its recovery.
    private static void Blip(RunLog runs, FakeClock clock, string key, string failure) {
        runs.Failed(key, failure, key + " failed: " + failure);
        clock.Advance(TimeSpan.FromMinutes(1));
        runs.Recovered(key, key + " recovered");
        runs.SumUpIfDue();
    }

    [Fact]
    public void Constructor_RejectsMissingParts() {
        Assert.Throws<ArgumentNullException>(() => new RunLog(null!, _log, _clock));
        Assert.Throws<ArgumentNullException>(() => new RunLog("W0", null!, _clock));
        Assert.Throws<ArgumentNullException>(() => new RunLog("W0", _log, null!));
    }

    [Fact]
    public void ARun_LogsItsFailureOnce_AgainWhenTheFailureChanges_AndItsRecoveryOnce() {
        RunLog runs = NewLog();

        runs.Failed("list", "silent", "list failed: silent");
        runs.Failed("list", "silent", "list failed: silent");
        runs.Failed("list", "refused", "list failed: refused");
        Assert.True(runs.IsFailing("list"));
        runs.Recovered("list", "list recovered");
        runs.Recovered("list", "list recovered");

        Assert.False(runs.IsFailing("list"));
        Assert.False(runs.IsFailing("master"));
        runs.Recovered("master", "master recovered"); // never failed: nothing
        Assert.Equal(new[] { "list failed: silent", "list failed: refused", "list recovered" }, _log.Messages);
    }

    // Record is Failed with a failure and Recovered without one.
    [Fact]
    public void Record_FailsWithAFailure_AndRecoversWithout() {
        RunLog runs = NewLog();

        runs.Record("rpm 0", "implausible rpm 50000", "rpm 0 implausible");
        Assert.True(runs.IsFailing("rpm 0"));
        runs.Record("rpm 0", null, "rpm 0 recovered");

        Assert.False(runs.IsFailing("rpm 0"));
        Assert.Equal(new[] { "rpm 0 implausible", "rpm 0 recovered" }, _log.Messages);
    }

    [Fact]
    public void TheFourthRunOfAKeyInAnHour_IsSummedUpOnceAnHour_ThenNothingOnceAnHourHasNothing() {
        RunLog runs = NewLog();
        for (int run = 0; run < 6; run++) {
            Blip(runs, _clock, "list", "silent " + run);
        }

        Assert.Equal(6, _log.Messages.Count); // three runs, two lines each
        Blip(runs, _clock, "master", "silent"); // another key has runs of its own

        _clock.Advance(TimeSpan.FromMinutes(56));
        runs.SumUpIfDue();
        Assert.Equal("W0 is failing on and off: 3 more failure(s) and 3 recovery(ies) in the last hour, the last list: silent 5", _log.Messages[^1]);
        Assert.Equal(9, _log.Messages.Count);

        _clock.Advance(TimeSpan.FromHours(1));
        runs.SumUpIfDue(); // an hour with nothing: the summing up ends without a line
        _clock.Advance(TimeSpan.FromHours(1));
        runs.SumUpIfDue();
        Assert.Equal(9, _log.Messages.Count);
    }

    [Fact]
    public void ARunStillFailing_IsSummedUpAsStillFailing_AndWhatIsLeftIsWrittenAtTheClose() {
        RunLog runs = NewLog();
        for (int run = 0; run < 3; run++) {
            Blip(runs, _clock, "list", "silent");
        }

        runs.Failed("list", "silent", "list failed: silent");
        runs.Failed("list", "gone", "list failed: gone"); // a summed-up run's change of failure is not logged either
        _clock.Advance(TimeSpan.FromHours(1));
        runs.SumUpIfDue();
        Assert.Equal("W0 is failing on and off: 1 more failure(s) and 0 recovery(ies) in the last hour, the last list: gone; still failing", _log.Messages[^1]);

        _clock.Advance(TimeSpan.FromHours(1));
        runs.SumUpIfDue();
        Assert.Equal("W0 is failing on and off: 0 more failure(s) and 0 recovery(ies) in the last hour, the last list: gone; still failing", _log.Messages[^1]);

        runs.Recovered("list", "list recovered");
        runs.Flush();
        Assert.Equal("W0 is failing on and off: 0 more failure(s) and 1 recovery(ies) before it was closed, the last list: gone", _log.Messages[^1]);
        Assert.Equal(9, _log.Messages.Count);
    }

    // An owner whose subject of some keys is gone (a device the table dropped) ends their runs with no
    // line: a run logged in full ends quietly, a summed-up one is counted as ended, so neither is
    // summed up as still failing; a key not picked, and a key not failing, are left as they are.
    [Fact]
    public void EndRuns_EndsThePickedRunsWithNoLine_SoNoneIsSummedUpAsStillFailing() {
        RunLog runs = NewLog();
        Assert.Throws<ArgumentNullException>(() => runs.EndRuns(null!));
        for (int run = 0; run < 3; run++) {
            Blip(runs, _clock, "a/speed", "drift");
        }

        runs.Failed("a/speed", "drift", "a/speed failed: drift"); // the fourth run: summed up
        runs.Failed("b/speed", "drift", "b/speed failed: drift"); // logged in full
        runs.Failed("list", "silent", "list failed: silent");
        Blip(runs, _clock, "c/speed", "drift"); // ended already
        int lines = _log.Messages.Count;

        runs.EndRuns(key => key.EndsWith("/speed", StringComparison.Ordinal));

        Assert.Equal(lines, _log.Messages.Count);
        Assert.False(runs.IsFailing("a/speed"));
        Assert.False(runs.IsFailing("b/speed"));
        Assert.True(runs.IsFailing("list"));
        _clock.Advance(TimeSpan.FromHours(1));
        runs.SumUpIfDue();
        Assert.Equal("W0 is failing on and off: 1 more failure(s) and 1 recovery(ies) in the last hour, the last a/speed: drift", _log.Messages[^1]);
    }

    // An owner disposed twice while a summed-up run is still failing writes what was left once.
    [Fact]
    public void Flush_Twice_WritesWhatWasLeftOnce() {
        RunLog runs = NewLog();
        for (int run = 0; run < 3; run++) {
            Blip(runs, _clock, "list", "silent");
        }

        runs.Failed("list", "gone", "list failed: gone");
        runs.Flush();
        runs.Flush();

        Assert.Equal(7, _log.Messages.Count);
        Assert.Equal("W0 is failing on and off: 1 more failure(s) and 0 recovery(ies) before it was closed, the last list: gone; still failing", _log.Messages[^1]);
    }

    [Fact]
    public void Flush_WithNothingToSumUp_WritesNothing() {
        RunLog runs = NewLog();
        runs.Flush();
        Blip(runs, _clock, "list", "silent");
        runs.Flush();
        Assert.Equal(2, _log.Messages.Count);

        for (int run = 0; run < 3; run++) {
            Blip(runs, _clock, "list", "silent");
        }

        _clock.Advance(TimeSpan.FromHours(1));
        runs.SumUpIfDue();
        int summed = _log.Messages.Count;
        runs.Flush(); // just summed up: nothing left
        Assert.Equal(summed, _log.Messages.Count);
        Assert.Equal(1, _log.Messages.Count(line => line.StartsWith("W0 is failing", StringComparison.Ordinal)));
    }

    // A summed-up run that outlasts its first hour and then recovers: the next hour holds only the
    // recovery, and is still summed up.
    [Fact]
    public void AnHourHoldingOnlyARecovery_IsStillSummedUp() {
        RunLog runs = NewLog();
        for (int run = 0; run < 3; run++) {
            Blip(runs, _clock, "list", "silent");
        }

        runs.Failed("list", "silent", "not written");
        _clock.Advance(TimeSpan.FromHours(1));
        runs.SumUpIfDue();
        runs.Recovered("list", "not written");
        _clock.Advance(TimeSpan.FromHours(1));
        runs.SumUpIfDue();

        Assert.Equal("W0 is failing on and off: 0 more failure(s) and 1 recovery(ies) in the last hour, the last list: silent", _log.Messages[^1]);
    }

    // An owner can record a failure on a tick before it calls SumUpIfDue (the Curve's pump and a FLEX
    // receiver's chain fail in ApplyPending, which runs before the poll). A failure that comes once the
    // hour being summed up is due closes that hour first, so it is counted in the next hour, not
    // folded into one that is over.
    [Fact]
    public void AFailureOnceTheHourIsDue_ClosesThatHourBeforeItIsCounted() {
        RunLog runs = NewLog();
        for (int run = 0; run < 4; run++) {
            Blip(runs, _clock, "list", "silent"); // the fourth, at 3 minutes, begins the hour summed up
        }

        for (int run = 0; run < 3; run++) {
            _clock.Advance(TimeSpan.FromMinutes(15));
            Blip(runs, _clock, "list", "silent"); // at 19, 35 and 51 minutes: still more than three an hour
        }

        _clock.Advance(TimeSpan.FromMinutes(12)); // 64 minutes: the hour that began at 3 is due
        int logged = _log.Messages.Count;
        runs.Failed("list", "after the hour", "not written");

        Assert.Equal(logged + 1, _log.Messages.Count);
        Assert.Equal("W0 is failing on and off: 4 more failure(s) and 4 recovery(ies) in the last hour, the last list: silent", _log.Messages[^1]);

        _clock.Advance(TimeSpan.FromHours(1));
        runs.SumUpIfDue();
        Assert.Equal("W0 is failing on and off: 1 more failure(s) and 0 recovery(ies) in the last hour, the last list: after the hour; still failing", _log.Messages[^1]);
        Assert.Equal(logged + 2, _log.Messages.Count);
    }

    // The same for a recovery: one that comes once the hour being summed up is due closes that hour
    // first, so it is counted in the next hour, not folded into one that is over.
    [Fact]
    public void ARecoveryOnceTheHourIsDue_ClosesThatHourBeforeItIsCounted() {
        RunLog runs = NewLog();
        for (int run = 0; run < 4; run++) {
            Blip(runs, _clock, "list", "silent"); // the fourth, at 3 minutes, begins the hour summed up
        }

        _clock.Advance(TimeSpan.FromMinutes(6));
        runs.Failed("list", "silent", "not written"); // at 10 minutes: the fifth run, summed up

        _clock.Advance(TimeSpan.FromMinutes(54)); // 64 minutes: the hour that began at 3 is due
        int logged = _log.Messages.Count;
        runs.Recovered("list", "not written");

        Assert.Equal(logged + 1, _log.Messages.Count);
        Assert.Equal("W0 is failing on and off: 2 more failure(s) and 1 recovery(ies) in the last hour, the last list: silent; still failing", _log.Messages[^1]);

        _clock.Advance(TimeSpan.FromHours(1));
        runs.SumUpIfDue();
        Assert.Equal("W0 is failing on and off: 0 more failure(s) and 1 recovery(ies) in the last hour, the last list: silent", _log.Messages[^1]);
        Assert.Equal(logged + 2, _log.Messages.Count);
    }

    // Once an hour with nothing has ended the summing up, the next run summed up starts an hour of its
    // own: it is summed up an hour after it began, not on the next tick.
    [Fact]
    public void ARunSummedUpAfterTheSummingUpEnded_IsSummedUpAnHourAfterItBegan() {
        RunLog runs = NewLog();
        for (int run = 0; run < 4; run++) {
            Blip(runs, _clock, "list", "silent");
        }

        _clock.Advance(TimeSpan.FromHours(1));
        runs.SumUpIfDue();
        _clock.Advance(TimeSpan.FromHours(1));
        runs.SumUpIfDue(); // an hour with nothing: the summing up ends
        _clock.Advance(TimeSpan.FromHours(1));
        int logged = _log.Messages.Count;
        for (int run = 0; run < 4; run++) {
            Blip(runs, _clock, "list", "silent again");
        }

        runs.SumUpIfDue();
        Assert.Equal(logged + 6, _log.Messages.Count); // the first three runs in full, the fourth not yet summed up

        _clock.Advance(TimeSpan.FromHours(1));
        runs.SumUpIfDue();
        Assert.Equal("W0 is failing on and off: 1 more failure(s) and 1 recovery(ies) in the last hour, the last list: silent again", _log.Messages[^1]);
    }

    // A faulted transport gives one text on the tick that tries its reopen and another on every
    // tick between: a run whose two failures take turns writes each once, not one line per swing.
    [Fact]
    public void TwoFailuresTakingTurns_AreLoggedOnceEach() {
        RunLog runs = NewLog();
        const string Failed = "transmitter write skipped: reopen of \\?\\usb#vid_0416&pid_8040#6&1&0&2 failed: Failed to open WinUSB device at \\?\\usb#vid_0416&pid_8040#6&1&0&2 (error 2).";
        const string Pending = "transmitter write skipped: WinUSB handle faulted, reopen pending.";
        for (int tick = 0; tick < 3600; tick++) {
            string failure = tick % 30 == 0 ? Failed : Pending;
            runs.Failed("master", failure, "W0 master failed: " + failure);
            _clock.Advance(TimeSpan.FromSeconds(1));
            runs.SumUpIfDue();
        }

        Assert.Equal(new[] { "W0 master failed: " + Failed, "W0 master failed: " + Pending }, _log.Messages);
    }

    // A failure carrying a byte that changes on every read writes at most FailureTexts.MaximumWritten
    // lines in its run, and a new run writes them again.
    [Fact]
    public void AFailureThatChangesEveryTime_WritesAFewLinesARun_NotOneATick() {
        RunLog runs = NewLog();
        for (int tick = 0; tick < 256; tick++) {
            string failure = string.Format(System.Globalization.CultureInfo.InvariantCulture, "reply 13 {0:x2}", tick);
            runs.Failed("speed", failure, "speed failed: " + failure);
        }

        Assert.Equal(FailureTexts.MaximumWritten, _log.Messages.Count);
        runs.Recovered("speed", "speed recovered");
        runs.Failed("speed", "reply 13 00", "speed failed: reply 13 00");
        Assert.Equal(FailureTexts.MaximumWritten + 2, _log.Messages.Count);
    }

    // With the process's budgets, a key's runs are counted across the owners a refresh builds again:
    // a fourth run in the hour on a new log is summed up, not logged in full.
    [Fact]
    public void WithTheProcesssBudgets_AKeysRunsAreCountedAcrossTheLogsARefreshBuilds() {
        var budgets = new LogBudgets();
        for (int refresh = 0; refresh < 4; refresh++) {
            var runs = new RunLog("W0", _log, _clock, budgets);
            Blip(runs, _clock, "list", "silent");
            runs.Flush();
        }

        Assert.Equal(7, _log.Messages.Count); // three runs in full; the fourth summed up at its close
        Assert.Equal("W0 is failing on and off: 1 more failure(s) and 1 recovery(ies) before it was closed, the last list: silent", _log.Messages[^1]);
    }
}
