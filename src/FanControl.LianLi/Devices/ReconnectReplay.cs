using System;

namespace FanControl.LianLi.Devices;

/// <summary>
/// The work a controller was given to replay to its device whenever the device comes back
/// (<see cref="IFanDevice.ReplayOnReconnect"/>): the Lighting build's saved look, or the ARGB build's
/// lighting handover on the original Uni Hub. A controller
/// owes it from the moment it sets a reopened device up again, and it stays owed until a replay
/// reports that it was done, so a look the device refused, or that was cut short by the device
/// going away again, is tried again not recorded as replayed. A refused look is tried
/// again on the keepalive interval (<see cref="ChannelWriteDecision.RefreshInterval"/>), like the
/// duty, so a device that keeps rejecting its look costs one try every fifteen seconds instead of
/// every tick (the work it replays logs a run of refusals once, not each try); a look owed again,
/// because the device came back again, is tried at once. A reconnect is owed once: a controller
/// whose setup write after the replay throws records nothing and goes through the reconnect again
/// next tick, and owing the same reconnect again leaves the look's pacing as it is, so the look
/// is not re-sent every tick for as long as the setup is refused. Worker-thread only, like the
/// controller that owns it.
/// </summary>
internal sealed class ReconnectReplay {
    private readonly IClock _clock;
    private Func<bool>? _replay;

    // What was registered when the device last came back, until it reports itself done; null
    // while nothing is owed.
    private Func<bool>? _owed;
    private DateTime _lastAttemptUtc = DateTime.MinValue;

    // The reconnect last owed, or null before the first.
    private long? _owedReconnect;

    public ReconnectReplay(IClock clock) {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>Whether a replay is owed to the device and has not yet reported itself done.</summary>
    public bool IsOwed => _owed != null;

    /// <summary>Hold <paramref name="replay"/> as the work to replay; at most one is held.</summary>
    public void Register(Func<bool> replay) {
        _replay = replay ?? throw new ArgumentNullException(nameof(replay));
    }

    /// <summary>
    /// The device is back under <paramref name="reconnect"/> (the transport generation it was
    /// reopened under): whatever is registered is owed to it now, and is tried at once by the next
    /// <see cref="Apply"/> however recently it was last tried. Owing the reconnect last owed again
    /// changes nothing, whether its replay is still owed or was done. Nothing is owed when nothing is
    /// registered.
    /// </summary>
    public void Owe(long reconnect) {
        if (reconnect == _owedReconnect) {
            return;
        }

        _owedReconnect = reconnect;
        _owed = _replay;
        _lastAttemptUtc = DateTime.MinValue;
    }

    /// <summary>
    /// Run the replay if it is owed and due, and clear the debt if it reports itself done. One
    /// that reports failure stays owed and is due again after the keepalive interval; one that
    /// throws propagates and stays owed.
    /// </summary>
    public void Apply() {
        if (_owed is null) {
            return;
        }

        DateTime now = _clock.UtcNow;
        if (_lastAttemptUtc != DateTime.MinValue && ClockSpan.Since(now, _lastAttemptUtc) < ChannelWriteDecision.RefreshInterval) {
            return;
        }

        _lastAttemptUtc = now;
        if (_owed()) {
            _owed = null;
        }
    }
}
