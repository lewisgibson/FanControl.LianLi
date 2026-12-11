using System;
using System.Collections.Generic;

namespace FanControl.LianLi.Plugin;

/// <summary>
/// One remembered controller as it is saved: under its key, with when it was last built. Or, for
/// a controller let go after no scan built it for <see cref="PluginRuntime.ForgetAfter"/>, only its
/// index, kept for it so that it gets that number back if it returns and no other controller takes
/// it meanwhile.
/// </summary>
internal sealed class StoredController {
    /// <summary>The controller remembered under <paramref name="key"/>, last built at <paramref name="lastSeenUtc"/>.</summary>
    public StoredController(string key, RememberedController controller, DateTime lastSeenUtc)
        : this(key, controller, lastSeenUtc, isReservation: false) {
    }

    /// <summary>
    /// As <see cref="StoredController(string, RememberedController, DateTime)"/>; when
    /// <paramref name="isReservation"/> is set, only the controller's plan and index are kept.
    /// </summary>
    public StoredController(string key, RememberedController controller, DateTime lastSeenUtc, bool isReservation) {
        Key = key ?? throw new ArgumentNullException(nameof(key));
        if (controller is null) {
            throw new ArgumentNullException(nameof(controller));
        }

        Controller = isReservation ? controller.Without(new HashSet<string>(controller.Ids, StringComparer.Ordinal)) : controller;
        LastSeenUtc = lastSeenUtc;
        IsReservation = isReservation;
    }

    /// <summary>The key the controller is remembered under: its first device's path.</summary>
    public string Key { get; }

    /// <summary>What is remembered about it: no sensors for a reservation.</summary>
    public RememberedController Controller { get; }

    /// <summary>When a scan last built it.</summary>
    public DateTime LastSeenUtc { get; }

    /// <summary>Whether only the controller's index is kept: it is not stood in for, and has no sensors.</summary>
    public bool IsReservation { get; }

    /// <summary>The index alone of this controller, as kept once it has been let go.</summary>
    public StoredController AsReservation() => new StoredController(Key, Controller, LastSeenUtc, isReservation: true);

    /// <summary>
    /// This controller with its last-seen times, its own and its sensors', moved on by the time the
    /// plugin was not running, from <paramref name="lastRanUtc"/> to <paramref name="nowUtc"/>
    /// (<see cref="RememberedController.ShiftedTime"/>: none comes out later than now).
    /// </summary>
    public StoredController Shifted(DateTime lastRanUtc, DateTime nowUtc)
        => new StoredController(
            Key,
            Controller.Shifted(lastRanUtc, nowUtc),
            RememberedController.ShiftedTime(LastSeenUtc, lastRanUtc, nowUtc),
            IsReservation);
}
