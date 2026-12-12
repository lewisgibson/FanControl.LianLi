using System;
using System.Collections.Generic;

namespace FanControl.LianLi.Devices;

/// <summary>
/// The hourly log budgets of the process, by what they are about ("C0 reconnects", "W1 list"), so
/// they outlive the plugin object and the controllers each refresh builds again. FanControl calls
/// Initialize again on every refresh, and a budget made with the controller would give a device
/// that keeps failing three fresh runs in full after each one, so the hourly cap never bit
/// (operational-awareness.md, "Log Volume"). Held by the process's runtime and handed to everything
/// a scan builds; a controller built without one keeps its budgets to itself. Safe from any thread:
/// a build, a stand-in's rebuild and the loops all take theirs.
/// </summary>
internal sealed class LogBudgets {
    // How many budgets are kept: far more than the devices of any machine have, so a bug that made
    // a key per tick would cost memory only up to this; a key past it gets a budget of its own.
    internal const int MaximumKept = 1024;

    private readonly object _gate = new object();
    private readonly Dictionary<string, RepeatWindow> _windows = new Dictionary<string, RepeatWindow>(StringComparer.Ordinal);

    /// <summary>
    /// The budget kept under <paramref name="key"/>, made on <paramref name="clock"/> the first time
    /// it is asked for.
    /// </summary>
    public RepeatWindow Window(string key, IClock clock) => Window(key, clock, RepeatWindow.LoggedPerHour);

    /// <summary>
    /// The budget kept under <paramref name="key"/>, logging the first <paramref name="loggedPerHour"/>
    /// times in any hour, made on <paramref name="clock"/> the first time it is asked for.
    /// </summary>
    public RepeatWindow Window(string key, IClock clock, int loggedPerHour) {
        if (key is null) {
            throw new ArgumentNullException(nameof(key));
        }

        if (clock is null) {
            throw new ArgumentNullException(nameof(clock));
        }

        lock (_gate) {
            if (_windows.TryGetValue(key, out RepeatWindow? window)) {
                return window;
            }

            window = new RepeatWindow(clock, loggedPerHour);
            if (_windows.Count < MaximumKept) {
                _windows[key] = window;
            }

            return window;
        }
    }

    /// <summary>
    /// The budget under <paramref name="key"/> from <paramref name="budgets"/>, or one of its own on
    /// <paramref name="clock"/> for an owner built without them.
    /// </summary>
    public static RepeatWindow WindowOf(LogBudgets? budgets, string key, IClock clock)
        => budgets is null ? new RepeatWindow(clock) : budgets.Window(key, clock);
}
