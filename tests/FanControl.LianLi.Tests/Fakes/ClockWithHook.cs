using System;
using System.Threading;
using FanControl.LianLi.Devices;

namespace FanControl.LianLi.Tests.Fakes;

// The fake clock with a hook: an action run inside the n-th read, by the thread that set it, after
// it is set, so a test can have another thread, or another controller of the process, act at one
// exact point of a call. Reads by other threads (a worker's loop timing its lines) do not count.
internal sealed class ClockWithHook : IClock {
    private readonly FakeClock _inner;
    private int _readsToGo;
    private Action? _action;
    private Thread? _reader;

    public ClockWithHook(FakeClock inner) => _inner = inner;

    public DateTime UtcNow {
        get {
            if (ReferenceEquals(Thread.CurrentThread, _reader) && _readsToGo > 0 && --_readsToGo == 0) {
                Action? action = _action;
                _action = null;
                action?.Invoke();
            }

            return _inner.UtcNow;
        }
    }

    public void RunOnRead(int reads, Action action) {
        _reader = Thread.CurrentThread;
        _readsToGo = reads;
        _action = action;
    }
}
