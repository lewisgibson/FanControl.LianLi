using System;
using System.Linq;
using System.Threading;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

/// <summary>
/// The log of a step the plugin retries: a run of failures is logged when it starts and once for each
/// new reason in it, never once per retry, and the success that ends it gets the count of failures;
/// the first three runs in any hour are logged in full, the rest summed up once an hour, and what is
/// left is written when the plugin stops its controllers.
/// </summary>
public sealed class AttemptLogTests {
    private readonly FakeClock _clock = new FakeClock();
    private readonly FakeLogger _log = new FakeLogger();

    private AttemptLog NewLog() => new AttemptLog("lighting for X", _log, _clock);

    // One run: a refusal, then fifteen seconds later the retry that goes through.
    private static int Blip(AttemptLog attempts, FakeClock clock, string reason) {
        attempts.Failed(reason, "refused: " + reason);
        clock.Advance(TimeSpan.FromSeconds(15));
        return attempts.Succeeded();
    }

    [Fact]
    public void Constructor_RejectsMissingParts() {
        Assert.Throws<ArgumentNullException>(() => new AttemptLog(null!, _log, _clock));
        Assert.Throws<ArgumentNullException>(() => new AttemptLog("lighting for X", null!, _clock));
        Assert.Throws<ArgumentNullException>(() => new AttemptLog("lighting for X", _log, null!));
    }

    [Fact]
    public void ARunOfFailures_IsLoggedWhenItStarts_AndWhenItsReasonChanges_AndCounted() {
        AttemptLog attempts = NewLog();

        for (int i = 0; i < 1000; i++) {
            attempts.Failed("refused", "first line");
        }

        attempts.Failed("gone", "second line");
        attempts.Failed("gone", "not written");

        Assert.Equal(new[] { "first line", "second line" }, _log.Messages);
        Assert.Equal(1002, attempts.Succeeded());
    }

    // A reason that carries a number changing on every retry writes a few lines in the run, not one
    // per retry.
    [Fact]
    public void AReasonThatChangesOnEveryRetry_IsLoggedAFewTimesInTheRun_NotOncePerRetry() {
        AttemptLog attempts = NewLog();

        for (int i = 0; i < 100; i++) {
            string reason = "refused with status " + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            attempts.Failed(reason, reason);
        }

        Assert.Equal(FanControl.LianLi.Devices.FailureTexts.MaximumWritten, _log.Messages.Count);
    }

    // With the process's budgets, the log a refresh builds again for the same step carries on the
    // count of its runs in the hour: a fourth run on a new log is not logged in full.
    [Fact]
    public void WithTheProcesssBudgets_AFourthRunOnALogARefreshBuilt_IsNotLoggedInFull() {
        var budgets = new FanControl.LianLi.Devices.LogBudgets();
        for (int refresh = 0; refresh < 4; refresh++) {
            var attempts = new AttemptLog("lighting for path", _log, _clock, budgets);
            attempts.Failed("refused", "lighting refused");
            _ = attempts.Succeeded();
        }

        Assert.Equal(3, _log.Messages.Count);
    }

    [Fact]
    public void TwoReasonsTakingTurns_AreLoggedOnceEach() {
        AttemptLog attempts = NewLog();

        for (int i = 0; i < 100; i++) {
            attempts.Failed(i % 2 == 0 ? "refused" : "gone", "reason " + (i % 2).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        Assert.Equal(new[] { "reason 0", "reason 1" }, _log.Messages);
        Assert.Equal(100, attempts.Succeeded());
    }

    [Fact]
    public void ASuccess_EndsTheRun_SoTheNextFailureIsLoggedAgain() {
        AttemptLog attempts = NewLog();
        Assert.Equal(0, attempts.Succeeded()); // nothing had failed
        attempts.Failed("refused", "line");

        Assert.Equal(1, attempts.Succeeded());
        Assert.Equal(0, attempts.Succeeded());
        attempts.Failed("refused", "line again");

        Assert.Equal(new[] { "line", "line again" }, _log.Messages);
    }

    // A look refused once after every reconnect, a reconnect every minute: the first three runs in the
    // hour are logged, and their successes get their counts; the rest are summed up an hour after the
    // fourth began, with nothing per run, until an hour has nothing to sum up.
    [Fact]
    public void TheFourthRunInAnHour_IsSummedUpOnceAnHour_ThenNothingOnceAnHourHasNothing() {
        AttemptLog attempts = NewLog();
        for (int run = 0; run < 90; run++) {
            int failed = Blip(attempts, _clock, "refused " + run);
            Assert.Equal(run < 3 ? 1 : 0, failed);
            _clock.Advance(TimeSpan.FromSeconds(45));
            attempts.SumUpIfDue();
        }

        for (int second = 0; second < 2 * 60 * 60; second++) {
            _clock.Advance(TimeSpan.FromSeconds(1));
            attempts.SumUpIfDue();
        }

        Assert.Equal(
            new[] {
                "refused: refused 0",
                "refused: refused 1",
                "refused: refused 2",
                "  lighting for X is failing on and off: 60 more failure(s) and 60 recovery(ies) in the last hour, the last refused 62",
                "  lighting for X is failing on and off: 27 more failure(s) and 27 recovery(ies) in the last hour, the last refused 89",
            },
            _log.Messages);
    }

    // A summed-up run still failing when the hour is up is summed up as still failing, and what is
    // left when the plugin stops its controllers is written then, once.
    [Fact]
    public void ARunStillFailing_IsSummedUpAsStillFailing_AndWhatIsLeftIsWrittenOnceAtTheStop() {
        AttemptLog attempts = NewLog();
        for (int run = 0; run < 3; run++) {
            Blip(attempts, _clock, "refused");
        }

        attempts.Failed("gone", "not written");
        _clock.Advance(TimeSpan.FromHours(1));
        attempts.SumUpIfDue();
        Assert.Equal("  lighting for X is failing on and off: 1 more failure(s) and 0 recovery(ies) in the last hour, the last gone; still failing", _log.Messages[^1]);

        Assert.Equal(0, attempts.Succeeded()); // a summed-up run's success gets no count
        attempts.Flush();
        attempts.Flush();
        Assert.Equal("  lighting for X is failing on and off: 0 more failure(s) and 1 recovery(ies) before the plugin stopped, the last gone", _log.Messages[^1]);
        Assert.Equal(5, _log.Messages.Count);
    }

    [Fact]
    public void Flush_WithNothingToSumUp_WritesNothing() {
        AttemptLog attempts = NewLog();
        attempts.Flush();
        Blip(attempts, _clock, "refused");
        attempts.Flush();
        Assert.Single(_log.Messages);

        for (int run = 0; run < 3; run++) {
            Blip(attempts, _clock, "refused");
        }

        _clock.Advance(TimeSpan.FromHours(1));
        attempts.SumUpIfDue();
        int summed = _log.Messages.Count;
        attempts.Flush(); // just summed up: nothing left
        Assert.Equal(summed, _log.Messages.Count);
        Assert.Equal(1, _log.Messages.Count(line => line.Contains("is failing on and off", StringComparison.Ordinal)));
    }

    // A failure on the first attempt after a long gap closes the hour first, so it is not folded into
    // an hour long gone; a clock stepped back does the same.
    [Fact]
    public void AFailureAfterALongGap_OrAClockSteppedBack_ClosesTheHourFirst() {
        AttemptLog attempts = NewLog();
        for (int run = 0; run < 4; run++) {
            Blip(attempts, _clock, "refused");
        }

        _clock.Advance(TimeSpan.FromHours(2));
        attempts.Failed("gone", "gone line");
        Assert.Equal("  lighting for X is failing on and off: 1 more failure(s) and 1 recovery(ies) in the last hour, the last refused", _log.Messages[^2]);
        Assert.Equal("gone line", _log.Messages[^1]);

        attempts.Succeeded();
        for (int run = 0; run < 3; run++) {
            Blip(attempts, _clock, "refused");
        }

        _clock.Advance(TimeSpan.FromMinutes(-10));
        attempts.SumUpIfDue();
        Assert.StartsWith("  lighting for X is failing on and off: 1 more failure(s)", _log.Messages[^1], StringComparison.Ordinal);
    }

    // A success on the first attempt after a long gap closes the hour first too, so the recovery is
    // counted in the hour it happened in.
    [Fact]
    public void ASuccessAfterALongGap_ClosesTheHourFirst() {
        AttemptLog attempts = NewLog();
        for (int run = 0; run < 3; run++) {
            Blip(attempts, _clock, "refused");
        }

        attempts.Failed("gone", "not written");
        _clock.Advance(TimeSpan.FromHours(2));
        attempts.Succeeded();

        Assert.Equal("  lighting for X is failing on and off: 1 more failure(s) and 0 recovery(ies) in the last hour, the last gone; still failing", _log.Messages[^1]);
    }

    // A success with nothing failing before it is no recovery, even while the step is summed up.
    [Fact]
    public void ASuccessWithNothingFailing_IsNotCountedAsARecovery() {
        AttemptLog attempts = NewLog();
        for (int run = 0; run < 4; run++) {
            Blip(attempts, _clock, "refused");
        }

        for (int attempt = 0; attempt < 5; attempt++) {
            Assert.Equal(0, attempts.Succeeded());
        }

        _clock.Advance(TimeSpan.FromHours(1));
        attempts.SumUpIfDue();
        Assert.Equal("  lighting for X is failing on and off: 1 more failure(s) and 1 recovery(ies) in the last hour, the last refused", _log.Messages[^1]);
    }

    // A summed-up run still failing at the stop is written once, however many times the stop comes.
    [Fact]
    public void Flush_Twice_WhileASummedUpRunIsStillFailing_WritesItOnce() {
        AttemptLog attempts = NewLog();
        for (int run = 0; run < 3; run++) {
            Blip(attempts, _clock, "refused");
        }

        attempts.Failed("gone", "not written");
        attempts.Flush();
        attempts.Flush();

        Assert.Equal(
            "  lighting for X is failing on and off: 1 more failure(s) and 0 recovery(ies) before the plugin stopped, the last gone; still failing",
            Assert.Single(_log.Messages, line => line.Contains("is failing on and off", StringComparison.Ordinal)));
    }

    // Once an hour with nothing has ended the summing up, the next run summed up starts an hour of its
    // own: it is summed up an hour after it began, not at the next attempt.
    [Fact]
    public void ARunSummedUpAfterTheSummingUpEnded_IsSummedUpAnHourAfterItBegan() {
        AttemptLog attempts = NewLog();
        for (int run = 0; run < 4; run++) {
            Blip(attempts, _clock, "refused");
        }

        _clock.Advance(TimeSpan.FromHours(1));
        attempts.SumUpIfDue();
        _clock.Advance(TimeSpan.FromHours(1));
        attempts.SumUpIfDue(); // an hour with nothing: the summing up ends
        _clock.Advance(TimeSpan.FromHours(1));
        int logged = _log.Messages.Count;
        for (int run = 0; run < 4; run++) {
            Blip(attempts, _clock, "refused again");
        }

        attempts.SumUpIfDue();
        Assert.Equal(logged + 3, _log.Messages.Count); // the first three runs in full, the fourth not yet summed up

        _clock.Advance(TimeSpan.FromHours(1));
        attempts.SumUpIfDue();
        Assert.Equal("  lighting for X is failing on and off: 1 more failure(s) and 1 recovery(ies) in the last hour, the last refused again", _log.Messages[^1]);
    }

    // The worker retries the step while FanControl's thread sums it up; neither loses a count.
    [Fact]
    public void TheWorkerAndFanControlsThread_CanUseItAtOnce() {
        AttemptLog attempts = NewLog();
        for (int run = 0; run < 3; run++) {
            Blip(attempts, _clock, "refused");
        }

        var worker = new Thread(() => {
            for (int run = 0; run < 1000; run++) {
                attempts.Failed("refused", "not written");
                attempts.Succeeded();
            }
        });
        worker.Start();
        for (int update = 0; update < 1000; update++) {
            attempts.SumUpIfDue();
        }

        worker.Join();
        attempts.Flush();
        Assert.Equal("  lighting for X is failing on and off: 1000 more failure(s) and 1000 recovery(ies) before the plugin stopped, the last refused", _log.Messages[^1]);
    }
}
