using System;
using System.Threading;

namespace FanControl.LianLi.Plugin;

/// <summary>
/// The claim on driving the controllers, as a named semaphore of one. A name is the one thing two
/// copies of the plugin share: each is its own assembly, with its own statics, and on .NET Framework
/// may even be in another application domain. A semaphore, not a mutex, because a mutex belongs to
/// the thread that took it, and FanControl closes a plugin on a different thread from the one it
/// initialised it on. The name carries the process id, so a second FanControl process (the app
/// beside the service) has a claim of its own.
/// </summary>
internal sealed class PluginCopyClaim : IPluginCopyClaim, IDisposable {
    private readonly string _name;

    // This claim's mark in the process's environment, which every copy in the process shares
    // whatever assembly or application domain it is in, and which no other process can write. Set
    // before every take and never cleared, so a claim that finds the semaphore held can tell a copy
    // that holds it (or is about to) from another program that created the name first: the name has
    // no prefix, and any process may create it before the plugin does.
    private readonly string _mark;

    // Held only while the claim is: closing the last handle to a named semaphore destroys it, so a
    // copy that is not driving anything keeps no kernel object open.
    private Semaphore? _held;

    /// <summary>A claim on the semaphore named <paramref name="name"/>.</summary>
    public PluginCopyClaim(string name) {
        if (string.IsNullOrEmpty(name)) {
            throw new ArgumentException("The claim needs a name.", nameof(name));
        }

        _name = name;
        _mark = name + "." + Guid.NewGuid().ToString("N");
    }

    /// <summary>The name every copy of the plugin in process <paramref name="processId"/> claims.</summary>
    public static string NameFor(int processId) => "FanControl.LianLi.Driving." + processId;

    /// <inheritdoc />
    public bool TryTake() {
        if (_held != null) {
            return true;
        }

        Environment.SetEnvironmentVariable(_mark, "1");
        var semaphore = new Semaphore(1, 1, _name);
        if (!semaphore.WaitOne(0)) {
            semaphore.Dispose();
            return false;
        }

        _held = semaphore;
        return true;
    }

    /// <inheritdoc />
    public void Release() {
        if (_held is null) {
            return;
        }

        _held.Release();
        _held.Dispose();
        _held = null;
    }

    /// <inheritdoc />
    public bool MayBeHeldByACopy() {
        string prefix = _name + ".";
        foreach (object key in Environment.GetEnvironmentVariables().Keys) {
            string variable = (string)key;
            if (variable.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(variable, _mark, StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
        }

        return false;
    }

    /// <summary>Give the claim up if it is held. Safe to call more than once.</summary>
    public void Dispose() => Release();
}
