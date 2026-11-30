using System;
using System.IO;
using System.IO.Pipes;
using FanControl.LianLi.Logging;

namespace FanControl.LianLi.Transport;

/// <summary>One host's admission to Lian Li USB, shared by its scan and every live transport.</summary>
internal sealed class HardwareSession {
    internal const string Name = "FanControl.LianLi.UsbOwner.v1";
    private readonly object _sync = new object();
    private readonly Func<IDisposable> _open;
    private IDisposable? _lease;
    private bool _active;
    private bool _reported;
    private int _users;

    internal HardwareSession(Func<IDisposable> open) {
        _open = open ?? throw new ArgumentNullException(nameof(open));
    }

    // No client is accepted. The first-instance handle is a machine-wide, thread-independent
    // claim, and Windows closes it if the desktop or service process ends unexpectedly.
    internal static IDisposable Open(string name) => new NamedPipeServerStream(name, PipeDirection.InOut, 1);

    internal bool TryStart(ILog log) {
        lock (_sync) {
            if (_active) { return true; }
            if (_lease != null) { return false; }
            try {
                _lease = _open();
                _active = true;
                _reported = false;
                return true;
            } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                if (!_reported) {
                    _reported = true;
                    log.Write("Lian Li USB ownership unavailable. Waiting for the other FanControl host to release it: " + ex.Message);
                }
                return false;
            }
        }
    }

    internal void Stop() {
        lock (_sync) {
            _active = false;
            ReleaseIfIdle();
        }
    }

    internal Action Hold() {
        lock (_sync) {
            if (!_active) { throw new IOException("The FanControl host no longer owns Lian Li USB."); }
            _users++;
        }
        return Release;
    }

    private void Release() {
        lock (_sync) {
            _users--;
            ReleaseIfIdle();
        }
    }

    private void ReleaseIfIdle() {
        if (!_active && _users == 0) {
            _lease?.Dispose();
            _lease = null;
        }
    }
}
