using System;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Devices;

/// <summary>
/// How a wired controller notices that its device came back and sets it up again. The transport's
/// generation moves each time it reopens the device, and a re-enumerated device may have been
/// power-cycled (hibernate does this) and lost everything volatile, so a controller compares it with
/// the generation it last set the device up under before every write. Nothing is done while the
/// handle is still faulted: the device is off the bus, and the controller's own next transfer is what
/// reopens it, on the backoff. Once the device is back, the controller owes it the work registered to
/// replay (<see cref="ReconnectReplay"/>), redoes its own setup in its own order, and only then calls
/// <see cref="Complete"/>, which takes a slot of the reconnect's log budget and records the
/// generation. A setup write that throws therefore leaves both as they were: the next tick goes
/// through the reconnect again, and it is not counted twice. Worker-thread only, like the controller
/// that owns it.
/// </summary>
internal sealed class ReconnectSetup {
    private readonly IDeviceTransport _transport;
    private readonly ReconnectReplay _replay;

    // Whether a reconnect is among the first three in an hour, and so logged.
    private readonly RepeatWindow _reconnects;

    // The transport generation the device was last set up under.
    private int _setUpGeneration;

    // Construct once the controller has set the device up, as the generation read here is the one
    // that setup was made under. reconnects: the budget its reconnect lines are logged under.
    public ReconnectSetup(IDeviceTransport transport, IClock clock, RepeatWindow reconnects) {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _replay = new ReconnectReplay(clock ?? throw new ArgumentNullException(nameof(clock)));
        _reconnects = reconnects ?? throw new ArgumentNullException(nameof(reconnects));
        _setUpGeneration = _transport.Generation;
    }

    /// <summary>Hold <paramref name="replay"/> as the work replayed whenever the device comes back.</summary>
    public void Register(Func<bool> replay) => _replay.Register(replay);

    /// <summary>
    /// Owe the registered work now, under the transport's current generation, as a reconnect does: for
    /// work the device refused at setup.
    /// </summary>
    public void OweNow() => _replay.Owe(_transport.Generation);

    /// <summary>
    /// The generation the device came back under, when it is to be set up again; null while the
    /// handle is faulted, or when it has not moved, after trying whatever replay is still owed.
    /// </summary>
    public int? Pending() {
        if (_transport.IsFaulted) {
            return null;
        }

        int generation = _transport.Generation;
        if (generation == _setUpGeneration) {
            _replay.Apply();
            return null;
        }

        return generation;
    }

    /// <summary>Owe the registered work to the device back under <paramref name="generation"/>, and try it.</summary>
    public void Replay(int generation) {
        _replay.Owe(generation);
        _replay.Apply();
    }

    /// <summary>
    /// The device is set up again under <paramref name="generation"/>: take a slot of the reconnect
    /// budget, record the generation, and return whether this reconnect is logged.
    /// </summary>
    public bool Complete(int generation) {
        bool logged = _reconnects.IsLogged();
        _setUpGeneration = generation;
        return logged;
    }
}
