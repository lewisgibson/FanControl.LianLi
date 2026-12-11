using System;
using System.Globalization;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Devices;

/// <summary>
/// Coordinates the pump of one HydroShift II OLED Curve AIO (vendor 0x0416, pid 0x8051): one
/// channel, the pump, and the liquid temperature as an <see cref="ITemperatureSource"/>. Like
/// <see cref="Galahad2Controller"/> the FanControl-thread methods only mutate locked in-memory
/// state and every USB transfer happens on the worker-thread methods, over the WinUSB transport
/// the L-Wireless dongles use: each command is written and its one-packet reply read, as
/// L-Connect's <c>WinUsbHS2.SendAndReadLed</c> does, and once a data reply was missed or read out of
/// turn the pipe is read empty before the next command (<see cref="StaleReplyDrain"/>), as L-Connect
/// reads it empty after every reply. A status or tachometer reply is the data, so
/// one that does not come, or echoes another command, fails or is ignored; the reply to a set-pump
/// or sync command is one L-Connect discards, so one that does not come is logged and nothing
/// more. The pump is re-sent every two seconds (<see cref="ResendInterval"/>), the interval of
/// L-Connect's own pump control timer. The pump is taken off the motherboard's PWM header only
/// together with a speed, as L-Connect takes it off only while that timer drives one: a pump
/// FanControl gives no speed is left on the header, and one it drives is taken off again with its
/// next speed after a reconnect, or at once when the status poll reports it back on the header. FanControl's duty spans 1600 to 2400
/// rpm, the range every ordinary L-Connect pump mode drives, through
/// <see cref="HydroShiftCurveProtocol.PumpRpmFromDuty"/>.
/// </summary>
internal sealed class HydroShiftCurveController : IFanDevice, ITemperatureSource {
    private const int PumpChannel = 0;
    private const int Channels = 1;
    private const int Temperatures = 1;

    // L-Connect's pump control timer sends the speed every two seconds (pumpSpeedControlInterval),
    // and nothing is known about how long the pump holds an output value with nothing driving it,
    // so the plugin keeps that interval instead of the fifteen seconds the other families refresh at.
    internal static readonly TimeSpan ResendInterval = TimeSpan.FromSeconds(2);

    private readonly int _index;
    private readonly IDeviceTransport _transport;
    private readonly IClock _clock;
    private readonly ILog _log;

    private readonly object _lock = new object();
    private long _polls;                       // polls made so far, the age of a reading (PolledReading); guarded by _lock
    private int _target = -1;                  // commanded duty %, -1 = unassigned
    private int _lastWritten = -2;             // last duty written
    private DateTime _lastWriteUtc = DateTime.MinValue;
    private PolledReading _rpm;                 // last measured RPM and the poll that took it, nothing until one is read
    private bool _rpmImplausible;              // last read rejected as garbage
    private PolledReading _temperature;         // last measured liquid temperature and the poll that took it, nothing until read

    // Whether the last status reply said the pump follows the motherboard's PWM header, or null
    // before the first. Worker-thread only: it decides the once-per-onset re-assert and its log line.
    private bool? _followsMotherboard;

    // Whether software control is to be asserted with the next speed sent: before the first, after a
    // reconnect, and for as long as the status reports the pump on the header. L-Connect takes the
    // pump off the header only while its timer drives a speed (HydroShiftIIOLEDCurveController's
    // pumpSpeedControlTimer, which sends none while motherboard sync is on), so a pump FanControl
    // gives no speed is never taken off it, with nothing then driving it. Worker-thread only.
    private bool _softwareControlOwed = true;

    // The poll count (_polls) when software control was last asserted, or -1 before the first. A poll
    // at least one tick later that still reports the header shows the pump ignored the assert. Worker-thread only.
    private long _assertedAtPoll = -1;

    // The transport generation this cooler was last set up under. A newer one means the transport
    // lost its handle to the device after that; a re-enumerated MCU may have been power-cycled and
    // handed the pump back to the motherboard header, so once the transport has reopened it,
    // software control is asserted again (after any registered replay) and the duty re-sent before
    // the next write. Worker-thread only; the replay is registered before the worker starts.
    private int _setUpGeneration;
    private readonly ReconnectReplay _reconnectReplay;

    // Whether a reconnect is among the first three in an hour, and so logged with the speed it re-sends.
    private readonly RepeatWindow _reconnects;

    // Runs of the pump following the motherboard header, of implausible pump readings, of replies out of
    // turn, of data replies that echo another command and of set-pump or sync replies that do not come,
    // each logged when it starts and ends, and summed up once an hour for a pump that keeps starting
    // them: a reply late at every re-send starts a run every two seconds. Worker only.
    private const string SyncKey = "pump sync";
    private const string RpmKey = "pump rpm";
    private const string ReplyOrderKey = "reply order";
    private const string StatusReplyKey = "status reply";
    private const string TachometerReplyKey = "tachometer reply";
    private const string SetPumpReplyKey = "set-pump reply";
    private const string SoftwareControlReplyKey = "software-control reply";
    private readonly RunLog _runs;

    // A reply that comes late stays in the MCU's IN endpoint and would be read as the next
    // command's; once a data reply is missed or read out of turn, the next exchange drains the pipe first.
    private readonly StaleReplyDrain _drain;

    public HydroShiftCurveController(int index, IDeviceTransport transport, IClock clock, ILog log) {
        _index = index;
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _setUpGeneration = _transport.Generation;
        _reconnectReplay = new ReconnectReplay(_clock);
        _reconnects = new RepeatWindow(_clock);
        _runs = new RunLog("H" + index.ToString(CultureInfo.InvariantCulture), _log, _clock);
        _drain = new StaleReplyDrain(_transport, HydroShiftCurveProtocol.ReplyLength);
    }

    /// <summary>The cooler exposes one channel: the pump.</summary>
    public int ChannelCount => Channels;

    /// <summary>The pump is a physical part of the AIO, so its one channel is always populated.</summary>
    public bool IsChannelPopulated(int channel) => true;

    /// <summary>
    /// The sensor identity for the pump channel. The ids share the stable LianLi/{index}/ch{channel}
    /// scheme so a saved curve binding survives a restart.
    /// </summary>
    public ChannelDescriptor Describe(int channel) {
        return new ChannelDescriptor(
            $"LianLi/{_index}/ch{channel}/ctl",
            $"Lian Li HydroShift II OLED Curve #{_index + 1} Pump",
            $"LianLi/{_index}/ch{channel}/fan",
            $"Lian Li HydroShift II OLED Curve #{_index + 1} Pump RPM");
    }

    /// <summary>The cooler reports one temperature: the liquid's.</summary>
    public int TemperatureCount => Temperatures;

    /// <summary>
    /// The sensor identity for the liquid temperature, keyed on the controller's index like the
    /// pump and named as the wireless water blocks name theirs.
    /// </summary>
    public TemperatureDescriptor DescribeTemperature(int index) {
        return new TemperatureDescriptor(
            $"LianLi/{_index}/coolant/temp",
            $"Lian Li HydroShift II OLED Curve #{_index + 1} Coolant");
    }

    /// <inheritdoc />
    public void ReplayOnReconnect(Func<bool> replay) => _reconnectReplay.Register(replay);

    // ---------- FanControl-thread methods (no I/O) ----------

    /// <summary>Set the commanded duty for the pump. The worker pushes it to hardware.</summary>
    public void SetTarget(int channel, int duty) {
        lock (_lock) {
            _target = duty;
        }
    }

    /// <summary>Release the pump so the keepalive stops asserting it (used by Reset).</summary>
    public void ReleaseChannel(int channel) {
        lock (_lock) {
            _target = -1;
        }
    }

    /// <summary>Read the last measured pump RPM, or null until one is read or once it has not been refreshed for too many polls (<see cref="PolledReading"/>).</summary>
    public float? GetRpm(int channel) {
        lock (_lock) {
            return _rpm.ValueAt(_polls);
        }
    }

    /// <inheritdoc />
    public float? GetTemperature(int index) {
        lock (_lock) {
            return _temperature.ValueAt(_polls);
        }
    }

    // ---------- worker-thread I/O (the only place the device is touched) ----------

    /// <summary>
    /// Push the pump target to the hardware when it changed or is due for its re-send, taking the
    /// pump off the motherboard's PWM header first when that is owed. Nothing is sent while
    /// FanControl gives the pump no speed.
    /// </summary>
    public void ApplyPending() {
        ReplaySetupIfReconnected();

        int target;
        int lastWritten;
        DateTime lastWrite;
        lock (_lock) {
            target = _target;
            lastWritten = _lastWritten;
            lastWrite = _lastWriteUtc;
        }

        if (!ChannelWriteDecision.ShouldWrite(target, lastWritten, lastWrite, _clock.UtcNow, ResendInterval)) {
            return;
        }

        // A throw leaves the assert owed and the duty unwritten, so both go out again next tick.
        if (_softwareControlOwed) {
            AssertSoftwareControl();
            _softwareControlOwed = false;
        }

        int rpm = HydroShiftCurveProtocol.PumpRpmFromDuty(target);
        int outputValue = HydroShiftCurveProtocol.OutputValueForRpm(rpm);
        Send(HydroShiftCurveProtocol.EncodeSetPump(outputValue), "set-pump", SetPumpReplyKey);

        DateTime writtenAt = _clock.UtcNow;
        lock (_lock) {
            _lastWritten = target;
            _lastWriteUtc = writtenAt;
        }

        // Only the first speed after the pump is set up (at start or after a reconnect) is logged, with
        // what was sent for it. Each later change and the re-send every two seconds are not.
        if (lastWritten < 0) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "Set H{0}:pump = {1}% ({2} rpm, output {3})",
                _index,
                target,
                rpm,
                outputValue));
        }
    }

    /// <inheritdoc />
    public void ForgetReadings() {
        lock (_lock) {
            _rpm = default;
            _temperature = default;
        }
    }

    /// <summary>
    /// Read the status (the liquid temperature and the sync state) and the tachometer, as
    /// L-Connect's pump info timer does every second, into the caches. A reply that echoes another
    /// command is a stale one and is ignored, logged once per run, so the caches keep their last
    /// good values instead of taking a tachometer's bytes for a temperature.
    /// </summary>
    public void PollRpm() {
        _runs.SumUpIfDue();
        lock (_lock) {
            _polls++;
        }

        byte[] statusReply = Exchange(HydroShiftCurveProtocol.EncodeStatusRequest());
        byte[] speedReply = Exchange(HydroShiftCurveProtocol.EncodePumpSpeedRequest());
        HydroShiftCurveStatus? status = HydroShiftCurveProtocol.DecodeStatus(statusReply);
        int? rpm = HydroShiftCurveProtocol.DecodePumpSpeed(speedReply);
        RecordEcho("status", StatusReplyKey, statusReply, status.HasValue);
        RecordEcho("tachometer", TachometerReplyKey, speedReply, rpm.HasValue);

        (string? Failure, string Line)? transition = null;
        lock (_lock) {
            if (status.HasValue) {
                _temperature = new PolledReading(status.Value.LiquidTemperature, _polls);
            }

            if (rpm.HasValue) {
                transition = UpdateRpm(rpm.Value);
            }
        }

        if (transition.HasValue) {
            _runs.Record(RpmKey, transition.Value.Failure, transition.Value.Line);
        }

        if (status.HasValue) {
            RecordSyncState(status.Value.FollowsMotherboard);
        }
    }

    public void Dispose() {
        _runs.Flush();
        _transport.Dispose();
    }

    // Take the pump off the motherboard's PWM header so the host owns its speed: the command
    // L-Connect sends when its motherboard sync is switched off (setMotherboardRPMSync(false)).
    private void AssertSoftwareControl() {
        Send(HydroShiftCurveProtocol.EncodeMotherboardSync(sync: false), "software-control", SoftwareControlReplyKey);
        lock (_lock) {
            _assertedAtPoll = _polls;
        }
    }

    // Every command is answered with one packet, which is read and returned so it is never left
    // in the pipe to be read as the next request's reply (SendAndReadLed reads after every write). A
    // data reply that did not come, or that echoes another command, is a slip: the reply it stands
    // for may still be in the pipe, so the next exchange drains it first (StaleReplyDrain).
    private byte[] Exchange(byte[] command) {
        DrainIfSlipped();
        _transport.Write(command);
        byte[] reply;
        try {
            reply = _transport.Read(HydroShiftCurveProtocol.ReplyLength);
        } catch (DeviceReplyMissingException) {
            _drain.Slipped();
            throw;
        }

        if (HydroShiftCurveProtocol.IsOtherCommandsReply(command, reply)) {
            _drain.Slipped();
        } else if (_runs.IsFailing(ReplyOrderKey)) {
            _runs.Recovered(ReplyOrderKey, string.Format(CultureInfo.InvariantCulture, "H{0}: the pump's replies are in turn again", _index));
        }

        return reply;
    }

    // L-Connect's WinUsb.Read drains the pipe after every reply (ReadFlush); the plugin drains it
    // before the next command once a data reply slipped, and logs a drain that found replies left over.
    private void DrainIfSlipped() {
        int? drained = _drain.DrainIfSlipped();
        if (drained > 0) {
            _runs.Failed(ReplyOrderKey, "replies left over", string.Format(
                CultureInfo.InvariantCulture,
                "H{0}: {1} reply packet(s) left over from earlier commands were drained from the pump's pipe, as L-Connect drains it after every reply",
                _index,
                drained));
        }
    }

    // A command whose reply L-Connect discards (the set-pump and sync commands: SendAndReadLed reads
    // it into a buffer nothing reads, and its Read returns zeros for one that never comes). The
    // reply is still read, to keep it out of the next exchange, but one that does not come within
    // the pipe timeout is logged once per run (RunLog) and does not fail the write, since the command
    // went out and whether this MCU answers these two at all is not known. A pipe that fails still throws.
    private void Send(byte[] command, string what, string key) {
        DrainIfSlipped();
        _transport.Write(command);
        try {
            _transport.Read(HydroShiftCurveProtocol.ReplyLength);
        } catch (DeviceReplyMissingException ex) {
            _runs.Failed(key, "no reply", string.Format(
                CultureInfo.InvariantCulture,
                "H{0}: the pump did not answer the {1} command ({2}); the command was sent, and L-Connect does not wait for that reply either (logged once until one comes)",
                _index,
                what,
                ex.Message));
            return;
        }

        _runs.Recovered(key, string.Format(CultureInfo.InvariantCulture, "H{0}: the pump answers the {1} command again", _index, what));
    }

    // A data reply that echoes another command, logged once per run of them (RunLog) and once when they end.
    private void RecordEcho(string what, string key, byte[] reply, bool echoed) {
        if (echoed) {
            _runs.Recovered(key, string.Format(CultureInfo.InvariantCulture, "H{0}: the {1} reply echoes its command again", _index, what));
            return;
        }

        _runs.Failed(key, "echoes another command", string.Format(
            CultureInfo.InvariantCulture,
            "H{0}: the {1} reply echoes another command (byte 0 = 0x{2:X2}); ignored, keeping the last reading (logged once until it echoes its own)",
            _index,
            what,
            reply[0]));
    }

    // A reopened transport means the MCU was re-enumerated and may have come back reset. Nothing is
    // replayed while the handle is still faulted: the MCU is off the bus, and the next poll's
    // request is what reopens it, on the backoff. Once it is back, replay the registered work (if
    // any), owe software control again and forget the last-written duty so the loop that follows
    // re-sends the pump now, taking it off the header with that speed; a pump with no speed is left
    // where the MCU put it. A throw leaves the generation unrecorded, so the replay is retried on
    // the next tick; registered work that reports failure stays owed and is tried again on its own.
    private void ReplaySetupIfReconnected() {
        if (_transport.IsFaulted) {
            return;
        }

        int generation = _transport.Generation;
        if (generation == _setUpGeneration) {
            _reconnectReplay.Apply();
            return;
        }

        _reconnectReplay.Owe(generation);
        _reconnectReplay.Apply();
        _softwareControlOwed = true;
        bool logged = _reconnects.IsLogged();
        lock (_lock) {
            // Only a speed being re-sent is re-sent quietly: a pump with none keeps its first speed
            // logged, however much later FanControl gives it one.
            _lastWritten = logged || _target < 0 ? -2 : ChannelWriteDecision.ResendQuietly;
        }

        _setUpGeneration = generation;
        if (logged) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "H{0} reconnected: setup replayed (transport generation {1})",
                _index,
                generation));
        }
    }

    // L-Connect never acts on the state byte, only reads it. A pump FanControl drives is taken off
    // the header again at once per onset - the pump reporting it follows the header after it did not,
    // or from the first reply - and with each later speed re-send for as long as it still reports
    // the header, so a lost assert is retried every two seconds. The onset and the recovery are logged
    // once each, so a pump that keeps reverting is visible without a line every second; one that
    // reverts again and again is summed up once an hour after its first three onsets in an hour
    // (RunLog). A pump that was already on the header when FanControl first gave it a speed has no
    // onset to log, so a driven pump still reporting the header a tick after an assert went out is
    // logged as one, once per run. A pump with no speed from FanControl is where it should be on the
    // header: nothing is sent or logged, and software control is owed to the speed it is given next.
    // The poll in the tick of an assert may still see the header the pump is being taken off, so a
    // status showing the header then, after one that did not, is left for the next poll to decide:
    // nothing is recorded, re-asserted or logged for it.
    private void RecordSyncState(bool followsMotherboard) {
        bool driven;
        lock (_lock) {
            driven = _target >= 0;
        }

        bool? previous = _followsMotherboard;
        if (followsMotherboard && previous != true && AssertedThisTick()) {
            return;
        }

        if (followsMotherboard) {
            _softwareControlOwed = true;
        }

        if (followsMotherboard == previous) {
            if (followsMotherboard && driven && !_runs.IsFailing(SyncKey) && IgnoredAnAssert()) {
                _runs.Failed(SyncKey, "the pump follows the motherboard PWM header", string.Format(
                    CultureInfo.InvariantCulture,
                    "H{0} reports the pump still following the motherboard PWM header after software control was asserted; asserted again with each speed re-send",
                    _index));
            }

            return;
        }

        if (followsMotherboard && driven) {
            // A throw leaves the state unrecorded, so the re-assert is tried again next poll.
            AssertSoftwareControl();
            _softwareControlOwed = false;
            _runs.Failed(SyncKey, "the pump follows the motherboard PWM header", string.Format(
                CultureInfo.InvariantCulture,
                "H{0} reports the pump following the motherboard PWM header; software control re-asserted",
                _index));
        } else if (previous == true) {
            _runs.Recovered(SyncKey, string.Format(CultureInfo.InvariantCulture, "H{0} reports the pump back under software control", _index));
        }

        _followsMotherboard = followsMotherboard;
    }

    // Whether software control was asserted in this tick, before this poll: the pump has had no time to
    // act on it. Never before the first assert, since every poll counts itself first.
    private bool AssertedThisTick() {
        lock (_lock) {
            return _polls == _assertedAtPoll + 1;
        }
    }

    // Whether software control was asserted before the poll ahead of this one, so the pump has had at
    // least a tick to act on it: the poll in the tick of the assert may still see the header.
    private bool IgnoredAnAssert() {
        lock (_lock) {
            return _assertedAtPoll >= 0 && _polls > _assertedAtPoll + 1;
        }
    }

    // Caller holds _lock. Mirrors Galahad2Controller: cache a plausible reading, keep the last good
    // value on a garbage read, and return the onset (with what failed) or recovery (with none) for
    // the pump's runs (_runs), or null.
    private (string? Failure, string Line)? UpdateRpm(int rpm) {
        if (ChannelReadDecision.IsPlausible(rpm)) {
            _rpm = new PolledReading(rpm, _polls);
            if (!_rpmImplausible) {
                return null;
            }

            _rpmImplausible = false;
            return (null, string.Format(CultureInfo.InvariantCulture, "H{0}:pump rpm recovered ({1})", _index, rpm));
        }

        if (_rpmImplausible) {
            return null;
        }

        _rpmImplausible = true;
        return (ChannelReadDecision.DescribeImplausible(rpm), string.Format(
            CultureInfo.InvariantCulture, "H{0}:pump implausible rpm {1} ignored, keeping {2}", _index, rpm, ChannelReadDecision.Describe(_rpm.Last)));
    }
}
