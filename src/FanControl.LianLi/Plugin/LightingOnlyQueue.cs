#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.Threading;
using FanControl.LianLi.Logging;

namespace FanControl.LianLi.Plugin;

/// <summary>Keep a lighting-only HID interface exclusively owned until its transfer and close have finished.</summary>
internal sealed class LightingOnlyQueue {
    private readonly object _gate = new object();
    private readonly HashSet<string> _active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Action> _pending = new Dictionary<string, Action>(StringComparer.OrdinalIgnoreCase);

    internal void Schedule(string path, Action apply, ILog log) {
        if (path is null) {
            throw new ArgumentNullException(nameof(path));
        }
        if (apply is null) {
            throw new ArgumentNullException(nameof(apply));
        }
        if (log is null) {
            throw new ArgumentNullException(nameof(log));
        }
        lock (_gate) {
            if (_active.Contains(path)) {
                // A refresh carries a fresh configuration snapshot. Only the newest can still be relevant.
                _pending[path] = apply;
                return;
            }
            var thread = new Thread(() => Run(path, apply, log)) { IsBackground = true, Name = "LianLiLightingOnly" };
            // Run takes this gate again before releasing the path. A failed Start reserves no interface.
            thread.Start();
            _ = _active.Add(path);
        }
    }

    internal void CancelPending() {
        lock (_gate) {
            _pending.Clear();
        }
    }

    private void Run(string path, Action apply, ILog log) {
        while (true) {
            try {
                apply();
            }
#pragma warning disable CA1031 // Own thread: an escaping application callback would terminate FanControl.
            catch (Exception ex) {
                log.Write("Lighting-only replay failed for " + path + ": " + ex.Message);
            }
#pragma warning restore CA1031
            lock (_gate) {
                if (!_pending.TryGetValue(path, out Action? next)) {
                    _ = _active.Remove(path);
                    return;
                }
                _ = _pending.Remove(path);
                apply = next;
            }
        }
    }
}
#endif
