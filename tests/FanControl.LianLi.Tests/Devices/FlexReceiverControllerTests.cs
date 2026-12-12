using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Tests.Protocol;
using FanControl.LianLi.Transport;
using FanControl.LianLi.Worker;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>
/// A FLEX or P28 V2 chain driven through its USB receiver: the status read at build for the
/// address and fans, the sensors keyed on that address as the wireless controller keys them and
/// given only once whose the chain is has been settled, the speed command on change and on the
/// keepalive interval with the reply checked, the readings from each poll, a fan reported later,
/// the identification and re-send after a reopen, the chain changing hands with the wireless
/// controller either way - decided from the shared state at every write, never from a flag - and
/// another receiver answering on the path.
/// </summary>
public sealed class FlexReceiverControllerTests {
    // Stands in for the wireless controller that publishes the bound set.
    private static readonly object RadioOwner = new object();

    private const string MacText = "a1b2c3d4e5f6";
    private static readonly byte[] Mac = { 0xA1, 0xB2, 0xC3, 0xD4, 0xE5, 0xF6 };
    private static readonly byte[] OtherMac = { 0xA1, 0xB2, 0xC3, 0xD4, 0xE5, 0x00 };
    private static readonly byte[] Master = { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66 };

    private static byte[] Status(int fanCount, params int[] rpm)
        => Status(Mac, fanCount, rpm);

    private static byte[] Status(byte[] mac, int fanCount, params int[] rpm)
        => Status(mac, new byte[] { 51, 51, 51, 51 }, fanCount, 0x12, rpm);

    private static byte[] Status(byte[] mac, byte[] fanTypes, int fanCount, byte echo, params int[] rpm) {
        var readings = new int[4];
        Array.Copy(rpm, readings, rpm.Length);
        return FlexReceiverProtocolTests.StatusReply(
            new FakeWirelessRecord(mac, Master) {
                FanCountByte = (byte)fanCount,
                FanTypes = fanTypes,
                Rpm = readings,
                RpmHighNibbles = new byte[] { 0xA, 0x3, 0x2, 0x6 },
            },
            echo);
    }

    private static readonly byte[] SpeedTaken = { 0x13, 0 };

    private sealed class Rig {
        public FakeDeviceTransport Transport { get; } = new FakeDeviceTransport();

        public FakeClock Clock { get; } = new FakeClock();

        public FakeLogger Logger { get; } = new FakeLogger();

        public WirelessProcessState State { get; } = new WirelessProcessState();

        public List<FlexReceiverChange> Changes { get; } = new List<FlexReceiverChange>();

        /// <summary>A receiver identified and settled, as the plugin builds one.</summary>
        public FlexReceiverController Build(FlexReceiverFamily family = FlexReceiverFamily.TlFlex, int index = 0, LogBudgets? budgets = null) {
            FlexReceiverController controller = Identify(family, index, budgets);
            controller.SettleOwnership();
            return controller;
        }

        /// <summary>A receiver identified but not yet settled: what a scan has while it waits for the wireless pair.</summary>
        public FlexReceiverController Identify(FlexReceiverFamily family = FlexReceiverFamily.TlFlex, int index = 0, LogBudgets? budgets = null) {
            var controller = new FlexReceiverController(index, Transport, family, Clock, Logger, State, budgets);
            controller.Changed += (_, change) => Changes.Add(change);
            return controller;
        }

        /// <summary>A receiver that answers every status request the same way, and takes every speed.</summary>
        public void Answer(byte[] status) {
            Transport.ReadReplies.Clear();
            Transport.ReplyFor = written => written[0] == 0x12 ? status : SpeedTaken;
        }

        public void RadioTakes() => State.RecordBoundDevices(RadioOwner, new[] { MacText });

        /// <summary>The log without the build's one dump of the first status reply, which has its own test.</summary>
        public List<string> Lines => Logger.Messages.Where(m => !m.Contains(" status reply: ", StringComparison.Ordinal)).ToList();

        public void RadioLetsGo() => State.ForgetBoundDevices(RadioOwner);
    }

    private static Rig NewRig(byte[] status) {
        var rig = new Rig();
        rig.Answer(status);
        return rig;
    }

    [Fact]
    public void Constructor_ReadsTheStatusOnce_AndKeysTheSensorsOnTheAddress_AsTheWirelessControllerDoes() {
        Rig rig = NewRig(Status(2, 1200, 1150));

        FlexReceiverController controller = rig.Build();

        Assert.Equal(new[] { FlexReceiverProtocol.EncodeStatusRequest() }, rig.Transport.Writes);
        Assert.Equal(1, rig.Transport.InterruptReadCount);
        Assert.Equal(MacText, controller.MacText);
        Assert.Equal(2, controller.FanCount);
        Assert.False(controller.IsLeftToWireless);
        Assert.True(controller.IsDrivingChain);
        Assert.Equal(1, controller.ChannelCount);
        Assert.True(controller.IsChannelPopulated(0));
        Assert.Equal(2, controller.FanSpeedCount);

        ChannelDescriptor control = controller.Describe(0);
        Assert.Equal("LianLi/wa1b2c3d4e5f6/ctl", control.ControlId);
        Assert.Equal("Lian Li UNI FAN TL FLEX USB d4e5f6", control.ControlName);
        Assert.Equal("LianLi/wa1b2c3d4e5f6/f0/fan", control.RpmId);
        Assert.Equal("Lian Li UNI FAN TL FLEX USB d4e5f6 Fan 1 RPM", control.RpmName);
        Assert.Equal("LianLi/wa1b2c3d4e5f6/f1/fan", controller.DescribeFanSpeed(1).Id);
        Assert.Equal("Lian Li UNI FAN TL FLEX USB d4e5f6 Fan 2 RPM", controller.DescribeFanSpeed(1).Name);
        Assert.Equal(1200f, controller.GetRpm(0));
        Assert.Equal(1150f, controller.GetFanSpeed(1));
        Assert.Null(controller.GetFanSpeed(2)); // not a registered reading
        Assert.Equal(
            new[] { "LianLi/wa1b2c3d4e5f6/ctl", "LianLi/wa1b2c3d4e5f6/f0/fan", "LianLi/wa1b2c3d4e5f6/f1/fan" },
            controller.DrivenSensorIds);
    }

    // The build identifies the receiver and reads its fans; whose the chain is waits for the plan.
    [Fact]
    public void Constructor_IdentifiesTheReceiver_ButGivesTheChainNoSensorsUntilOwnershipIsSettled() {
        Rig rig = NewRig(Status(2, 1200, 1150));

        FlexReceiverController controller = rig.Identify();

        Assert.Equal(MacText, controller.MacText);
        Assert.Equal(2, controller.FanCount);
        Assert.True(controller.IsDrivingChain);
        Assert.Equal(0, controller.ChannelCount);
        Assert.Equal(0, controller.FanSpeedCount);
        Assert.Empty(controller.DrivenSensorIds);

        rig.RadioTakes();
        controller.SettleOwnership();
        Assert.Equal(0, controller.ChannelCount);
        Assert.Contains(
            "F0:a1b2c3d4e5f6 is bound to the L-Wireless controller's master, which drives it; left to the radio, with no sensors of its own",
            rig.Logger.Messages);
    }

    [Theory]
    [InlineData("TlFlexLcd", "Lian Li UNI FAN TL FLEX LCD USB d4e5f6")]
    [InlineData("SlInfinityFlexLcd", "Lian Li UNI FAN SL-INF FLEX LCD USB d4e5f6")]
    [InlineData("P28V2", "Lian Li UNI FAN P28 V2 USB d4e5f6")]
    public void Constructor_NamesTheChainForItsProduct(string familyName, string expected) {
        Rig rig = NewRig(Status(1, 900));
        var family = Enum.Parse<FlexReceiverFamily>(familyName);

        Assert.Equal(expected, rig.Build(family).Describe(0).ControlName);
    }

    [Fact]
    public void Constructor_RefusesAReplyThatIsNotTheStatus() {
        var rig = new Rig();
        rig.Transport.ReadReplies.Enqueue(new byte[] { 0x13, 0 });
        IOException wrongEcho = Assert.Throws<IOException>(() => rig.Build());
        Assert.Equal("the receiver answered the status request with no address, not its status", wrongEcho.Message);

        // Nothing queued: the fake answers zeros, as L-Connect's own read returns for a reply
        // that timed out, and the address is all zeros, which UsbRecevierController.StatusFailReason
        // refuses too. The real transport throws DeviceReplyMissingException ("returned no data")
        // from Read instead, which fails the build the same way.
        Assert.Equal(
            "the receiver answered the status request with no address, not its status",
            Assert.Throws<IOException>(() => rig.Build()).Message);

        // A build that fails is tried again as a new controller, so it logs nothing of its own.
        Assert.Empty(rig.Logger.Messages);
    }

    // UsbRecevierController.SetStatus takes a status that does not echo the command at the first
    // read as at every other, and warns once; so does the plugin, once a second read at the build has
    // named the same receiver.
    [Fact]
    public void Constructor_TakesAStatusThatDoesNotEchoTheCommand_AsSetStatusDoes_AndSaysSoOnce() {
        Rig rig = NewRig(Status(Mac, new byte[] { 51, 51, 0, 0 }, 2, 0x00, 900, 910));

        FlexReceiverController controller = rig.Build();
        controller.PollRpm();
        controller.PollRpm();

        Assert.Equal(MacText, controller.MacText);
        Assert.Equal(910f, controller.GetFanSpeed(1));
        Assert.Equal(
            new[] {
                "F0:a1b2c3d4e5f6 answers the status request with 00 a1 b2 c3 d4 e5 f6 11 22 33 44 55 66, not its echo; taken, as L-Connect 2.2.1 takes it (said once)",
            },
            rig.Lines);
    }

    // The build itself says it, before any poll.
    [Fact]
    public void Constructor_SaysAtTheBuild_ThatTheStatusDoesNotEchoTheCommand() {
        Rig rig = NewRig(Status(Mac, new byte[] { 51, 51, 0, 0 }, 2, 0x00, 900, 910));

        rig.Build();

        Assert.Single(rig.Logger.Messages, m => m.Contains("not its echo", StringComparison.Ordinal));
    }

    // At the build no address is known yet, so a non-echo reply is a stray packet unless the status
    // asked for again at once names the same receiver: one that does not fails that attempt, and the
    // build fails once all three have, to be retried as a new controller, with nothing logged for it.
    [Fact]
    public void Constructor_RefusesAStatusThatDoesNotEchoTheCommand_WhenTheNextReadDoesNotNameTheSameReceiver() {
        Rig rig = NewRig(Status(2, 800, 810));
        rig.Transport.ReplyFor = null;
        for (int attempt = 0; attempt < 3; attempt++) {
            rig.Transport.ReadReplies.Enqueue(Status(OtherMac, new byte[] { 51, 51, 0, 0 }, 2, 0x00, 1, 1));
            rig.Transport.ReadReplies.Enqueue(Status(Mac, new byte[] { 51, 51, 0, 0 }, 2, 0x12, 1, 1));
        }

        IOException refused = Assert.Throws<IOException>(() => rig.Build());

        Assert.Equal("the receiver answered the status request without its echo, and did not name the same receiver again; not taken as its status", refused.Message);
        Assert.Equal(6, rig.Transport.Writes.Count(w => w[0] == 0x12));
        Assert.Empty(rig.Logger.Messages);
    }

    // The second reply at the build may itself be the echoing status: it is what the receiver is taken as.
    [Fact]
    public void Constructor_TakesTheSecondReply_WhenItNamesTheSameReceiver() {
        Rig rig = NewRig(Status(2, 800, 810));
        rig.Transport.ReplyFor = null;
        rig.Transport.ReadReplies.Enqueue(Status(Mac, new byte[] { 51, 51, 0, 0 }, 2, 0x00, 1, 1));
        rig.Transport.ReadReplies.Enqueue(Status(Mac, new byte[] { 51, 51, 0, 0 }, 2, 0x12, 700, 710));

        FlexReceiverController controller = rig.Build();

        Assert.Equal(MacText, controller.MacText);
        Assert.Empty(rig.Lines); // the reply taken echoed
    }

    // Once the address is known, a status that does not echo the command but names it is taken,
    // as UsbRecevierController.SetStatus takes it, and said once.
    [Fact]
    public void PollRpm_TakesAStatusThatDoesNotEchoTheCommand_WhenItNamesThisReceiver_AndSaysSoOnce() {
        Rig rig = NewRig(Status(2, 800, 810));
        FlexReceiverController controller = rig.Build();

        rig.Answer(Status(Mac, new byte[] { 51, 51, 0, 0 }, 2, 0x00, 820, 830));
        controller.PollRpm();
        controller.PollRpm();
        Assert.Equal(830f, controller.GetFanSpeed(1));
        Assert.Single(rig.Logger.Messages, m => m.Contains("not its echo", StringComparison.Ordinal));
        Assert.Equal(2, rig.Transport.Writes.Count(w => w[0] == 0x12) - 1); // one request per poll
    }

    // A non-echo reply naming another address may be a stray reply: the status is asked for again
    // at once, and the read refused when the second reply does not name that address too. The
    // message is fixed text, whatever the replies carried, so the worker logs it once; the first
    // refused reply's bytes are logged once on their own.
    [Fact]
    public void PollRpm_RefusesAStatusThatDoesNotEchoTheCommand_NamingAnotherReceiver_WhenTheNextReadDoesNotNameItToo() {
        Rig rig = NewRig(Status(2, 800, 810));
        FlexReceiverController controller = rig.Build();
        rig.Transport.Clear();
        const string refused = "the receiver answered the status request without its echo, naming another receiver, and did not name it again; not taken as its status";

        rig.Transport.ReadReplies.Enqueue(Status(OtherMac, new byte[] { 51, 51, 0, 0 }, 2, 0x45, 1, 1));
        rig.Transport.ReadReplies.Enqueue(Status(Mac, new byte[] { 51, 51, 0, 0 }, 2, 0x00, 1, 1));
        Assert.Equal(refused, Assert.Throws<IOException>(controller.PollRpm).Message);
        Assert.Equal(2, rig.Transport.Writes.Count);

        rig.Transport.ReadReplies.Enqueue(Status(new byte[] { 1, 2, 3, 4, 5, 6 }, new byte[] { 51, 51, 0, 0 }, 2, 0x44, 1, 1));
        rig.Transport.ReadReplies.Enqueue(new byte[] { 0x12 });
        Assert.Equal(refused, Assert.Throws<IOException>(controller.PollRpm).Message);

        Assert.Equal(810f, controller.GetFanSpeed(1));
        Assert.True(controller.IsDrivingChain);
        Assert.Empty(rig.Changes);
        Assert.Equal(
            new[] {
                "F0:a1b2c3d4e5f6: a status reply was refused (" + refused + "); it began 45 a1 b2 c3 d4 e5 00 11 22 33 44 55 66 (said once)",
            },
            rig.Lines);
    }

    // Two non-echo replies naming the same other address are that receiver's: the path is given
    // up as it is for an echoing one (two receivers swapped between ports while the host slept).
    [Fact]
    public void PollRpm_TakesAnotherReceiverThatDoesNotEchoTheCommand_WhenTheNextReadNamesItToo() {
        Rig rig = NewRig(Status(2, 800, 810));
        FlexReceiverController controller = rig.Build();
        rig.Transport.Clear();

        rig.Answer(Status(OtherMac, new byte[] { 51, 51, 0, 0 }, 2, 0x00, 1, 1));
        rig.Transport.Generation = 1;
        controller.PollRpm();

        Assert.Equal(2, rig.Transport.Writes.Count);
        Assert.Equal(new[] { FlexReceiverChange.AnotherReceiverAnswered }, rig.Changes);
        Assert.False(controller.IsDrivingChain);
        Assert.Null(controller.GetFanSpeed(0));
        Assert.DoesNotContain(rig.Logger.Messages, m => m.Contains("not its echo", StringComparison.Ordinal));
    }

    // A reply with no address after the build is refused with the same fixed message, and its
    // bytes are logged once.
    [Fact]
    public void PollRpm_RefusesAReplyWithNoAddress_AndLogsItsBytesOnce() {
        Rig rig = NewRig(Status(2, 800, 810));
        FlexReceiverController controller = rig.Build();

        rig.Transport.ReadReplies.Enqueue(new byte[] { 0x12, 0, 0, 0, 0, 0, 0, 9 });
        Assert.Equal(
            "the receiver answered the status request with no address, not its status",
            Assert.Throws<IOException>(controller.PollRpm).Message);
        rig.Transport.ReadReplies.Enqueue(new byte[] { 0x13 });
        Assert.Throws<IOException>(controller.PollRpm);

        Assert.Equal(
            new[] {
                "F0:a1b2c3d4e5f6: a status reply was refused (the receiver answered the status request with no address, not its status); it began 12 00 00 00 00 00 00 09 00 00 00 00 00 (said once)",
            },
            rig.Lines);
    }

    [Fact]
    public void Constructor_WithNoFanReported_HasNoSensors_AndGainsThemWhenOneIs() {
        Rig rig = NewRig(Status(0));
        FlexReceiverController controller = rig.Build();
        Assert.Equal(0, controller.ChannelCount);
        Assert.Equal(0, controller.FanSpeedCount);
        Assert.Null(controller.GetRpm(0));

        controller.SetTarget(0, 50);
        controller.ApplyPending(); // a chain without fans is never written
        Assert.DoesNotContain(rig.Transport.Writes, w => w[0] == 0x13);

        rig.Answer(Status(2, 800, 810));
        controller.PollRpm();

        Assert.Equal(1, controller.ChannelCount);
        Assert.Equal(2, controller.FanSpeedCount);
        Assert.Equal(810f, controller.GetFanSpeed(1));
        Assert.Equal(new[] { FlexReceiverChange.FanReported }, rig.Changes);

        controller.PollRpm();
        Assert.Single(rig.Changes); // nothing new
    }

    [Fact]
    public void ForgetReadings_ReadsNothing_UntilTheNextStatusRead() {
        Rig rig = NewRig(Status(0));
        FlexReceiverController controller = rig.Build();
        rig.Answer(Status(2, 800, 810));
        controller.PollRpm();

        controller.ForgetReadings();
        Assert.Null(controller.GetFanSpeed(0));
        Assert.Null(controller.GetRpm(0));

        rig.Answer(Status(2, 820, 830));
        controller.PollRpm();
        Assert.Equal(830f, controller.GetFanSpeed(1));
    }

    [Fact]
    public void PollRpm_WithNobodyListening_StillAddsTheSensors() {
        Rig rig = NewRig(Status(0));
        var controller = new FlexReceiverController(0, rig.Transport, FlexReceiverFamily.TlFlex, rig.Clock, rig.Logger, rig.State);
        controller.SettleOwnership();

        rig.Answer(Status(1, 700));
        controller.PollRpm();

        Assert.Equal(1, controller.ChannelCount);
        Assert.Equal(700f, controller.GetRpm(0));
    }

    [Fact]
    public void Constructor_WhenTheWirelessControllerHasTheChain_LeavesItToTheRadio_WithNoSensors() {
        Rig rig = NewRig(Status(2, 1200, 1150));
        rig.RadioTakes();

        FlexReceiverController controller = rig.Build();

        Assert.True(controller.IsLeftToWireless);
        Assert.False(controller.IsDrivingChain);
        Assert.Equal(0, controller.ChannelCount);
        Assert.Equal(0, controller.FanSpeedCount);
        Assert.Contains(
            "F0:a1b2c3d4e5f6 is bound to the L-Wireless controller's master, which drives it; left to the radio, with no sensors of its own",
            rig.Logger.Messages);

        controller.SetTarget(0, 50);
        controller.ApplyPending();
        controller.PollRpm();

        Assert.DoesNotContain(rig.Transport.Writes, w => w[0] == 0x13);
        Assert.Equal(2, rig.Transport.Writes.Count(w => w[0] == 0x12)); // the build's read and the poll
        Assert.Empty(rig.Changes);
        Assert.Null(controller.GetRpm(0)); // no registered reading to publish to
    }

    [Fact]
    public void ApplyPending_SendsTheFamilysPwmOncePerFan_TakesTheReply_AndLogsTheChange() {
        Rig rig = NewRig(Status(3, 1000, 1000, 1000));
        FlexReceiverController controller = rig.Build();
        rig.Transport.Clear();

        controller.SetTarget(0, 50);
        controller.ApplyPending();

        Assert.Equal(new[] { FlexReceiverProtocol.EncodeSpeed(new byte[] { 128, 128, 128 }) }, rig.Transport.Writes);
        Assert.Equal(1, rig.Transport.InterruptReadCount);
        Assert.Contains("Set F0:a1b2c3d4e5f6 = 50% (PWM 128, 128, 128 to 3 fan(s))", rig.Logger.Messages);
    }

    // The duty is kept in the shared state, keyed on the chain's address: one the host gave to
    // the chain's other controller, or to a stand-in's control, is sent all the same.
    [Fact]
    public void ApplyPending_SendsTheDutyKeptForTheChainInTheSharedState_WhoeverPutItThere() {
        Rig rig = NewRig(Status(2, 1000, 1000));
        FlexReceiverController controller = rig.Build();
        rig.Transport.Clear();

        rig.State.SetChainTarget(MacText, 60);
        controller.ApplyPending();
        Assert.Equal(new byte[] { 0x13, 153, 153 }, rig.Transport.Writes.Single().Take(3));

        controller.SetTarget(0, 70);
        Assert.Equal(70, rig.State.ChainTarget(MacText));
        controller.ReleaseChannel(0);
        Assert.Equal(-1, rig.State.ChainTarget(MacText));
    }

    // As of L-Connect 2.2.1: TL FLEX LCD sends 0 as 1% (PWM 3) and floors at 10%; plain TL FLEX
    // still sends 0 as 5% (PWM 13).
    [Theory]
    [InlineData("SlInfinityFlexLcd", 5, 26)]
    [InlineData("P28V2", 0, 3)]
    [InlineData("TlFlexLcd", 0, 3)]
    [InlineData("TlFlexLcd", 5, 26)]
    [InlineData("TlFlex", 0, 13)]
    public void ApplyPending_UsesTheFamilysDutyRule(string familyName, int duty, int pwm) {
        Rig rig = NewRig(Status(1, 500));
        FlexReceiverController controller = rig.Build(Enum.Parse<FlexReceiverFamily>(familyName));

        controller.SetTarget(0, duty);
        controller.ApplyPending();

        Assert.Equal(new byte[] { 0x13, (byte)pwm, 0 }, rig.Transport.Writes[1].Take(3));
    }

    // SLINFFlexLCDController.pushFanRPMToHardware sends a 0 as 1% to a slot whose fan has a screen
    // and 5% to any other, read from the last status record's fan types.
    [Fact]
    public void ApplyPending_StopsAnSlInfinityFlexLcdChain_ScreenFansAtOnePercentAndPlainFansAtFive() {
        Rig rig = NewRig(Status(Mac, new byte[] { 43, 45, 48, 0 }, 3, 0x12, 900, 900, 900));
        FlexReceiverController controller = rig.Build(FlexReceiverFamily.SlInfinityFlexLcd);

        controller.SetTarget(0, 0);
        controller.ApplyPending();

        Assert.Equal(new byte[] { 0x13, 3, 13, 3, 0 }, rig.Transport.Writes[1].Take(5));
        Assert.Contains("Set F0:a1b2c3d4e5f6 = 0% (PWM 3, 13, 3 to 3 fan(s))", rig.Logger.Messages);
    }

    [Fact]
    public void ApplyPending_UnassignedTarget_WritesNothing() {
        Rig rig = NewRig(Status(2, 1, 1));
        FlexReceiverController controller = rig.Build();
        rig.Transport.Clear();

        controller.ApplyPending();

        Assert.Empty(rig.Transport.Writes);
    }

    [Fact]
    public void ApplyPending_ResendsOnTheKeepaliveInterval_WithoutLoggingTheResend() {
        Rig rig = NewRig(Status(2, 1, 1));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 40);
        controller.ApplyPending();
        rig.Transport.Clear();

        rig.Clock.Advance(TimeSpan.FromSeconds(14));
        controller.ApplyPending();
        Assert.Empty(rig.Transport.Writes);

        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        controller.ApplyPending();
        Assert.Single(rig.Transport.Writes);
        Assert.Single(rig.Logger.Messages, m => m.StartsWith("Set F0:", StringComparison.Ordinal));
    }

    [Fact]
    public void ReleaseChannel_StopsTheResend() {
        Rig rig = NewRig(Status(2, 1, 1));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 40);
        controller.ApplyPending();
        controller.ReleaseChannel(0);
        rig.Transport.Clear();

        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        controller.ApplyPending();

        Assert.Empty(rig.Transport.Writes);
    }

    [Fact]
    public void ApplyPending_ARefusedOrForeignReply_Throws_AndTheDutyGoesOutAgainNextTick() {
        Rig rig = NewRig(Status(2, 1, 1));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 40);

        rig.Transport.ReplyFor = _ => new byte[] { 0x13, 1 };
        IOException refused = Assert.Throws<IOException>(controller.ApplyPending);
        Assert.Equal("a1b2c3d4e5f6 refused the speed write", refused.Message);
        Assert.Contains("F0:a1b2c3d4e5f6 refused a speed write with reply 13 01 (said once)", rig.Logger.Messages);

        rig.Transport.ReplyFor = _ => new byte[] { 0x12, 0 };
        Assert.Equal("a1b2c3d4e5f6 refused the speed write", Assert.Throws<IOException>(controller.ApplyPending).Message);

        rig.Transport.ReplyFor = _ => SpeedTaken;
        controller.ApplyPending();
        Assert.Equal(3, rig.Transport.Writes.Count(w => w[0] == 0x13));
        Assert.Single(rig.Logger.Messages, m => m.StartsWith("Set F0:", StringComparison.Ordinal));
    }

    // After a reopen the device on the path is identified first - the status read - and only then
    // is the registered work replayed and the duty re-sent, at once.
    [Fact]
    public void ApplyPending_AfterTheTransportReopened_IdentifiesTheReceiver_ReplaysTheRegisteredWork_ThenResendsTheDutyNow() {
        Rig rig = NewRig(Status(2, 1, 1));
        FlexReceiverController controller = rig.Build();
        int replayedAt = -1;
        controller.ReplayOnReconnect(() => {
            replayedAt = rig.Transport.Writes.Count;
            return true;
        });
        controller.SetTarget(0, 40);
        controller.ApplyPending();
        rig.Transport.Clear();

        rig.Transport.Generation = 1;
        Assert.False(controller.IsDrivingChain); // not until the device on the path has answered as this receiver
        controller.ApplyPending();

        Assert.Equal(1, replayedAt); // after the status read, before the speed
        Assert.Equal(new[] { (byte)0x12, (byte)0x13 }, rig.Transport.Writes.Select(w => w[0]));
        Assert.True(controller.IsDrivingChain);
        Assert.Contains("F0:a1b2c3d4e5f6 reconnected and answers as the same receiver (transport generation 1)", rig.Logger.Messages);
        Assert.Contains("F0:a1b2c3d4e5f6 duty re-sent after the reconnect", rig.Logger.Messages);

        controller.ApplyPending();
        Assert.Equal(2, rig.Transport.Writes.Count); // the generation is recorded; no second identification or replay
    }

    // A reconnect found by the poll's status read replays the registered work there, not a tick later.
    [Fact]
    public void PollRpm_AfterTheTransportReopened_ReplaysTheRegisteredWork() {
        Rig rig = NewRig(Status(2, 1, 1));
        FlexReceiverController controller = rig.Build();
        int replays = 0;
        controller.ReplayOnReconnect(() => {
            replays++;
            return true;
        });

        rig.Transport.Generation = 1;
        controller.PollRpm();

        Assert.Equal(1, replays);
    }

    // The duty is re-sent after a reconnect whatever it is, a duty of 2% included.
    [Fact]
    public void ApplyPending_AfterAReopen_ResendsEveryDuty() {
        Rig rig = NewRig(Status(2, 1, 1));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 2);
        controller.ApplyPending();
        rig.Transport.Clear();

        rig.Transport.Generation = 1;
        controller.ApplyPending();

        Assert.Single(rig.Transport.Writes, w => w[0] == 0x13);
    }

    // 0% is a duty like any other: only the chain's first duty is logged, even when it was 0%.
    [Fact]
    public void ApplyPending_AChangeFromAFirstDutyOfZero_IsNotLoggedAgain() {
        Rig rig = NewRig(Status(3, 1000, 1000, 1000));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 0);
        controller.ApplyPending();
        controller.SetTarget(0, 60);
        controller.ApplyPending();

        Assert.Single(rig.Logger.Messages, m => m.StartsWith("Set F0:a1b2c3d4e5f6 = ", StringComparison.Ordinal));
    }

    // Registered work that reports failure on the reopened path stays owed, and is tried again on
    // the identified path with the keepalive re-send, until it reports itself done; the duty is
    // not held up by it.
    [Fact]
    public void ApplyPending_AfterAReopen_RegisteredWorkThatReportsFailure_IsTriedAgainOnTheKeepaliveInterval() {
        Rig rig = NewRig(Status(2, 1, 1));
        FlexReceiverController controller = rig.Build();
        int replays = 0;
        controller.ReplayOnReconnect(() => ++replays >= 2);
        controller.SetTarget(0, 40);
        controller.ApplyPending();
        rig.Transport.Clear();

        rig.Transport.Generation = 1;
        controller.ApplyPending();
        Assert.Equal(1, replays);
        Assert.Equal(new[] { (byte)0x12, (byte)0x13 }, rig.Transport.Writes.Select(w => w[0]));

        controller.ApplyPending();
        Assert.Equal(1, replays);
        rig.Clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        Assert.Equal(2, replays);
        rig.Clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        Assert.Equal(2, replays);
    }

    [Fact]
    public void ApplyPending_AfterAReopen_WithNoReplayRegistered_ResendsTheDuty() {
        Rig rig = NewRig(Status(2, 1, 1));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 40);
        controller.ApplyPending();
        rig.Transport.Clear();

        rig.Transport.Generation = 1;
        controller.ApplyPending();

        Assert.Single(rig.Transport.Writes, w => w[0] == 0x13);
    }

    // The radio took the chain during the outage: the first good tick after it identifies the
    // receiver and sends nothing, and says nothing about a re-send that did not happen.
    [Fact]
    public void ApplyPending_AfterAReopen_WithTheChainNowTheRadios_IdentifiesTheReceiver_AndSendsNothing() {
        Rig rig = NewRig(Status(2, 1, 1));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 40);
        controller.ApplyPending();
        rig.Transport.Clear();

        rig.RadioTakes();
        rig.Transport.Generation = 1;
        controller.ApplyPending();

        Assert.Equal(new[] { (byte)0x12 }, rig.Transport.Writes.Select(w => w[0]));
        Assert.Contains("F0:a1b2c3d4e5f6 reconnected and answers as the same receiver (transport generation 1)", rig.Logger.Messages);
        Assert.DoesNotContain(rig.Logger.Messages, m => m.Contains("re-sent"));

        // Let go again later: the poll notices, and the duty that was due goes out then.
        rig.RadioLetsGo();
        controller.PollRpm();
        controller.ApplyPending();
        Assert.Single(rig.Transport.Writes, w => w[0] == 0x13);
        Assert.Contains("F0:a1b2c3d4e5f6 duty re-sent after the reconnect", rig.Logger.Messages);
    }

    // A reopened path that does not answer yet: nothing is sent to it, and the identification is
    // tried again next tick.
    [Fact]
    public void ApplyPending_AfterAReopen_WhoseStatusReadFails_SendsNothingUntilItAnswers() {
        Rig rig = NewRig(Status(2, 1, 1));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 40);
        controller.ApplyPending();
        rig.Transport.Clear();

        rig.Transport.Generation = 1;
        rig.Transport.FailReads = true;
        controller.SetTarget(0, 80);
        Assert.Throws<IOException>(controller.ApplyPending);
        Assert.Throws<IOException>(controller.PollRpm);
        Assert.DoesNotContain(rig.Transport.Writes, w => w[0] == 0x13);
        Assert.Empty(controller.DrivenSensorIds);

        rig.Transport.FailReads = false;
        controller.ApplyPending();
        Assert.Equal(new byte[] { 0x13, 204, 204 }, rig.Transport.Writes.Last().Take(3));
    }

    // The real transport: a status transfer fails while the receiver is unplugged, and the next
    // transfer reopens the path inside its own call. The controller sees the lost handle before
    // that transfer, so the first command on the fresh handle is the status request, and the duty
    // follows only once the same address has answered on it.
    [Fact]
    public void ApplyPending_OverTheRealTransport_IdentifiesTheDeviceOnTheReopenedPath_BeforeItSendsTheDuty() {
        var api = new FakeWinUsbApi();
        var logger = new FakeLogger();
        using WinUsbTransport transport = OpenRealTransport(api, logger);
        api.Replies.Enqueue((Status(2, 1000, 1000), 0));
        using var controller = new FlexReceiverController(0, transport, FlexReceiverFamily.TlFlex, new FakeClock(), logger, new WirelessProcessState());
        controller.SettleOwnership();
        controller.SetTarget(0, 40);
        api.WriteResults.Enqueue((false, 0, 31));
        Assert.Throws<IOException>(controller.PollRpm);
        Assert.Equal(1, transport.Generation);
        Assert.False(controller.IsDrivingChain);
        api.Written.Clear();

        api.Replies.Enqueue((Status(2, 1000, 1000), 0));
        api.Replies.Enqueue((SpeedTaken, 0));
        controller.ApplyPending();

        Assert.Equal(new[] { (byte)0x12, (byte)0x13 }, api.Written.Select(w => w[0]));
        Assert.Equal(new byte[] { 0x13, 0x66, 0x66, 0 }, api.Written[1].Take(4));
        Assert.Equal("WritePipe interface1 0x01 64", api.Calls.Last(call => call.StartsWith("WritePipe", StringComparison.Ordinal)));
        Assert.True(controller.IsDrivingChain);
        Assert.Contains("F0:a1b2c3d4e5f6 reconnected and answers as the same receiver (transport generation 1)", logger.Messages);
    }

    // The same, with another receiver on the path after the reopen: it is asked who it is and
    // sent nothing else, whatever duty was due.
    [Fact]
    public void ApplyPending_OverTheRealTransport_SendsAnotherReceiverOnTheReopenedPathNothingButTheStatusRequest() {
        var api = new FakeWinUsbApi();
        var logger = new FakeLogger();
        using WinUsbTransport transport = OpenRealTransport(api, logger);
        api.Replies.Enqueue((Status(2, 1000, 1000), 0));
        using var controller = new FlexReceiverController(0, transport, FlexReceiverFamily.TlFlex, new FakeClock(), logger, new WirelessProcessState());
        controller.SettleOwnership();
        controller.SetTarget(0, 40);
        api.WriteResults.Enqueue((false, 0, 31));
        Assert.Throws<IOException>(controller.PollRpm);
        api.Written.Clear();

        api.Replies.Enqueue((Status(OtherMac, 2, 900, 900), 0));
        controller.ApplyPending();
        controller.ApplyPending();
        controller.PollRpm();

        Assert.Equal((byte)0x12, Assert.Single(api.Written)[0]);
        Assert.False(controller.IsDrivingChain);
        Assert.Contains(logger.Messages, m => m.Contains("now answers as a1b2c3d4e500"));
    }

    private static WinUsbTransport OpenRealTransport(FakeWinUsbApi api, FakeLogger logger) {
        var calls = new FakeDeviceCallRunner();
        return WinUsbTransport.Open(
            @"\\?\usb#vid_43a8&pid_0101#8&3&0&2#{guid}",
            WinUsbPipePolicy.FlexReceiver,
            logger,
            api,
            new DeviceCallGate(calls, new FakeDeviceCallClock(), logger),
            new FakeTransferDelay(),
            System.Threading.CancellationToken.None);
    }

    [Fact]
    public void PollRpm_PublishesEveryRegisteredReading_AndKeepsAReadingWhoseFanIsGone() {
        Rig rig = NewRig(Status(3, 1000, 1100, 1200));
        FlexReceiverController controller = rig.Build();

        rig.Answer(Status(2, 1010, 1110, 0));
        controller.PollRpm();

        Assert.Equal(2, controller.FanCount);
        Assert.Equal(3, controller.FanSpeedCount); // append-only
        Assert.Equal(1010f, controller.GetFanSpeed(0));
        Assert.Equal(1110f, controller.GetFanSpeed(1));
        Assert.Equal(0f, controller.GetFanSpeed(2)); // reported stopped, not unheard
        Assert.Empty(rig.Changes);
    }

    // The path carries another receiver now (two swapped between ports while the host slept):
    // said once, reported once so the plugin can plan the path again, the readings are not the
    // chain's any more, and nothing is ever sent on the path again - not the duty the host set,
    // not a keepalive, not after a further reopen.
    [Fact]
    public void PollRpm_WhenAnotherReceiverAnswers_GivesThePathUp_AndNeverWritesToItAgain() {
        Rig rig = NewRig(Status(2, 1000, 1000));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 40);
        controller.ApplyPending();
        rig.Transport.Clear();

        rig.Answer(Status(OtherMac, 2, 900, 900));
        rig.Transport.Generation = 1;
        controller.PollRpm();

        Assert.Equal(new[] { FlexReceiverChange.AnotherReceiverAnswered }, rig.Changes);
        Assert.Contains(
            "F0:a1b2c3d4e5f6: the receiver on its path now answers as a1b2c3d4e500; nothing more is sent on it, and a refresh is asked for to plan it again",
            rig.Logger.Messages);
        Assert.False(controller.IsDrivingChain);
        Assert.Empty(controller.DrivenSensorIds);
        Assert.Null(controller.GetRpm(0));
        Assert.Null(controller.GetFanSpeed(0));
        Assert.Null(controller.GetFanSpeed(1));
        Assert.Equal(1, controller.ChannelCount); // the sensors stay registered, reading nothing

        controller.SetTarget(0, 80);
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        controller.ApplyPending();
        controller.PollRpm();
        rig.Transport.Generation = 2;
        controller.ApplyPending();
        controller.PollRpm();

        Assert.Single(rig.Transport.Writes); // the one status request that found the other receiver
        Assert.Single(rig.Changes);
    }

    [Fact]
    public void PollRpm_WhenAnotherReceiverAnswers_WithNobodyListening_StillGivesThePathUp() {
        Rig rig = NewRig(Status(2, 1000, 1000));
        var controller = new FlexReceiverController(0, rig.Transport, FlexReceiverFamily.TlFlex, rig.Clock, rig.Logger, rig.State);
        controller.SettleOwnership();

        rig.Answer(Status(OtherMac, 2, 900, 900));
        controller.PollRpm();

        Assert.False(controller.IsDrivingChain);
        Assert.Null(controller.GetRpm(0));
    }

    [Fact]
    public void ApplyPending_WhenAnotherReceiverAnswersTheIdentification_WritesNothing() {
        Rig rig = NewRig(Status(2, 1000, 1000));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 40);
        controller.ApplyPending();
        rig.Transport.Clear();

        rig.Answer(Status(OtherMac, 2, 900, 900));
        rig.Transport.Generation = 1;
        controller.ApplyPending();

        Assert.Equal(new[] { (byte)0x12 }, rig.Transport.Writes.Select(w => w[0]));
        Assert.Equal(new[] { FlexReceiverChange.AnotherReceiverAnswered }, rig.Changes);
    }

    // A receiver that answers every speed with a reply whose second byte counts up, all day, through
    // the worker's loop: the refusal's text is fixed and its bytes are said once for the process, so
    // the run writes one failure line, not one a tick.
    [Fact]
    public void LogVolume_ADayOfSpeedRepliesWhoseBytesChangeEveryTick_WritesTheRefusalOnce() {
        Rig rig = NewRig(Status(2, 1, 1));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 40);
        byte counter = 0;
        byte[] status = Status(2, 1, 1);
        rig.Transport.ReplyFor = written => written[0] == 0x12 ? status : new byte[] { 0x13, ++counter == 0 ? (byte)1 : counter };
        using var loop = new ControllerLoop(0, controller, rig.Logger, 1000, rig.Clock);

        LongRun.Run(loop, rig.Clock, LongRun.Day);

        Assert.Equal(
            new[] {
                "F0:a1b2c3d4e5f6 refused a speed write with reply 13 01 (said once)",
                "apply err C0: a1b2c3d4e5f6 refused the speed write",
            },
            rig.Lines.Where(m => !m.StartsWith("Set F0", StringComparison.Ordinal)));
    }

    // Two receivers in range whose records name this master on one read and another on the next:
    // the chain flips hands every second all day. What a write is decided on follows every read, but
    // the lines saying so are written for the first three flips each way and then not while the flips
    // keep coming (being the radio's is no failure, so nothing is summed up as one), and the plugin is
    // told of the first changes at once and then of none (no refresh per flip) until new hands have
    // held for a minute.
    [Fact]
    public void LogVolume_AChainThatChangesHandsEveryRead_AllDay_WritesThreeLinesEachWay_AndIsReportedAFewTimes() {
        Rig rig = NewRig(Status(2, 1000, 1000));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 40);
        using var loop = new ControllerLoop(0, controller, rig.Logger, 1000, rig.Clock);
        loop.Tick();
        int startup = rig.Logger.Messages.Count;

        LongRun.Run(loop, rig.Clock, LongRun.Day, tick => {
            if (tick % 2 == 0) {
                rig.RadioTakes();
            } else {
                rig.RadioLetsGo();
            }
        });

        IReadOnlyList<string> lines = LongRun.Since(rig.Logger, startup);
        Assert.Equal(3, lines.Count(m => m.EndsWith("is now bound to the L-Wireless controller's master, which drives it; nothing more is sent over USB", StringComparison.Ordinal)));
        Assert.Equal(3, lines.Count(m => m.EndsWith("is no longer bound to the L-Wireless controller's master; driven over USB", StringComparison.Ordinal)));
        Assert.Equal(6, lines.Count);
        FlexReceiverChange[] told = {
            FlexReceiverChange.TakenByRadio, FlexReceiverChange.ReleasedByRadio, FlexReceiverChange.TakenByRadio, FlexReceiverChange.ReleasedByRadio,
        };
        Assert.Equal(told, rig.Changes);

        // The flips stop with the radio holding the chain: once that has held for a minute the plugin
        // is told.
        rig.RadioTakes();
        LongRun.Run(loop, rig.Clock, 59);
        Assert.Equal(told, rig.Changes);
        LongRun.Run(loop, rig.Clock, 2);
        Assert.Equal(told.Append(FlexReceiverChange.TakenByRadio), rig.Changes);
    }

    // The said-once lines are said once for the process, not once for each controller a refresh
    // builds: a receiver that does not echo the status command says so at its first build only.
    [Fact]
    public void TheStatusThatDoesNotEcho_IsSaidOnceForTheProcess_NotAtEveryBuild() {
        Rig rig = NewRig(Status(Mac, new byte[] { 51, 51, 0, 0 }, 2, 0x00, 900, 910));

        for (int build = 0; build < 4; build++) {
            rig.Build();
        }

        Assert.Single(rig.Logger.Messages, m => m.Contains("not its echo", StringComparison.Ordinal));
    }

    [Fact]
    public void PollRpm_WhenTheWirelessControllerTakesTheChain_StopsWriting_AndReportsTheChange() {
        Rig rig = NewRig(Status(2, 1000, 1000));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 40);
        controller.ApplyPending();
        rig.Transport.Clear();

        rig.RadioTakes();
        controller.PollRpm();

        Assert.True(controller.IsLeftToWireless);
        Assert.Equal(new[] { FlexReceiverChange.TakenByRadio }, rig.Changes);
        Assert.Contains(
            "F0:a1b2c3d4e5f6 is now bound to the L-Wireless controller's master, which drives it; nothing more is sent over USB",
            rig.Logger.Messages);
        Assert.Equal(1, controller.ChannelCount); // its sensors stay; only the writes stop
        Assert.Empty(controller.DrivenSensorIds);

        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        controller.ApplyPending();
        controller.PollRpm();
        Assert.DoesNotContain(rig.Transport.Writes, w => w[0] == 0x13);
        Assert.Equal(1000f, controller.GetRpm(0)); // still read from the receiver
        Assert.Single(rig.Changes);
    }

    // The write is decided on the shared state at the moment of the write, not on what the last
    // poll saw: the radio recording the chain between two ticks stops the next tick's write,
    // which the worker runs before the poll.
    [Fact]
    public void ApplyPending_WhenTheRadioTookTheChainSinceTheLastPoll_SendsNothing_EvenBeforeTheNextPoll() {
        Rig rig = NewRig(Status(2, 1000, 1000));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 40);
        controller.ApplyPending();
        rig.Transport.Clear();

        rig.RadioTakes();
        controller.SetTarget(0, 80);
        using var loop = new ControllerLoop(0, controller, rig.Logger, 1000, rig.Clock);
        loop.Tick();

        Assert.DoesNotContain(rig.Transport.Writes, w => w[0] == 0x13);
        Assert.Equal(new[] { FlexReceiverChange.TakenByRadio }, rig.Changes);
    }

    [Fact]
    public void PollRpm_WhenTheWirelessControllerLetsTheChainGo_ResendsTheDutyAtOnce_AndReportsTheChange() {
        Rig rig = NewRig(Status(2, 1000, 1000));
        rig.RadioTakes();
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 40);
        controller.ApplyPending();
        Assert.DoesNotContain(rig.Transport.Writes, w => w[0] == 0x13);

        rig.RadioLetsGo();
        controller.PollRpm();

        Assert.False(controller.IsLeftToWireless);
        Assert.Equal(1, controller.ChannelCount);
        Assert.Equal(2, controller.FanSpeedCount);
        Assert.Equal(new[] { FlexReceiverChange.ReleasedByRadio }, rig.Changes);
        Assert.Contains("F0:a1b2c3d4e5f6 is no longer bound to the L-Wireless controller's master; driven over USB", rig.Logger.Messages);
        Assert.Equal(3, controller.DrivenSensorIds.Count());

        controller.ApplyPending();
        Assert.Single(rig.Transport.Writes, w => w[0] == 0x13);
    }

    [Fact]
    public void PollRpm_AChainHandedBackAfterItsDutyWasWritten_GetsItAgain() {
        Rig rig = NewRig(Status(2, 1000, 1000));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 40);
        controller.ApplyPending();
        rig.RadioTakes();
        controller.PollRpm();
        rig.RadioLetsGo();
        controller.PollRpm();
        rig.Transport.Clear();

        controller.ApplyPending();

        Assert.Single(rig.Transport.Writes); // the unchanged duty, since the radio may have changed the receiver's
        Assert.Equal(new[] { FlexReceiverChange.TakenByRadio, FlexReceiverChange.ReleasedByRadio }, rig.Changes);
    }

    private static byte[] SyncBoxStatus(byte receiver, params int[] rpm) {
        var readings = new int[4];
        Array.Copy(rpm, readings, rpm.Length);
        return FlexReceiverProtocolTests.StatusReply(
            new FakeWirelessRecord(Mac, Master) { FanCountByte = 2, FanTypes = new byte[] { 51, 51, 51, 51 }, Rpm = readings, Receiver = receiver },
            0x12);
    }

    // A receiver on the ARGB sync box's slot (0xF0) is still sent its speed, as v1.1.47 sent it:
    // L-Connect 2.2.1 refuses it a wired speed only while the box it names is connected, which the
    // plugin cannot see. It is read and keeps its sensors, and each change of slot is said once.
    [Fact]
    public void ApplyPending_OnTheSyncBoxSlot_StillSendsTheSpeed_AndSaysEachChangeOfSlotOnce() {
        Rig rig = NewRig(SyncBoxStatus(0xF0, 900, 910));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 40);
        controller.ApplyPending();
        controller.PollRpm();
        controller.PollRpm();

        Assert.Single(rig.Transport.Writes, w => w[0] == 0x13);
        Assert.True(controller.IsDrivingChain);
        Assert.Equal(910f, controller.GetFanSpeed(1));
        Assert.Equal(
            "F0:a1b2c3d4e5f6 reports receiver slot 0xf0, the ARGB sync box's: its speed still goes out over USB, since whether the box is connected cannot be seen (L-Connect 2.2.1 drives it through the box when it is)",
            Assert.Single(rig.Logger.Messages, m => m.Contains("0xf0", StringComparison.Ordinal)));
        Assert.Single(rig.Logger.Messages, m => m.StartsWith("Set F0:a1b2c3d4e5f6 = 40%", StringComparison.Ordinal));

        rig.Answer(SyncBoxStatus(3, 900, 910));
        controller.PollRpm();
        controller.PollRpm();
        Assert.Equal("F0:a1b2c3d4e5f6 no longer reports the ARGB sync box's receiver slot", rig.Logger.Messages[^1]);

        rig.Answer(SyncBoxStatus(0xF0, 900, 910));
        controller.PollRpm();
        controller.SetTarget(0, 60);
        controller.ApplyPending();
        Assert.Equal(2, rig.Transport.Writes.Count(w => w[0] == 0x13));
        Assert.Equal(2, rig.Logger.Messages.Count(m => m.Contains("reports receiver slot 0xf0", StringComparison.Ordinal)));
    }

    // A chain on the sync box's slot when it is settled says so then, before any poll, and says
    // nothing of leaving the slot.
    [Fact]
    public void SettleOwnership_OnTheSyncBoxSlot_SaysSoAtOnce() {
        Rig rig = NewRig(SyncBoxStatus(0xF0, 900, 910));

        rig.Build();

        Assert.Equal(
            "F0:a1b2c3d4e5f6 reports receiver slot 0xf0, the ARGB sync box's: its speed still goes out over USB, since whether the box is connected cannot be seen (L-Connect 2.2.1 drives it through the box when it is)",
            Assert.Single(rig.Logger.Messages, m => m.Contains("sync box", StringComparison.Ordinal)));
    }

    // While the radio has the chain the sync box's slot is not looked at: the radio's chain is not
    // this controller's to say anything about.
    [Fact]
    public void PollRpm_WhileTheRadioHasTheChain_SaysNothingOfTheSyncBox() {
        Rig rig = NewRig(SyncBoxStatus(0xF0, 900, 910));
        rig.RadioTakes();
        FlexReceiverController controller = rig.Build();
        controller.PollRpm();

        Assert.DoesNotContain(rig.Logger.Messages, m => m.Contains("sync box", StringComparison.Ordinal));
    }

    // The status that identifies the receiver after a reopen is the chain's from then on: the speed
    // sent straight after it is built from the fan types and count it reports, not the ones before.
    [Fact]
    public void ApplyPending_AfterAReopen_BuildsTheSpeedFromTheStatusThatIdentifiedTheReceiver() {
        Rig rig = NewRig(Status(Mac, new byte[] { 43, 43, 0, 0 }, 2, 0x12, 900, 900));
        FlexReceiverController controller = rig.Build(FlexReceiverFamily.SlInfinityFlexLcd);
        controller.SetTarget(0, 0);
        controller.ApplyPending();
        Assert.Equal(new byte[] { 0x13, 3, 3, 0 }, rig.Transport.Writes[^1].Take(4));

        rig.Answer(Status(Mac, new byte[] { 45, 43, 45, 0 }, 3, 0x12, 900, 900, 900));
        rig.Transport.Generation = 1;
        controller.ApplyPending();

        Assert.Equal(new byte[] { 0x13, 13, 3, 13, 0 }, rig.Transport.Writes[^1].Take(5));
        Assert.Equal(3, controller.FanCount);
    }

    [Fact]
    public void LogVolume_ADayOfStatusRepliesThatDoNotEcho_ButNameThisReceiver_WritesNothingAfterTheBuild() {
        Rig rig = NewRig(Status(Mac, new byte[] { 51, 51, 0, 0 }, 2, 0x00, 1200, 1150));
        FlexReceiverController controller = rig.Build();
        using var loop = new ControllerLoop(0, controller, rig.Logger, 1000, rig.Clock);
        controller.SetTarget(0, 50);
        loop.Tick();
        int startup = rig.Logger.Messages.Count;

        LongRun.Run(loop, rig.Clock, LongRun.Day, tick => {
            if (LongRun.MovingDuty(tick) is int duty) {
                controller.SetTarget(0, duty);
            }
        });

        LongRun.AssertLines(Array.Empty<string>(), LongRun.Since(rig.Logger, startup));
        Assert.Single(rig.Logger.Messages, m => m.Contains("not its echo", StringComparison.Ordinal));
    }

    [Fact]
    public void LogVolume_ADayOnTheSyncBoxSlot_WritesNothingAfterTheBuild_AndTheSpeedGoesOut() {
        Rig rig = NewRig(SyncBoxStatus(0xF0, 900, 910));
        FlexReceiverController controller = rig.Build();
        using var loop = new ControllerLoop(0, controller, rig.Logger, 1000, rig.Clock);
        controller.SetTarget(0, 50);
        loop.Tick();
        int startup = rig.Logger.Messages.Count;

        LongRun.Run(loop, rig.Clock, LongRun.Day, tick => {
            if (LongRun.MovingDuty(tick) is int duty) {
                controller.SetTarget(0, duty);
            }
        });

        LongRun.AssertLines(Array.Empty<string>(), LongRun.Since(rig.Logger, startup));
        Assert.True(rig.Transport.Writes.Count(w => w[0] == 0x13) >= LongRun.Day / 15); // the refresh re-sent all day
    }

    // Bound to the wireless kit, or on the sync box's slot, is a state an owner lives in for weeks,
    // not a failure. Built again and again in an hour on the process's budgets (the kit's check-ins at
    // start, a wake, a manual refresh), the chain says so at its first three builds, then nothing: no
    // line at a later build, none an hour all day, and none when the controller is closed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LogVolume_AChainLeftToTheRadioOrOnTheSyncBox_BuiltFiveTimesInAnHour_WritesNothingAfterTheThirdBuild_AllDayOrAtClose(bool radio) {
        Rig rig = NewRig(radio ? Status(2, 1000, 1000) : SyncBoxStatus(0xF0, 900, 910));
        if (radio) {
            rig.RadioTakes();
        }

        var budgets = new LogBudgets();
        string stateLine = radio
            ? "F0:a1b2c3d4e5f6 is bound to the L-Wireless controller's master, which drives it; left to the radio, with no sensors of its own"
            : "F0:a1b2c3d4e5f6 reports receiver slot 0xf0, the ARGB sync box's: *";
        FlexReceiverController controller = rig.Build(budgets: budgets);
        for (int build = 1; build < 3; build++) {
            rig.Clock.Advance(TimeSpan.FromMinutes(5));
            controller = rig.Build(budgets: budgets);
        }

        IReadOnlyList<string> builds = rig.Lines.Where(m => !m.StartsWith("Set F0", StringComparison.Ordinal)).ToList();
        LongRun.AssertLines(new[] { stateLine, stateLine, stateLine }, builds);
        int startup = rig.Logger.Messages.Count;

        for (int build = 3; build < 5; build++) {
            rig.Clock.Advance(TimeSpan.FromMinutes(5));
            controller = rig.Build(budgets: budgets);
        }

        var loop = new ControllerLoop(0, controller, rig.Logger, 1000, rig.Clock);
        controller.SetTarget(0, 50);
        LongRun.Run(loop, rig.Clock, LongRun.Day, tick => {
            if (LongRun.MovingDuty(tick) is int duty) {
                controller.SetTarget(0, duty);
            }
        });
        loop.Dispose();

        LongRun.AssertLines(Array.Empty<string>(), LongRun.Since(rig.Logger, startup));
    }

    // A day of status replies whose bytes change from read to read - never echoing, naming a different
    // address at every read, or naming none - writes each kind of refusal once, the first refused
    // reply's bytes once, and the recovery once.
    [Fact]
    public void LogVolume_ADayOfStatusRepliesThatChangeEveryRead_WritesEachRefusalOnce_ThenTheRecovery() {
        Rig rig = NewRig(Status(2, 1200, 1150));
        FlexReceiverController controller = rig.Build();
        using var loop = new ControllerLoop(0, controller, rig.Logger, 1000, rig.Clock);
        controller.SetTarget(0, 50);
        loop.Tick();
        int startup = rig.Logger.Messages.Count;

        int reads = 0;
        rig.Transport.ReplyFor = written => {
            if (written[0] != 0x12) {
                return SpeedTaken;
            }

            reads++;
            if (reads % 3 == 0) {
                // Never 0x12 or 0x13: a reply echoing the other command is a slip, drained (its own tests).
                return new byte[] { (byte)(reads | 0x80) };
            }

            var other = new byte[] { 0x02, (byte)(reads >> 16), (byte)(reads >> 8), (byte)reads, 0x5A, 0xA5 };
            return Status(other, new byte[] { 51, 51, 0, 0 }, 2, (byte)(reads | 0x20), 1, 1);
        };
        LongRun.Run(loop, rig.Clock, LongRun.Day, tick => controller.SetTarget(0, LongRun.MovingDuty(tick) ?? 50));
        rig.Answer(Status(2, 1200, 1150));
        LongRun.Run(loop, rig.Clock, LongRun.Hour);

        LongRun.AssertLines(new[] {
            "F0:a1b2c3d4e5f6: a status reply was refused (*",
            "poll err C0: the receiver answered the status request without its echo, naming another receiver, and did not name it again; not taken as its status",
            "poll err C0: the receiver answered the status request with no address, not its status",
            "poll C0 recovered after 86400 failed tick(s)",
        }, LongRun.Since(rig.Logger, startup));
        Assert.True(controller.IsDrivingChain);
        Assert.Empty(rig.Changes);
    }

    // A receiver that stops answering for an hour, its handle fine, then answers again: the failures
    // once each and their recovery, and nothing of the pipe, since a drain that finds nothing is silent.
    [Fact]
    public void LogVolume_AnHourOfMissingReplies_AndTheirRecovery_WriteTheFailuresOnce_AndNoDrain() {
        FakeOnePacketDevice device = Receiver(Status(2, 1200, 1150));
        var clock = new FakeClock();
        var logger = new FakeLogger();
        FlexReceiverController controller = Built(device, clock, logger);
        using var loop = new ControllerLoop(0, controller, logger, 1000, clock);
        controller.SetTarget(0, 50);
        loop.Tick();
        int startup = logger.Messages.Count;

        device.Answers = false;
        LongRun.Run(loop, clock, LongRun.Hour, tick => controller.SetTarget(0, LongRun.MovingDuty(tick) ?? 50));
        device.Answers = true;
        LongRun.Run(loop, clock, LongRun.Hour);

        LongRun.AssertLines(new[] {
            "apply err C0: WinUSB interrupt-IN read returned no data.",
            "poll err C0: WinUSB interrupt-IN read returned no data.",
            "apply C0 recovered after *", // the apply side fails only on the ticks it has a speed to send
            "poll C0 recovered after 3600 failed tick(s)",
        }, LongRun.Since(logger, startup));
    }

    // A receiver one of whose replies comes late every ten seconds, all day: each slip is one failed
    // poll and one drain, the first three runs of each in an hour logged in full, then one line an
    // hour for each, and nothing once the replies come on time.
    [Fact]
    public void LogVolume_AReplyLateEveryTenSeconds_AllDay_LogsThreeRunsInFull_ThenOneLineAnHour() {
        FakeOnePacketDevice device = Receiver(Status(2, 1200, 1150));
        var clock = new FakeClock();
        var logger = new FakeLogger();
        FlexReceiverController controller = Built(device, clock, logger);
        using var loop = new ControllerLoop(0, controller, logger, 1000, clock);
        controller.SetTarget(0, 50);
        loop.Tick();
        int startup = logger.Messages.Count;

        LongRun.RunFlappingDay(loop, clock, late => device.LateReplies = late ? 1 : 0);

        var expected = new List<string>();
        for (int run = 0; run < 3; run++) {
            expected.Add("poll err C0: WinUSB interrupt-IN read returned no data.");
            expected.Add(DrainedLine);
            expected.Add(InTurnLine);
            expected.Add("poll C0 recovered after 1 failed tick(s)");
        }

        List<string> loopLines = LongRun.FlappingDayLines(Array.Empty<string>(), "poll: WinUSB interrupt-IN read returned no data.");
        List<string> drains = LongRun.RunLogDayLines(Array.Empty<string>(), "F0", "reply order: replies left over");
        for (int hour = 0; hour < loopLines.Count; hour++) {
            expected.Add(loopLines[hour]);
            expected.Add(drains[hour]);
        }

        LongRun.AssertLines(expected, LongRun.Since(logger, startup));
    }

    [Fact]
    public void Dispose_DisposesTheTransport() {
        Rig rig = NewRig(Status(1, 1));
        FlexReceiverController controller = rig.Build();

        controller.Dispose();

        Assert.True(rig.Transport.IsDisposed);
    }

    [Fact]
    public void Constructor_RejectsMissingDependencies() {
        Rig rig = NewRig(Status(1, 1));
        Assert.Throws<ArgumentNullException>(() => new FlexReceiverController(0, null!, FlexReceiverFamily.TlFlex, rig.Clock, rig.Logger, rig.State));
        Assert.Throws<ArgumentNullException>(() => new FlexReceiverController(0, rig.Transport, FlexReceiverFamily.TlFlex, null!, rig.Logger, rig.State));
        Assert.Throws<ArgumentNullException>(() => new FlexReceiverController(0, rig.Transport, FlexReceiverFamily.TlFlex, rig.Clock, null!, rig.State));
        Assert.Throws<ArgumentNullException>(() => new FlexReceiverController(0, rig.Transport, FlexReceiverFamily.TlFlex, rig.Clock, rig.Logger, null!));
        Assert.Throws<ArgumentNullException>(() => rig.Build().ReplayOnReconnect(null!));
    }

    // ---------- a reply that comes late or out of turn (L-Connect's ReadFlush) ----------

    // A receiver whose IN endpoint holds each reply until a read takes it: the status request answered
    // with status, the speed taken.
    private static FakeOnePacketDevice Receiver(byte[] status)
        => new FakeOnePacketDevice { Answer = written => written[0] == 0x12 ? status : SpeedTaken };

    private static FlexReceiverController Built(FakeOnePacketDevice device, FakeClock clock, FakeLogger logger, WirelessProcessState? state = null) {
        var controller = new FlexReceiverController(0, device, FlexReceiverFamily.TlFlex, clock, logger, state ?? new WirelessProcessState());
        controller.SettleOwnership();
        return controller;
    }

    private const string DrainedLine = "F0:a1b2c3d4e5f6: 1 reply packet(s) left over from earlier commands were drained from the receiver's pipe, as L-Connect drains it after every reply";
    private const string InTurnLine = "F0:a1b2c3d4e5f6: the receiver's replies are in turn again";

    // One status reply that comes after its read has given up stays in the endpoint. Without a drain
    // every later exchange reads the reply to the command before it, for good; the next exchange
    // drains it, so one late reply costs one exchange, as it costs L-Connect.
    [Fact]
    public void OneLateStatusReply_IsDrainedBeforeTheNextExchange_AndEveryLaterReplyIsInTurn() {
        FakeOnePacketDevice device = Receiver(Status(2, 1200, 1150));
        var clock = new FakeClock();
        var logger = new FakeLogger();
        FlexReceiverController controller = Built(device, clock, logger);
        controller.SetTarget(0, 50);
        clock.Advance(TimeSpan.FromSeconds(1));
        controller.ApplyPending();
        controller.PollRpm();

        device.LateReplies = 1;
        clock.Advance(TimeSpan.FromSeconds(1));
        controller.ApplyPending();
        Assert.IsType<DeviceReplyMissingException>(Record.Exception(controller.PollRpm));

        device.Answer = written => written[0] == 0x12 ? Status(2, 1500, 1450) : SpeedTaken;
        controller.SetTarget(0, 60);
        for (int tick = 0; tick < 10; tick++) {
            clock.Advance(TimeSpan.FromSeconds(1));
            controller.ApplyPending();
            controller.PollRpm();
        }

        Assert.Equal(1500f, controller.GetRpm(0));
        Assert.Empty(device.Endpoint);
        Assert.Equal(new[] { DrainedLine, InTurnLine }, logger.Messages.Where(m => m.Contains("pipe", StringComparison.Ordinal) || m.Contains("in turn", StringComparison.Ordinal)));
    }

    // A status reply already waiting when the receiver is opened is taken at the build; the speed
    // command then reads the status the build asked for, which is a slip: refused, and the poll after
    // it drains the speed's own reply before it asks for the status.
    [Fact]
    public void AStatusLeftInThePipeBeforeTheBuild_IsCaughtUpWith_AtTheFirstSpeed() {
        FakeOnePacketDevice device = Receiver(Status(2, 1200, 1150));
        device.Endpoint.Enqueue(Status(2, 900, 900));
        var clock = new FakeClock();
        var logger = new FakeLogger();
        FlexReceiverController controller = Built(device, clock, logger);
        controller.SetTarget(0, 50);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("a1b2c3d4e5f6 refused the speed write", Assert.Throws<IOException>(controller.ApplyPending).Message);
        controller.PollRpm();
        clock.Advance(TimeSpan.FromSeconds(1));
        controller.ApplyPending();
        controller.PollRpm();

        Assert.Equal(1200f, controller.GetRpm(0));
        Assert.Empty(device.Endpoint);
        Assert.Equal(new[] { DrainedLine, InTurnLine }, logger.Messages.Where(m => m.Contains("pipe", StringComparison.Ordinal) || m.Contains("in turn", StringComparison.Ordinal)));
        Assert.Single(logger.Messages, m => m.StartsWith("Set F0:", StringComparison.Ordinal));
    }

    // A receiver that stops answering leaves nothing in the pipe: every exchange's drain finds nothing,
    // and only the failure itself is logged.
    [Fact]
    public void AReceiverThatStopsAnswering_DrainsNothing_AndSaysNothingOfThePipe() {
        FakeOnePacketDevice device = Receiver(Status(2, 1200, 1150));
        var clock = new FakeClock();
        var logger = new FakeLogger();
        FlexReceiverController controller = Built(device, clock, logger);

        device.Answers = false;
        Assert.Throws<DeviceReplyMissingException>(controller.PollRpm);
        Assert.Throws<DeviceReplyMissingException>(controller.PollRpm);
        device.Answers = true;
        controller.PollRpm();

        Assert.Equal(6, device.Reads); // the build, a miss, a drain that found nothing and a miss, a drain that found nothing and the status
        Assert.DoesNotContain(logger.Messages, m => m.Contains("pipe", StringComparison.Ordinal) || m.Contains("in turn", StringComparison.Ordinal));
    }

    // L-Connect asks a receiver for its status again every round until one is valid; the build asks
    // up to three times, so a first reply that comes late does not leave the receiver unbuilt until
    // FanControl's next refresh. The late reply is drained before the second request.
    [Fact]
    public void Constructor_AFirstStatusReplyThatIsLate_IsAskedForAgain_AndSaysSo() {
        FakeOnePacketDevice device = Receiver(Status(2, 1200, 1150));
        device.LateReplies = 1;
        var logger = new FakeLogger();

        FlexReceiverController controller = Built(device, new FakeClock(), logger);

        Assert.Equal(MacText, controller.MacText);
        Assert.Equal(1200f, controller.GetRpm(0));
        Assert.Equal(2, device.Writes.Count);
        Assert.Empty(device.Endpoint);
        Assert.Equal(
            "F0:a1b2c3d4e5f6 answered the status request at attempt 2 of 3; the first failed: WinUSB interrupt-IN read returned no data.",
            logger.Messages[0]);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("pipe", StringComparison.Ordinal)); // a drain at the build is not logged
    }

    // A speed reply left in the pipe is read for the build's first status request: refused, and a slip,
    // so the second request drains the status waiting behind it first.
    [Fact]
    public void Constructor_ASpeedReplyLeftInThePipe_IsDrained_AndTheStatusAskedForAgain() {
        FakeOnePacketDevice device = Receiver(Status(2, 1200, 1150));
        device.Endpoint.Enqueue(SpeedTaken);
        var logger = new FakeLogger();

        FlexReceiverController controller = Built(device, new FakeClock(), logger);

        Assert.Equal(MacText, controller.MacText);
        Assert.Empty(device.Endpoint);
        Assert.Equal(
            "F0:a1b2c3d4e5f6 answered the status request at attempt 2 of 3; the first failed: the receiver answered the status request with no address, not its status",
            logger.Messages[0]);
    }

    // Two failures before the status comes: the line names the first, not the one just before it.
    [Fact]
    public void Constructor_AStatusAnsweredAtTheLastAttempt_NamesTheFirstFailure() {
        FakeOnePacketDevice device = Receiver(Status(2, 1200, 1150));
        device.Endpoint.Enqueue(SpeedTaken);
        int requests = 0;
        device.LateReplyFor = _ => ++requests == 2;
        var logger = new FakeLogger();

        FlexReceiverController controller = Built(device, new FakeClock(), logger);

        Assert.Equal(MacText, controller.MacText);
        Assert.Equal(3, device.Writes.Count);
        Assert.Empty(device.Endpoint);
        Assert.Equal(
            "F0:a1b2c3d4e5f6 answered the status request at attempt 3 of 3; the first failed: the receiver answered the status request with no address, not its status",
            logger.Messages[0]);
    }

    [Fact]
    public void Constructor_AReceiverThatNeverAnswers_FailsTheBuild_AfterThreeRequests_LoggingNothing() {
        FakeOnePacketDevice device = Receiver(Status(2, 1200, 1150));
        device.Answers = false;
        var logger = new FakeLogger();

        Assert.Throws<DeviceReplyMissingException>(() => Built(device, new FakeClock(), logger));

        Assert.Equal(3, device.Writes.Count);
        Assert.Empty(logger.Messages);
    }

    // A failure that lost the handle is not asked again at the build: the transport reopens the path on
    // its own backoff, and the scan's deadline is not spent on a device that is gone.
    [Fact]
    public void Constructor_AFailureThatFaultsTheHandle_FailsTheBuildAtOnce() {
        var rig = new Rig();
        int attempts = 0;
        rig.Transport.FailWrite = _ => ++attempts > 0;
        rig.Transport.IsFaulted = true;

        Assert.Equal("simulated device write failure", Assert.Throws<IOException>(() => rig.Build()).Message);

        Assert.Equal(1, attempts);
        Assert.Empty(rig.Logger.Messages);
    }

    // The first status reply is written whole once for the process, so the first owner's log holds the
    // bytes its record is decoded from, at the first build; a receiver built again after FanControl's
    // refresh does not repeat it.
    [Fact]
    public void Constructor_LogsTheFirstStatusReplyWhole_OnceForTheProcess() {
        Rig rig = NewRig(Status(2, 1200, 1150));

        rig.Build();
        string line = Assert.Single(rig.Logger.Messages, m => m.Contains(" status reply: ", StringComparison.Ordinal));
        rig.Build();

        Assert.Single(rig.Logger.Messages, m => m.Contains(" status reply: ", StringComparison.Ordinal));
        Assert.StartsWith("F0:a1b2c3d4e5f6 status reply: 12 a1 b2 c3 d4 e5 f6 11 22 33 44 55 66 ", line, StringComparison.Ordinal);
        Assert.Equal(64, line.Substring(line.IndexOf(": ", StringComparison.Ordinal) + 2).Split(' ').Length);
    }

    // ---------- log volume (operational-awareness.md, "Log Volume") ----------

    [Fact]
    public void LogVolume_ADayOfSteadyRunning_WithTheDutyMovingAndTheRefreshResending_WritesNothing() {
        Rig rig = NewRig(Status(2, 1200, 1150));
        FlexReceiverController controller = rig.Build();
        using var loop = new ControllerLoop(0, controller, rig.Logger, 1000, rig.Clock);
        controller.SetTarget(0, 50);
        loop.Tick();
        int startup = rig.Logger.Messages.Count;

        LongRun.Run(loop, rig.Clock, LongRun.Day, tick => {
            if (LongRun.MovingDuty(tick) is int duty) {
                controller.SetTarget(0, duty);
            }
        });

        LongRun.AssertLines(Array.Empty<string>(), LongRun.Since(rig.Logger, startup));
        Assert.True(rig.Transport.Writes.Count(w => w[0] != 0x12) >= LongRun.Day / 15);
    }

    [Fact]
    public void LogVolume_AnHourLongOutage_AndItsRecovery_WriteTheFailuresOnce_ThenTheReconnect() {
        Rig rig = NewRig(Status(2, 1200, 1150));
        FlexReceiverController controller = rig.Build();
        using var loop = new ControllerLoop(0, controller, rig.Logger, 1000, rig.Clock);
        controller.SetTarget(0, 50);
        loop.Tick();
        int startup = rig.Logger.Messages.Count;

        rig.Transport.FailWrites = true;
        rig.Transport.FailReads = true;
        rig.Transport.IsFaulted = true;
        rig.Transport.Generation = 1;
        LongRun.Run(loop, rig.Clock, LongRun.Hour, tick => controller.SetTarget(0, LongRun.MovingDuty(tick) ?? 50));
        rig.Transport.FailWrites = false;
        rig.Transport.FailReads = false;
        rig.Transport.IsFaulted = false;
        LongRun.Run(loop, rig.Clock, LongRun.Hour);

        LongRun.AssertLines(new[] {
            "apply err C0: simulated device write failure",
            "poll err C0: simulated device write failure",
            "F0:a1b2c3d4e5f6 reconnected and answers as the same receiver (transport generation 1)",
            "F0:a1b2c3d4e5f6 duty re-sent after the reconnect",
            "apply C0 recovered after 3600 failed tick(s)",
            "poll C0 recovered after 3600 failed tick(s)",
        }, LongRun.Since(rig.Logger, startup));
    }

    // A receiver that goes down one tick in ten, all day: its first three runs are logged in full,
    // the reconnect and the re-sent duty included, then one line an hour.
    [Fact]
    public void LogVolume_AReceiverThatFaultsSoonAfterEachReconnect_AllDay_LogsThreeRunsInFull_ThenOneLineAnHour() {
        Rig rig = NewRig(Status(2, 1200, 1150));
        FlexReceiverController controller = rig.Build();
        using var loop = new ControllerLoop(0, controller, rig.Logger, 1000, rig.Clock);
        controller.SetTarget(0, 50);
        loop.Tick();
        int startup = rig.Logger.Messages.Count;

        LongRun.RunFlappingDay(loop, rig.Clock, LongRun.Flaps(rig.Transport));

        var firstRuns = new List<string>();
        for (int generation = 1; generation <= 3; generation++) {
            string g = generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
            firstRuns.Add("apply err C0: simulated device write failure");
            firstRuns.Add("poll err C0: simulated device write failure");
            firstRuns.Add("F0:a1b2c3d4e5f6 reconnected and answers as the same receiver (transport generation " + g + ")");
            firstRuns.Add("F0:a1b2c3d4e5f6 duty re-sent after the reconnect");
            firstRuns.Add("apply C0 recovered after 1 failed tick(s)");
            firstRuns.Add("poll C0 recovered after 1 failed tick(s)");
        }
        LongRun.AssertLines(LongRun.FlappingDayLines(firstRuns, "poll: simulated device write failure"), LongRun.Since(rig.Logger, startup));
    }

    // FanControl refreshing again and again builds the receiver again each time: its first speed is
    // logged for its first three builds in an hour, and a fourth's goes out without a line.
    [Fact]
    public void AFourthBuildInAnHour_SendsItsFirstSpeedWithoutALine() {
        Rig rig = NewRig(Status(2, 1, 1));
        var budgets = new LogBudgets();
        for (int build = 0; build < 4; build++) {
            var built = new FlexReceiverController(0, rig.Transport, FlexReceiverFamily.TlFlex, rig.Clock, rig.Logger, rig.State, budgets);
            built.SettleOwnership();
            built.SetTarget(0, 40);
            rig.Transport.Clear();
            built.ApplyPending();
            Assert.Contains(rig.Transport.Writes, w => w[0] == 0x13); // the speed went out
            rig.Clock.Advance(TimeSpan.FromSeconds(30));
        }

        Assert.Equal(3, rig.Lines.Count(m => m.StartsWith("Set F0:", StringComparison.Ordinal)));
    }

    // A receiver that comes back again within an hour of its last reconnect is identified and sent
    // its duty again as before, but neither the reconnect nor the re-send is logged; an hour later
    // they are again.
    [Fact]
    public void TheFourthReconnectInAnHour_IsReplayedButNotLogged_AndOneOnceFewerThanThreeAreInTheHourBefore_IsLoggedAgain() {
        Rig rig = NewRig(Status(2, 1, 1));
        FlexReceiverController controller = rig.Build();
        controller.SetTarget(0, 40);
        controller.ApplyPending();
        for (int generation = 1; generation <= 3; generation++) {
            rig.Clock.Advance(TimeSpan.FromMinutes(1));
            rig.Transport.Generation = generation;
            controller.ApplyPending();
            Assert.Contains("F0:a1b2c3d4e5f6 reconnected and answers as the same receiver (transport generation " + generation.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")", rig.Logger.Messages);
        }

        Assert.Contains("F0:a1b2c3d4e5f6 duty re-sent after the reconnect", rig.Logger.Messages);
        int lines = rig.Logger.Messages.Count;
        rig.Transport.Clear();

        rig.Clock.Advance(TimeSpan.FromMinutes(50));
        rig.Transport.Generation = 4;
        controller.ApplyPending();
        Assert.Equal(lines, rig.Logger.Messages.Count);
        Assert.Contains(rig.Transport.Writes, w => w[0] == 0x13); // the duty went out again

        rig.Clock.Advance(TimeSpan.FromHours(1));
        rig.Transport.Generation = 5;
        controller.ApplyPending();
        Assert.Contains("F0:a1b2c3d4e5f6 reconnected and answers as the same receiver (transport generation 5)", rig.Logger.Messages);
    }
}
