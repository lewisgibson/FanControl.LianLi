using System;
using System.Collections.Generic;
using System.Linq;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Worker;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

public class Galahad2ControllerTests {
    private const int FanChannel = 0;
    private const int PumpChannel = 1;
    private const int TrinityProductId = 0x7371;
    private const int VisionProductId = 0x7395;

    private static (Galahad2Controller controller, FakeDeviceTransport transport, FakeClock clock) NewController() {
        var transport = new FakeDeviceTransport();
        var clock = new FakeClock();
        var controller = new Galahad2Controller(0, transport, TrinityProductId, clock, new FakeLogger());
        return (controller, transport, clock);
    }

    private static (Galahad2Controller controller, FakeDeviceTransport transport) NewCooler(int productId = VisionProductId) {
        var transport = new FakeDeviceTransport();
        var controller = new Galahad2Controller(0, transport, productId, new FakeClock(), new FakeLogger());
        return (controller, transport);
    }

    // An LCD cooler's handshake reply: the RPM pairs, then the coolant valid flag, whole degrees and tenths.
    private static byte[] CoolerHandshakeReply(int fanRpm, int pumpRpm, byte valid, byte whole, byte tenths) {
        return CommandPacket.Build(
            0x81,
            (byte)((fanRpm >> 8) & 0xFF),
            (byte)(fanRpm & 0xFF),
            (byte)((pumpRpm >> 8) & 0xFF),
            (byte)(pumpRpm & 0xFF),
            valid,
            whole,
            tenths);
    }

    // The handshake reply frame: fan rpm at payload 0-1, pump rpm at payload 2-3, big-endian.
    private static byte[] HandshakeReply(int fanRpm, int pumpRpm) {
        return CommandPacket.Build(
            0x81,
            (byte)((fanRpm >> 8) & 0xFF),
            (byte)(fanRpm & 0xFF),
            (byte)((pumpRpm >> 8) & 0xFF),
            (byte)(pumpRpm & 0xFF));
    }

    [Fact]
    public void Constructor_DoesNoIo() {
        var (_, transport, _) = NewController();
        Assert.Empty(transport.Writes);
    }

    [Fact]
    public void ApplyPending_AfterTransportReopened_ReplaysLookThenResendsFanAndPump() {
        var (controller, transport, _) = NewController();
        var replayedAt = new List<int>();
        controller.ReplayOnReconnect(() => {
            replayedAt.Add(transport.Writes.Count);
            return true;
        });
        controller.SetTarget(FanChannel, 50);
        controller.SetTarget(PumpChannel, 70);
        controller.ApplyPending();
        transport.Clear();

        // The transport lost and reopened the cooler (a wake): no setup writes of its own, so the
        // saved look replays first, then both unchanged duties are re-sent - the cooler may have reset.
        transport.Generation = 1;
        controller.ApplyPending();

        Assert.Equal(new[] { 0 }, replayedAt);
        Assert.Equal(2, transport.Writes.Count);
        Assert.Equal(0x8B, transport.Writes[0][1]); // fan
        Assert.Equal(0x8A, transport.Writes[1][1]); // pump
    }

    // While the handle is still faulted the cooler is off the bus: the look is not replayed (it
    // would be refused, or reopen the path itself and be lost on it), and the duties go out as
    // usual, one of them being what reopens the cooler on the backoff. The look follows once it
    // is back.
    [Fact]
    public void ApplyPending_WhileTheTransportIsStillFaulted_ReplaysNothing_UntilTheCoolerIsBack() {
        var (controller, transport, _) = NewController();
        int replays = 0;
        controller.ReplayOnReconnect(() => {
            replays++;
            return true;
        });
        controller.SetTarget(FanChannel, 50);
        controller.ApplyPending();
        transport.Clear();

        transport.Generation = 1;
        transport.IsFaulted = true;
        controller.ApplyPending();

        Assert.Equal(0, replays);
        Assert.Empty(transport.Writes); // the duty is fresh, and nothing was replayed

        transport.IsFaulted = false;
        controller.ApplyPending();

        Assert.Equal(1, replays);
        Assert.Single(transport.Writes); // the fan, re-sent after the look
    }

    // A look the cooler refused stays owed on its own and is tried again on the keepalive
    // interval; the duties are re-sent regardless, and the reconnect is recorded.
    [Fact]
    public void ApplyPending_ALookTheCoolerRefused_StaysOwed_AndIsTriedAgainOnTheKeepaliveInterval() {
        var (controller, transport, clock) = NewController();
        int replays = 0;
        controller.ReplayOnReconnect(() => ++replays >= 2);
        controller.SetTarget(PumpChannel, 70);
        controller.ApplyPending();
        transport.Clear();

        transport.Generation = 1;
        controller.ApplyPending();
        Assert.Equal(1, replays);
        Assert.Single(transport.Writes);

        controller.ApplyPending();
        Assert.Equal(1, replays);
        clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        Assert.Equal(2, replays);
        clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        Assert.Equal(2, replays);
    }

    [Fact]
    public void ApplyPending_FanChannel_WritesTheFanCommand() {
        var (controller, transport, _) = NewController();

        controller.SetTarget(FanChannel, 50);
        controller.ApplyPending();

        Assert.Single(transport.Writes);
        Assert.Equal(0x8B, transport.Writes[0][1]); // SetFan command
        Assert.Equal(0x00, transport.Writes[0][6]); // motherboard-sync flag off
        Assert.Equal(50, transport.Writes[0][7]);   // duty 1:1
    }

    [Fact]
    public void ApplyPending_PumpChannel_FloorsTheDutySoThePumpNeverStops() {
        var (controller, transport, _) = NewController();

        controller.SetTarget(PumpChannel, 0); // a curve commanding 0% must not stop the pump
        controller.ApplyPending();

        Assert.Single(transport.Writes);
        Assert.Equal(0x8A, transport.Writes[0][1]); // SetPump command
        Assert.Equal(Galahad2Protocol.PumpDutyFloor, transport.Writes[0][7]);
    }

    [Fact]
    public void ApplyPending_UnchangedAndFresh_WritesNothing() {
        var (controller, transport, _) = NewController();
        controller.SetTarget(FanChannel, 50);
        controller.ApplyPending();
        transport.Clear();

        controller.ApplyPending(); // same target, clock not advanced

        Assert.Empty(transport.Writes);
    }

    [Fact]
    public void ApplyPending_StaleAfterFifteenSeconds_Reasserts() {
        var (controller, transport, clock) = NewController();
        controller.SetTarget(FanChannel, 50);
        controller.ApplyPending();
        transport.Clear();

        clock.Advance(TimeSpan.FromSeconds(15));
        controller.ApplyPending();

        Assert.Single(transport.Writes);
        Assert.Equal(0x8B, transport.Writes[0][1]);
    }

    [Fact]
    public void ApplyPending_LogsTheFirstSpeed_ButNotALaterChangeOrTheKeepaliveResend() {
        var clock = new FakeClock();
        var logger = new FakeLogger();
        var controller = new Galahad2Controller(0, new FakeDeviceTransport(), TrinityProductId, clock, logger);
        controller.SetTarget(FanChannel, 50);
        controller.ApplyPending();
        Assert.Contains("Set G0:fan = 50%", logger.Messages);
        int before = logger.Messages.Count;

        clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        controller.SetTarget(FanChannel, 60);
        controller.ApplyPending();

        Assert.Equal(before, logger.Messages.Count);
    }

    [Fact]
    public void ReleaseChannel_StopsKeepaliveForThatChannel() {
        var (controller, transport, clock) = NewController();
        controller.SetTarget(PumpChannel, 80);
        controller.ApplyPending();
        controller.ReleaseChannel(PumpChannel);
        transport.Clear();

        clock.Advance(TimeSpan.FromSeconds(30));
        controller.ApplyPending();

        Assert.Empty(transport.Writes);
    }

    [Fact]
    public void PollRpm_WritesHandshakeAndCachesFanAndPumpRpm() {
        var (controller, transport, _) = NewController();
        transport.ReadReplies.Enqueue(HandshakeReply(1200, 2800));

        controller.PollRpm();

        Assert.Equal(0x81, transport.Writes[0][1]); // the handshake request was written
        Assert.Equal(1, transport.InterruptReadCount); // then the reply was read
        Assert.Equal(1200f, controller.GetRpm(FanChannel));
        Assert.Equal(2800f, controller.GetRpm(PumpChannel));
    }

    // A packet that arrives after the handshake is written and before the cooler's answer (another
    // program's reply, or one the Vision sends unasked) is read past, not decoded.
    [Fact]
    public void ForgetReadings_ReadsNothing_UntilTheNextPoll() {
        var (controller, transport, _) = NewController();
        transport.ReadReplies.Enqueue(HandshakeReply(1200, 2800));
        controller.PollRpm();

        controller.ForgetReadings();
        Assert.Null(controller.GetRpm(FanChannel));
        Assert.Null(controller.GetRpm(PumpChannel));

        transport.ReadReplies.Enqueue(HandshakeReply(1300, 2900));
        controller.PollRpm();
        Assert.Equal(1300f, controller.GetRpm(FanChannel));
        Assert.Equal(2900f, controller.GetRpm(PumpChannel));
    }

    [Fact]
    public void PollRpm_ReadsPastOtherReportsToTheHandshakeReply() {
        var (controller, transport, _) = NewController();
        transport.ReadReplies.Enqueue(CommandPacket.Build(0x8A, 0x00, 0x50));
        transport.ReadReplies.Enqueue(HandshakeReply(1200, 2800));

        controller.PollRpm();

        Assert.Equal(2, transport.InterruptReadCount);
        Assert.Equal(1200f, controller.GetRpm(FanChannel));
        Assert.Equal(2800f, controller.GetRpm(PumpChannel));
    }

    [Fact]
    public void PollRpm_AReportThatIsNotAHandshakeReply_IsNeverTakenAsRpm() {
        var (controller, transport, _) = NewController();
        transport.ReadReplies.Enqueue(HandshakeReply(1200, 2800));
        controller.PollRpm();
        for (int i = 0; i < 40; i++) {
            transport.ReadReplies.Enqueue(CommandPacket.Build(0x8A, 0x03, 0xE8, 0x07, 0xD0)); // would decode to a plausible 1000 and 2000 rpm
        }

        transport.Clear();

        controller.PollRpm();

        Assert.Equal(0x81, Assert.Single(transport.Writes)[1]);
        Assert.Equal(32, transport.InterruptReadCount);
        Assert.Equal(1200f, controller.GetRpm(FanChannel));
        Assert.Equal(2800f, controller.GetRpm(PumpChannel));
    }

    // A cooler that stops answering is said once, with how far the poll got and the command the last
    // report echoed, and once more when it answers again.
    [Fact]
    public void PollRpm_WithNoHandshakeReply_IsLoggedOnce_AndOnceWhenOneComesAgain() {
        var transport = new FakeDeviceTransport();
        var logger = new FakeLogger();
        var controller = new Galahad2Controller(0, transport, TrinityProductId, new FakeClock(), logger);
        transport.ReadReplies.Enqueue(HandshakeReply(1200, 2700));
        controller.PollRpm();
        transport.ReplyFor = _ => CommandPacket.Build(0x8B, 0x00, 0x32);

        controller.PollRpm();
        controller.PollRpm();
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 2800));
        controller.PollRpm();
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 2800));
        controller.PollRpm();

        Assert.Equal(
            new[] {
                "G0: the cooler did not answer the handshake (32 report(s) read, the last echoing command 0x8B); RPM left as it was (logged once until it does)",
                "G0: the cooler answers the handshake again",
            },
            logger.Messages);
        Assert.Equal(1500f, controller.GetRpm(FanChannel));
    }

    // A cooler that has never answered is not answering "again" when it first does.
    [Fact]
    public void PollRpm_TheFirstAnswerAfterAMiss_IsLoggedAsTheFirst() {
        var transport = new FakeDeviceTransport();
        var logger = new FakeLogger();
        var controller = new Galahad2Controller(0, transport, TrinityProductId, new FakeClock(), logger);

        controller.PollRpm();
        Assert.Null(controller.GetRpm(FanChannel)); // a cooler that never answered has no reading, not 0
        Assert.Null(controller.GetRpm(PumpChannel));
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 2800));
        controller.PollRpm();

        Assert.Equal(
            new[] {
                "G0: the cooler did not answer the handshake (32 report(s) read, the last echoing command 0x00); RPM left as it was (logged once until it does)",
                "G0: the cooler answers the handshake for the first time",
            },
            logger.Messages);
    }

    // A stream of other reports cannot hold the tick: the poll stops reading once a second has passed,
    // even short of the report count.
    [Fact]
    public void PollRpm_StopsReadingOnceTheTimeLimitHasPassed() {
        var transport = new FakeDeviceTransport();
        var clock = new FakeClock();
        var logger = new FakeLogger();
        var controller = new Galahad2Controller(0, transport, TrinityProductId, clock, logger);
        transport.ReplyFor = _ => {
            clock.Advance(TimeSpan.FromMilliseconds(200));
            return CommandPacket.Build(0x8A, 0x00, 0x50);
        };

        controller.PollRpm();

        Assert.Equal(6, transport.InterruptReadCount); // reads at 0-1000 ms; the one due at 1200 ms is not made
        Assert.Single(transport.Writes);
        Assert.Equal(
            "G0: the cooler did not answer the handshake (6 report(s) read, the last echoing command 0x8A); RPM left as it was (logged once until it does)",
            Assert.Single(logger.Messages));
    }

    // A garbage first read leaves the reading as it was: none.
    [Fact]
    public void PollRpm_AnImplausibleFirstReading_LeavesNoReading() {
        var transport = new FakeDeviceTransport();
        var logger = new FakeLogger();
        var controller = new Galahad2Controller(0, transport, TrinityProductId, new FakeClock(), logger);
        transport.ReadReplies.Enqueue(HandshakeReply(50000, 2800));

        controller.PollRpm();

        Assert.Null(controller.GetRpm(FanChannel));
        Assert.Equal(2800f, controller.GetRpm(PumpChannel));
        Assert.Contains("G0:0 implausible rpm 50000 ignored, keeping no reading", logger.Messages);
    }

    [Fact]
    public void PollRpm_IgnoresImplausibleReading_AndKeepsLastGood() {
        var (controller, transport, _) = NewController();
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 2800));
        controller.PollRpm();

        // A post-hibernate garbage read decodes to ~50000 rpm; it must be ignored, not cached.
        transport.ReadReplies.Enqueue(HandshakeReply(50000, 50000));
        controller.PollRpm();

        Assert.Equal(1500f, controller.GetRpm(FanChannel));
        Assert.Equal(2800f, controller.GetRpm(PumpChannel));
    }

    [Fact]
    public void Describe_NamesFanAndPumpDistinctly() {
        var (controller, _, _) = NewController();

        ChannelDescriptor fan = controller.Describe(FanChannel);
        ChannelDescriptor pump = controller.Describe(PumpChannel);

        Assert.Contains("Fan", fan.ControlName);
        Assert.Contains("Pump", pump.ControlName);
        Assert.NotEqual(fan.ControlId, pump.ControlId);
        Assert.NotEqual(fan.ControlId, fan.RpmId); // control and rpm ids never collide
    }

    [Fact]
    public void Dispose_DisposesTransport() {
        var (controller, transport, _) = NewController();
        controller.Dispose();
        Assert.True(transport.IsDisposed);
    }

    [Fact]
    public void PollRpm_LogsImplausibleOnsetOnce_ThenRecovery() {
        var transport = new FakeDeviceTransport();
        var logger = new FakeLogger();
        var controller = new Galahad2Controller(0, transport, TrinityProductId, new FakeClock(), logger);
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 2800));
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 50000));
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 50000));
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 2700));

        for (int i = 0; i < 4; i++) {
            controller.PollRpm();
        }

        Assert.Equal(2700f, controller.GetRpm(PumpChannel));
        Assert.Single(logger.Messages, m => m.Contains("G0:1 implausible rpm 50000"));
        Assert.Single(logger.Messages, m => m.Contains("G0:1 rpm recovered (2700)"));
    }

    [Fact]
    public void Constructor_RejectsMissingDependencies() {
        Assert.Throws<ArgumentNullException>(() => new Galahad2Controller(0, null!, TrinityProductId, new FakeClock(), new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() => new Galahad2Controller(0, new FakeDeviceTransport(), TrinityProductId, null!, new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() => new Galahad2Controller(0, new FakeDeviceTransport(), TrinityProductId, new FakeClock(), null!));
        Assert.Throws<ArgumentNullException>(
            () => new Galahad2Controller(0, new FakeDeviceTransport(), TrinityProductId, new FakeClock(), new FakeLogger()).ReplayOnReconnect(null!));
    }

    [Fact]
    public void ApplyPending_AfterAReopen_WithNoReplayRegistered_ResendsBothDuties() {
        var (controller, transport, _) = NewController();
        controller.SetTarget(FanChannel, 50);
        controller.SetTarget(PumpChannel, 70);
        controller.ApplyPending();
        transport.Clear();

        transport.Generation = 1;
        controller.ApplyPending();

        Assert.Equal(2, transport.Writes.Count);
    }

    [Fact]
    public void PollRpm_BothChannelsChangingStateInOnePoll_AreBothLogged() {
        var transport = new FakeDeviceTransport();
        var logger = new FakeLogger();
        var controller = new Galahad2Controller(0, transport, TrinityProductId, new FakeClock(), logger);
        transport.ReadReplies.Enqueue(HandshakeReply(50000, 50000));
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 2800));

        controller.PollRpm();
        controller.PollRpm();

        Assert.Equal(2, logger.Messages.Count(m => m.Contains("implausible rpm")));
        Assert.Equal(2, logger.Messages.Count(m => m.Contains("rpm recovered")));
    }

    [Theory]
    [InlineData(0x7391)]
    [InlineData(0x7395)]
    [InlineData(0x7398)]
    [InlineData(0x7399)]
    [InlineData(0x739A)]
    public void AnLcdCooler_ReportsTheCoolantTemperature_UnderItsOwnId(int productId) {
        var (controller, transport) = NewCooler(productId);
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1440, 2910, 0x01, 21, 6));

        Assert.Null(controller.GetTemperature(0)); // not measured until the cooler answers
        controller.PollRpm();

        Assert.Equal(1, controller.TemperatureCount);
        TemperatureDescriptor coolant = controller.DescribeTemperature(0);
        Assert.Equal("LianLi/0/coolant/temp", coolant.Id);
        Assert.Equal("Lian Li Galahad #1 Coolant", coolant.Name);
        Assert.Equal(21.6f, controller.GetTemperature(0));
        Assert.Equal(1440f, controller.GetRpm(FanChannel));
        Assert.Equal(2910f, controller.GetRpm(PumpChannel));
    }

    // A reply whose valid flag is clear has no coolant reading: the last one is not kept, so a curve
    // on it does not follow a stale value.
    [Fact]
    public void AnLcdCooler_AReplyWithTheValidFlagClear_LeavesTheCoolantNotMeasured() {
        var (controller, transport) = NewCooler();
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1440, 2910, 0x01, 21, 6));
        controller.PollRpm();

        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1440, 2910, 0x00, 21, 6));
        controller.PollRpm();

        Assert.Null(controller.GetTemperature(0));
        Assert.Equal(1440f, controller.GetRpm(FanChannel));
    }

    // A handshake that goes unanswered leaves the coolant as it was, as it does the RPM; forgetting
    // the readings, as the plugin does for a cooler that has stopped answering, forgets it too.
    [Fact]
    public void AnLcdCooler_KeepsTheCoolantThroughAMissedHandshake_AndForgetsItWithTheReadings() {
        var (controller, transport) = NewCooler();
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1440, 2910, 0x01, 21, 6));
        controller.PollRpm();

        controller.PollRpm(); // nothing answers
        Assert.Equal(21.6f, controller.GetTemperature(0));

        controller.ForgetReadings();
        Assert.Null(controller.GetTemperature(0));
        Assert.Null(controller.GetRpm(FanChannel));
        Assert.Null(controller.GetRpm(PumpChannel));
    }

    // The Trinity's reply has bytes where the LCD coolers keep the coolant, but nothing shows they are
    // a temperature: it gets no temperature sensor, and its reply is never read as one.
    [Theory]
    [InlineData(0x7371)]
    [InlineData(0x7373)]
    public void ATrinity_ReportsNoTemperature(int productId) {
        var (controller, transport) = NewCooler(productId);
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1440, 2670, 0x01, 0x01, 0x01));

        controller.PollRpm();

        Assert.Equal(0, controller.TemperatureCount);
        Assert.Null(controller.GetTemperature(0));
        Assert.Equal(1440f, controller.GetRpm(FanChannel));
        Assert.Equal(2670f, controller.GetRpm(PumpChannel));
    }

    // The HydroShift LCD RGB's fan duty is rescaled as L-Connect rescales it; its pump is not.
    [Fact]
    public void ApplyPending_OnAHydroShiftLcdRgb_WritesTheRescaledFanDuty() {
        var (controller, transport) = NewCooler(0x7399);
        controller.SetTarget(FanChannel, 100);
        controller.SetTarget(PumpChannel, 100);

        controller.ApplyPending();

        Assert.Equal(Galahad2Protocol.EncodeSetFan(0x7399, motherboardSync: false, dutyPercent: 100), transport.Writes[0]);
        Assert.Equal(95, transport.Writes[0][7]);
        Assert.Equal(100, transport.Writes[1][7]);
    }

    // Readings refreshed by every answered poll stay current however long the cooler runs; the
    // thirty-poll lifetime only ever lets go of a reading that has stopped coming.
    [Fact]
    public void ReadingsRefreshedEverySecond_StayCurrentPastTheirLifetime() {
        var transport = new FakeDeviceTransport();
        var clock = new FakeClock();
        var controller = new Galahad2Controller(0, transport, VisionProductId, clock, new FakeLogger());

        for (int second = 0; second < 90; second++) {
            transport.ReadReplies.Enqueue(CoolerHandshakeReply(1200, 2800, 1, 30, 5));
            controller.PollRpm();
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(1200f, controller.GetRpm(FanChannel));
        Assert.Equal(2800f, controller.GetRpm(PumpChannel));
        Assert.Equal(30.5f, controller.GetTemperature(0));
    }

    // A cooler that keeps sending reports but never answers the handshake does not fail a poll, so
    // the failed-poll count never forgets its readings; they lapse after thirty polls without one,
    // so a curve on the coolant never follows a frozen value, and come back with the next answer.
    [Fact]
    public void ReadingsNotRefreshedForThirtySeconds_ReadNothing_UntilTheCoolerAnswersAgain() {
        var transport = new FakeDeviceTransport();
        var clock = new FakeClock();
        var controller = new Galahad2Controller(0, transport, VisionProductId, clock, new FakeLogger());
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1200, 2800, 1, 30, 5));
        controller.PollRpm();
        transport.ReplyFor = _ => CommandPacket.Build(0x8B, 0x00, 0x32);

        for (int second = 0; second < 30; second++) {
            clock.Advance(TimeSpan.FromSeconds(1));
            controller.PollRpm();
        }

        Assert.Equal(30.5f, controller.GetTemperature(0)); // thirty polls old: still shown
        clock.Advance(TimeSpan.FromSeconds(1));
        controller.PollRpm();
        Assert.Null(controller.GetRpm(FanChannel));
        Assert.Null(controller.GetRpm(PumpChannel));
        Assert.Null(controller.GetTemperature(0));

        transport.ReplyFor = null;
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1300, 2900, 1, 31, 0));
        controller.PollRpm();
        Assert.Equal(1300f, controller.GetRpm(FanChannel));
        Assert.Equal(31f, controller.GetTemperature(0));
    }

    // A reading ages by polls, not by the clock: a sleep makes no polls, so the readings from before it
    // are still shown through the reopen after the wake, as they always were.
    [Fact]
    public void ReadingsAreNotAgedByTimeWithoutPolls_SoASleepKeepsThem() {
        var transport = new FakeDeviceTransport();
        var clock = new FakeClock();
        var controller = new Galahad2Controller(0, transport, VisionProductId, clock, new FakeLogger());
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1200, 2800, 1, 30, 5));
        controller.PollRpm();

        clock.Advance(TimeSpan.FromHours(8));

        Assert.Equal(1200f, controller.GetRpm(FanChannel));
        Assert.Equal(30.5f, controller.GetTemperature(0));
    }

    // ---------- log volume (operational-awareness.md, "Log Volume") ----------

    // A cooler that answers every handshake and acknowledges everything else: the Trinity's reply
    // carries the two speeds, an LCD cooler's the coolant temperature too.
    private static (Galahad2Controller controller, FakeDeviceTransport transport, FakeClock clock, FakeLogger log) NewAnsweringCooler(int productId) {
        var transport = new FakeDeviceTransport();
        byte[] handshake = productId == TrinityProductId ? HandshakeReply(1200, 2500) : CoolerHandshakeReply(1200, 2500, 1, 31, 5);
        transport.ReplyFor = written => written[1] == 0x81 ? handshake : CommandPacket.Build(written[1], 0x00);
        var clock = new FakeClock();
        var log = new FakeLogger();
        return (new Galahad2Controller(0, transport, productId, clock, log), transport, clock, log);
    }

    // FanControl refreshing again and again builds the cooler again each time: the first speeds of
    // its first three builds in an hour are logged, a fourth's go out without a line, and a logged
    // reconnect of that build logs them again.
    [Fact]
    public void AFourthBuildInAnHour_SendsItsFirstSpeedsWithoutALine_UntilALoggedReconnect() {
        var (_, transport, clock, log) = NewAnsweringCooler(TrinityProductId);
        var budgets = new LogBudgets();
        Galahad2Controller? built = null;
        for (int build = 0; build < 4; build++) {
            built = new Galahad2Controller(0, transport, TrinityProductId, clock, log, budgets);
            built.SetTarget(0, 50);
            built.ApplyPending();
            clock.Advance(TimeSpan.FromSeconds(30));
        }

        Assert.Equal(3, log.Messages.Count(m => m.StartsWith("Set G0:", StringComparison.Ordinal)));
        clock.Advance(TimeSpan.FromHours(1));
        transport.Generation = 1;
        built!.ApplyPending();
        Assert.Equal(4, log.Messages.Count(m => m.StartsWith("Set G0:", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(TrinityProductId)]
    [InlineData(VisionProductId)]
    [InlineData(0x7398)] // a HydroShift LCD
    public void LogVolume_ADayOfSteadyRunning_WithTheDutiesMovingAndTheRefreshResending_WritesNothing(int productId) {
        var (controller, transport, clock, log) = NewAnsweringCooler(productId);
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        controller.SetTarget(FanChannel, 50);
        controller.SetTarget(PumpChannel, 70);
        loop.Tick();
        int startup = log.Messages.Count;

        LongRun.Run(loop, clock, LongRun.Day, tick => {
            if (LongRun.MovingDuty(tick) is int duty) {
                controller.SetTarget(FanChannel, duty);
                controller.SetTarget(PumpChannel, 100 - duty);
            }
        });

        LongRun.AssertLines(Array.Empty<string>(), LongRun.Since(log, startup));
        Assert.True(transport.Writes.Count(w => w[1] != 0x81) >= LongRun.Day / 15);
    }

    [Theory]
    [InlineData(TrinityProductId)]
    [InlineData(VisionProductId)]
    public void LogVolume_AnHourLongOutage_AndItsRecovery_WriteTheFailuresOnce_ThenTheReconnect(int productId) {
        var (controller, transport, clock, log) = NewAnsweringCooler(productId);
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        controller.SetTarget(FanChannel, 50);
        loop.Tick();
        int startup = log.Messages.Count;

        transport.FailWrites = true;
        transport.FailReads = true;
        transport.IsFaulted = true;
        transport.Generation = 1;
        LongRun.Run(loop, clock, LongRun.Hour, tick => controller.SetTarget(FanChannel, LongRun.MovingDuty(tick) ?? 50));
        transport.FailWrites = false;
        transport.FailReads = false;
        transport.IsFaulted = false;
        LongRun.Run(loop, clock, LongRun.Hour);

        LongRun.AssertLines(new[] {
            "apply err C0: simulated device write failure",
            "poll err C0: simulated device write failure",
            "G0 reconnected: setup replayed (transport generation 1)",
            "Set G0:fan = 50%",
            "apply C0 recovered after 3587 failed tick(s)",
            "poll C0 recovered after 3600 failed tick(s)",
        }, LongRun.Since(log, startup));
    }

    // A cooler that goes down one tick in ten, all day: its first three runs are logged in full, the
    // reconnect and its speed included, then one line an hour. The LCD coolers are driven by the
    // same controller and logged the same way.
    [Theory]
    [InlineData(TrinityProductId)]
    [InlineData(VisionProductId)]
    [InlineData(Galahad2Protocol.HydroShiftLcdProductId)]
    public void LogVolume_ACoolerThatFaultsSoonAfterEachReconnect_AllDay_LogsThreeRunsInFull_ThenOneLineAnHour(int productId) {
        var (controller, transport, clock, log) = NewAnsweringCooler(productId);
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        controller.SetTarget(FanChannel, 50);
        loop.Tick();
        int startup = log.Messages.Count;

        LongRun.RunFlappingDay(loop, clock, LongRun.Flaps(transport));

        var firstRuns = new List<string>();
        for (int generation = 1; generation <= 3; generation++) {
            string g = generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
            firstRuns.Add("poll err C0: simulated device write failure");
            firstRuns.Add("G0 reconnected: setup replayed (transport generation " + g + ")");
            firstRuns.Add("Set G0:fan = 50%");
            firstRuns.Add("poll C0 recovered after 1 failed tick(s)");
        }
        LongRun.AssertLines(LongRun.FlappingDayLines(firstRuns, "poll: simulated device write failure"), LongRun.Since(log, startup));
    }

    // A cooler that misses its handshake one poll in ten, all day: its first three runs of missed
    // handshakes are logged when they start and end, then one line an hour sums them up.
    [Fact]
    public void LogVolume_ACoolerThatMissesItsHandshakeOnAndOff_AllDay_LogsThreeRunsInFull_ThenOneLineAnHour() {
        var (controller, transport, clock, log) = NewAnsweringCooler(TrinityProductId);
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        loop.Tick();
        int startup = log.Messages.Count;
        Func<byte[], byte[]>? answers = transport.ReplyFor;

        LongRun.RunFlappingDay(loop, clock, down => transport.ReplyFor = down ? _ => CommandPacket.Build(0x8B, 0x00, 0x32) : answers);

        string Summary(int runs) => string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "G0 is failing on and off: {0} more failure(s) and {0} recovery(ies) in the last hour, the last handshake: the cooler did not answer",
            runs);
        var expected = new List<string>();
        for (int run = 0; run < 3; run++) {
            expected.Add("G0: the cooler did not answer the handshake (32 report(s) read, the last echoing command 0x8B); RPM left as it was (logged once until it does)");
            expected.Add("G0: the cooler answers the handshake again");
        }

        // The same hours as a controller's own failures (LongRun.FlappingDayLines), from the fourth run.
        expected.AddRange(Enumerable.Repeat(Summary(360), 23));
        expected.Add(Summary(357));
        LongRun.AssertLines(expected, LongRun.Since(log, startup));
    }

    // A cooler whose fan reads 50000 rpm one handshake in ten, all day: the reading is ignored every
    // time, while the log has the first three runs of it, then one line an hour.
    [Fact]
    public void LogVolume_ACoolerWhoseFanReadsGarbageOnAndOff_AllDay_LogsThreeRunsInFull_ThenOneLineAnHour() {
        var (controller, transport, clock, log) = NewAnsweringCooler(TrinityProductId);
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        loop.Tick();
        int startup = log.Messages.Count;
        Func<byte[], byte[]>? answers = transport.ReplyFor;
        Func<byte[], byte[]> garbage = written => written[1] == 0x81 ? HandshakeReply(50000, 2500) : answers!(written);

        LongRun.RunFlappingDay(loop, clock, down => transport.ReplyFor = down ? garbage : answers);

        var firstRuns = new List<string>();
        for (int run = 0; run < 3; run++) {
            firstRuns.Add("G0:0 implausible rpm 50000 ignored, keeping 1200");
            firstRuns.Add("G0:0 rpm recovered (1200)");
        }

        LongRun.AssertLines(LongRun.RunLogDayLines(firstRuns, "G0", "rpm 0: implausible rpm 50000"), LongRun.Since(log, startup));
    }

    // A device that comes back a fourth time inside an hour is set up and sent its speeds again as
    // before, but neither the reconnect nor the speeds are logged: the loop sums up a device that
    // keeps coming back. One that comes back once fewer than three are in the hour before is logged again.
    [Fact]
    public void TheFourthReconnectInAnHour_IsReplayedButNotLogged_AndOneOnceFewerThanThreeAreInTheHourBefore_IsLoggedAgain() {
        var (controller, transport, clock, log) = NewAnsweringCooler(0x7371);
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        for (int generation = 1; generation <= 3; generation++) {
            clock.Advance(TimeSpan.FromMinutes(1));
            transport.Generation = generation;
            controller.ApplyPending();
            Assert.Contains("G0 reconnected: setup replayed (transport generation " + generation.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")", log.Messages);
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
        Assert.Contains("G0 reconnected: setup replayed (transport generation 5)", log.Messages);
    }

    // A reconnect that is not logged re-sends the speeds it had quietly, but a channel that had no
    // speed then has nothing re-sent: the first speed FanControl gives it later is its first, and logged.
    // A speed of 0% is a speed like any other: it is re-sent quietly, not logged again.
    [Theory]
    [InlineData(50)]
    [InlineData(0)]
    public void AChannelWithNoSpeedAtAReconnectThatIsNotLogged_HasItsFirstSpeedLogged(int duty) {
        var (controller, transport, clock, log) = NewAnsweringCooler(0x7371);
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

        string set = Assert.Single(log.Messages.Skip(lines));
        Assert.StartsWith("Set G0:", set, StringComparison.Ordinal);
        Assert.EndsWith(" = 70%", set, StringComparison.Ordinal);
    }
}
