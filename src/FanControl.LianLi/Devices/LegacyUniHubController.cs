using System;
using System.Globalization;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Devices;

/// <summary>
/// Coordinates the original Uni Hub (0x0CF2:0x7750): four fan channels driven with vendor control
/// transfers on its WinUSB interface (see <see cref="LegacyUniHubProtocol"/>). Like the other
/// controllers, the FanControl-thread methods only touch locked in-memory state and every transfer
/// happens on the worker-thread methods. A channel's duty becomes a target of 800 to 1900 rpm,
/// written to its speed register and committed; after any speed write in a tick the fan control
/// mode is written too, putting every channel under the hub's control rather than the motherboard
/// header's, and committed. Each speed is re-sent every <see cref="ChannelWriteDecision.RefreshInterval"/>
/// as the other Uni controllers' are, and after the transport reopens the device, since a hub that
/// was re-enumerated may have reset. Each channel's rpm is read back from the hub.
/// </summary>
internal sealed class LegacyUniHubController : IFanDevice {
    // OpenRGB waits 5 ms after every commit before the next transfer (SendCommit).
    internal static readonly TimeSpan CommitSettle = TimeSpan.FromMilliseconds(5);

    // How many rpm reads the startup population probe takes per channel.
    internal const int PopulationProbeReads = 3;

    private readonly int _index;
    private readonly IVendorControlTransport _transport;
    private readonly IClock _clock;
    private readonly IDelay _delay;
    private readonly ILog _log;

    private readonly object _lock = new object();
    private readonly int[] _target = new int[LegacyUniHubProtocol.ChannelCount];
    private readonly int[] _lastWritten = new int[LegacyUniHubProtocol.ChannelCount];
    private readonly DateTime[] _lastWriteUtc = new DateTime[LegacyUniHubProtocol.ChannelCount];
    private readonly float?[] _rpm = new float?[LegacyUniHubProtocol.ChannelCount];
    private readonly bool[] _rpmImplausible = new bool[LegacyUniHubProtocol.ChannelCount];

    // Fixed by ProbePopulation before Describe is read; every channel is shown until then.
    private readonly bool[] _populated = { true, true, true, true };

    // The transport generation the hub was last set up under; see HydroShiftCurveController.
    private int _setUpGeneration;
    private readonly ReconnectReplay _reconnectReplay;

    public LegacyUniHubController(int index, IVendorControlTransport transport, IClock clock, IDelay delay, ILog log) {
        _index = index;
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _delay = delay ?? throw new ArgumentNullException(nameof(delay));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _setUpGeneration = _transport.Generation;
        _reconnectReplay = new ReconnectReplay(_clock);
        for (int channel = 0; channel < LegacyUniHubProtocol.ChannelCount; channel++) {
            _target[channel] = -1;
            _lastWritten[channel] = -2;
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
    /// Read the hub's firmware version, proving the vendor transfers reach it. Throws when the hub
    /// does not answer, so a hub that cannot be driven is skipped instead of registered.
    /// </summary>
    public string ReadFirmwareVersion() {
        byte[] version = _transport.VendorRead(LegacyUniHubProtocol.VersionRegister, LegacyUniHubProtocol.VersionLength);
        var parts = new string[version.Length];
        for (int i = 0; i < version.Length; i++) {
            parts[i] = version[i].ToString("x", CultureInfo.InvariantCulture);
        }

        return string.Join(".", parts);
    }

    /// <summary>
    /// Decide which channels have a fan from a burst of rpm reads, as the other Uni controllers do
    /// (<see cref="ChannelPopulationDecision"/>): a channel with a spinning fan reads a plausible
    /// non-zero rpm, an empty one reads 0. A read that fails counts as not plausible.
    /// </summary>
    public void ProbePopulation() {
        var counts = new int[LegacyUniHubProtocol.ChannelCount];
        for (int read = 0; read < PopulationProbeReads; read++) {
            for (int channel = 0; channel < LegacyUniHubProtocol.ChannelCount; channel++) {
                int? rpm = TryReadRpm(channel);
                if (rpm.HasValue && rpm.Value > 0 && ChannelReadDecision.IsPlausible(rpm.Value)) {
                    counts[channel]++;
                }
            }
        }

        bool[] populated = ChannelPopulationDecision.Resolve(counts, PopulationProbeReads);
        Array.Copy(populated, _populated, populated.Length);
    }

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

    public float? GetRpm(int channel) {
        lock (_lock) {
            return _rpm[channel];
        }
    }

    // ---------- worker-thread I/O ----------

    /// <summary>Push every channel whose target changed or is due for its re-send, then the fan control mode.</summary>
    public void ApplyPending() {
        ReplaySetupIfReconnected();

        DateTime now = _clock.UtcNow;
        bool anyWritten = false;
        for (int channel = 0; channel < LegacyUniHubProtocol.ChannelCount; channel++) {
            int target;
            int lastWritten;
            DateTime lastWrite;
            lock (_lock) {
                target = _target[channel];
                lastWritten = _lastWritten[channel];
                lastWrite = _lastWriteUtc[channel];
            }

            if (!ChannelWriteDecision.ShouldWrite(target, lastWritten, lastWrite, now, ChannelWriteDecision.RefreshInterval)) {
                continue;
            }

            int rpm = LegacyUniHubProtocol.RpmFromDuty(target);
            _transport.VendorWrite(LegacyUniHubProtocol.SpeedRegister(channel), LegacyUniHubProtocol.EncodeSpeed(rpm));
            Commit(LegacyUniHubProtocol.SpeedCommitRegister(channel));
            anyWritten = true;

            lock (_lock) {
                _lastWritten[channel] = target;
                _lastWriteUtc[channel] = _clock.UtcNow;
            }

            // Only the first speed after setup is logged; later changes and re-sends are not.
            if (lastWritten < 0) {
                _log.Write(string.Format(
                    CultureInfo.InvariantCulture, "Set U{0}:{1} = {2}% ({3} rpm target)", _index, channel, target, rpm));
            }
        }

        if (anyWritten) {
            _transport.VendorWrite(LegacyUniHubProtocol.ActionRegister, LegacyUniHubProtocol.EncodeAllChannelsUnderHub());
            Commit(LegacyUniHubProtocol.CommitRegister);
        }
    }

    /// <summary>Read every channel's rpm into the cache, keeping the last good value on a garbage read.</summary>
    public void PollRpm() {
        for (int channel = 0; channel < LegacyUniHubProtocol.ChannelCount; channel++) {
            byte[] reply = _transport.VendorRead(LegacyUniHubProtocol.RpmRegister(channel), LegacyUniHubProtocol.RpmLength);
            int? rpm = LegacyUniHubProtocol.DecodeRpm(reply);
            string? transition = null;
            lock (_lock) {
                transition = UpdateRpm(channel, rpm);
            }

            if (transition != null) {
                _log.Write(transition);
            }
        }
    }

    public void ForgetReadings() {
        lock (_lock) {
            for (int channel = 0; channel < LegacyUniHubProtocol.ChannelCount; channel++) {
                _rpm[channel] = null;
            }
        }
    }

    public void Dispose() {
        _transport.Dispose();
    }

    private void Commit(ushort register) {
        _transport.VendorWrite(register, LegacyUniHubProtocol.EncodeCommit());
        _delay.Wait(CommitSettle);
    }

    private int? TryReadRpm(int channel) {
        try {
            return LegacyUniHubProtocol.DecodeRpm(
                _transport.VendorRead(LegacyUniHubProtocol.RpmRegister(channel), LegacyUniHubProtocol.RpmLength));
        } catch (System.IO.IOException) {
            return null;
        }
    }

    // A reopened transport means the hub was re-enumerated and may have reset: replay any registered
    // work and forget every last-written speed, so this tick re-sends them all, and the mode with them.
    private void ReplaySetupIfReconnected() {
        if (_transport.IsFaulted) {
            return;
        }

        int generation = _transport.Generation;
        if (generation == _setUpGeneration) {
            _reconnectReplay.Apply();
            return;
        }

        _reconnectReplay.Owe();
        _reconnectReplay.Apply();
        lock (_lock) {
            for (int channel = 0; channel < LegacyUniHubProtocol.ChannelCount; channel++) {
                _lastWritten[channel] = -2;
            }
        }

        _setUpGeneration = generation;
        _log.Write(string.Format(
            CultureInfo.InvariantCulture, "U{0} reconnected: speeds re-sent (transport generation {1})", _index, generation));
    }

    // Caller holds _lock. Cache a plausible reading; keep the last good value on a garbage one and
    // return the onset or recovery to log once, or null.
    private string? UpdateRpm(int channel, int? rpm) {
        if (rpm.HasValue && ChannelReadDecision.IsPlausible(rpm.Value)) {
            _rpm[channel] = rpm.Value;
            if (!_rpmImplausible[channel]) {
                return null;
            }

            _rpmImplausible[channel] = false;
            return string.Format(CultureInfo.InvariantCulture, "U{0}:{1} rpm recovered ({2})", _index, channel, rpm.Value);
        }

        if (_rpmImplausible[channel]) {
            return null;
        }

        _rpmImplausible[channel] = true;
        return string.Format(
            CultureInfo.InvariantCulture,
            "U{0}:{1} implausible rpm {2} ignored, keeping {3}",
            _index,
            channel,
            rpm.HasValue ? rpm.Value.ToString(CultureInfo.InvariantCulture) : "(short reply)",
            ChannelReadDecision.Describe(_rpm[channel]));
    }
}
