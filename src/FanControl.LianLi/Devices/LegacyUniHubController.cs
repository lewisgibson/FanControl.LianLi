using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Devices;

/// <summary>
/// Coordinates the original Uni Hub (0x0CF2:0x7750): four fan channels driven with vendor control
/// transfers on its WinUSB interface (see <see cref="LegacyUniHubProtocol"/>). Like the other
/// controllers, the FanControl-thread methods only touch locked in-memory state and every transfer
/// happens on the worker-thread methods. Nothing is written until FanControl gives a channel a speed,
/// and then not until <see cref="EngageGrace"/> has passed, so every control of FanControl's first
/// pass is in; from then on every channel is set as L-Connect 1's SetFan sets it (deviceFan.js): a channel
/// FanControl drives gets its duty as a target of 800 to 1900 rpm, written to its speed register
/// with its rpm/duty switch set to rpm, and a channel it does not drive - never given a speed, or
/// released - is handed to the motherboard's PWM header as L-Connect 1 hands one over, with
/// SetFanDuty(channel, 0) (Ec_SetFanDuty: the switch set to duty, then a duty of 0). After the
/// channels the fan control mode names the ones on the header, and is committed, in the order and
/// with the pauses L-Connect 1 uses. A released channel thus goes back to the header, the fail-safe
/// side, and is taken back when FanControl drives it again. Each speed is re-sent every
/// <see cref="ChannelWriteDecision.RefreshInterval"/>, with the mode: that is the plugin's own safety
/// re-send, which the other Uni controllers need and this hub is given for the same reason, not
/// something L-Connect 1 does (it writes only when a setting is applied, the hub is plugged in or it
/// starts). Everything is re-sent after the transport reopens the device, since a hub that was
/// re-enumerated may have reset. Each channel's rpm is read back from the hub.
/// </summary>
internal sealed class LegacyUniHubController : IFanDevice {
    // L-Connect 1 sends a speed and its commit back to back, then waits 50 ms after each channel and
    // after the mode and its commit (deviceFan.js, SetFan, lines 340 to 355), and 50 ms after the
    // lighting source (SetArgb, line 363).
    internal static readonly TimeSpan CommandGap = TimeSpan.FromMilliseconds(50);

    // How many rpm reads the startup population probe takes per channel.
    internal const int PopulationProbeReads = 3;

    // How long the hub waits after FanControl first gives a channel a speed before it writes
    // anything. FanControl sets every control bound to a curve in the same pass of its update loop,
    // the first one after Load, one after another; the worker wakes at the first, and writing then
    // would hand the channels whose Set has not arrived yet to the motherboard header and take each
    // back a tick later. Two passes at FanControl's default update interval of a second, so the
    // controls of the first pass, and of a curve that settles a pass late, are all in before the hub
    // is set up. Until then it holds what it held before the plugin started.
    internal static readonly TimeSpan EngageGrace = TimeSpan.FromSeconds(2);

    // What _lastWritten holds for a channel handed to the motherboard header, and for one written
    // nothing since setup (or since the hub was last reopened).
    private const int HandedOver = -1;
    private const int NotWritten = -2;

    private readonly int _index;
    private readonly IDeviceTransport _transport;
    private readonly IClock _clock;
    private readonly IDelay _delay;
    private readonly ILog _log;

    private readonly object _lock = new object();
    private long _polls;                                                              // polls made so far, the age of a reading (PolledReading); guarded by _lock
    private readonly int[] _target = new int[LegacyUniHubProtocol.ChannelCount];       // commanded duty %, -1 = unassigned
    private readonly int[] _lastWritten = new int[LegacyUniHubProtocol.ChannelCount];  // last duty written, HandedOver, or NotWritten since setup
    private readonly DateTime[] _lastWriteUtc = new DateTime[LegacyUniHubProtocol.ChannelCount];
    private readonly PolledReading[] _rpm = new PolledReading[LegacyUniHubProtocol.ChannelCount];
    private readonly bool[] _rpmImplausible = new bool[LegacyUniHubProtocol.ChannelCount];

    // Fixed by ProbePopulation before Describe is read; every channel is shown until then.
    private readonly bool[] _populated = { true, true, true, true };

    // Whether the fan control mode still has to follow a channel write. Set by every channel write
    // and cleared only once the mode and its commit went through, so a tick that fails after its
    // channels still sends the mode on the next one, with nothing else due. Worker-thread only.
    private bool _modeOwed;

    // Whether FanControl has driven a channel since the plugin started, and since when a channel has
    // had a speed before that (EngageGrace). Until it has, the hub is left as it was found; once it
    // has, a channel without a speed is on the motherboard header, even after every channel is
    // released. Worker-thread only.
    private bool _engaged;
    private bool _speedSeen;
    private DateTime _speedSeenUtc;

    // Channels to send again without a line, after a reconnect that was itself not logged (see
    // RepeatWindow); each is cleared by the channel's next write. Worker-thread only.
    private readonly bool[] _resendQuietly = new bool[LegacyUniHubProtocol.ChannelCount];
    private readonly RepeatWindow _reconnects;

    // Each channel's runs of implausible readings, which a hub that keeps coming back can start on
    // every reconnect: the first three in an hour in full, then summed up (RunLog). Worker-thread only.
    private readonly RunLog _runs;

    // The transport generation the hub was last set up under; see HydroShiftCurveController.
    private int _setUpGeneration;
    private readonly ReconnectReplay _reconnectReplay;

    public LegacyUniHubController(int index, IDeviceTransport transport, IClock clock, IDelay delay, ILog log) {
        _index = index;
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _delay = delay ?? throw new ArgumentNullException(nameof(delay));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _setUpGeneration = _transport.Generation;
        _reconnectReplay = new ReconnectReplay(_clock);
        _reconnects = new RepeatWindow(_clock);
        _runs = new RunLog("U" + index.ToString(CultureInfo.InvariantCulture), _log, _clock);
        for (int channel = 0; channel < LegacyUniHubProtocol.ChannelCount; channel++) {
            _target[channel] = -1;
            _lastWritten[channel] = NotWritten;
            _lastWriteUtc[channel] = DateTime.MinValue;
        }
    }

    public int ChannelCount => LegacyUniHubProtocol.ChannelCount;

    public bool IsChannelPopulated(int channel) => _populated[channel];

    /// <summary>
    /// The same id scheme as the other Uni controllers, LianLi/{index}/ch{channel}, so a saved curve
    /// binding survives a restart.
    /// </summary>
    public ChannelDescriptor Describe(int channel) {
        return new ChannelDescriptor(
            $"LianLi/{_index}/ch{channel}/ctl",
            $"Lian Li Uni Hub #{_index + 1} Ch {channel + 1}",
            $"LianLi/{_index}/ch{channel}/fan",
            $"Lian Li Uni Hub #{_index + 1} Ch {channel + 1} RPM");
    }

    /// <inheritdoc />
    public void ReplayOnReconnect(Func<bool> replay) => _reconnectReplay.Register(replay);

    // ---------- setup (composition root, before the worker starts) ----------

    /// <summary>
    /// Read the hub's firmware version, proving the vendor transfers reach it, and check it identifies
    /// the hub as L-Connect 1 checks it. Throws <see cref="IOException"/> when the hub does not answer,
    /// answers as something else, or is of a kind L-Connect 1 refuses to drive, so a hub that cannot be
    /// driven is skipped instead of registered, and the caller logs why.
    /// </summary>
    public string ReadFirmwareVersion() {
        byte[] version = _transport.VendorRead(
            LegacyUniHubProtocol.ReadRequest, LegacyUniHubProtocol.VersionRegister, LegacyUniHubProtocol.VersionLength);
        var parts = new string[version.Length];
        for (int i = 0; i < version.Length; i++) {
            parts[i] = version[i].ToString("x", CultureInfo.InvariantCulture);
        }

        string text = string.Join(".", parts);
        if (!LegacyUniHubProtocol.IsHubVersion(version)) {
            throw new IOException(string.Format(
                CultureInfo.InvariantCulture,
                "U{0} firmware version reply [{1}] is not an original Uni Hub's (five bytes, the first 0xe0)",
                _index,
                text));
        }

        // L-Connect 1 writes no register to a hub of any other kind (LianLi.dll, the version check
        // after its read of 0xB500), and the register map is only known for the kinds it does drive.
        if (!LegacyUniHubProtocol.IsKnownVersionKind(version)) {
            throw new IOException(string.Format(
                CultureInfo.InvariantCulture,
                "U{0} firmware {1} is of a kind L-Connect 1 refuses (the fourth byte's low nibble is not 1 or 2), so it is not driven",
                _index,
                text));
        }

        return text;
    }

    /// <summary>
    /// Decide which channels have a fan from a burst of rpm reads, as the other Uni controllers do
    /// (<see cref="ChannelPopulationDecision"/>): a channel with a spinning fan reads a plausible
    /// non-zero rpm, an empty one reads 0. A read that fails throws; the caller guards this call, so
    /// a fault leaves every channel shown, never loses the hub.
    /// </summary>
    public void ProbePopulation() {
        var counts = new int[LegacyUniHubProtocol.ChannelCount];
        for (int read = 0; read < PopulationProbeReads; read++) {
            for (int channel = 0; channel < LegacyUniHubProtocol.ChannelCount; channel++) {
                int? rpm = LegacyUniHubProtocol.DecodeRpm(ReadRpm(channel));
                if (rpm.HasValue && rpm.Value > 0 && ChannelReadDecision.IsPlausible(rpm.Value)) {
                    counts[channel]++;
                }
            }
        }

        bool[] populated = ChannelPopulationDecision.Resolve(counts, PopulationProbeReads);
        Array.Copy(populated, _populated, populated.Length);
    }

#if ENABLE_ARGB
    /// <summary>
    /// ARGB build only: hand the fans' lighting to the motherboard's ARGB header, as L-Connect 1's
    /// ARGB switch does, and commit it. Called by the composition root at setup and again after
    /// every reconnect, since a re-enumerated hub may have reset; it throws on a failed transfer.
    /// </summary>
    public void HandLightingToMotherboard() {
        WritePair(
            LegacyUniHubProtocol.ActionRegister,
            LegacyUniHubProtocol.EncodeLightingSource(fromMotherboard: true),
            LegacyUniHubProtocol.CommitRegister,
            LegacyUniHubProtocol.EncodeCommit());
    }

    /// <summary>
    /// ARGB build only: owe the registered reconnect work now, as a reconnect does, so the next tick
    /// tries it and the keepalive interval retries it until it reports itself done. For a handover
    /// the hub refused at setup.
    /// </summary>
    public void OweReplay() => _reconnectReplay.Owe(_transport.Generation);
#endif

    // ---------- FanControl-thread methods (no I/O) ----------

    public void SetTarget(int channel, int duty) {
        lock (_lock) {
            _target[channel] = duty;
        }
    }

    public void ReleaseChannel(int channel) {
        lock (_lock) {
            _target[channel] = -1;
        }
    }

    /// <summary>The last measured rpm for a channel, or null until one is read or once it has not been refreshed for too many polls (<see cref="PolledReading"/>).</summary>
    public float? GetRpm(int channel) {
        lock (_lock) {
            return _rpm[channel].ValueAt(_polls);
        }
    }

    // ---------- worker-thread I/O ----------

    /// <summary>
    /// Push every channel whose target changed or is due for its re-send, hand every channel without
    /// a speed to the motherboard header, then send the fan control mode. A channel the hub refuses
    /// does not hold up the others or the mode, as L-Connect 1 carries on to the next channel when one
    /// fails (deviceFan.js, SetFan): the mode names what went through, and the refusal is thrown once
    /// the rest is sent, so the loop logs it and the channel is tried again on the next tick.
    /// </summary>
    public void ApplyPending() {
        ReplaySetupIfReconnected();

        var targets = new int[LegacyUniHubProtocol.ChannelCount];
        var lastWritten = new int[LegacyUniHubProtocol.ChannelCount];
        var lastWrite = new DateTime[LegacyUniHubProtocol.ChannelCount];
        lock (_lock) {
            Array.Copy(_target, targets, targets.Length);
            Array.Copy(_lastWritten, lastWritten, lastWritten.Length);
            Array.Copy(_lastWriteUtc, lastWrite, lastWrite.Length);
        }

        DateTime now = _clock.UtcNow;
        if (!_engaged) {
            if (!Array.Exists(targets, target => target >= 0)) {
                _speedSeen = false;
                return;
            }

            if (!_speedSeen) {
                _speedSeen = true;
                _speedSeenUtc = now;
            }

            if (ClockSpan.Since(now, _speedSeenUtc) < EngageGrace) {
                return;
            }

            _engaged = true;
        }

        List<string>? refused = null;
        for (int channel = 0; channel < LegacyUniHubProtocol.ChannelCount; channel++) {
            try {
                if (targets[channel] >= 0) {
                    WriteSpeedIfDue(channel, targets[channel], lastWritten[channel], lastWrite[channel], now);
                } else if (lastWritten[channel] != HandedOver) {
                    HandToMotherboard(channel);
                }
            } catch (IOException ex) {
                (refused ??= new List<string>()).Add(string.Format(CultureInfo.InvariantCulture, "ch{0}: {1}", channel, ex.Message));

                // A handle that faulted reaches nothing more this tick: the next one reopens it and
                // sends everything again.
                if (_transport.IsFaulted) {
                    break;
                }
            }
        }

        if (_modeOwed && !_transport.IsFaulted) {
            bool[] onHeader;
            lock (_lock) {
                onHeader = Array.ConvertAll(_lastWritten, written => written == HandedOver);
            }

            WritePair(
                LegacyUniHubProtocol.ActionRegister,
                LegacyUniHubProtocol.EncodeFanMode(onHeader),
                LegacyUniHubProtocol.CommitRegister,
                LegacyUniHubProtocol.EncodeCommit());
            _modeOwed = false;
        }

        if (refused != null) {
            throw new IOException(string.Join("; ", refused));
        }
    }

    // A driven channel: its rpm target, then its switch set to rpm (Ec_SetFanRPM), when the target
    // changed or the re-send is due. Only its first speed after setup, or after it was on the header,
    // is logged; later changes and re-sends are not.
    private void WriteSpeedIfDue(int channel, int target, int lastWritten, DateTime lastWrite, DateTime now) {
        if (!ChannelWriteDecision.ShouldWrite(target, lastWritten, lastWrite, now, ChannelWriteDecision.RefreshInterval)) {
            return;
        }

        int rpm = LegacyUniHubProtocol.RpmFromDuty(target);
        WritePair(
            LegacyUniHubProtocol.SpeedRegister(channel),
            LegacyUniHubProtocol.EncodeSpeed(rpm),
            LegacyUniHubProtocol.RpmModeRegister(channel),
            LegacyUniHubProtocol.EncodeRpmMode());

        // Owed only once the channel went through, so a channel the hub keeps refusing does not
        // send the mode again on every tick.
        _modeOwed = true;
        lock (_lock) {
            _lastWritten[channel] = target;
            _lastWriteUtc[channel] = _clock.UtcNow;
        }

        bool quietly = _resendQuietly[channel];
        _resendQuietly[channel] = false;
        if (lastWritten < 0 && !quietly) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture, "Set U{0}:{1} = {2}% ({3} rpm target)", _index, channel, target, rpm));
        }
    }

    // A channel FanControl does not drive goes to the motherboard header, as L-Connect 1 sends one
    // there (deviceFan.js, SetFan: SetFanDuty(i, 0) for each channel on the header, before SwitchFan):
    // its switch set to duty, then a duty of 0, with no pause between. Once, when it is released or
    // first found without a speed; the mode carries it from then on.
    private void HandToMotherboard(int channel) {
        WritePair(
            LegacyUniHubProtocol.RpmModeRegister(channel),
            LegacyUniHubProtocol.EncodeDutyMode(),
            LegacyUniHubProtocol.DutyRegister(channel),
            LegacyUniHubProtocol.EncodeHandedOverDuty());

        _modeOwed = true;
        lock (_lock) {
            _lastWritten[channel] = HandedOver;
        }

        bool quietly = _resendQuietly[channel];
        _resendQuietly[channel] = false;
        if (!quietly) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture, "U{0}:{1} has no speed from FanControl; handed to the motherboard header", _index, channel));
        }
    }

    /// <summary>Read every channel's rpm into the cache, keeping the last good value on a garbage read.</summary>
    public void PollRpm() {
        _runs.SumUpIfDue();
        lock (_lock) {
            _polls++;
        }

        for (int channel = 0; channel < LegacyUniHubProtocol.ChannelCount; channel++) {
            int? rpm = LegacyUniHubProtocol.DecodeRpm(ReadRpm(channel));
            (string? Failure, string Line)? transition;
            lock (_lock) {
                transition = UpdateRpm(channel, rpm);
            }

            if (transition.HasValue) {
                _runs.Record("rpm " + channel.ToString(CultureInfo.InvariantCulture), transition.Value.Failure, transition.Value.Line);
            }
        }
    }

    public void ForgetReadings() {
        lock (_lock) {
            for (int channel = 0; channel < LegacyUniHubProtocol.ChannelCount; channel++) {
                _rpm[channel] = default;
            }
        }
    }

    public void Dispose() {
        _runs.Flush();
        _transport.Dispose();
    }

    private byte[] ReadRpm(int channel)
        => _transport.VendorRead(
            LegacyUniHubProtocol.ReadRequest, LegacyUniHubProtocol.RpmRegister(channel), LegacyUniHubProtocol.RpmLength);

    // Two register writes back to back, then L-Connect 1's pause.
    private void WritePair(ushort register, byte[] data, ushort secondRegister, byte[] secondData) {
        _transport.VendorWrite(LegacyUniHubProtocol.WriteRequest, register, data);
        _transport.VendorWrite(LegacyUniHubProtocol.WriteRequest, secondRegister, secondData);
        _delay.Wait(CommandGap);
    }

    // A reopened transport means the hub was re-enumerated and may have reset: replay any registered
    // work and forget what every channel was last sent, so this tick sends each again - a speed or
    // the header - and the mode with them.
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
        bool logged = _reconnects.IsLogged();
        lock (_lock) {
            for (int channel = 0; channel < LegacyUniHubProtocol.ChannelCount; channel++) {
                _lastWritten[channel] = NotWritten;
                _resendQuietly[channel] = !logged;
            }
        }

        _setUpGeneration = generation;
        if (logged) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture, "U{0} reconnected: speeds re-sent (transport generation {1})", _index, generation));
        }
    }

    // Caller holds _lock. Cache a plausible reading; keep the last good value on a garbage one and
    // return the onset (with what failed) or recovery (with none) for the channel's runs (_runs), or null.
    private (string? Failure, string Line)? UpdateRpm(int channel, int? rpm) {
        if (rpm.HasValue && ChannelReadDecision.IsPlausible(rpm.Value)) {
            _rpm[channel] = new PolledReading(rpm.Value, _polls);
            if (!_rpmImplausible[channel]) {
                return null;
            }

            _rpmImplausible[channel] = false;
            return (null, string.Format(CultureInfo.InvariantCulture, "U{0}:{1} rpm recovered ({2})", _index, channel, rpm.Value));
        }

        if (_rpmImplausible[channel]) {
            return null;
        }

        _rpmImplausible[channel] = true;
        string reading = rpm.HasValue ? rpm.Value.ToString(CultureInfo.InvariantCulture) : "(short reply)";
        return ("implausible rpm " + reading, string.Format(
            CultureInfo.InvariantCulture,
            "U{0}:{1} implausible rpm {2} ignored, keeping {3}",
            _index,
            channel,
            reading,
            ChannelReadDecision.Describe(_rpm[channel].Last)));
    }
}
