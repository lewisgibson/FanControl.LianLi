using System;
using System.Collections.Generic;
using System.Threading;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Plugin;

namespace FanControl.LianLi.Tests.Fakes;

// Keeps what is saved in memory, and returns whatever a test put in it.
internal sealed class FakeRememberedControllerStore : IRememberedControllerStore {
    public List<StoredController> Stored { get; } = new List<StoredController>();

    public int Saves { get; private set; }

    /// <summary>How many loads report the store unreadable before one succeeds.</summary>
    public int UnreadableLoads { get; set; }

    public Action? DuringLoad { get; set; }

    public IReadOnlyList<StoredController>? Load(ILog log) {
        DuringLoad?.Invoke();
        if (UnreadableLoads > 0) {
            UnreadableLoads--;
            return null;
        }

        return Stored.ToArray();
    }

    /// <summary>Run inside each save, e.g. to hold it while another thread tries to save.</summary>
    public Action? DuringSave { get; set; }

    /// <summary>The most saves ever running at once.</summary>
    public int MostAtOnce { get; private set; }

    private int _running;

    public void Save(IReadOnlyList<StoredController> controllers, ILog log) {
        MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref _running));
        DuringSave?.Invoke();
        Interlocked.Decrement(ref _running);
        lock (_sync) {
            Saves++;
            Stored.Clear();
            Stored.AddRange(controllers);
        }
    }

    /// <summary>What the last save left, read under the save's lock, for a test waiting on a worker's save.</summary>
    public IReadOnlyList<StoredController> Snapshot() {
        lock (_sync) {
            return Stored.ToArray();
        }
    }

    private readonly object _sync = new object();
}
