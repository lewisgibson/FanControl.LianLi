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
}
