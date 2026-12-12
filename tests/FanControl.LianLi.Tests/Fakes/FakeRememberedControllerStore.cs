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

    /// <summary>When what is stored was saved, or null for a file an earlier version saved.</summary>
    public DateTime? SavedUtc { get; set; }

    public IReadOnlyList<StoredController>? Load(ILog log, out DateTime? savedUtc) {
        savedUtc = null;
        if (UnreadableLoads > 0) {
            UnreadableLoads--;
            return null;
        }

        savedUtc = SavedUtc;
        StoredController[] read = Stored.ToArray();
        AfterRead?.Invoke();
        return read;
    }

    /// <summary>
    /// Run inside a load that reads the store, once it has read and before it returns: between the
    /// runtime's read of the file and its merge of what it read.
    /// </summary>
    public Action? AfterRead { get; set; }

    /// <summary>Run inside each save, e.g. to hold it while another thread tries to save.</summary>
    public Action? DuringSave { get; set; }

    /// <summary>The most saves ever running at once.</summary>
    public int MostAtOnce { get; private set; }

    private int _running;

    /// <summary>Whether saves fail, as a file that cannot be written does: logged, and nothing kept.</summary>
    public bool FailSaves { get; set; }

    public bool Save(IReadOnlyList<StoredController> controllers, DateTime savedUtc, ILog log) {
        if (FailSaves) {
            log.Write("remembered controllers not saved: simulated failure");
            return false;
        }

        MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref _running));
        DuringSave?.Invoke();
        Interlocked.Decrement(ref _running);
        lock (_sync) {
            Saves++;
            SavedUtc = savedUtc;
            Stored.Clear();
            Stored.AddRange(controllers);
        }

        return true;
    }

    /// <summary>What the last save left, read under the save's lock, for a test waiting on a worker's save.</summary>
    public IReadOnlyList<StoredController> Snapshot() {
        lock (_sync) {
            return Stored.ToArray();
        }
    }

    private readonly object _sync = new object();
}
