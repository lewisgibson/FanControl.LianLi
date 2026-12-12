using System;
using System.Collections.Generic;
using System.Linq;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Worker;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

public class TlFanControllerTests {
    // A handshake reply: one 3-byte record per detected fan - header (detected bit | port | fan),
    // then the big-endian RPM.
    private static byte[] HandshakeReply(params (int port, int fan, int rpm)[] fans) {
        var payload = new List<byte>();
        foreach ((int port, int fan, int rpm) in fans) {
            payload.Add((byte)(0x80 | ((port & 0x0F) << 4) | (fan & 0x0F)));
            payload.Add((byte)((rpm >> 8) & 0xFF));
            payload.Add((byte)(rpm & 0xFF));
        }

        return CommandPacket.Build(0xA1, payload.ToArray());
    }

    private static (TlFanController controller, FakeDeviceTransport transport, FakeClock clock) NewController(
        params (int port, int fan, int rpm)[] fans) {
        var transport = new FakeDeviceTransport();
        transport.ReadReplies.Enqueue(HandshakeReply(fans)); // consumed by the construction handshake
        var clock = new FakeClock();
        var controller = new TlFanController(0, transport, clock, new FakeLogger());
        return (controller, transport, clock);
    }

    [Fact]
    public void Constructor_DiscoversFansAndTakesSoftwareControl() {
        var (controller, transport, _) = NewController((0, 0, 1000), (0, 1, 1100));

        Assert.Equal(2, controller.ChannelCount);
        Assert.Equal(0xA1, transport.Writes[0][1]); // handshake request first
        // Then a motherboard-sync-off command per fan (command 0xB1, sync bit clear).
        Assert.Equal(0xB1, transport.Writes[1][1]);
        Assert.Equal(0x00, transport.Writes[1][6] & 0x80); // sync bit off
        Assert.Equal(3, transport.Writes.Count); // handshake + two fans
    }

    // The discovery handshake measured every fan it found, so a hub whose later handshakes go
    // unanswered still reports those readings, and no fan reads 0 while it spins.
    [Fact]
    public void Constructor_TakesEachFansDiscoveryReading_AndKeepsItWhenLaterHandshakesMiss() {
        var (controller, transport, _) = NewController((0, 0, 1000), (0, 1, 1100));
        Assert.Equal(1000f, controller.GetRpm(0));
        Assert.Equal(1100f, controller.GetRpm(1));
        for (int i = 0; i < 70; i++) {
            transport.ReadReplies.Enqueue(CommandPacket.Build(TlSpeedCommand, 0xB3, 0x05, 0xDC));
        }

        controller.PollRpm();

        Assert.Equal(1000f, controller.GetRpm(0));
        Assert.Equal(1100f, controller.GetRpm(1));
    }

    [Fact]
    public void Constructor_AGarbageDiscoveryReading_LeavesTheFanWithNoReading() {
        var transport = new FakeDeviceTransport();
        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 50000), (0, 1, 1100)));
        var logger = new FakeLogger();

        var controller = new TlFanController(0, transport, new FakeClock(), logger);

        Assert.Equal(2, controller.ChannelCount);
        Assert.Null(controller.GetRpm(0));
        Assert.Equal(1100f, controller.GetRpm(1));
        Assert.Contains("T0:0/0 implausible rpm 50000 ignored, keeping no reading", logger.Messages);
    }

    [Fact]
    public void Constructor_OrdersChannelsByPortThenFan() {
        var (controller, _, _) = NewController((1, 0, 900), (0, 1, 1100), (0, 0, 1000));

        Assert.Equal("LianLi/0/p0f0/ctl", controller.Describe(0).ControlId);
        Assert.Equal("LianLi/0/p0f1/ctl", controller.Describe(1).ControlId);
        Assert.Equal("LianLi/0/p1f0/ctl", controller.Describe(2).ControlId);
    }

    [Fact]
    public void ApplyPending_AfterTransportReopened_RetakesSoftwareControlThenResendsEveryFan() {
        var (controller, transport, _) = NewController((0, 0, 1000), (0, 1, 1100));
        var replayedAt = new List<int>();
        controller.ReplayOnReconnect(() => {
            replayedAt.Add(transport.Writes.Count);
            return true;
        });
        controller.SetTarget(0, 50);
        controller.SetTarget(1, 60);
        controller.ApplyPending();
        transport.Clear();

        // The transport lost and reopened the hub (a wake): motherboard sync is switched off per fan
        // again, then the saved look replays, then both unchanged duties are re-sent - the hub may
        // have reset.
        transport.Generation = 1;
        controller.ApplyPending();

        Assert.Equal(0xB1, transport.Writes[0][1]);
        Assert.Equal(0x00, transport.Writes[0][6] & 0x80);
        Assert.Equal(0xB1, transport.Writes[1][1]);
        Assert.Equal(new[] { 2 }, replayedAt);
        Assert.Equal(4, transport.Writes.Count); // two sync-off, two set-speed
    }

    // While the handle is still faulted the hub is off the bus: neither software control nor the
    // look is replayed, and the duty writes go out as usual, one of them being what reopens the
    // hub on the backoff. Both follow once it is back.
    [Fact]
    public void ApplyPending_WhileTheTransportIsStillFaulted_ReplaysNothing_UntilTheHubIsBack() {
        var (controller, transport, _) = NewController((0, 0, 1000));
        int replays = 0;
        controller.ReplayOnReconnect(() => {
            replays++;
            return true;
        });
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        transport.Clear();

        transport.Generation = 1;
        transport.IsFaulted = true;
        controller.ApplyPending();

        Assert.Equal(0, replays);
        Assert.Empty(transport.Writes);

        transport.IsFaulted = false;
        controller.ApplyPending();

        Assert.Equal(1, replays);
        Assert.Equal(0xB1, transport.Writes[0][1]); // software control first
        Assert.Equal(2, transport.Writes.Count);    // then the duty
    }

    // A look the hub refused stays owed on its own: software control and the duty are replayed
    // regardless, and the look is tried again on the keepalive interval.
    [Fact]
    public void ApplyPending_ALookTheHubRefused_StaysOwed_AndIsTriedAgainOnTheKeepaliveInterval() {
        var (controller, transport, clock) = NewController((0, 0, 1000));
        int replays = 0;
        controller.ReplayOnReconnect(() => ++replays >= 2);
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        transport.Clear();

        transport.Generation = 1;
        controller.ApplyPending();
        Assert.Equal(1, replays);
        Assert.Equal(2, transport.Writes.Count);

        controller.ApplyPending();
        Assert.Equal(1, replays);
        clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        Assert.Equal(2, replays);
    }

    [Fact]
    public void ApplyPending_WritesSetSpeedForTheFan() {
        var (controller, transport, _) = NewController((0, 0, 1000));
        transport.Clear();

        controller.SetTarget(0, 50);
        controller.ApplyPending();

        Assert.Single(transport.Writes);
        Assert.Equal(0xAA, transport.Writes[0][1]);  // SetFanSpeed
        Assert.Equal(0x00, transport.Writes[0][6]);  // address: port 0, fan 0
        Assert.Equal(50, transport.Writes[0][7]);    // duty 50 within the 12-100 window
    }

    [Fact]
    public void ApplyPending_ClampsAndIdlesTheDuty() {
        var (controller, transport, _) = NewController((0, 0, 1000));
        transport.Clear();

        controller.SetTarget(0, 0); // 0% idles the fan at the wire value 1
        controller.ApplyPending();

        Assert.Equal(1, transport.Writes[0][7]);
    }

    [Fact]
    public void ApplyPending_UnchangedAndFresh_WritesNothing() {
        var (controller, transport, _) = NewController((0, 0, 1000));
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        transport.Clear();

        controller.ApplyPending();

        Assert.Empty(transport.Writes);
    }

    [Fact]
    public void ApplyPending_StaleAfterFifteenSeconds_Reasserts() {
        var (controller, transport, clock) = NewController((0, 0, 1000));
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        transport.Clear();

        clock.Advance(TimeSpan.FromSeconds(15));
        controller.ApplyPending();

        Assert.Single(transport.Writes);
        Assert.Equal(0xAA, transport.Writes[0][1]);
    }

    [Fact]
    public void ApplyPending_LogsTheFirstSpeed_ButNotALaterChangeOrTheKeepaliveResend() {
        var transport = new FakeDeviceTransport();
        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 1000)));
        var clock = new FakeClock();
        var logger = new FakeLogger();
        var controller = new TlFanController(0, transport, clock, logger);
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        Assert.Contains("Set T0:0/0 = 50%", logger.Messages);
        int before = logger.Messages.Count;

        clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        controller.SetTarget(0, 60);
        controller.ApplyPending();

        Assert.Equal(before, logger.Messages.Count);
    }

    [Fact]
    public void PollRpm_MatchesReplyRecordsBackToChannels() {
        var (controller, transport, _) = NewController((0, 0, 1000), (0, 1, 1100));
        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 1500), (0, 1, 1600)));

        controller.PollRpm();

        Assert.Equal(1500f, controller.GetRpm(0));
        Assert.Equal(1600f, controller.GetRpm(1));
    }

    // The transport empties the queue before the handshake is written, but answers can still arrive
    // after that and ahead of the handshake's (to a write made a moment earlier, or to another
    // program's command): the poll reads past them to the reply that echoes the handshake.
    [Fact]
    public void ForgetReadings_ReadsNothing_UntilTheNextPoll() {
        var (controller, transport, _) = NewController((0, 0, 1000), (0, 1, 1100));

        controller.ForgetReadings();
        Assert.Null(controller.GetRpm(0));
        Assert.Null(controller.GetRpm(1));

        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 1500), (0, 1, 1600)));
        controller.PollRpm();
        Assert.Equal(1500f, controller.GetRpm(0));
        Assert.Equal(1600f, controller.GetRpm(1));
    }

    [Fact]
    public void PollRpm_ReadsPastTheAnswersQueuedAheadOfTheHandshakeReply() {
        var (controller, transport, _) = NewController((0, 0, 1000));
        transport.ReadReplies.Enqueue(CommandPacket.Build(TlSpeedCommand, 0x80, 0xC3, 0x50));
        transport.ReadReplies.Enqueue(CommandPacket.Build(0xB1, 0x80));
        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 1500)));
        int reads = transport.InterruptReadCount;

        controller.PollRpm();

        Assert.Equal(1500f, controller.GetRpm(0));
        Assert.Equal(1, controller.ChannelCount);
        Assert.Equal(reads + 3, transport.InterruptReadCount);
    }

    // With no handshake reply among the reports a poll reads, it asks once more, as L-Connect does,
    // then takes no reading and adds no fan, and a bounded number of reports is read.
    [Fact]
    public void PollRpm_WithNoHandshakeReply_ReadsABoundedNumber_AndAddsNothing() {
        var (controller, transport, _) = NewController((0, 0, 1000));
        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 1500)));
        controller.PollRpm();
        for (int i = 0; i < 70; i++) {
            transport.ReadReplies.Enqueue(CommandPacket.Build(TlSpeedCommand, 0xB3, 0x05, 0xDC));
        }

        int reads = transport.InterruptReadCount;
        transport.Writes.Clear();

        controller.PollRpm();

        Assert.Equal(reads + 64, transport.InterruptReadCount);
        Assert.Equal(2, transport.Writes.Count(w => w[1] == 0xA1));
        Assert.Equal(1, controller.ChannelCount);
        Assert.Equal(1500f, controller.GetRpm(0));
    }

    [Fact]
    public void PollRpm_AHandshakeReplyOnTheSecondAsk_IsUsed() {
        var transport = new FakeDeviceTransport();
        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 1000)));
        var logger = new FakeLogger();
        var controller = new TlFanController(0, transport, new FakeClock(), logger);
        for (int i = 0; i < 32; i++) {
            transport.ReadReplies.Enqueue(CommandPacket.Build(0xB1, 0x00));
        }

        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 1500)));
        transport.Writes.Clear();

        controller.PollRpm();

        Assert.Equal(1500f, controller.GetRpm(0));
        Assert.Equal(2, transport.Writes.Count(w => w[1] == 0xA1));
        Assert.Empty(logger.Messages);
    }

    // A hub that stops answering is said once, with the command the last report echoed, and once more
    // when it answers again.
    [Fact]
    public void PollRpm_WithNoHandshakeReply_IsLoggedOnce_AndOnceWhenOneComesAgain() {
        var transport = new FakeDeviceTransport();
        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 1000)));
        var logger = new FakeLogger();
        var controller = new TlFanController(0, transport, new FakeClock(), logger);
        transport.ReplyFor = _ => CommandPacket.Build(TlSpeedCommand, 0x00, 0x32);

        controller.PollRpm();
        controller.PollRpm();
        Poll(controller, transport, 2, (0, 0, 1500));

        Assert.Equal(
            new[] {
                "T0: the hub did not answer the handshake (2 ask(s), 64 report(s) read, the last echoing command 0xAA); fans and RPM left as they were (logged once until it does)",
                "T0: the hub answers the handshake again",
            },
            logger.Messages);
        Assert.Equal(1500f, controller.GetRpm(0));
    }

    // A poll the hub did not answer says nothing about which fans exist, so it does not restart a
    // late fan's count (L-Connect's updateFanGroupStatus ignores an invalid handshake the same way).
    [Fact]
    public void PollRpm_AnUnansweredPoll_DoesNotRestartALateFansCount() {
        var (controller, transport, _) = NewController((0, 0, 1000));

        Poll(controller, transport, 2, (0, 0, 1500), (1, 3, 1200));
        controller.PollRpm(); // nothing queued: every report read is zeros, none a handshake reply
        Assert.Equal(1, controller.ChannelCount);
        Poll(controller, transport, 1, (0, 0, 1500), (1, 3, 1200));

        Assert.Equal(2, controller.ChannelCount);
        Assert.Equal("LianLi/0/p1f3/ctl", controller.Describe(1).ControlId);
    }

    // A hub that does not answer at construction starts with no fans and says so; the late-fan path
    // adds them once it answers.
    [Fact]
    public void Constructor_WithNoHandshakeReply_StartsWithNoFans_AndSaysSo() {
        var transport = new FakeDeviceTransport();
        var logger = new FakeLogger();

        var controller = new TlFanController(0, transport, new FakeClock(), logger);

        Assert.Equal(0, controller.ChannelCount);
        Assert.Equal(2, transport.Writes.Count);
        Assert.Equal(64, transport.InterruptReadCount);
        Assert.Equal(
            "T0: the hub did not answer the handshake (2 ask(s), 64 report(s) read, the last echoing command 0x00); fans and RPM left as they were (logged once until it does)",
            Assert.Single(logger.Messages));
    }

    // A hub that never answered at construction is not answering "again" when it first does.
    [Fact]
    public void PollRpm_TheFirstAnswerAfterAnUnansweredConstruction_IsLoggedAsTheFirst() {
        var transport = new FakeDeviceTransport();
        var logger = new FakeLogger();
        var controller = new TlFanController(0, transport, new FakeClock(), logger);

        Poll(controller, transport, 1, (0, 0, 1500));

        Assert.Equal(2, logger.Messages.Count);
        Assert.Equal("T0: the hub answers the handshake for the first time", logger.Messages[1]);
    }

    // A stream of other reports cannot hold the tick: the poll stops reading once L-Connect's worst
    // case of 450 ms has passed, even short of the report count, and does not ask a second time.
    [Fact]
    public void PollRpm_StopsReadingOnceTheTimeLimitHasPassed() {
        var transport = new FakeDeviceTransport();
        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 1000)));
        var clock = new FakeClock();
        var logger = new FakeLogger();
        var controller = new TlFanController(0, transport, clock, logger);
        transport.Clear();
        transport.ReplyFor = _ => {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            return CommandPacket.Build(TlSpeedCommand, 0x00, 0x32);
        };

        controller.PollRpm();

        Assert.Equal(5, transport.InterruptReadCount); // reads at 0-400 ms; the one due at 500 ms is not made
        Assert.Single(transport.Writes, w => w[1] == 0xA1);
        Assert.Equal(1, controller.ChannelCount);
        Assert.Equal(
            "T0: the hub did not answer the handshake (1 ask(s), 5 report(s) read, the last echoing command 0xAA); fans and RPM left as they were (logged once until it does)",
            Assert.Single(logger.Messages));
    }

    private static void Poll(TlFanController controller, FakeDeviceTransport transport, int polls, params (int port, int fan, int rpm)[] fans) {
        for (int poll = 0; poll < polls; poll++) {
            transport.ReadReplies.Enqueue(HandshakeReply(fans));
            controller.PollRpm();
        }
    }

    // A fan that first answers a later poll - slow to come back after a wake - becomes a channel after
    // the others once three polls in a row report it (TLFanController.updateFanGroupStatus), taken
    // under software control, with its own address as its sensor identity.
    [Fact]
    public void PollRpm_AFanFirstHeardLater_IsAdded_OnTheThirdPollInARow_UnderSoftwareControl() {
        var (controller, transport, _) = NewController((0, 0, 1000));
        transport.Writes.Clear();

        Poll(controller, transport, 2, (0, 0, 1500), (3, 3, 1200));
        Assert.Equal(1, controller.ChannelCount);
        Assert.DoesNotContain(transport.Writes, w => w[1] == 0xB1);

        Poll(controller, transport, 1, (0, 0, 1500), (3, 3, 1200));

        Assert.Equal(1500f, controller.GetRpm(0));
        Assert.Equal(2, controller.ChannelCount);
        Assert.Equal("LianLi/0/p3f3/ctl", controller.Describe(1).ControlId);
        Assert.Equal(1200f, controller.GetRpm(1));
        Assert.Equal(0xB1, transport.Writes[3][1]); // after the third poll's handshake, sync off for the new fan

        controller.SetTarget(1, 60);
        controller.ApplyPending();
        Assert.Contains(transport.Writes, w => w[1] == TlSpeedCommand && w[6] == 0x33);
    }

    // A fan added before a later fan's setup write fails is still reported, since the next poll finds
    // it already a channel.
    [Fact]
    public void PollRpm_AFanAddedBeforeALaterWriteFails_IsStillReported() {
        var (controller, transport, _) = NewController((0, 0, 1000));
        int reports = 0;
        controller.TopologyChanged += (_, _) => reports++;
        Poll(controller, transport, 2, (0, 0, 1500), (0, 1, 1100), (0, 2, 1200));
        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 1500), (0, 1, 1100), (0, 2, 1200)));
        int syncWrites = 0;
        transport.FailWrite = packet => packet[1] == 0xB1 && ++syncWrites == 2;

        Assert.Throws<System.IO.IOException>(() => controller.PollRpm());

        Assert.Equal(2, controller.ChannelCount);
        Assert.Equal(1, reports);
    }

    // One reply that misses a new fan starts its count again: a garbled reply after a wake that names
    // a fan twice is not enough to add it.
    [Fact]
    public void PollRpm_AFanNotReportedThreePollsInARow_IsNotAdded() {
        var (controller, transport, _) = NewController((0, 0, 1000));
        int reports = 0;
        controller.TopologyChanged += (_, _) => reports++;

        Poll(controller, transport, 2, (0, 0, 1500), (1, 3, 1200));
        Poll(controller, transport, 1, (0, 0, 1500));
        Poll(controller, transport, 2, (0, 0, 1500), (1, 3, 1200));

        Assert.Equal(1, controller.ChannelCount);
        Assert.Equal(0, reports);
    }

    // The TL set-speed command byte, as the encoder writes it.
    private static readonly byte TlSpeedCommand = TlFanProtocol.EncodeSetFanSpeed(0, 0, 50)[1];

    [Fact]
    public void PollRpm_IgnoresImplausibleReading_AndKeepsLastGood() {
        var (controller, transport, _) = NewController((0, 0, 1000));
        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 1500)));
        controller.PollRpm();

        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 50000))); // garbage idle-buffer read
        controller.PollRpm();

        Assert.Equal(1500f, controller.GetRpm(0));
    }

    [Fact]
    public void Dispose_DisposesTransport() {
        var (controller, transport, _) = NewController((0, 0, 1000));
        controller.Dispose();
        Assert.True(transport.IsDisposed);
    }

    [Fact]
    public void PollRpm_LogsImplausibleOnsetOnce_ThenRecovery() {
        var transport = new FakeDeviceTransport();
        transport.ReadReplies.Enqueue(HandshakeReply((0, 2, 1000)));
        var logger = new FakeLogger();
        var controller = new TlFanController(0, transport, new FakeClock(), logger);
        transport.ReadReplies.Enqueue(HandshakeReply((0, 2, 50000)));
        transport.ReadReplies.Enqueue(HandshakeReply((0, 2, 50000)));
        transport.ReadReplies.Enqueue(HandshakeReply((0, 2, 1200)));

        for (int i = 0; i < 3; i++) {
            controller.PollRpm();
        }

        Assert.Equal(1200f, controller.GetRpm(0));
        Assert.Single(logger.Messages, m => m.Contains("T0:0/2 implausible rpm 50000"));
        Assert.Single(logger.Messages, m => m.Contains("T0:0/2 rpm recovered (1200)"));
    }

    [Fact]
    public void EveryDiscoveredFanIsPopulated() {
        var (controller, _, _) = NewController((0, 0, 1000), (1, 3, 1000));

        Assert.True(controller.IsChannelPopulated(0));
        Assert.True(controller.IsChannelPopulated(1));
    }

    [Fact]
    public void ReleaseChannel_StopsAssertingTheDuty() {
        var (controller, transport, _) = NewController((0, 0, 1000));
        controller.SetTarget(0, 60);
        controller.ApplyPending();
        transport.Clear();

        controller.ReleaseChannel(0);
        controller.ApplyPending();

        Assert.Empty(transport.Writes);
    }

    [Fact]
    public void Constructor_RejectsMissingDependencies() {
        Assert.Throws<ArgumentNullException>(() => new TlFanController(0, null!, new FakeClock(), new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() => new TlFanController(0, new FakeDeviceTransport(), null!, new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() => new TlFanController(0, new FakeDeviceTransport(), new FakeClock(), null!));
        var (controller, _, _) = NewController((0, 0, 1000));
        Assert.Throws<ArgumentNullException>(() => controller.ReplayOnReconnect(null!));
    }

    [Fact]
    public void ApplyPending_AfterAReopen_WithNoReplayRegistered_StillRetakesControl() {
        var (controller, transport, _) = NewController((0, 0, 1000));
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        transport.Clear();

        transport.Generation = 1;
        controller.ApplyPending();

        Assert.NotEmpty(transport.Writes);
    }

    [Fact]
    public void PollRpm_TwoFansChangingStateInOnePoll_AreBothLogged() {
        var transport = new FakeDeviceTransport();
        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 1000), (0, 1, 1000)));
        var logger = new FakeLogger();
        var controller = new TlFanController(0, transport, new FakeClock(), logger);
        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 50000), (0, 1, 50000)));
        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 1100), (0, 1, 1200)));

        controller.PollRpm();
        controller.PollRpm();

        Assert.Equal(2, logger.Messages.Count(m => m.Contains("implausible rpm")));
        Assert.Equal(2, logger.Messages.Count(m => m.Contains("rpm recovered")));
    }

    // Every detected fan is in every reply (a frame holds nineteen records, a hub at most sixteen
    // fans), so a fan answered every second stays current past the lifetime, and one that drops out
    // of the replies - unplugged from the chain - reads nothing after thirty polls instead of
    // showing its last speed as if it were still spinning.
    [Fact]
    public void AFanMissingFromTheRepliesForThirtySeconds_ReadsNothing_WhileTheOthersStayCurrent() {
        var (controller, transport, clock) = NewController((0, 0, 1000), (0, 1, 1100));
        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 1000), (0, 1, 1100)));
        controller.PollRpm();

        for (int second = 0; second < 90; second++) {
            clock.Advance(TimeSpan.FromSeconds(1));
            transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 1000)));
            controller.PollRpm();
        }

        Assert.Equal(1000f, controller.GetRpm(0));
        Assert.Null(controller.GetRpm(1));

        transport.ReadReplies.Enqueue(HandshakeReply((0, 0, 1000), (0, 1, 1150)));
        controller.PollRpm();
        Assert.Equal(1150f, controller.GetRpm(1));
    }

    // ---------- log volume (operational-awareness.md, "Log Volume") ----------

    // A hub that answers every handshake with its one fan, and acknowledges everything else.
    private static (TlFanController controller, FakeDeviceTransport transport, FakeClock clock, FakeLogger log) NewAnsweringController() {
        var transport = new FakeDeviceTransport();
        transport.ReplyFor = written => written[1] == 0xA1 ? HandshakeReply((0, 0, 1000)) : CommandPacket.Build(written[1], 0x00);
        var clock = new FakeClock();
        var log = new FakeLogger();
        return (new TlFanController(0, transport, clock, log), transport, clock, log);
    }

    [Fact]
    public void LogVolume_ADayOfSteadyRunning_WithTheDutyMovingAndTheRefreshResending_WritesNothing() {
        var (controller, transport, clock, log) = NewAnsweringController();
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        controller.SetTarget(0, 50);
        loop.Tick();
        int startup = log.Messages.Count;

        LongRun.Run(loop, clock, LongRun.Day, tick => {
            if (LongRun.MovingDuty(tick) is int duty) {
                controller.SetTarget(0, duty);
            }
        });

        LongRun.AssertLines(Array.Empty<string>(), LongRun.Since(log, startup));
        Assert.True(transport.Writes.Count(w => w[1] == TlSpeedCommand) >= LongRun.Day / 15);
    }

    [Fact]
    public void LogVolume_AnHourLongOutage_AndItsRecovery_WriteTheFailuresOnce_ThenTheReconnect() {
        var (controller, transport, clock, log) = NewAnsweringController();
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        controller.SetTarget(0, 50);
        loop.Tick();
        int startup = log.Messages.Count;

        transport.FailWrites = true;
        transport.FailReads = true;
        transport.IsFaulted = true;
        transport.Generation = 1;
        LongRun.Run(loop, clock, LongRun.Hour, tick => controller.SetTarget(0, LongRun.MovingDuty(tick) ?? 50));
        transport.FailWrites = false;
        transport.FailReads = false;
        transport.IsFaulted = false;
        LongRun.Run(loop, clock, LongRun.Hour);

        LongRun.AssertLines(new[] {
            "apply err C0: simulated device write failure",
            "poll err C0: simulated device write failure",
            "T0 reconnected: setup replayed (transport generation 1)",
            "Set T0:0/0 = 50%",
            "apply C0 recovered after 3587 failed tick(s)",
            "poll C0 recovered after 3600 failed tick(s)",
        }, LongRun.Since(log, startup));
    }

    // A hub that goes down one tick in ten, all day: its first three runs are logged in full, the
    // reconnect and its speed included, then one line an hour.
    [Fact]
    public void LogVolume_AHubThatFaultsSoonAfterEachReconnect_AllDay_LogsThreeRunsInFull_ThenOneLineAnHour() {
        var (controller, transport, clock, log) = NewAnsweringController();
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        controller.SetTarget(0, 50);
        loop.Tick();
        int startup = log.Messages.Count;

        LongRun.RunFlappingDay(loop, clock, LongRun.Flaps(transport));

        var firstRuns = new List<string>();
        for (int generation = 1; generation <= 3; generation++) {
            string g = generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
            firstRuns.Add("poll err C0: simulated device write failure");
            firstRuns.Add("T0 reconnected: setup replayed (transport generation " + g + ")");
            firstRuns.Add("Set T0:0/0 = 50%");
            firstRuns.Add("poll C0 recovered after 1 failed tick(s)");
        }
        LongRun.AssertLines(LongRun.FlappingDayLines(firstRuns, "poll: simulated device write failure"), LongRun.Since(log, startup));
    }

    // A hub that misses its handshake one poll in ten, all day: its first three runs of missed
    // handshakes are logged when they start and end, then one line an hour sums them up.
    [Fact]
    public void LogVolume_AHubThatMissesItsHandshakeOnAndOff_AllDay_LogsThreeRunsInFull_ThenOneLineAnHour() {
        var (controller, transport, clock, log) = NewAnsweringController();
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        loop.Tick();
        int startup = log.Messages.Count;
        Func<byte[], byte[]>? answers = transport.ReplyFor;

        LongRun.RunFlappingDay(loop, clock, down => transport.ReplyFor = down ? _ => CommandPacket.Build(TlSpeedCommand, 0x00, 0x32) : answers);

        string Summary(int runs) => string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "T0 is failing on and off: {0} more failure(s) and {0} recovery(ies) in the last hour, the last handshake: the hub did not answer",
            runs);
        var expected = new List<string>();
        for (int run = 0; run < 3; run++) {
            expected.Add("T0: the hub did not answer the handshake (2 ask(s), 64 report(s) read, the last echoing command 0xAA); fans and RPM left as they were (logged once until it does)");
            expected.Add("T0: the hub answers the handshake again");
        }

        // The same hours as a controller's own failures (LongRun.FlappingDayLines), from the fourth run.
        expected.AddRange(Enumerable.Repeat(Summary(360), 23));
        expected.Add(Summary(357));
        LongRun.AssertLines(expected, LongRun.Since(log, startup));
    }

    // A hub whose fan reads 50000 rpm one handshake in ten, all day: the reading is ignored every time,
    // while the log has the first three runs of it, then one line an hour.
    [Fact]
    public void LogVolume_AHubWhoseFanReadsGarbageOnAndOff_AllDay_LogsThreeRunsInFull_ThenOneLineAnHour() {
        var (controller, transport, clock, log) = NewAnsweringController();
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        loop.Tick();
        int startup = log.Messages.Count;
        Func<byte[], byte[]>? answers = transport.ReplyFor;
        Func<byte[], byte[]> garbage = written => written[1] == 0xA1 ? HandshakeReply((0, 0, 50000)) : answers!(written);

        LongRun.RunFlappingDay(loop, clock, down => transport.ReplyFor = down ? garbage : answers);

        var firstRuns = new List<string>();
        for (int run = 0; run < 3; run++) {
            firstRuns.Add("T0:0/0 implausible rpm 50000 ignored, keeping 1000");
            firstRuns.Add("T0:0/0 rpm recovered (1000)");
        }

        LongRun.AssertLines(LongRun.RunLogDayLines(firstRuns, "T0", "rpm 0/0: implausible rpm 50000"), LongRun.Since(log, startup));
    }

    // FanControl refreshing again and again builds the hub again each time: the first speeds of its
    // first three builds in an hour are logged, a fourth's go out without a line, and a logged
    // reconnect of that build logs them again.
    [Fact]
    public void AFourthBuildInAnHour_SendsItsFirstSpeedsWithoutALine_UntilALoggedReconnect() {
        var (_, transport, clock, log) = NewAnsweringController();
        var budgets = new LogBudgets();
        TlFanController? built = null;
        for (int build = 0; build < 4; build++) {
            built = new TlFanController(0, transport, clock, log, budgets);
            built.SetTarget(0, 50);
            built.ApplyPending();
            clock.Advance(TimeSpan.FromSeconds(30));
        }

        Assert.Equal(3, log.Messages.Count(m => m.StartsWith("Set T0:", StringComparison.Ordinal)));
        clock.Advance(TimeSpan.FromHours(1));
        transport.Generation = 1;
        built!.ApplyPending();
        Assert.Equal(4, log.Messages.Count(m => m.StartsWith("Set T0:", StringComparison.Ordinal)));
    }

    // A device that comes back a fourth time inside an hour is set up and sent its speeds again as
    // before, but neither the reconnect nor the speeds are logged: the loop sums up a device that
    // keeps coming back. One that comes back once fewer than three are in the hour before is logged again.
    [Fact]
    public void TheFourthReconnectInAnHour_IsReplayedButNotLogged_AndOneOnceFewerThanThreeAreInTheHourBefore_IsLoggedAgain() {
        var (controller, transport, clock, log) = NewAnsweringController();
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        for (int generation = 1; generation <= 3; generation++) {
            clock.Advance(TimeSpan.FromMinutes(1));
            transport.Generation = generation;
            controller.ApplyPending();
            Assert.Contains("T0 reconnected: setup replayed (transport generation " + generation.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")", log.Messages);
        }

        int lines = log.Messages.Count;
        int sent = transport.Writes.Count + transport.Features.Count;

        clock.Advance(TimeSpan.FromMinutes(50));
        transport.Generation = 4;
        controller.ApplyPending();
        Assert.Equal(lines, log.Messages.Count);
        Assert.True(transport.Writes.Count + transport.Features.Count > sent, "the setup and the speed went out again");

        clock.Advance(TimeSpan.FromHours(1));
        transport.Generation = 5;
        controller.ApplyPending();
        Assert.Contains("T0 reconnected: setup replayed (transport generation 5)", log.Messages);
    }

    // A reconnect that is not logged re-sends the speeds it had quietly, but a fan that had no speed
    // then has nothing re-sent: the first speed FanControl gives it later is its first, and logged.
    // A speed of 0% is a speed like any other: it is re-sent quietly, not logged again.
    [Theory]
    [InlineData(50)]
    [InlineData(0)]
    public void AFanWithNoSpeedAtAReconnectThatIsNotLogged_HasItsFirstSpeedLogged(int duty) {
        var transport = new FakeDeviceTransport();
        transport.ReplyFor = written => written[1] == 0xA1 ? HandshakeReply((0, 0, 1000), (0, 1, 1000)) : CommandPacket.Build(written[1], 0x00);
        var clock = new FakeClock();
        var log = new FakeLogger();
        var controller = new TlFanController(0, transport, clock, log);
        controller.SetTarget(0, duty);
        controller.ApplyPending();
        for (int generation = 1; generation <= 3; generation++) {
            clock.Advance(TimeSpan.FromMinutes(1));
            transport.Generation = generation;
            controller.ApplyPending();
        }

        int lines = log.Messages.Count;
        clock.Advance(TimeSpan.FromMinutes(1));
        transport.Generation = 4;
        controller.ApplyPending();
        Assert.Equal(lines, log.Messages.Count); // the fourth reconnect and the speed it re-sends, 0% as much as any

        controller.SetTarget(1, 70);
        controller.ApplyPending();

        Assert.Equal(new[] { "Set T0:0/1 = 70%" }, log.Messages.Skip(lines));
    }
}
