using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Transport;

/// <summary>
/// The fault state the transports share: the generation moves at every fault, a faulted handle is
/// reopened on the doubling schedule, which every reopen starts afresh, and a reopen is logged only
/// when fewer than three were in the hour before it. The timing is pinned to the transports' own before the schedule
/// was shared: the same backoff, reset at every reopen.
/// </summary>
public sealed class ReopenScheduleTests {
    private const string Path = @"\\?\usb#vid_0cf2&pid_7750&mi_00#fake";

    private readonly FakeDeviceCallClock _clock = new FakeDeviceCallClock();
    private readonly FakeLogger _log = new FakeLogger();

    private ReopenSchedule NewSchedule() => new ReopenSchedule(Path, _clock, _log);

    // The generation is moved on by the worker thread and read by others too: a stand-in's rebuild
    // thread raising its adoption asks a FLEX receiver which sensors it drives, which reads it. Like
    // the fault flag, it is volatile, so such a reader sees the worker's latest write. A field's
    // volatility cannot be raced into a failing test, so its declaration is what is checked.
    [Fact]
    public void Declaration_TheGenerationAndTheFaultFlagAreDeclaredVolatile() {
        foreach (string name in new[] { "_generation", "_faulted" }) {
            FieldInfo? field = typeof(ReopenSchedule).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(field);
            Assert.Contains(typeof(IsVolatile), field.GetRequiredCustomModifiers());
        }
    }

    [Fact]
    public void Constructor_RejectsMissingParts() {
        Assert.Throws<ArgumentNullException>(() => new ReopenSchedule(null!, _clock, _log));
        Assert.Throws<ArgumentNullException>(() => new ReopenSchedule(Path, null!, _log));
        Assert.Throws<ArgumentNullException>(() => new ReopenSchedule(Path, _clock, null!));
    }

    [Fact]
    public void AFault_LatchesAndMovesTheGeneration_AndTheFirstReopenIsImmediate_AndLogged() {
        ReopenSchedule schedule = NewSchedule();
        Assert.False(schedule.IsFaulted);
        Assert.Equal(0, schedule.Generation);

        schedule.Fault();
        Assert.True(schedule.IsFaulted);
        Assert.Equal(1, schedule.Generation);

        Assert.True(schedule.ShouldReopen());
        schedule.Reopened();

        Assert.False(schedule.IsFaulted);
        Assert.Equal(1, schedule.Generation);
        Assert.Equal("  reopened " + Path + " after 1 faulted transfer(s)", Assert.Single(_log.Messages));
    }

    // The process keeps each device's reopen log (DeviceCallGate.ReopenLogOf), so the transport a
    // refresh opens again on the device carries on the count: a fourth reopen in the hour, on a new
    // schedule, is not logged.
    [Fact]
    public void SchedulesSharingADevicesReopenLog_CountItsReopensTogether() {
        var gate = new DeviceCallGate(new FakeDeviceCallRunner(), _clock, _log);
        for (int refresh = 0; refresh < 4; refresh++) {
            var schedule = new ReopenSchedule(Path, _clock, _log, gate.ReopenLogOf(Path));
            _clock.NowMilliseconds += 1000;
            schedule.Fault();
            Assert.True(schedule.ShouldReopen());
            schedule.Reopened();
        }

        Assert.Equal(ReopenSchedule.LoggedPerHour, _log.Messages.Count);
        Assert.Same(gate.ReopenLogOf(Path), gate.ReopenLogOf(Path.ToUpperInvariant()));
    }

    [Fact]
    public void AFaultSoonAfterAReopen_IsRetriedAtOnce_AndTheFirstThreeReopensInAnHourAreLogged_ButNotTheFourth() {
        ReopenSchedule schedule = NewSchedule();
        for (int reopen = 0; reopen < 4; reopen++) {
            _clock.NowMilliseconds += 1000;
            schedule.Fault();
            Assert.True(schedule.ShouldReopen());
            schedule.Reopened();
        }

        Assert.Equal(ReopenSchedule.LoggedPerHour, _log.Messages.Count);
        Assert.Equal(4, schedule.Generation);
    }

    // A reopen a whole hour after the oldest of the last three is outside that hour, so it is logged.
    [Fact]
    public void AReopenExactlyAnHourAfterTheOldestOfTheLastThree_IsLogged() {
        ReopenSchedule schedule = NewSchedule();
        for (int reopen = 0; reopen < 3; reopen++) {
            _clock.NowMilliseconds = 1000 * (reopen + 1);
            schedule.Fault();
            _ = schedule.ShouldReopen();
            schedule.Reopened();
        }

        _clock.NowMilliseconds = 1000 + ReopenSchedule.RepeatWindowMilliseconds;
        schedule.Fault();
        _ = schedule.ShouldReopen();
        schedule.Reopened();

        Assert.Equal(4, _log.Messages.Count);
    }

    [Fact]
    public void AReopenOnceFewerThanThreeAreInTheHourBefore_IsLoggedAgain_SayingHowManyWentUnlogged() {
        ReopenSchedule schedule = NewSchedule();
        for (int reopen = 0; reopen < 3; reopen++) {
            _clock.NowMilliseconds += 10_000;
            schedule.Fault();
            _ = schedule.ShouldReopen();
            schedule.Reopened();
        }

        for (int reopen = 0; reopen < 3; reopen++) {
            _clock.NowMilliseconds += (ReopenSchedule.RepeatWindowMilliseconds / 3) - 1;
            schedule.Fault();
            _ = schedule.ShouldReopen();
            schedule.Reopened();
        }

        Assert.Equal(3, _log.Messages.Count); // each with three others inside the hour before it

        _clock.NowMilliseconds += ReopenSchedule.RepeatWindowMilliseconds;
        schedule.Fault();
        _ = schedule.ShouldReopen();
        _ = schedule.ShouldReopen();
        schedule.Reopened();
        Assert.Equal("  reopened " + Path + " after 2 faulted transfer(s); 3 reopen(s) since the last one logged", _log.Messages[3]);

        _clock.NowMilliseconds += ReopenSchedule.RepeatWindowMilliseconds;
        schedule.Fault();
        _ = schedule.ShouldReopen();
        schedule.Reopened();
        Assert.Equal("  reopened " + Path + " after 1 faulted transfer(s)", _log.Messages[4]);
    }

    // The reopen times, transfer by transfer, against the transports' own logic before the schedule
    // was shared (HidTransport and WinUsbTransport at v1.1.47): a DoublingBackoff asked at every
    // transfer to a faulted handle and reset by every reopen. Each pattern offers a transfer a second
    // for two hours; the device faults, refuses opens, or works, as scripted.
    [Theory]
    [InlineData("transient", 0, 0, 0)]
    [InlineData("fails its first transfer every time", 1, 0, 0)]
    [InlineData("faults every 5 s", 5, 0, 0)]
    [InlineData("faults every 10 s", 10, 0, 0)]
    [InlineData("faults every 20 s", 20, 0, 0)]
    [InlineData("faults every 29 s", 29, 0, 0)]
    [InlineData("faults every 31 s", 31, 0, 0)]
    [InlineData("faults every 60 s", 60, 0, 0)]
    [InlineData("unplugged for ten minutes", 0, 600, 0)]
    [InlineData("a wake whose opens fail for 40 s, then faults every 3 s", 3, 40, 0)]
    [InlineData("a wake whose opens fail for 70 s, then faults every 10 s", 10, 70, 0)]
    [InlineData("opens that fail one time in three, faults every 7 s", 7, 0, 3)]
    public void ReopenTimes_AreTheTransportsOwn_ForEveryFaultPattern(string pattern, int faultEvery, int opensFailFor, int openFailsOneIn) {
        var log = new FakeLogger();
        var scheduled = new ReopenSchedule(Path, _clock, log);
        var reference = new ReferenceTransportBackoff(_clock);

        List<long> scheduledReopens = Drive(faultEvery, opensFailFor, openFailsOneIn, new Gate(
            () => scheduled.IsFaulted, scheduled.Fault, scheduled.ShouldReopen, scheduled.Reopened));
        _clock.NowMilliseconds = 0;
        List<long> referenceReopens = Drive(faultEvery, opensFailFor, openFailsOneIn, new Gate(
            () => reference.Faulted, reference.Fault, reference.ShouldReopen, reference.Reopened));

        Assert.True(referenceReopens.Count > 0, pattern);
        Assert.Equal(referenceReopens, scheduledReopens);
        // Reopens that keep coming: the first three are logged, and every later one has three inside the hour before it.
        Assert.Equal(Math.Min(ReopenSchedule.LoggedPerHour, referenceReopens.Count), log.Messages.Count);
    }

    // Two hours of a transfer a second: the device's first fault comes at 100 s; after that, while
    // opensFailFor seconds have not passed since it, every open fails; one open in openFailsOneIn
    // fails anyway; and a handle faults at its faultEvery'th transfer since it was opened (never at 0,
    // and only the first fault happens at 0). Returns when each reopen happened.
    private List<long> Drive(int faultEvery, int opensFailFor, int openFailsOneIn, Gate gate) {
        var reopens = new List<long>();
        int sinceOpen = 0;
        int opens = 0;
        for (int second = 1; second <= 7200; second++) {
            _clock.NowMilliseconds = second * 1000L;
            if (gate.IsFaulted()) {
                if (!gate.ShouldReopen()) {
                    continue;
                }

                opens++;
                bool refused = second < 100 + opensFailFor || (openFailsOneIn > 0 && opens % openFailsOneIn == 0);
                if (refused) {
                    continue;
                }

                gate.Reopened();
                reopens.Add(_clock.NowMilliseconds);
                sinceOpen = 0;
            }

            sinceOpen++;
            bool faults = second == 100 || (second > 100 && faultEvery > 0 && sinceOpen % faultEvery == 0);
            if (faults) {
                gate.Fault();
            }
        }

        return reopens;
    }

    private sealed class Gate {
        public Gate(Func<bool> isFaulted, Action fault, Func<bool> shouldReopen, Action reopened) {
            IsFaulted = isFaulted;
            Fault = fault;
            ShouldReopen = shouldReopen;
            Reopened = reopened;
        }

        public Func<bool> IsFaulted { get; }

        public Action Fault { get; }

        public Func<bool> ShouldReopen { get; }

        public Action Reopened { get; }
    }

    // HidTransport's and WinUsbTransport's fault latch and reopen gate as they were at v1.1.47, before
    // ReopenSchedule: a latched flag, the backoff asked at every transfer to a faulted handle, and the
    // backoff reset by every reopen that succeeded.
    private sealed class ReferenceTransportBackoff {
        private readonly DoublingBackoff _backoff;

        public ReferenceTransportBackoff(IDeviceCallClock clock)
            => _backoff = new DoublingBackoff(DoublingBackoff.DeviceFirstGapMilliseconds, DoublingBackoff.DeviceMaximumGapMilliseconds, clock);

        public bool Faulted { get; private set; }

        public void Fault() => Faulted = true;

        public bool ShouldReopen() => _backoff.ShouldAttempt();

        public void Reopened() {
            Faulted = false;
            _backoff.Reset();
        }
    }
}
