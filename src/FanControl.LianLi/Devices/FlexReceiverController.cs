using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Devices;

/// <summary>
/// Drives one FLEX or P28 V2 chain through its USB receiver (vendor 0x43A8), the way L-Connect's
/// wired controllers drive it (<c>docs/protocol.md</c>, "The FLEX receivers over USB"): the status
/// record read once a second for the fan count and each fan's RPM, and one speed command for the
/// whole chain whenever its duty changes or is due its re-send. Each command is written and its
/// one-packet reply read, and once a reply was missed or read out of turn the pipe is read empty
/// before the next command (<see cref="StaleReplyDrain"/>). A status reply too short for the record or naming no address is refused,
/// as L-Connect 2.2.1 refuses it; one that does not echo the command is taken, as 2.2.1 takes it,
/// and said once, except that once the address is known one naming another is taken only when the
/// next read names it too. A chain whose status puts it on receiver slot
/// <see cref="WirelessProtocol.SyncReceiverType"/>, the slot L-Connect 2.2.1's ARGB sync box gives a
/// chain it holds, is still sent its speed, as v1.1.47 sent it: L-Connect sends it none only while
/// the box it names is connected, which the plugin cannot see, so the slot is only logged.
///
/// <para>The receiver is the same device the L-Wireless list carries, and its RF address, read
/// from the status reply, is its identity in both modes; so every sensor id is the one the
/// wireless controller gives the same chain (<see cref="WirelessSensorIds"/>), and a chain moved
/// between its receiver's USB port and the dongles keeps its curves. One address is never driven
/// both ways, and which way is decided again from the shared state at every write: a speed goes
/// out over USB only while <see cref="WirelessProcessState"/> says no wireless controller has the
/// chain bound to its master (L-Connect's <c>IsWirelessBound</c> rule), the duty comes from the
/// same state (<see cref="WirelessProcessState.ChainTarget"/>, so the host's curve reaches the
/// chain whichever controller it is registered on), and only after the device on the path has
/// answered the status request with this address since the transport last lost its handle to it.
/// A device that answers with another address is never written to again.</para>
///
/// <para>Sensors are only added, so an index keeps naming the same fan, and they are added
/// only while the chain is driven here: a receiver built while the radio has the chain has none
/// until the radio lets it go. A change of hands either way, a fan reported later and another
/// receiver answering raise <see cref="Changed"/> for the plugin. The FanControl-thread methods
/// only mutate locked state; the constructor and the worker-thread methods are the only places
/// the receiver is touched.</para>
/// </summary>
internal sealed class FlexReceiverController : IFanDevice, IFanSpeedSource, IDrivenSensorSource {
    private readonly int _index;
    private readonly IDeviceTransport _transport;
    private readonly FlexReceiverFamily _family;
    private readonly IClock _clock;
    private readonly ILog _log;
    private readonly WirelessProcessState _processState;

    // The receiver's RF address, read at construction: the key of every sensor id, and what every
    // later status reply must repeat.
    private readonly byte[] _mac;
    private readonly string _label;

    // The host reads the sensors; the worker publishes readings and adds sensors; both under
    // _lock. The readings are append-only.
    private readonly object _lock = new object();
    private readonly List<float> _speeds = new List<float>();
    private bool _readingsForgotten;           // set by ForgetReadings, cleared by the next status read
    private bool _hasControl;
    private int _fanCount;
    private int _lastWritten = -2;             // last duty written; -2 forces the next write
    private DateTime _lastWriteUtc = DateTime.MinValue;
    private int _loggedDuty = -1;
    private bool _resendAfterReconnect;
    private WirelessDeviceRecord _lastStatus;

    // Whether the last status put the chain on the ARGB sync box's slot when the worker last
    // looked, so the change is logged once each way. Worker-thread only.
    private bool _noticedSyncBox;

    // Whether the chain was the radio's when the worker last looked, so a change of hands is
    // noticed once and reported; never what a write is decided on. Worker-thread only.
    private bool _noticedBound;

    // Whose the chain was when the plugin was last told (Changed), and when what the worker noticed
    // last changed. A change of hands is told at once when what was told last had held for
    // OwnershipSettles, or when it is among the first three quick changes in an hour
    // (_quickReports), and otherwise only once the new hands have held that long, so a chain whose
    // record names this master on one read and another on the next (two kits in range, a damaged
    // record) is told a few times, not every second, and asks FanControl for no refresh per flip.
    // Worker-thread only, after SettleOwnership.
    private bool _reportedBound;

    // Long ago until the first change: the hands settled at the build are taken as held.
    private DateTime _noticedUtc = DateTime.MinValue;

    // Whether the hands the chain last left were the ones last told, held for OwnershipSettles.
    private bool _leftSettled;
    private readonly RepeatWindow _quickReports;

    // Longer than a refresh takes, and far shorter than a real change of hands is apart.
    private static readonly TimeSpan OwnershipSettles = TimeSpan.FromMinutes(1);

    // The lines saying the chain is the radio's, or on the ARGB sync box's slot, and the line saying
    // it no longer is. Neither is a failure: an owner whose kit drives the chain, or who has the box,
    // lives in that state for weeks, so they are not RunLog runs, which would sum a fourth build in an
    // hour up as "still failing" every hour. Each pair is written for the first three times in an
    // hour the state is entered (the budgets are the process's, so the builds a refresh makes count
    // too), the line leaving it only when the line entering it was written, and nothing after that.
    private readonly RepeatWindow _radioLines;
    private readonly RepeatWindow _syncBoxLines;
    private bool _radioLineWritten;
    private bool _syncBoxLineWritten;

    // The transport generation under which the status last named _mac. A newer one means the
    // transport lost its handle to the device and its next transfer reopens the path, so whatever
    // answers there is identified before anything is sent to it: a re-enumerated receiver may have
    // been power-cycled, and the path may even carry another receiver.
    private int _identifiedGeneration;

    // Set, and never cleared, once the device on the path answered with another address.
    private volatile bool _anotherReceiver;
    private readonly ReconnectReplay _reconnectReplay;

    // Whether a reconnect is among the first three in an hour, and so logged with the re-send that follows it.
    private readonly RepeatWindow _reconnects;

    // A reply that comes late stays in the receiver's IN endpoint and would be read as the next
    // command's; once one is missed or read out of turn, the next exchange drains the pipe first.
    private readonly StaleReplyDrain _drain;

    // The runs of drains that found replies left over, logged under the Log Volume rule.
    private readonly RunLog _runs;

    // Set once the build has identified the receiver: a drain during the build is not logged, since a
    // build that fails is retried as a new controller and one that succeeds says how many attempts it took.
    private bool _identified;

    // The status is asked for this many times at the build, a drain before each after a slip, so one
    // late or stray reply does not leave the receiver unbuilt until FanControl's next refresh. L-Connect
    // asks again on its receiver timer, every round, until a status is valid (SetStatus: "wait for the
    // next round").
    private const int BuildStatusAttempts = 3;

    // RunLog key of a drain that found replies left over from earlier commands.
    private const string ReplyOrderKey = "reply order";

    /// <summary>
    /// Take ownership of the receiver and read its status for its address and fan count, asking up
    /// to three times. Throws when the receiver does not answer, or answers with something other than
    /// its status, at all three.
    /// The chain gets no sensors until <see cref="SettleOwnership"/> says it is driven here.
    /// </summary>
    public FlexReceiverController(
        int index,
        IDeviceTransport transport,
        FlexReceiverFamily family,
        IClock clock,
        ILog log,
        WirelessProcessState processState,
        LogBudgets? budgets = null) {
        _index = index;
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _family = family;
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _processState = processState ?? throw new ArgumentNullException(nameof(processState));
        _reconnectReplay = new ReconnectReplay(_clock);
        string owner = "F" + index.ToString(CultureInfo.InvariantCulture);
        _reconnects = LogBudgets.WindowOf(budgets, owner + " reconnects", _clock);
        _drain = new StaleReplyDrain(_transport, FlexReceiverProtocol.PacketLength);
        _runs = new RunLog(owner, _log, _clock, budgets);
        _quickReports = LogBudgets.WindowOf(budgets, owner + " quick changes of hands", _clock);
        _radioLines = LogBudgets.WindowOf(budgets, owner + " radio lines", _clock);
        _syncBoxLines = LogBudgets.WindowOf(budgets, owner + " sync box lines", _clock);

        // A build past the third of this receiver in an hour, which only a FanControl refreshing again
        // and again makes, sends its first speed without a line, as if it had been logged already.
        if (!LogBudgets.WindowOf(budgets, owner + " builds", _clock).IsLogged()) {
            _loggedDuty = 0;
        }

        WirelessDeviceRecord status;
        byte[] reply;
        string? firstFailure = null;
        int attempt = 1;
        while (true) {
            try {
                status = ReadStatus(null, out reply);
                break;
            } catch (IOException ex) when (attempt < BuildStatusAttempts && !_transport.IsFaulted) {
                // Asked again, after a drain when the failure was a slip; the last attempt's failure fails
                // the build, and so does one that lost the handle, which the transport reopens on its backoff.
                firstFailure ??= ex.Message;
                attempt++;
            }
        }

        _mac = status.Mac;
        MacText = status.MacText;
        _label = "Lian Li " + FlexReceiverProtocol.ProductName(family) + " USB " + MacText.Substring(MacText.Length - 6);
        _fanCount = status.FanCount;
        _lastStatus = status;
        _identifiedGeneration = _transport.Generation;
        _identified = true;
        if (firstFailure != null) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "F{0}:{1} answered the status request at attempt {2} of {3}; the first failed: {4}",
                _index,
                MacText,
                attempt,
                BuildStatusAttempts,
                firstFailure));
        }

        NoteFirstStatus(reply);
        NoteNotEchoed(reply);
    }

    /// <summary>
    /// Raised on the worker thread when the chain changed hands with the wireless controller
    /// either way, reported a fan it had not before, or turned out to be another receiver. The
    /// plugin answers each as <see cref="FlexReceiverChange"/> says.
    /// </summary>
    public event EventHandler<FlexReceiverChange>? Changed;

    /// <summary>The receiver's RF address as twelve lowercase hex digits: the key of its sensor ids, in either mode.</summary>
    public string MacText { get; }

    /// <summary>How many fans the receiver last reported, 0-4.</summary>
    public int FanCount {
        get {
            lock (_lock) {
                return _fanCount;
            }
        }
    }

    /// <summary>
    /// Whether the chain is the wireless controller's at this moment: bound to its master, heard by
    /// it and naming it, so nothing is sent to it over USB. Read from the shared state every time.
    /// </summary>
    public bool IsLeftToWireless => _processState.IsBoundToMaster(MacText);

    /// <summary>
    /// Whether the chain's sensors are this controller's at this moment: the device on the path has
    /// answered as this receiver since the transport last opened it, and the radio does not have
    /// the chain. A speed goes out only then.
    /// </summary>
    public bool IsDrivingChain
        => !_anotherReceiver && Volatile.Read(ref _identifiedGeneration) == _transport.Generation && !IsLeftToWireless;

    /// <summary>The chain's sensors while it is driven here (see <see cref="IsDrivingChain"/>); none while it is retained only.</summary>
    public IEnumerable<string> DrivenSensorIds {
        get {
            if (!IsDrivingChain) {
                yield break;
            }

            bool hasControl;
            int readings;
            lock (_lock) {
                hasControl = _hasControl;
                readings = _speeds.Count;
            }

            if (hasControl) {
                yield return ControlId;
            }

            for (int slot = 0; slot < readings; slot++) {
                yield return FanId(slot);
            }
        }
    }

    /// <summary>One control for the chain once a fan is reported while it is driven here; none before.</summary>
    public int ChannelCount {
        get {
            lock (_lock) {
                return _hasControl ? 1 : 0;
            }
        }
    }

    /// <inheritdoc />
    public int FanSpeedCount {
        get {
            lock (_lock) {
                return _speeds.Count;
            }
        }
    }

    /// <summary>The one control exists only once a fan is reported, so it is populated.</summary>
    public bool IsChannelPopulated(int channel) => true;

    /// <summary>
    /// The sensor identity of the chain's control, keyed on the receiver's RF address exactly as the
    /// wireless controller keys the same chain's. The RPM half names the first fan's reading, which
    /// the plugin registers through <see cref="IFanSpeedSource"/>.
    /// </summary>
    public ChannelDescriptor Describe(int channel)
        => new ChannelDescriptor(ControlId, _label, FanId(0), FanName(0));

    /// <inheritdoc />
    public FanSpeedDescriptor DescribeFanSpeed(int index) => new FanSpeedDescriptor(FanId(index), FanName(index));

    /// <inheritdoc />
    public void ReplayOnReconnect(Func<bool> replay) => _reconnectReplay.Register(replay);

    /// <summary>
    /// Decide, once whose the chain is can be known (after the wireless pair's build in a scan, or
    /// straight after construction on a rebuild), whether it is driven here now: if the radio does
    /// not have it, it gets its sensors. Called once after construction; every poll decides again.
    /// </summary>
    public void SettleOwnership() {
        bool bound = IsLeftToWireless;
        _noticedBound = bound;
        _reportedBound = bound;
        if (bound) {
            EnterState(_radioLines, ref _radioLineWritten, string.Format(
                CultureInfo.InvariantCulture,
                "F{0}:{1} is bound to the L-Wireless controller's master, which drives it; left to the radio, with no sensors of its own",
                _index,
                MacText));
            return;
        }

        _ = EnsureSensors();
        Publish(_lastStatus);
        NoticeSyncBox(_lastStatus);
    }

    // ---------- FanControl-thread methods (no I/O) ----------

    /// <summary>Set the commanded duty for the chain, kept for it in the shared state: whichever controller drives the chain pushes it.</summary>
    public void SetTarget(int channel, int duty) => _processState.SetChainTarget(MacText, duty);

    /// <summary>Release the chain so the keepalive stops asserting it (used by Reset); the receiver keeps what it last had.</summary>
    public void ReleaseChannel(int channel) => _processState.ReleaseChainTarget(MacText);

    /// <summary>The first fan's last reported speed, which stands for the control; null while there is none.</summary>
    public float? GetRpm(int channel) => GetFanSpeed(0);

    /// <inheritdoc />
    public float? GetFanSpeed(int index) {
        if (_anotherReceiver) {
            return null;
        }

        lock (_lock) {
            return index < _speeds.Count && !_readingsForgotten ? _speeds[index] : (float?)null;
        }
    }

    // ---------- worker-thread I/O (the only place the receiver is touched) ----------

    /// <summary>
    /// Send the chain its duty when it changed or is due its re-send, if a speed may go to it over
    /// USB at this moment (<see cref="IsDrivingChain"/>). L-Connect sends a speed only when the user
    /// changes something and relies on the receiver holding it; the plugin re-asserts it on the
    /// usual keepalive interval, the same command, so a receiver that reset or reconnected is driven
    /// again within it.
    /// </summary>
    public void ApplyPending() {
        if (_anotherReceiver) {
            return;
        }

        // After the handle was lost the device on the path is identified before anything is sent
        // to it (the status request is what reopens the path); a failed read throws to the worker's
        // catch and is tried again next tick. Its status is the chain's from now, so the speed sent
        // straight after is built from the fan types and count it reports.
        if (_transport.Generation != _identifiedGeneration) {
            if (!TryReadStatus(out WirelessDeviceRecord reopened)) {
                return;
            }

            TakeStatus(reopened);
        }

        // Registered work still owed after the reconnect (it reported failure then) is tried again
        // here, on the identified path, before the duty.
        _reconnectReplay.Apply();

        // The decision, from the shared state now: the radio's chain gets nothing over USB, and the
        // duty is the one the host last commanded for the chain, whichever controller it told. A
        // chain on the sync box's slot still gets its speed (NoticeSyncBox says why).
        if (IsLeftToWireless) {
            return;
        }

        int target = _processState.ChainTarget(MacText);
        int lastWritten;
        DateTime lastWrite;
        int fanCount;
        bool hasControl;
        lock (_lock) {
            lastWritten = _lastWritten;
            lastWrite = _lastWriteUtc;
            fanCount = _fanCount;
            hasControl = _hasControl;
        }

        // A chain that has never reported a fan has no control, so nothing to send; once it has, a
        // count that drops to 0 still gets one slot, as L-Connect sends Math.Max(1, fanNum).
        if (!hasControl || !ChannelWriteDecision.ShouldWrite(target, lastWritten, lastWrite, _clock.UtcNow, ChannelWriteDecision.RefreshInterval)) {
            return;
        }

        // The last status record's per-slot fan types decide a stopped SL-INF FLEX LCD fan's byte.
        byte[] command = FlexReceiverProtocol.EncodeSpeed(_family, target, fanCount, _lastStatus.FanTypes);
        byte[] reply = Exchange(command);
        // The exception's text is fixed, since the worker's fault log writes every new one and a
        // refused speed is sent again every tick: a reply's changing bytes in it would write a line a
        // tick. The bytes are said once for the process instead.
        if (!FlexReceiverProtocol.IsSpeedAccepted(reply)) {
            if (_processState.NoteOnce("flex speed refused " + MacText)) {
                _log.Write(string.Format(
                    CultureInfo.InvariantCulture,
                    "F{0}:{1} refused a speed write with reply {2:x2} {3:x2} (said once)",
                    _index,
                    MacText,
                    reply[0],
                    reply[1]));
            }

            throw new IOException(MacText + " refused the speed write");
        }

        DateTime writtenAt = _clock.UtcNow;
        bool first;
        bool afterReconnect;
        lock (_lock) {
            _lastWritten = target;
            _lastWriteUtc = writtenAt;
            first = _loggedDuty < 0;
            _loggedDuty = target;
            afterReconnect = _resendAfterReconnect;
            _resendAfterReconnect = false;
        }

        // Only the first speed is logged, with every slot's byte sent for it (an SL-INF FLEX LCD chain
        // at 0% sends its screen fans and plain fans different bytes), and the one re-send that follows
        // a reconnect, since that is the receiver being driven again. Each later change and the
        // keepalive re-send are not: a curve moves the speed hundreds of times a day.
        if (first) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "Set F{0}:{1} = {2}% (PWM {3} to {4} fan(s))",
                _index,
                MacText,
                target,
                string.Join(", ", command.Skip(1).Take(Math.Max(1, fanCount)).Select(b => b.ToString(CultureInfo.InvariantCulture))),
                Math.Max(1, fanCount)));
        } else if (afterReconnect) {
            _log.Write(string.Format(CultureInfo.InvariantCulture, "F{0}:{1} duty re-sent after the reconnect", _index, MacText));
        }
    }

    /// <inheritdoc />
    public void ForgetReadings() {
        lock (_lock) {
            _readingsForgotten = true;
        }
    }

    /// <summary>
    /// Read the status record, as L-Connect's receiver timer does every second: publish every fan's
    /// speed, add a reading for a fan reported for the first time while the chain is driven here,
    /// and notice the chain changing hands with the wireless controller.
    /// </summary>
    public void PollRpm() {
        _runs.SumUpIfDue();
        if (_anotherReceiver || !TryReadStatus(out WirelessDeviceRecord status)) {
            return;
        }

        TakeStatus(status);
        bool bound = IsLeftToWireless;
        FlexReceiverChange? change = null;
        if (bound != _noticedBound) {
            DateTime now = _clock.UtcNow;
            _leftSettled = _noticedBound == _reportedBound && ClockSpan.Since(now, _noticedUtc) >= OwnershipSettles;
            _noticedBound = bound;
            _noticedUtc = now;
            if (bound) {
                EnterState(_radioLines, ref _radioLineWritten, string.Format(
                    CultureInfo.InvariantCulture,
                    "F{0}:{1} is now bound to the L-Wireless controller's master, which drives it; nothing more is sent over USB",
                    _index,
                    MacText));
            } else {
                // Back from the radio: whatever the receiver holds now is the radio's or the
                // motherboard's, so the duty goes out on the next tick whether or not it changed.
                lock (_lock) {
                    _lastWritten = -2;
                }

                LeaveState(ref _radioLineWritten, string.Format(
                    CultureInfo.InvariantCulture,
                    "F{0}:{1} is no longer bound to the L-Wireless controller's master; driven over USB",
                    _index,
                    MacText));
                _ = EnsureSensors();
            }
        } else if (!bound && EnsureSensors()) {
            change = FlexReceiverChange.FanReported;
        }

        if (OwnershipToReport(bound)) {
            change = bound ? FlexReceiverChange.TakenByRadio : FlexReceiverChange.ReleasedByRadio;
        }

        // After the sensors, so a reading added for a fan just reported carries this poll's value.
        Publish(status);
        if (!bound) {
            NoticeSyncBox(status);
        }

        if (change is FlexReceiverChange noticed) {
            Changed?.Invoke(this, noticed);
        }
    }

    public void Dispose() {
        _runs.Flush();
        _transport.Dispose();
    }

    private string ControlId => WirelessSensorIds.GroupControlId(MacText);

    private string FanId(int slot) => WirelessSensorIds.FanId(MacText, slot);

    private string FanName(int slot) => _label + " Fan " + (slot + 1).ToString(CultureInfo.InvariantCulture) + " RPM";

    // Every command is answered with one packet, which is read and returned so it is never left in
    // the pipe to be read as the next request's reply (SendAndRead reads after every write). A reply
    // that did not come, or that echoes the other command, is a slip: the reply it stands for may
    // still be in the pipe, so the next exchange drains it first (StaleReplyDrain).
    private byte[] Exchange(byte[] command) {
        int? drained = _drain.DrainIfSlipped();
        if (drained > 0 && _identified) {
            _runs.Failed(ReplyOrderKey, "replies left over", string.Format(
                CultureInfo.InvariantCulture,
                "F{0}:{1}: {2} reply packet(s) left over from earlier commands were drained from the receiver's pipe, as L-Connect drains it after every reply",
                _index,
                MacText,
                drained));
        }

        _transport.Write(command);
        byte[] reply;
        try {
            reply = _transport.Read(FlexReceiverProtocol.PacketLength);
        } catch (DeviceReplyMissingException) {
            _drain.Slipped();
            throw;
        }

        if (FlexReceiverProtocol.IsOtherCommandsReply(command, reply)) {
            _drain.Slipped();
        } else if (_runs.IsFailing(ReplyOrderKey)) {
            _runs.Recovered(ReplyOrderKey, string.Format(
                CultureInfo.InvariantCulture, "F{0}:{1}: the receiver's replies are in turn again", _index, MacText));
        }

        return reply;
    }

    // The receiver's first status reply whole, once per process for each receiver, so the first
    // owner's log holds the bytes the record is decoded from.
    private void NoteFirstStatus(byte[] reply) {
        if (_processState.NoteOnce("flex status " + MacText)) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture, "F{0}:{1} status reply: {2}", _index, MacText, Hex(reply)));
        }
    }

    // The status record, refused when it is too short or names no address, as
    // UsbRecevierController.StatusFailReason refuses it. One that does not echo the command is taken,
    // as SetStatus takes it; the caller says so once (NoteNotEchoed). The one safety the plugin adds
    // is against a stray packet: a non-echo reply at the build, when no address is known yet, or one
    // naming another address than the one held, has the status asked for again at once, and is taken
    // (as the receiver's identity, or for TryReadStatus to find another receiver on the path) only
    // when that reply names the same address; otherwise this read is refused, and the build fails
    // and is retried, or the tick's read is tried again next tick.
    // An echoing reply naming another address is taken as it is. The refusals' messages are fixed
    // text, since the worker's fault log writes every new message: a reply's changing bytes in them
    // would write a line a tick. The bytes of the first refused reply are logged once instead.
    private WirelessDeviceRecord ReadStatus(byte[]? knownMac, out byte[] reply) {
        reply = Exchange(FlexReceiverProtocol.EncodeStatusRequest());
        WirelessDeviceRecord? status = FlexReceiverProtocol.DecodeStatus(reply);
        if (status is null) {
            throw Refused("the receiver answered the status request with no address, not its status", reply, knownMac);
        }

        if (FlexReceiverProtocol.IsStatusEcho(reply) || (knownMac != null && SameBytes(status.Mac, knownMac))) {
            return status;
        }

        byte[] again = Exchange(FlexReceiverProtocol.EncodeStatusRequest());
        WirelessDeviceRecord? confirmed = FlexReceiverProtocol.DecodeStatus(again);
        if (confirmed is null || !SameBytes(confirmed.Mac, status.Mac)) {
            throw Refused(
                knownMac is null
                    ? "the receiver answered the status request without its echo, and did not name the same receiver again; not taken as its status"
                    : "the receiver answered the status request without its echo, naming another receiver, and did not name it again; not taken as its status",
                reply,
                knownMac);
        }

        reply = again;
        return confirmed;
    }

    // A refused status reply's exception, with its first bytes logged the first time a reply is
    // refused after a build in the process (a build that fails is retried as a new controller, so it
    // logs nothing). Once for the process, not per controller, since every refresh builds one again;
    // the exception's own text is fixed, since a reply that changes from read to read would otherwise
    // make every failure message new.
    private IOException Refused(string reason, byte[] reply, byte[]? knownMac) {
        if (knownMac != null && _processState.NoteOnce("flex refused " + MacText)) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "F{0}:{1}: a status reply was refused ({2}); it began {3} (said once)",
                _index,
                MacText,
                reason,
                Head(reply)));
        }

        return new IOException(reason);
    }

    // Say once for the process that the receiver answers the status request without echoing it, as
    // UsbRecevierController.SetStatus warns once.
    private void NoteNotEchoed(byte[] reply) {
        if (FlexReceiverProtocol.IsStatusEcho(reply) || !_processState.NoteOnce("flex not echoed " + MacText)) {
            return;
        }

        _log.Write(string.Format(
            CultureInfo.InvariantCulture,
            "F{0}:{1} answers the status request with {2}, not its echo; taken, as L-Connect 2.2.1 takes it (said once)",
            _index,
            MacText,
            Head(reply)));
    }

    // The status as the chain's latest: its fan types decide a stopped SL-INF FLEX LCD fan's byte,
    // its count the speed command's slots, and its receiver slot whether it is on the sync box's.
    private void TakeStatus(WirelessDeviceRecord status) {
        _lastStatus = status;
        lock (_lock) {
            _fanCount = status.FanCount;
        }
    }

    // A device the ARGB sync box holds reports receiver slot 0xF0 (RfDevice.rx_type's setter sets IsSync).
    // L-Connect 2.2.1 sends such a chain no wired speed only when the box is plugged into this PC and
    // the device names it (RfDevice.GetStatus calls it BindLink only when ArgbSyncController's box is
    // connected and SyncMacStr is the device's master, and canWriteFanCurve refuses a BindLink
    // device); it then drives the chain through the box (ArgbSyncController.SetPWM). The plugin never
    // opens the box and cannot see whether it is connected, so it keeps sending the speed over USB,
    // as v1.1.47 did, rather than leave the chain with no speed from anything: a departure from
    // 2.2.1 for an owner of the box whose box is connected.
    private static bool IsOnSyncBoxSlot(WirelessDeviceRecord status) => status.ReceiverType == WirelessProtocol.SyncReceiverType;

    // Whether the plugin is to be told the chain changed hands now (see _reportedBound): the chain is
    // not in the hands it was last told of, and either those had held for OwnershipSettles when it
    // left them, or the new ones have held that long, or it is among the first three quick changes
    // in an hour. A quick change past them is counted while the flips go on, so they stay untold.
    private bool OwnershipToReport(bool bound) {
        if (bound == _reportedBound
            || (!_leftSettled && ClockSpan.Since(_clock.UtcNow, _noticedUtc) < OwnershipSettles && !_quickReports.IsLogged())) {
            return false;
        }

        _reportedBound = bound;
        _leftSettled = false;
        return true;
    }

    // Log the chain going to the sync box's slot and leaving it, once each way, for the first three
    // times in an hour it goes there.
    private void NoticeSyncBox(WirelessDeviceRecord status) {
        bool held = IsOnSyncBoxSlot(status);
        if (held == _noticedSyncBox) {
            return;
        }

        _noticedSyncBox = held;
        if (held) {
            EnterState(_syncBoxLines, ref _syncBoxLineWritten, string.Format(
                CultureInfo.InvariantCulture,
                "F{0}:{1} reports receiver slot 0xf0, the ARGB sync box's: its speed still goes out over USB, since whether the box is connected cannot be seen (L-Connect 2.2.1 drives it through the box when it is)",
                _index,
                MacText));
            return;
        }

        LeaveState(ref _syncBoxLineWritten, string.Format(
            CultureInfo.InvariantCulture, "F{0}:{1} no longer reports the ARGB sync box's receiver slot", _index, MacText));
    }

    // The chain entered a state its owner can live in for weeks: write the line saying so if it is
    // among the first three in an hour, and remember whether it was, for the line leaving it.
    private void EnterState(RepeatWindow lines, ref bool written, string line) {
        written = lines.IsLogged();
        if (written) {
            _log.Write(line);
        }
    }

    // The chain left that state: say so only when entering it was said.
    private void LeaveState(ref bool written, string line) {
        if (written) {
            written = false;
            _log.Write(line);
        }
    }

    // A reply's first bytes, for the said-once lines: the command byte, the address and the master.
    private static string Head(byte[] reply) => Hex(reply.Take(13));

    private static string Hex(IEnumerable<byte> bytes)
        => string.Join(" ", bytes.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));

    // The status of the receiver on the path, which must name this address: false, with the
    // receiver given up on permanently, when it names another (two receivers swapped between ports while
    // the host slept, say), so nothing is sent to it again, its readings read nothing and the plugin is
    // told once. When the transport has reopened the device since it was last identified, the same
    // read identifies it again, and the registered replay and the duty follow. A read that throws
    // leaves everything as it was, to be tried again next tick.
    private bool TryReadStatus(out WirelessDeviceRecord status) {
        int generation = _transport.Generation;
        status = ReadStatus(_mac, out byte[] reply);
        if (!SameBytes(status.Mac, _mac)) {
            _anotherReceiver = true;
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "F{0}:{1}: the receiver on its path now answers as {2}; nothing more is sent on it, and a refresh is asked for to plan it again",
                _index,
                MacText,
                status.MacText));
            Changed?.Invoke(this, FlexReceiverChange.AnotherReceiverAnswered);
            return false;
        }

        NoteNotEchoed(reply);

        if (generation != _identifiedGeneration) {
            _reconnectReplay.Owe(generation);
            _reconnectReplay.Apply();
            bool logged = _reconnects.IsLogged();
            lock (_lock) {
                _lastWritten = -2;
                _resendAfterReconnect = logged;
            }

            Volatile.Write(ref _identifiedGeneration, generation);
            if (logged) {
                _log.Write(string.Format(
                    CultureInfo.InvariantCulture,
                    "F{0}:{1} reconnected and answers as the same receiver (transport generation {2})",
                    _index,
                    MacText,
                    generation));
            }
        }

        return true;
    }

    // Every registered reading, from the record. A decoded RPM is twelve bits, so no reading a
    // record can carry is beyond what a fan could produce.
    private void Publish(WirelessDeviceRecord status) {
        lock (_lock) {
            for (int slot = 0; slot < _speeds.Count; slot++) {
                _speeds[slot] = status.Rpm[slot];
            }

            _readingsForgotten = false;
        }
    }

    // Give the chain the sensors its fan count now needs: the control once a fan is reported (a
    // chain without fans is never written, as NeedSyncPwm never writes a device without fans), and a
    // reading per reported fan. Only added to. Returns whether any was added.
    private bool EnsureSensors() {
        lock (_lock) {
            int before = (_hasControl ? 1 : 0) + _speeds.Count;
            if (_fanCount > 0) {
                _hasControl = true;
            }

            while (_speeds.Count < _fanCount) {
                _speeds.Add(0f);
            }

            return (_hasControl ? 1 : 0) + _speeds.Count != before;
        }
    }

    private static bool SameBytes(byte[] a, byte[] b) {
        for (int i = 0; i < a.Length; i++) {
            if (a[i] != b[i]) {
                return false;
            }
        }

        return true;
    }
}
