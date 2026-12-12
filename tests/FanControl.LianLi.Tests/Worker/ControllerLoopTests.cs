using System;
using System.Linq;
using System.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Worker;
using Xunit;

namespace FanControl.LianLi.Tests.Worker;

/// <summary>One controller's loop: its ticks, its wake, and the bounded two-party stop.</summary>
public sealed class ControllerLoopTests {
    private readonly FakeClock _clock = new FakeClock();

    [Fact]
    public void NeverStarted_StoppingReleasesTheControllerAtOnce() {
        var device = new FakeFanDevice("c0");
        var loop = new ControllerLoop(0, device, new FakeLogger(), 1000, _clock);

        loop.Dispose();

        Assert.True(device.IsDisposed);
    }

    // Answering is the last poll going through: not before the first, and not after one that failed,
    // whatever the apply does.
    [Fact]
    public void IsAnswering_FollowsTheLastPoll() {
        var device = new FakeFanDevice("c0");
        using var loop = new ControllerLoop(0, device, new FakeLogger(), 1000, _clock);
        Assert.False(loop.IsAnswering);

        device.ApplyFault = new InvalidOperationException("apply");
        loop.Tick();
        Assert.True(loop.IsAnswering);

        device.PollFault = new InvalidOperationException("poll");
        loop.Tick();
        Assert.False(loop.IsAnswering);

        device.PollFault = null;
        loop.Tick();
        Assert.True(loop.IsAnswering);
    }

    [Fact]
    public void Started_StoppingWaitsForTheLoop_ThenReleasesTheController() {
        var device = new FakeFanDevice("c0");
        var loop = new ControllerLoop(0, device, new FakeLogger(), 1000, _clock);
        loop.Start();
        Assert.True(SpinWait.SpinUntil(() => device.PollCount >= 1, TestWait.Eventually));

        loop.Dispose();

        Assert.True(device.IsDisposed);
    }

    [Fact]
    public void Tick_LogsEachDifferentFailureOnce_ThenTheRecoveryWithItsCount() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(0, device, logger, 1000, _clock);
        device.ApplyFault = new InvalidOperationException("write refused");
        device.PollFault = new InvalidOperationException("reopen pending");

        loop.Tick();
        loop.Tick();
        device.PollFault = new InvalidOperationException("reopen failed");
        loop.Tick();
        device.PollFault = new InvalidOperationException("reopen pending");
        loop.Tick();
        device.ApplyFault = null;
        device.PollFault = null;
        loop.Tick();
        loop.Tick();

        Assert.Equal(
            new[] {
                "apply err C0: write refused",
                "poll err C0: reopen pending",
                "poll err C0: reopen failed",
                "apply C0 recovered after 4 failed tick(s)",
                "poll C0 recovered after 4 failed tick(s)",
            },
            logger.Messages);

        // A failure an hour after the last one is a new problem, logged as the first was.
        _clock.Advance(TimeSpan.FromHours(1));
        loop.Tick();
        device.PollFault = new InvalidOperationException("reopen pending");
        loop.Tick();
        Assert.Equal("poll err C0: reopen pending", logger.Messages[logger.Messages.Count - 1]);
        Assert.Equal(6, logger.Messages.Count);
    }

    // A device whose poll fails on every tick while a write only fails now and then - a refresh
    // re-send landing on a handle still waiting to reopen - is one outage: the apply's run goes on
    // through the ticks between its re-sends, so each failure is logged once, and both recoveries
    // once, when a whole tick finally goes through.
    [Fact]
    public void Tick_AnApplyThatFailsAndRecoversWhileThePollKeepsFailing_IsOneOutage() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(0, device, logger, 1000, _clock);
        device.PollFault = new InvalidOperationException("read refused");

        LongRun.Run(loop, _clock, 2 * LongRun.Hour, tick => device.ApplyFault = tick % 15 == 0 ? new InvalidOperationException("reopen pending") : null);
        device.ApplyFault = null;
        device.PollFault = null;
        LongRun.Run(loop, _clock, 2 * LongRun.Hour);

        Assert.Equal(
            new[] {
                "apply err C0: reopen pending",
                "poll err C0: read refused",
                "apply C0 recovered after 480 failed tick(s)",
                "poll C0 recovered after 7200 failed tick(s)",
            },
            logger.Messages);
    }

    // Three outages in forty minutes, in each of which the poll fails from its first tick and the
    // apply only from the tenth, when the next re-send lands on the device still gone: each outage is
    // one run, so all three are logged in full, the apply's failure and recovery included.
    [Fact]
    public void Tick_AnOutageWhoseApplyStartsFailingLater_IsOneRun_SoThreeOfThemAreLoggedInFull() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(0, device, logger, 1000, _clock);

        LongRun.Run(loop, _clock, 40 * 60, tick => {
            int second = tick % (15 * 60);
            device.PollFault = second < 60 ? new InvalidOperationException("gone") : null;
            device.ApplyFault = second >= 10 && second < 60 ? new InvalidOperationException("refused") : null;
        });

        var expected = new System.Collections.Generic.List<string>();
        for (int outage = 0; outage < 3; outage++) {
            expected.Add("poll err C0: gone");
            expected.Add("apply err C0: refused");
            expected.Add("apply C0 recovered after 50 failed tick(s)");
            expected.Add("poll C0 recovered after 60 failed tick(s)");
        }

        Assert.Equal(expected, logger.Messages);
    }

    // A controller that fails one tick in ten and works between, for a day: its first three runs of
    // failures are logged in full, then one line an hour sums it up, until an hour goes by with
    // nothing to sum up.
    [Fact]
    public void Tick_AControllerFailingOnAndOff_LogsThreeRunsInFull_ThenIsSummedUpOnceAnHour() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(0, device, logger, 1000, _clock);

        LongRun.Run(loop, _clock, LongRun.Day, tick => {
            device.PollFault = tick % 10 == 0 ? new InvalidOperationException("handle faulted " + (tick / 10 % 2)) : null;
            device.ApplyFault = tick % 10 == 0 ? new InvalidOperationException("skipped") : null;
        });
        device.PollFault = null;
        device.ApplyFault = null;
        LongRun.Run(loop, _clock, 2 * LongRun.Hour);

        var expected = new System.Collections.Generic.List<string>();
        for (int run = 0; run < 3; run++) {
            expected.Add("apply err C0: skipped");
            expected.Add("poll err C0: handle faulted " + (run % 2));
            expected.Add("apply C0 recovered after 1 failed tick(s)");
            expected.Add("poll C0 recovered after 1 failed tick(s)");
        }

        // The fourth run, at 30 s, starts the hours summed up; the day's last run is at 86,390 s.
        for (int hour = 0; hour < 23; hour++) {
            expected.Add("C0 is failing on and off: 360 more failure(s), 360 recovery(ies) and 360 failed tick(s) in the last hour, the last poll: handle faulted 0");
        }

        expected.Add("C0 is failing on and off: 357 more failure(s), 357 recovery(ies) and 357 failed tick(s) in the last hour, the last poll: handle faulted 1");
        Assert.Equal(expected, logger.Messages);
    }

    // A device whose refusal carries a byte that changes on every reply, all day: the run writes a
    // few of its texts, not one a tick, since the seen-set of a run is capped.
    [Fact]
    public void Tick_AFailureWhoseTextChangesEveryTick_WritesAFewLinesForTheRun_NotOneATick() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(0, device, logger, 1000, _clock);

        LongRun.Run(loop, _clock, LongRun.Day, tick => device.ApplyFault = new System.IO.IOException(
            string.Format(System.Globalization.CultureInfo.InvariantCulture, "refused the speed write: reply 13 {0:x2}", tick & 0xff)));

        Assert.Equal(FailureTexts.MaximumWritten, logger.Messages.Count);
        Assert.All(logger.Messages, line => Assert.StartsWith("apply err C0: refused the speed write: reply 13 ", line, System.StringComparison.Ordinal));
    }

    // With the process's budgets, a loop a refresh builds again for the same controller carries on
    // the count of its outages in the hour: a fourth outage on a new loop is summed up, not logged.
    [Fact]
    public void WithTheProcesssBudgets_AFourthOutageOnALoopARefreshBuilt_IsNotLoggedInFull() {
        var budgets = new LogBudgets();
        var logger = new FakeLogger();
        for (int refresh = 0; refresh < 4; refresh++) {
            var device = new FakeFanDevice("c0");
            using var loop = new ControllerLoop(0, device, logger, 1000, _clock, budgets);
            LongRun.Run(loop, _clock, 2, tick => device.ApplyFault = tick == 0 ? new InvalidOperationException("refused") : null);
        }

        Assert.Equal(3, logger.Messages.Count(m => m == "apply err C0: refused"));
        Assert.Equal("C0 is failing on and off: 1 more failure(s), 1 recovery(ies) and 1 failed tick(s) before the loop stopped, the last apply: refused", logger.Messages[^1]);
    }

    // An apply that fails on its own, one tick a minute: its outages count against the hour as the
    // poll's do, so the first three are logged in full and the fourth is summed up.
    [Fact]
    public void Tick_AnApplyFailingOnItsOwn_LogsThreeOutagesInFull_ThenSumsUpTheFourth() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(0, device, logger, 1000, _clock);

        LongRun.Run(loop, _clock, 4 * 60, tick => device.ApplyFault = tick % 60 == 0 ? new InvalidOperationException("refused") : null);

        var expected = new System.Collections.Generic.List<string>();
        for (int outage = 0; outage < 3; outage++) {
            expected.Add("apply err C0: refused");
            expected.Add("apply C0 recovered after 1 failed tick(s)");
        }

        Assert.Equal(expected, logger.Messages);
    }

    // An outage whose poll starts failing after its apply: the poll joins the apply's run, so the
    // outage is one run, logged in full.
    [Fact]
    public void Tick_AnOutageWhosePollStartsFailingLater_JoinsTheApplysRun() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(0, device, logger, 1000, _clock);

        LongRun.Run(loop, _clock, 21, tick => {
            device.ApplyFault = tick < 20 ? new InvalidOperationException("refused") : null;
            device.PollFault = tick >= 5 && tick < 20 ? new InvalidOperationException("gone") : null;
        });

        Assert.Equal(
            new[] {
                "apply err C0: refused",
                "poll err C0: gone",
                "apply C0 recovered after 20 failed tick(s)",
                "poll C0 recovered after 15 failed tick(s)",
            },
            logger.Messages);
    }

    // A side that went through while the other keeps failing ends its run once it has gone through
    // for 30 seconds since it last failed: on the tick 30 seconds after, not a tick later.
    [Fact]
    public void Tick_ASideGoingThroughWhileTheOtherFails_EndsItsRunThirtySecondsAfterItLastFailed() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(0, device, logger, 1000, _clock);
        device.PollFault = new InvalidOperationException("gone");

        LongRun.Run(loop, _clock, 30, tick => device.ApplyFault = tick == 0 ? new InvalidOperationException("refused") : null);
        Assert.DoesNotContain("apply C0 recovered after 1 failed tick(s)", logger.Messages);

        LongRun.Run(loop, _clock, 1);
        Assert.Equal("apply C0 recovered after 1 failed tick(s)", logger.Messages[^1]);
    }

    // A summed-up outage that lasts past its first summary: the next hour is summed up with only its
    // failed ticks, and the hour after it with only the recovery.
    [Fact]
    public void Tick_AnHourHoldingOnlyFailedTicks_OrOnlyARecovery_IsStillSummedUp() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(0, device, logger, 1000, _clock);

        LongRun.Run(loop, _clock, 7380, tick => device.PollFault = tick % 60 == 0 || tick >= 180 ? new InvalidOperationException("gone") : null);
        device.PollFault = null;
        LongRun.Run(loop, _clock, 2 * LongRun.Hour); // the recovery comes on the tick that closes the second hour

        string[] summaries = logger.Messages.Where(line => line.StartsWith("C0 is failing on and off", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, summaries.Length);
        Assert.StartsWith("C0 is failing on and off: 1 more failure(s), 0 recovery(ies) and ", summaries[0], StringComparison.Ordinal);
        Assert.Equal("C0 is failing on and off: 0 more failure(s), 0 recovery(ies) and 3600 failed tick(s) in the last hour, the last poll: gone; still failing", summaries[1]);
        Assert.Equal("C0 is failing on and off: 0 more failure(s), 1 recovery(ies) and 0 failed tick(s) in the last hour, the last poll: gone", summaries[2]);
    }

    // Once an hour with nothing has ended the summing up, the next outage summed up starts an hour of
    // its own: it is summed up an hour after it began, not on the next tick.
    [Fact]
    public void Tick_AnOutageSummedUpAfterTheSummingUpEnded_IsSummedUpAnHourAfterItBegan() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(0, device, logger, 1000, _clock);
        Action<int> blips = tick => device.PollFault = tick % 60 == 0 && tick < 4 * 60 ? new InvalidOperationException("gone") : null;

        LongRun.Run(loop, _clock, 3 * LongRun.Hour, blips);
        int logged = logger.Messages.Count;
        LongRun.Run(loop, _clock, 30 * 60, blips);

        Assert.Equal(logged + 6, logger.Messages.Count); // three outages in full, the fourth not yet summed up
        LongRun.Run(loop, _clock, LongRun.Hour);
        Assert.Equal(
            "C0 is failing on and off: 1 more failure(s), 1 recovery(ies) and 1 failed tick(s) in the last hour, the last poll: gone",
            logger.Messages[^1]);
    }

    // A blip, then a failure for good a few minutes later: the second run is logged at once, as the
    // first was, not left to an hourly summary.
    [Fact]
    public void Tick_AFailureForGood_SoonAfterABlip_IsLoggedAtOnce() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(0, device, logger, 1000, _clock);

        LongRun.Run(loop, _clock, 10 * 60, tick => device.PollFault = tick == 0 || tick >= 5 * 60 ? new InvalidOperationException("gone") : null);

        Assert.Equal(new[] { "poll err C0: gone", "poll C0 recovered after 1 failed tick(s)", "poll err C0: gone" }, logger.Messages);
    }

    // Four blips in four minutes, the last summed up, then the loop stops while a fifth run is still
    // failing: what is still to be summed up is written as it stops, not lost.
    [Fact]
    public void Stopping_WhileFailingOnAndOff_WritesWhatIsStillToBeSummedUp() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        var loop = new ControllerLoop(0, device, logger, 1000, _clock);

        LongRun.Run(loop, _clock, 5 * 60, tick => device.PollFault = tick % 60 == 0 || tick > 4 * 60 ? new InvalidOperationException("gone " + (tick / 60)) : null);
        int beforeStop = logger.Messages.Count;
        loop.Dispose();

        Assert.Equal(6, beforeStop);
        Assert.Equal(
            "C0 is failing on and off: 2 more failure(s), 1 recovery(ies) and 61 failed tick(s) before the loop stopped, the last poll: gone 4; still failing",
            logger.Messages[6]);
        Assert.Equal(7, logger.Messages.Count);
    }

    // A loop that stops with nothing to sum up writes nothing more: not after runs logged in full, and
    // not just after an hour's summary.
    [Fact]
    public void Stopping_WithNothingToSumUp_WritesNothing() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        var loop = new ControllerLoop(0, device, logger, 1000, _clock);
        LongRun.Run(loop, _clock, 60, tick => device.PollFault = tick == 0 ? new InvalidOperationException("gone") : null);
        loop.Dispose();
        Assert.Equal(2, logger.Messages.Count);

        var summedUp = new FakeLogger();
        var second = new ControllerLoop(1, device, summedUp, 1000, _clock);
        LongRun.Run(second, _clock, LongRun.Hour + (4 * 60), tick => device.PollFault = tick % 60 == 0 && tick < 4 * 60 ? new InvalidOperationException("gone") : null);
        second.Dispose();

        Assert.Equal(
            new[] {
                "poll err C1: gone",
                "poll C1 recovered after 1 failed tick(s)",
                "poll err C1: gone",
                "poll C1 recovered after 1 failed tick(s)",
                "poll err C1: gone",
                "poll C1 recovered after 1 failed tick(s)",
                "C1 is failing on and off: 1 more failure(s), 1 recovery(ies) and 1 failed tick(s) in the last hour, the last poll: gone",
            },
            summedUp.Messages);
    }

    // Four blips, the last summed up, then two hours with no ticks (a sleep), then a failure on the
    // first tick after it: the old hour is summed up first, and the failure is logged as a new one.
    [Fact]
    public void Tick_AFailureOnTheFirstTickAfterALongGap_IsLoggedAsANewOne() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(0, device, logger, 1000, _clock);
        LongRun.Run(loop, _clock, 4 * 60, tick => device.PollFault = tick % 60 == 0 ? new InvalidOperationException("blip") : null);

        _clock.Advance(TimeSpan.FromHours(2));
        device.PollFault = new InvalidOperationException("gone");
        loop.Tick();

        Assert.Equal(8, logger.Messages.Count);
        Assert.Equal(
            "C0 is failing on and off: 1 more failure(s), 1 recovery(ies) and 1 failed tick(s) in the last hour, the last poll: blip",
            logger.Messages[6]);
        Assert.Equal("poll err C0: gone", logger.Messages[7]);
    }

    // A clock that steps back sums up what is pending at once, and the next failure is logged in full.
    [Fact]
    public void Tick_AClockSteppingBack_SumsUpAndLogsTheNextFailureInFull() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(0, device, logger, 1000, _clock);
        LongRun.Run(loop, _clock, 4 * 60, tick => device.PollFault = tick % 60 == 0 ? new InvalidOperationException("blip") : null);

        _clock.Advance(TimeSpan.FromMinutes(-10));
        device.PollFault = new InvalidOperationException("gone");
        loop.Tick();

        Assert.Equal(8, logger.Messages.Count);
        Assert.StartsWith("C0 is failing on and off: 1 more failure(s)", logger.Messages[6], StringComparison.Ordinal);
        Assert.Equal("poll err C0: gone", logger.Messages[7]);
    }

    // The case that let readings freeze: the apply failing on every tick, the poll on one tick a
    // minute. Only polls failing in a row count towards forgetting the readings, so the single
    // failures never do, and a real run of failed polls still does, once.
    [Fact]
    public void Tick_ForgetsTheReadingsOnlyForPollsFailedInARow_WhateverTheApplyDoes() {
        var device = new FakeFanDevice("c0");
        var logger = new FakeLogger();
        using var loop = new ControllerLoop(0, device, logger, 1000, _clock);
        device.ApplyFault = new InvalidOperationException("setup refused");

        LongRun.Run(loop, _clock, 40 * 60, tick => device.PollFault = tick % 60 == 0 ? new InvalidOperationException("blip") : null);
        Assert.Equal(0, device.ForgetCount);

        device.PollFault = new InvalidOperationException("gone");
        LongRun.Run(loop, _clock, 300);
        Assert.Equal(1, device.ForgetCount);

        // The apply's run and the poll's first, which start on the same tick, count as one; the poll's
        // next two runs are logged in full while the apply goes on failing, and its later ones, and
        // the run of failed polls, are the controller failing on and off.
        Assert.Equal(
            new[] {
                "apply err C0: setup refused",
                "poll err C0: blip",
                "poll C0 recovered after 1 failed tick(s)",
                "poll err C0: blip",
                "poll C0 recovered after 1 failed tick(s)",
                "poll err C0: blip",
                "poll C0 recovered after 1 failed tick(s)",
            },
            logger.Messages);
    }

    [Fact]
    public void Tick_ForgetsTheReadingsOnce_WhenPollsHaveFailedLongEnough_AndAgainAfterARecovery() {
        var device = new FakeFanDevice("c0");
        using var loop = new ControllerLoop(0, device, new FakeLogger(), 1000, _clock);
        device.PollFault = new InvalidOperationException("gone");

        for (int i = 1; i < ControllerLoop.ForgetReadingsAfterFailedPolls; i++) {
            loop.Tick();
        }

        Assert.Equal(0, device.ForgetCount); // a shorter run of failures keeps the readings
        loop.Tick();
        Assert.Equal(1, device.ForgetCount);
        loop.Tick();
        Assert.Equal(1, device.ForgetCount); // once per run, not on every failed poll after it

        device.PollFault = null;
        loop.Tick();
        device.PollFault = new InvalidOperationException("gone");
        for (int i = 0; i < ControllerLoop.ForgetReadingsAfterFailedPolls; i++) {
            loop.Tick();
        }

        Assert.Equal(2, device.ForgetCount);
    }

    [Fact]
    public void Tick_AppliesThenPolls() {
        var device = new FakeFanDevice("c0");
        using var loop = new ControllerLoop(0, device, new FakeLogger(), 1000, _clock);

        loop.Tick();

        Assert.Equal(1, device.ApplyCount);
        Assert.Equal(1, device.PollCount);
    }

    [Fact]
    public void StoppingTwice_AndWakingAfterStopping_DoNothing() {
        var device = new FakeFanDevice("c0");
        var loop = new ControllerLoop(0, device, new FakeLogger(), 1000, _clock);
        loop.SignalStop();
        loop.SignalStop();
        loop.Wake();
        loop.WaitForStop(100);
        loop.WaitForStop(100);

        Assert.True(device.IsDisposed);
    }

    [Fact]
    public void AControllerThatThrowsOnDispose_IsLogged_NotLetEscapeTheLoopThread() {
        var device = new FakeFanDevice("c0") { DisposeFault = new InvalidOperationException("handle gone") };
        var logger = new FakeLogger();
        var loop = new ControllerLoop(2, device, logger, 1000, _clock);
        loop.Start();
        Assert.True(SpinWait.SpinUntil(() => device.PollCount >= 1, TestWait.Eventually));

        loop.Dispose();

        // Dispose waits a bounded time for the loop; on a loaded machine its thread can still be on
        // its way out after that, so its end is waited for rather than assumed.
        Assert.True(SpinWait.SpinUntil(() => loop.HasStopped, TestWait.Eventually));
        Assert.Contains("release err C2: handle gone", logger.Messages);
    }

    // The loop's thread is one the plugin starts, where an exception that escapes ends FanControl's
    // whole process. Tick isolates the device's apply and poll; anything else a tick throws (here the
    // controller forgetting its readings, called after thirty failed polls) is caught by the loop,
    // logged once per different message with its type and stack trace, since only those can place
    // a bug in a user's log, and the loop carries on ticking.
    [Fact]
    public void AnExceptionATickLetsOut_IsLoggedOnceWithItsStackTrace_AndTheLoopCarriesOn() {
        var device = new ForgetThrowsDevice();
        var logger = new FakeLogger();
        var loop = new ControllerLoop(5, device, logger, 1, _clock);
        loop.Start();

        // Two streaks of thirty failed polls, each ending in a throwing forget, and ticks after them.
        Assert.True(SpinWait.SpinUntil(() => device.Forgets >= 2 && device.Polls >= 2 * ForgetThrowsDevice.PollsPerStreak + 5, TestWait.Eventually));
        loop.Dispose();

        Assert.True(SpinWait.SpinUntil(() => loop.HasStopped, TestWait.Eventually));
        string line = Assert.Single(logger.Messages, m => m.StartsWith("loop err C5: ", StringComparison.Ordinal));
        Assert.StartsWith("loop err C5: System.InvalidOperationException: forget failed" + Environment.NewLine + "   at ", line, StringComparison.Ordinal);
        Assert.Contains(nameof(ForgetThrowsDevice.ForgetReadings), line, StringComparison.Ordinal);
    }

    // A controller whose polls fail in streaks of thirty, each followed by one that goes through, and
    // whose forgetting of its readings throws.
    private sealed class ForgetThrowsDevice : FanControl.LianLi.Devices.IFanDevice {
        public const int PollsPerStreak = ControllerLoop.ForgetReadingsAfterFailedPolls + 1;

        private int _polls;
        private int _forgets;

        public int Polls => Volatile.Read(ref _polls);

        public int Forgets => Volatile.Read(ref _forgets);

        public int ChannelCount => 0;

        public bool IsChannelPopulated(int channel) => true;

        public FanControl.LianLi.Devices.ChannelDescriptor Describe(int channel) => throw new NotSupportedException();

        public void SetTarget(int channel, int duty) {
        }

        public void ReleaseChannel(int channel) {
        }

        public float? GetRpm(int channel) => null;

        public void ApplyPending() {
        }

        public void PollRpm() {
            if (Interlocked.Increment(ref _polls) % PollsPerStreak != 0) {
                throw new InvalidOperationException("device gone");
            }
        }

        public void ForgetReadings() {
            _ = Interlocked.Increment(ref _forgets);
            throw new InvalidOperationException("forget failed");
        }

        public void ReplayOnReconnect(Func<bool> replay) {
        }

        public void Dispose() {
        }
    }

    [Fact]
    public void WakingAndStopping_WhileTheLoopReleasesItself_NeverTouchesADisposedEvent() {
        // The loop's thread disposes its event as its last act; a wake or a stop from another thread
        // that lands in that moment must be ignored instead of setting a disposed handle.
        for (int round = 0; round < 200; round++) {
            var device = new FakeFanDevice("c0");
            var loop = new ControllerLoop(0, device, new FakeLogger(), 1, _clock);
            loop.Start();
            using var go = new ManualResetEventSlim(false);
            var waker = new Thread(() => {
                go.Wait();
                for (int i = 0; i < 1000 && !loop.HasStopped; i++) {
                    loop.Wake();
                }

                loop.Wake();
            });
            waker.Start();
            go.Set();
            loop.SignalStop();
            loop.SignalStop();
            Assert.True(loop.Join(5000));
            waker.Join();
            loop.Wake();
            Assert.True(device.IsDisposed);
        }
    }

    [Fact]
    public void Constructor_RejectsBadArguments() {
        Assert.Throws<ArgumentNullException>(() => new ControllerLoop(0, null!, new FakeLogger(), 1000, _clock));
        Assert.Throws<ArgumentNullException>(() => new ControllerLoop(0, new FakeFanDevice("c0"), null!, 1000, _clock));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ControllerLoop(0, new FakeFanDevice("c0"), new FakeLogger(), 0, _clock));
        Assert.Throws<ArgumentNullException>(() => new ControllerLoop(0, new FakeFanDevice("c0"), new FakeLogger(), 1000, null!));
    }

    // A controller whose device call does not return while the loop is being stopped.
    private sealed class StuckDevice : FanControl.LianLi.Devices.IFanDevice {
        private readonly ManualResetEventSlim _release;

        public StuckDevice(ManualResetEventSlim release) => _release = release;

        public ManualResetEventSlim Entered { get; } = new ManualResetEventSlim(false);

        public int ChannelCount => 0;

        public bool IsChannelPopulated(int channel) => true;

        public FanControl.LianLi.Devices.ChannelDescriptor Describe(int channel) => throw new NotSupportedException();

        public void SetTarget(int channel, int duty) {
        }

        public void ReleaseChannel(int channel) {
        }

        public float? GetRpm(int channel) => 0f;

        public void ApplyPending() {
            Entered.Set();
            _release.Wait();
        }

        public void PollRpm() {
        }

        public void ForgetReadings() {
        }

        public void ReplayOnReconnect(Func<bool> replay) {
        }

        public void Dispose() {
        }
    }

    [Fact]
    public void WaitForStop_ThatRunsOut_SaysTheLoopIsStillInADeviceCall() {
        using var release = new ManualResetEventSlim(false);
        var device = new StuckDevice(release);
        var logger = new FakeLogger();
        var loop = new ControllerLoop(3, device, logger, 1000, _clock);
        loop.Start();
        Assert.True(device.Entered.Wait(TestWait.EventuallyMilliseconds, TestContext.Current.CancellationToken));

        loop.SignalStop();
        loop.WaitForStop(20);

        Assert.Contains("C3 still inside a device call at shutdown; it is released when the call returns", logger.Messages);
        Assert.False(loop.HasStopped);
        release.Set();
    }
}
