using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Worker;

namespace FanControl.LianLi.Plugin;

/// <summary>
/// The plugin's state that has to outlive a plugin object. FanControl creates a new plugin
/// instance on every refresh (its plugin loader instantiates the type again on each Initialize, while
/// the assembly stays loaded), and it only calls Close on an instance that registered at least one
/// sensor. So what an instance starts - the worker and the controllers it drives - is owned here,
/// where the next instance can shut it down even when the previous one was never closed; and the
/// controllers the process has built are remembered here, where the next instance can stand in for
/// one it cannot reach. What is remembered is also kept between runs through an
/// <see cref="IRememberedControllerStore"/>, so after a reboot the sensors are registered before the
/// devices have answered, and one not built for <see cref="ForgetAfter"/> is let go. A controller
/// let go keeps its index: the wired sensor ids are keyed on it, so one that returns gets it back,
/// and no other controller is given it meanwhile.
/// </summary>
internal sealed class PluginRuntime {
    // The least time between two refresh requests. A device that keeps appearing and vanishing
    // must not keep FanControl refreshing; one refresh is at most two attempts three seconds apart, so
    // this leaves it room to finish and settle before the next.
    private static readonly TimeSpan RefreshSpacing = TimeSpan.FromSeconds(30);

    // How long a controller no scan has built is still stood in for, and a sensor no build has
    // reported still registered: long enough to outlast a holiday with the machine off, a device
    // unplugged for a while or a fan stopped by its curve, short enough that hardware that is gone
    // for good stops showing as a fan reading nothing.
    internal static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(30);

    private readonly object _sync = new object();

    // Saves come from FanControl's thread (Load) and from a late build's own thread. They are one at
    // a time, each snapshot taken inside the gate, so the file always ends with the newest state and
    // two writers never share its temporary file.
    private readonly object _saveGate = new object();

    // When a save was last tried, in UTC ticks, and whether the last save made while running
    // (PersistIfDue) failed, so a file that cannot be written is logged once, not at every interval.
    // Both are written under _saveGate; the time is also read outside it, by PersistIfDue checking
    // whether a save is due before it tries the gate, so it is read and written whole (Interlocked).
    private long _lastSaveTicks = DateTime.MinValue.Ticks;
    private bool _saveWhileRunningFailing;
    private readonly IClock _clock;
    private readonly IRememberedControllerStore _store;
    // Bumped when the file is read after a scan numbered controllers without it.
    private int _numberingEpoch;

    // Builds still running from before that read: they hold their device, but not the index they
    // were guessed, which IndexFor assigns by the file.
    private readonly HashSet<string> _unnumberedBuilds = new HashSet<string>(StringComparer.Ordinal);

    // The keys this process remembered first, not read back from the file, that have not yet
    // had a sensor. A move takes the mark with it.
    private readonly HashSet<string> _firstRememberedHere = new HashSet<string>(StringComparer.Ordinal);

    private readonly Dictionary<string, RememberedController> _remembered =
        new Dictionary<string, RememberedController>(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _lastSeen = new Dictionary<string, DateTime>(StringComparer.Ordinal);

    // The indices kept for controllers let go, by key: not stood in for, but numbered by
    // IndexFor as if they were still remembered.
    private readonly Dictionary<string, StoredController> _reserved = new Dictionary<string, StoredController>(StringComparer.Ordinal);

    // The build running for each key, and the index it was given. A build can outlive the scan that
    // started it - and that scan's plugin instance - so its index is held here until its result lands,
    // or a later scan could give the same index to another controller and the two would collide when
    // the late one is remembered. And only one build of a device runs at a time, whichever scan starts it -
    // a scan, or a stand-in rebuilding - so a device is never opened and set up by two owners at once.
    private readonly Dictionary<string, int> _building = new Dictionary<string, int>(StringComparer.Ordinal);
    private bool _restored;
    private bool _restoring;

    // Whether a save refused because the file has not been read yet has said so. Under _sync.
    private bool _unsavedUnreadLogged;

    // The sensor ids the running instance's Load registered, each under the key of the controller
    // it was registered on, or null before that instance has loaded. Kept under the memory's lock
    // so that a claim (Remember) and Load's publication are ordered: a claim remembered before the
    // publication is seen by Load's check of the memory after it, and one remembered after sees
    // the publication, so one side or the other always asks for the refresh a hand-over or a late
    // sensor needs.
    private Dictionary<string, string>? _registered;

    private object? _owner;
    private KeepAliveWorker? _worker;

    // The running worker's controllers, in the worker's order, and the key each was remembered under
    // (empty when the worker was started without them): what PersistIfDue marks as seen.
    private IReadOnlyList<IFanDevice> _workerControllers = Array.Empty<IFanDevice>();
    private IReadOnlyList<string> _workerKeys = Array.Empty<string>();

    // The sensors each controller's latest build reported and drove, by key: the ones a save made
    // while it runs and answers marks as seen, as the next scan's build of it would.
    private readonly Dictionary<string, IReadOnlyCollection<string>> _driven =
        new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.Ordinal);
    private string? _refreshReason;
    private DateTime? _lastRefresh;

    /// <summary>A runtime timed by <paramref name="clock"/>, keeping what it remembers in <paramref name="store"/>.</summary>
    public PluginRuntime(IClock clock, IRememberedControllerStore store) {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>What the wireless controller keeps across the new one each refresh builds: its channel, save schedule and switched screens.</summary>
    public WirelessProcessState WirelessState { get; } = new WirelessProcessState();

    /// <summary>
    /// The lines of the last scan that was written, which the next scan is compared with (ScanLog);
    /// none before the first.
    /// </summary>
    public IReadOnlyList<string> LastScan {
        get {
            lock (_sync) {
                return _lastScan;
            }
        }

        set {
            if (value is null) {
                throw new ArgumentNullException(nameof(value));
            }

            lock (_sync) {
                _lastScan = value.ToArray();
            }
        }
    }

    // Under _sync.
    private IReadOnlyList<string> _lastScan = Array.Empty<string>();

    /// <summary>
    /// The hourly log budgets every controller, loop and retried step takes, kept here so a refresh,
    /// which builds them all again, does not give a device that keeps failing three fresh runs in full.
    /// </summary>
    public LogBudgets LogBudgets { get; } = new LogBudgets();

    /// <summary>
    /// How often the worker's loops tick, when not the worker's own once a second; a test lengthens
    /// it to see that a wake alone brings a write forward.
    /// </summary>
    internal int? WorkerTickIntervalMilliseconds { get; set; }

    /// <summary>
    /// Whether the worker is built without starting its loops' threads, so only <see cref="Tick"/>
    /// ticks the controllers; for a test that drives the plugin through a long run on a fake clock,
    /// where a loop's own tick, landing whenever its thread is scheduled, would add lines the run
    /// never made. Never set outside tests. Stopping such a worker releases every controller at once
    /// (<see cref="ControllerLoop.Join"/>), as it does a loop that never started.
    /// </summary>
    internal bool TicksByHandOnly { get; set; }

    /// <summary>The one runtime of this process, shared by every plugin instance the host creates.</summary>
    public static PluginRuntime Process { get; } = new PluginRuntime(new SystemClock(), RememberedControllerFile.Machine);

    /// <summary>
    /// Read what earlier runs remembered, once per process; later calls do nothing, unless the file
    /// could not be read then, when the next call reads it again (and nothing is saved until one has).
    /// A controller no scan has built for longer than <see cref="ForgetAfter"/> is dropped, keeping
    /// its index. The time is counted while the plugin ran: what was saved is aged from when it was
    /// saved (or, in a file an earlier version saved, from the newest time in it), so a machine left
    /// off, or an account whose FanControl was not opened, for longer than the window loses nothing,
    /// the app and the service each number the controllers as they last did, and a controller gone
    /// for good is still let go across restarts.
    /// </summary>
    public void Restore(ILog log) {
        if (log is null) {
            throw new ArgumentNullException(nameof(log));
        }

        lock (_sync) {
            if (_restored || _restoring) {
                return;
            }

            _restoring = true;
        }

        IReadOnlyList<StoredController>? read = _store.Load(log, out DateTime? savedUtc);
        if (read is null) {
            lock (_sync) {
                _restoring = false;
            }

            return;
        }

        IReadOnlyList<StoredController> stored = read;
        DateTime now = _clock.UtcNow;
        int kept = 0;
        int expired = 0;
        List<string> repaired;
        lock (_sync) {
            // Saves go through from here, inside the lock that merges what was read: a save from
            // another thread (a late build, a stand-in's adoption, a loop that outlived its stop)
            // that came between the read and the merge would write the memory over the file
            // without what the file held.
            _restoring = false;
            _restored = true;

            // A scan that ran before this read numbered its controllers without the file. Any build
            // it started that is still running carries those numbers, so a new epoch begins: what
            // such a build reports is not remembered (see NumberingEpoch).
            if (_remembered.Count > 0 || _building.Count > 0) {
                _numberingEpoch++;

                // Those builds' indices were guesses: the next scan numbers by the file instead.
                _unnumberedBuilds.UnionWith(_building.Keys);
            }

            // The file was last saved by this account's plugin when it last ran (Persist, after each
            // scan, every quarter of an hour while running and when FanControl closes it), so the time since
            // is time it was not running. A file an earlier version saved has no such time, and is aged
            // from its newest controller time, when that plugin last built one: measured from that
            // alone, a controller missing for good would be moved on again at every restart and never
            // let go. The later of the two is taken, so a saved time behind the controllers' own (a
            // boot with the clock years back, or a damaged time) never moves them into the future. A
            // time at or after it is taken as now, and nothing is moved past now (ShiftedTime), so a
            // damaged time near the end of the calendar cannot overflow. With the clock behind it (the
            // clock went back) nothing is moved on, and a time after now is brought back to now, so
            // such a controller is kept for a whole window from now rather than aged by the jump.
            DateTime lastRan = savedUtc ?? DateTime.MinValue;
            foreach (StoredController entry in stored) {
                if (!entry.IsReservation && entry.LastSeenUtc > lastRan) {
                    lastRan = entry.LastSeenUtc;
                }
            }
            var saved = new Dictionary<string, StoredController>(StringComparer.Ordinal);
            var reservations = new List<StoredController>();
            foreach (StoredController entry in stored) {
                if (entry.IsReservation) {
                    reservations.Add(entry);
                    continue;
                }

                StoredController controller = entry.Shifted(lastRan, now);
                if (ClockSpan.IsOlderThan(now, controller.LastSeenUtc, ForgetAfter)) {
                    expired++;
                    reservations.Add(controller.AsReservation());
                    continue;
                }

                // Two controllers at one index would register the same wired sensor ids; a file
                // that has that is not one this process wrote, and the later entry is not used.
                if (saved.Values.Any(other => other.Controller.Index == controller.Controller.Index)) {
                    log.Write(string.Format(
                        CultureInfo.InvariantCulture,
                        "remembered controller {0} not used: index {1} is already another's",
                        controller.Key,
                        controller.Controller.Index));
                    continue;
                }

                saved[controller.Key] = controller;
                kept++;
            }

            // An index is kept for a controller let go only while no controller remembered, and no
            // other kept index, has it.
            var reserved = new Dictionary<string, StoredController>(StringComparer.Ordinal);
            foreach (StoredController reservation in reservations) {
                if (!saved.ContainsKey(reservation.Key)
                    && !saved.Values.Concat(reserved.Values).Any(other => other.Controller.Index == reservation.Controller.Index)) {
                    reserved[reservation.Key] = reservation;
                }
            }

            // Anything already remembered was built by a scan that ran while the file could not be
            // read, and numbered without it. The file wins: a controller it has keeps its saved index
            // and every sensor it saved, and one numbered onto an index the file gives another
            // controller, remembered or let go, is let go, to be numbered again by the next scan.
            // Keeping the guesses would move a curve onto another controller's fans permanently once
            // they were saved over the file.
            foreach (KeyValuePair<string, RememberedController> guessed in _remembered.ToList()) {
                if (!saved.ContainsKey(guessed.Key)
                    && saved.Values.Concat(reserved.Values).Any(
                        other => other.Controller.Index == guessed.Value.Index && !string.Equals(other.Key, guessed.Key, StringComparison.Ordinal))) {
                    _ = _remembered.Remove(guessed.Key);
                    _ = _lastSeen.Remove(guessed.Key);
                    _ = _firstRememberedHere.Remove(guessed.Key);
                    log.Write(string.Format(
                        CultureInfo.InvariantCulture,
                        "controller {0} was numbered {1} before the saved controllers could be read; it is numbered again at the next scan",
                        guessed.Key,
                        guessed.Value.Index));
                }
            }

            foreach (StoredController controller in saved.Values) {
                RememberedController fromFile = controller.Controller.Pruned(now, ForgetAfter);
                if (_remembered.TryGetValue(controller.Key, out RememberedController? built) && built.Index == fromFile.Index) {
                    _remembered[controller.Key] = built.MergedWith(fromFile, now, ForgetAfter);
                } else {
                    _remembered[controller.Key] = fromFile;
                    _lastSeen[controller.Key] = controller.LastSeenUtc;
                }

                _ = _firstRememberedHere.Remove(controller.Key);
            }

            // A kept index whose controller is remembered again (a scan built it while the file
            // could not be read) is its own.
            foreach (StoredController reservation in reserved.Values) {
                if (!_remembered.ContainsKey(reservation.Key)) {
                    _reserved[reservation.Key] = reservation;
                }
            }

            repaired = GiveEachSensorOneOwner();
        }

        foreach (string line in repaired) {
            log.Write(line);
        }

        if (stored.Count > 0) {
            log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "remembered {0} controller(s) from earlier runs; {1} not built for {2} days were let go",
                kept,
                expired,
                ForgetAfter.TotalDays));
        }
    }

    /// <summary>
    /// Let go of every remembered controller no scan has built for <see cref="ForgetAfter"/>, keeping
    /// its index, and of every sensor no build has reported for as long, on every scan: FanControl's
    /// service can run for months across sleeps and wakes, so the window cannot wait for the next
    /// process. A controller whose build is still running is kept.
    /// </summary>
    public void ForgetExpired(ILog log) {
        if (log is null) {
            throw new ArgumentNullException(nameof(log));
        }

        var forgotten = new List<string>();
        lock (_sync) {
            DateTime now = _clock.UtcNow;
            foreach (string key in new List<string>(_remembered.Keys)) {
                if (ClockSpan.IsOlderThan(now, _lastSeen[key], ForgetAfter) && !_building.ContainsKey(key)) {
                    _reserved[key] = new StoredController(key, _remembered[key], _lastSeen[key], isReservation: true);
                    _ = _remembered.Remove(key);
                    _ = _lastSeen.Remove(key);
                    forgotten.Add(key);
                } else {
                    _remembered[key] = _remembered[key].Pruned(now, ForgetAfter);
                }
            }
        }

        foreach (string key in forgotten) {
            log.Write(string.Format(
                CultureInfo.InvariantCulture, "  {0} not built for {1} days; no longer stood in for", key, ForgetAfter.TotalDays));
        }
    }

    /// <summary>
    /// How often what is remembered is saved while the plugin runs (<see cref="PersistIfDue"/>), so the
    /// time in the file is at most this stale however the session ends: a session FanControl ends
    /// without closing the plugin (Windows shutting it down, a crash, a power cut) would otherwise count
    /// as time not running, and a controller gone for good would never be let go on a PC used that way.
    /// A quarter of an hour, so a PC used for short sessions still counts most of each, for one small
    /// file write each time.
    /// </summary>
    public static readonly TimeSpan SaveWhileRunningInterval = TimeSpan.FromMinutes(15);

    /// <summary>Save what is remembered now, for the next run.</summary>
    public void Persist(ILog log) {
        if (log is null) {
            throw new ArgumentNullException(nameof(log));
        }

        lock (_saveGate) {
            _ = Save(log);
        }
    }

    /// <summary>
    /// Save what is remembered when <paramref name="owner"/> runs the controllers and
    /// <see cref="SaveWhileRunningInterval"/> has passed since the last save, so at most one write an
    /// interval. Each controller the worker drives whose last poll went through is marked as seen
    /// first, with the sensors its latest build reported: a time is otherwise only set when a scan
    /// builds the controller, so a FanControl left running for longer than <see cref="ForgetAfter"/>
    /// would let every healthy controller go at its next refresh or start. A stand-in that has not
    /// reached its controller, or a controller whose device stopped answering, is left to age. Writes
    /// no line for a save that goes through; one that fails is logged once, and once more when a save
    /// goes through again. Called on every host update.
    /// </summary>
    public void PersistIfDue(object owner, ILog log) {
        if (log is null) {
            throw new ArgumentNullException(nameof(log));
        }

        KeepAliveWorker running;
        IReadOnlyList<IFanDevice> controllers;
        IReadOnlyList<string> keys;
        lock (_sync) {
            if (!_restored || !(_worker is KeepAliveWorker worker) || !ReferenceEquals(_owner, owner)) {
                return;
            }

            running = worker;
            controllers = _workerControllers;
            keys = _workerKeys;
        }

        // FanControl's thread must not wait for another thread's save, a file write flushed to disk
        // that a stalled disk can hold for seconds: whether one is due is checked before the gate,
        // and a gate already taken is not waited for, since the save in flight is as new as this one
        // would be and starts the interval again. Checked once more inside, for a save that landed
        // between the two.
        if (!IsSaveDue()) {
            return;
        }

        if (!Monitor.TryEnter(_saveGate)) {
            return;
        }

        try {
            if (!IsSaveDue()) {
                return;
            }

            // Asked outside the memory's lock: a stand-in takes its own lock to answer, and raises
            // its adoption, which remembers, outside it.
            var answering = new List<string>();
            for (int i = 0; i < keys.Count; i++) {
                if (running.IsAnswering(i) && !(controllers[i] is ReconnectingFanDevice standIn && !standIn.IsConnected)) {
                    answering.Add(keys[i]);
                }
            }

            bool wasFailing = _saveWhileRunningFailing;
            _saveWhileRunningFailing = !Save(wasFailing ? DiscardedLog.Instance : log, answering);
            if (wasFailing && !_saveWhileRunningFailing) {
                log.Write("remembered controllers saved again");
            }
        } finally {
            Monitor.Exit(_saveGate);
        }
    }

    private bool IsSaveDue() {
        var lastSaveUtc = new DateTime(Interlocked.Read(ref _lastSaveTicks), DateTimeKind.Utc);
        return ClockSpan.Since(_clock.UtcNow, lastSaveUtc) >= SaveWhileRunningInterval;
    }

    // Caller holds _saveGate. Every attempt counts as a save for PersistIfDue's interval, so a file
    // that cannot be written is tried once an interval, not on every update.
    private bool Save(ILog log) => Save(log, Array.Empty<string>());

    // Caller holds _saveGate. As Save, first marking the controllers under answering as seen now.
    private bool Save(ILog log, IReadOnlyCollection<string> answering) {
        DateTime savedUtc = _clock.UtcNow;
        _ = Interlocked.Exchange(ref _lastSaveTicks, savedUtc.Ticks);
        var stored = new List<StoredController>();
        lock (_sync) {
            // A saved file not read yet would lose what it holds; it is read again, and only
            // then replaced. Said once while it stays unread, not at every save each scan, close
            // and sensor report asks for (the read's own failure is logged at each scan).
            if (!_restored) {
                if (!_unsavedUnreadLogged) {
                    _unsavedUnreadLogged = true;
                    log.Write("remembered controllers not saved: the saved ones have not been read yet");
                }

                return false;
            }

            // Only a controller this process built under its key is marked: one remembered only
            // from the file, or let go since, is left as it is.
            foreach (string key in answering) {
                if (_remembered.TryGetValue(key, out RememberedController? remembered)
                    && _driven.TryGetValue(key, out IReadOnlyCollection<string>? driven)) {
                    _remembered[key] = remembered.Seen(driven, savedUtc);
                    _lastSeen[key] = savedUtc;
                }
            }

            foreach (KeyValuePair<string, RememberedController> entry in _remembered) {
                stored.Add(new StoredController(entry.Key, entry.Value, _lastSeen[entry.Key]));
            }

            stored.AddRange(_reserved.Values);
        }

        stored.Sort((a, b) => a.Controller.Index.CompareTo(b.Controller.Index));
        return _store.Save(stored, savedUtc, log);
    }

    /// <summary>
    /// Stop the running worker and release its controllers, whichever instance started them.
    /// Bounded by the worker's own join.
    /// </summary>
    public void Stop() {
        KeepAliveWorker? worker;
        lock (_sync) {
            worker = _worker;
            _worker = null;
            _owner = null;
        }

        worker?.Dispose();
    }

    /// <summary>
    /// Stop the running worker only if <paramref name="owner"/> started it, and say whether it did.
    /// When it did, <paramref name="whenStopped"/> runs once every one of the worker's loops has
    /// stopped and closed its device (see <see cref="KeepAliveWorker.Stop"/>): before this returns when
    /// they stop within the worker's bounded wait, on the worker's own thread later when one is still
    /// inside a device call. When it did not, nothing of the owner's runs and it is not called.
    /// </summary>
    public bool StopIfOwnedBy(object owner, Action whenStopped) {
        if (whenStopped is null) {
            throw new ArgumentNullException(nameof(whenStopped));
        }

        KeepAliveWorker? worker = null;
        bool owned;
        lock (_sync) {
            owned = ReferenceEquals(_owner, owner);
            if (owned) {
                worker = _worker;
                _worker = null;
                _owner = null;
            }
        }

        worker?.Stop(whenStopped);
        return owned;
    }

    /// <summary>
    /// Start a worker over <paramref name="controllers"/> on behalf of <paramref name="owner"/>,
    /// stopping whatever was running first. Without their keys, none of them is marked as seen while
    /// it runs (see <see cref="PersistIfDue"/>).
    /// </summary>
    public void Start(object owner, IReadOnlyList<IFanDevice> controllers, ILog log)
        => Start(owner, controllers, Array.Empty<string>(), log);

    /// <summary>
    /// Start a worker over <paramref name="controllers"/>, each under the key it is remembered by, on
    /// behalf of <paramref name="owner"/>, stopping whatever was running first. A controller that
    /// answers is marked as seen by the saves made while it runs (<see cref="PersistIfDue"/>).
    /// </summary>
    public void Start(object owner, IReadOnlyList<KeyValuePair<string, IFanDevice>> controllers, ILog log) {
        if (controllers is null) {
            throw new ArgumentNullException(nameof(controllers));
        }

        Start(owner, controllers.Select(controller => controller.Value).ToArray(), controllers.Select(controller => controller.Key).ToArray(), log);
    }

    private void Start(object owner, IReadOnlyList<IFanDevice> controllers, IReadOnlyList<string> keys, ILog log) {
        if (owner is null) {
            throw new ArgumentNullException(nameof(owner));
        }

        // The loops time their failure lines by the plugin's clock, as the controllers time theirs.
        var worker = new KeepAliveWorker(controllers, log, WorkerTickIntervalMilliseconds ?? KeepAliveWorker.DefaultTickIntervalMs, _clock, LogBudgets);
        KeepAliveWorker? previous;
        lock (_sync) {
            previous = _worker;
            _worker = worker;
            _owner = owner;
            _workerControllers = controllers;
            _workerKeys = keys;

            // The instance starting the worker has not loaded yet: what the last one registered is
            // FanControl's until this one's Load replaces it, and a claim made before then is that
            // Load's to put right.
            _registered = null;
        }

        previous?.Dispose();
        if (!TicksByHandOnly) {
            worker.Start();
        }
    }

    /// <summary>
    /// Publish what the running instance's Load registered: each sensor id under the key of the
    /// controller it was registered on. Ordered with every claim
    /// (<see cref="Remember(string, RememberedController)"/>) under the one lock: a claim remembered
    /// before this is in the memory Load reads after it, and one remembered after is handed this
    /// registration to compare against.
    /// </summary>
    public void Publish(Dictionary<string, string> registered) {
        if (registered is null) {
            throw new ArgumentNullException(nameof(registered));
        }

        lock (_sync) {
            _registered = registered;
        }
    }

    /// <summary>What the running instance's Load registered (see <see cref="Publish"/>), or null before it has loaded.</summary>
    public Dictionary<string, string>? Registered {
        get {
            lock (_sync) {
                return _registered;
            }
        }
    }

    /// <summary>Whether <paramref name="owner"/> started the worker that is running now.</summary>
    public bool IsOwnedBy(object owner) {
        lock (_sync) {
            return _worker != null && ReferenceEquals(_owner, owner);
        }
    }

    /// <summary>Have the worker run a tick now instead of at its next interval: a target changed.</summary>
    public void Wake() {
        // Under the lock: a worker is only disposed after it has been taken out of _worker under
        // this same lock, so the one woken here is never one that is being disposed.
        lock (_sync) {
            _worker?.Wake();
        }
    }

    /// <summary>
    /// Run one tick of every controller of the running worker on the calling thread, as
    /// <see cref="KeepAliveWorker.Tick"/> does; for a test that drives the plugin through a long run on
    /// a fake clock, with <see cref="TicksByHandOnly"/> set so the loops have no ticks of their own.
    /// Each loop's tick is serialised with its own, so the two never overlap.
    /// </summary>
    internal void Tick() {
        KeepAliveWorker? worker;
        lock (_sync) {
            worker = _worker;
        }

        worker?.Tick();
    }

    /// <summary>
    /// Remember what was built for <paramref name="key"/>, merged with what was remembered for it
    /// before (<see cref="RememberedController.MergedWith"/>): a sensor the build did not report is
    /// kept until no build has reported it for <see cref="ForgetAfter"/>. A sensor id belongs to one
    /// controller: a FLEX chain keeps the same ids on its USB receiver and on the dongles, and the
    /// one that drives it now is the one to stand in with it, never both. So only the sensors
    /// <paramref name="controller"/> drives (<see cref="RememberedController.DrivenIds"/>) are added
    /// to its memory, and they are taken from any other remembered controller that has them; a
    /// sensor it reports but only retains stays where it is remembered, so a chain no controller drives
    /// keeps its last driver's binding. Returns what is now remembered, which is what the
    /// controller's sensors are registered from.
    /// </summary>
    public RememberedController Remember(string key, RememberedController controller)
        => Remember(key, controller, out _);

    /// <summary>
    /// <see cref="Remember(string, RememberedController)"/>, also giving back the ids
    /// <paramref name="claimed"/> from other remembered controllers: the plugin instance that registered those
    /// sensors under the other controller has to refresh.
    /// </summary>
    public RememberedController Remember(string key, RememberedController controller, out IReadOnlyCollection<string> claimed) {
        if (key is null) {
            throw new ArgumentNullException(nameof(key));
        }

        if (controller is null) {
            throw new ArgumentNullException(nameof(controller));
        }

        lock (_sync) {
            DateTime now = _clock.UtcNow;
            var retained = new HashSet<string>(controller.Ids.Where(id => !controller.DrivenIds.Contains(id)), StringComparer.Ordinal);
            RememberedController driven = retained.Count == 0 ? controller : controller.Without(retained);
            RememberedController merged = _remembered.TryGetValue(key, out RememberedController? earlier)
                ? driven.MergedWith(earlier, now, ForgetAfter)
                : driven;
            // New until it first has a sensor: one a later prune empties is not new again.
            if (earlier is null && !HasSensors(merged)) {
                _ = _firstRememberedHere.Add(key);
            } else if (HasSensors(merged)) {
                _ = _firstRememberedHere.Remove(key);
            }

            _remembered[key] = merged;
            _lastSeen[key] = now;
            _driven[key] = driven.DrivenIds;
            _ = _reserved.Remove(key);
            claimed = Claim(key, controller.DrivenIds);
            return merged;
        }
    }

    // Caller holds _sync. Take the sensors the controller at key drives from every other
    // remembered controller that has them; returns the ones taken.
    private List<string> Claim(string key, IReadOnlyCollection<string> driven) {
        var taken = new List<string>();
        if (driven.Count == 0) {
            return taken;
        }

        var claimed = new HashSet<string>(driven, StringComparer.Ordinal);
        foreach (KeyValuePair<string, RememberedController> entry in _remembered.ToList()) {
            if (string.Equals(entry.Key, key, StringComparison.Ordinal)) {
                continue;
            }

            List<string> theirs = entry.Value.Ids.Where(claimed.Contains).ToList();
            if (theirs.Count > 0) {
                _remembered[entry.Key] = entry.Value.Without(claimed);
                taken.AddRange(theirs);
            }
        }

        return taken;
    }

    // Caller holds _sync. A sensor id belongs to one controller (see Remember), but a file this did
    // not write, or one read only after a scan remembered without it, can give one id to two. Each
    // such id is left with the controller seen last (the lower index on a tie) and taken from the
    // others, or every pass would register it under one and find it remembered under the other.
    // Returns a line for each controller that lost any.
    private List<string> GiveEachSensorOneOwner() {
        var lines = new List<string>();
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        IEnumerable<KeyValuePair<string, RememberedController>> newestFirst = _remembered
            .OrderByDescending(entry => _lastSeen[entry.Key])
            .ThenBy(entry => entry.Value.Index)
            .ToList();
        foreach (KeyValuePair<string, RememberedController> entry in newestFirst) {
            var shared = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in entry.Value.Ids) {
                if (owners.ContainsKey(id)) {
                    _ = shared.Add(id);
                    continue;
                }

                owners[id] = entry.Key;
            }

            if (shared.Count > 0) {
                _remembered[entry.Key] = entry.Value.Without(shared);
                lines.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "remembered controller {0} let go of {1} sensor(s) another controller seen later also had: {2}",
                    entry.Key,
                    shared.Count,
                    string.Join(", ", shared)));
            }
        }

        return lines;
    }

    /// <summary>
    /// Every remembered sensor id and the key of the controller it is remembered under, as one
    /// snapshot: what a registration pass decides whose each id is from, so a hand-over the worker
    /// makes while the pass runs cannot leave an id registered under both controllers or neither.
    /// </summary>
    public Dictionary<string, string> Owners() {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        lock (_sync) {
            // Walked last to first, so an id under two controllers ends with the first, the one
            // OwnerOf answers. Restore and Remember leave each id under one controller, so this only
            // decides a tie that should not arise.
            foreach (KeyValuePair<string, RememberedController> entry in _remembered.Reverse()) {
                foreach (string id in entry.Value.Ids) {
                    owners[id] = entry.Key;
                }
            }
        }

        return owners;
    }

    /// <summary>The key of the remembered controller whose sensor <paramref name="id"/> is, or null when none remembers it.</summary>
    public string? OwnerOf(string id) {
        if (id is null) {
            throw new ArgumentNullException(nameof(id));
        }

        lock (_sync) {
            foreach (KeyValuePair<string, RememberedController> entry in _remembered) {
                if (entry.Value.Ids.Contains(id)) {
                    return entry.Key;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Which numbering the controllers are built under. It moves on when the saved controllers are
    /// read only after a scan had numbered controllers without them: a build or rebuild started
    /// under an earlier epoch carries an index the file may contradict, and its controller is not
    /// remembered.
    /// </summary>
    public int NumberingEpoch {
        get {
            lock (_sync) {
                return _numberingEpoch;
            }
        }
    }

    /// <summary>
    /// Whether the controller under <paramref name="key"/> is new: never remembered, or first
    /// remembered by this process and never yet with a sensor. Only a new controller may still be
    /// waiting for its devices to answer; one an earlier process remembered with nothing (a pair that
    /// only hears a neighbour's kit, say) is not, so the placeholder it would bring cannot stay indefinitely.
    /// </summary>
    public bool IsNew(string key) {
        lock (_sync) {
            return !_remembered.ContainsKey(key) || _firstRememberedHere.Contains(key);
        }
    }

    private static bool HasSensors(RememberedController controller)
        => controller.Channels.Count > 0 || controller.FanSpeeds.Count > 0 || controller.Temperatures.Count > 0;

    /// <summary>
    /// <see cref="Remember(string, RememberedController)"/>, but only while the numbering is still
    /// <paramref name="epoch"/>, the one the build ran under; null, remembering nothing, once the
    /// saved controllers have been read since. Checked and remembered under one lock, so a read
    /// cannot come between the two.
    /// </summary>
    public RememberedController? RememberUnder(int epoch, string key, RememberedController controller)
        => RememberUnder(epoch, key, controller, out _, out _);

    /// <summary>
    /// <see cref="RememberUnder(int, string, RememberedController)"/>, also giving back the ids
    /// <paramref name="claimed"/> from other controllers (none when nothing was remembered) and
    /// what the running instance's Load had <paramref name="registered"/> (<see cref="Registered"/>)
    /// as it stood when the controller was remembered, so the caller compares its claim against a
    /// registration that either preceded the claim or will see it.
    /// </summary>
    public RememberedController? RememberUnder(
        int epoch, string key, RememberedController controller, out IReadOnlyCollection<string> claimed, out Dictionary<string, string>? registered) {
        lock (_sync) {
            registered = _registered;
            if (epoch != _numberingEpoch) {
                claimed = Array.Empty<string>();
                return null;
            }

            return Remember(key, controller, out claimed);
        }
    }

    /// <summary>Whether a build of the controller at <paramref name="key"/> is running, whichever scan started it.</summary>
    public bool IsBuilding(string key) {
        if (key is null) {
            throw new ArgumentNullException(nameof(key));
        }

        lock (_sync) {
            return _building.ContainsKey(key);
        }
    }

    /// <summary>The time on this runtime's clock, for stamping what a build reported.</summary>
    public DateTime UtcNow => _clock.UtcNow;

    /// <summary>
    /// When nothing is remembered under <paramref name="plan"/>'s key, take over a remembered
    /// controller that is the same device on a new path: one of the same kind and product id whose
    /// own key is not in <paramref name="plannedKeys"/> (this scan did not find it where it was):
    /// the one in the same Windows container if there is one, otherwise the only one, and none when
    /// there are several and nothing tells them apart. A device's path is where it is plugged in, and a Lian Li controller has no
    /// serial of its own to tell it by (every Uni unit shares one), so this is the identity that
    /// survives a move to another port: the moved device keeps its index, so its wired sensor ids,
    /// and its sensors, so the user's curves stay bound, instead of registering beside a stand-in
    /// for its old path that can never connect. Returns the key taken over, or null.
    /// </summary>
    public string? TakeOverMoved(ControllerPlan plan, ISet<string> plannedKeys) {
        if (plan is null) {
            throw new ArgumentNullException(nameof(plan));
        }

        if (plannedKeys is null) {
            throw new ArgumentNullException(nameof(plannedKeys));
        }

        lock (_sync) {
            if (_remembered.ContainsKey(plan.Key)) {
                return null;
            }

            // The one candidate Windows put in the same container as the new path is the same unit
            // for certain (where the container outlives the move). Without one, only a single
            // candidate is taken over: with two or more missing, nothing says which moved, and a
            // guess could put one unit's curves on another's fans, so the new path gets an index of
            // its own and the missing ones are stood in for.
            KeyValuePair<string, RememberedController>? moved = null;
            KeyValuePair<string, RememberedController>? sameContainer = null;
            int candidates = 0;
            string? container = plan.Devices[0].ContainerId;
            foreach (KeyValuePair<string, RememberedController> entry in _remembered) {
                RememberedController candidate = entry.Value;
                if (candidate.Plan.Kind != plan.Kind
                    || candidate.Plan.Devices[0].ProductId != plan.Devices[0].ProductId
                    || plannedKeys.Contains(entry.Key)
                    || _building.ContainsKey(entry.Key)) {
                    continue;
                }

                candidates++;
                moved = entry;
                if (container != null && string.Equals(candidate.Plan.Devices[0].ContainerId, container, StringComparison.OrdinalIgnoreCase)) {
                    sameContainer = entry;
                }
            }

            moved = sameContainer ?? (candidates == 1 ? moved : null);
            if (moved is null) {
                return null;
            }

            string from = moved.Value.Key;
            _ = _remembered.Remove(from);
            _remembered[plan.Key] = moved.Value.Value.MovedTo(plan);
            _lastSeen[plan.Key] = _lastSeen[from];
            _ = _lastSeen.Remove(from);
            if (_firstRememberedHere.Remove(from)) {
                _ = _firstRememberedHere.Add(plan.Key);
            }

            return from;
        }
    }

    /// <summary>
    /// How many remembered controllers of <paramref name="kind"/> and <paramref name="productId"/>
    /// are not in <paramref name="plannedKeys"/>: the ones this scan did not find where they were.
    /// </summary>
    public int CountMissing(DeviceKind kind, int productId, ISet<string> plannedKeys) {
        if (plannedKeys is null) {
            throw new ArgumentNullException(nameof(plannedKeys));
        }

        lock (_sync) {
            int missing = 0;
            foreach (KeyValuePair<string, RememberedController> entry in _remembered) {
                if (entry.Value.Plan.Kind == kind
                    && entry.Value.Plan.Devices[0].ProductId == productId
                    && !plannedKeys.Contains(entry.Key)) {
                    missing++;
                }
            }

            return missing;
        }
    }

    /// <summary>What was last built for <paramref name="key"/>, if anything has been.</summary>
    public RememberedController? Recall(string key) {
        lock (_sync) {
            return _remembered.TryGetValue(key, out RememberedController? controller) ? controller : null;
        }
    }

    /// <summary>Every remembered controller, in index order.</summary>
    public IReadOnlyList<KeyValuePair<string, RememberedController>> Remembered() {
        lock (_sync) {
            var entries = new List<KeyValuePair<string, RememberedController>>(_remembered);
            entries.Sort((a, b) => a.Value.Index.CompareTo(b.Value.Index));
            return entries;
        }
    }

    /// <summary>
    /// The index for the controller at <paramref name="key"/>: the one it was first built at, so its
    /// sensor ids never move within a process, or the one kept for it since it was let go, or else
    /// the lowest index neither remembered nor kept for another controller nor already in
    /// <paramref name="taken"/>. The first scan of a process
    /// therefore numbers controllers in scan order, as before any were remembered. The
    /// chosen index is added to <paramref name="taken"/>.
    /// </summary>
    public int IndexFor(string key, ISet<int> taken) {
        if (key is null) {
            throw new ArgumentNullException(nameof(key));
        }

        if (taken is null) {
            throw new ArgumentNullException(nameof(taken));
        }

        lock (_sync) {
            if (_remembered.TryGetValue(key, out RememberedController? known) && taken.Add(known.Index)) {
                return known.Index;
            }

            if (_building.TryGetValue(key, out int running) && !_unnumberedBuilds.Contains(key) && taken.Add(running)) {
                return running;
            }

            if (_reserved.TryGetValue(key, out StoredController? kept) && taken.Add(kept.Controller.Index)) {
                return kept.Controller.Index;
            }

            var reserved = new HashSet<int>();
            foreach (KeyValuePair<string, RememberedController> entry in _remembered) {
                if (!string.Equals(entry.Key, key, StringComparison.Ordinal)) {
                    _ = reserved.Add(entry.Value.Index);
                }
            }

            foreach (KeyValuePair<string, StoredController> entry in _reserved) {
                if (!string.Equals(entry.Key, key, StringComparison.Ordinal)) {
                    _ = reserved.Add(entry.Value.Controller.Index);
                }
            }

            foreach (KeyValuePair<string, int> entry in _building) {
                if (!string.Equals(entry.Key, key, StringComparison.Ordinal) && !_unnumberedBuilds.Contains(entry.Key)) {
                    _ = reserved.Add(entry.Value);
                }
            }

            int index = 0;
            while (taken.Contains(index) || reserved.Contains(index)) {
                index++;
            }

            _ = taken.Add(index);
            return index;
        }
    }

    /// <summary>
    /// <see cref="TryBeginBuild"/>, but only while the numbering is still <paramref name="epoch"/>:
    /// a rebuild from an instance whose scan numbered its controllers before the saved ones were read
    /// would claim the device at a guessed index, which the file may give another controller.
    /// Checked and claimed under one lock.
    /// </summary>
    public bool TryBeginBuildUnder(int epoch, string key, int index) {
        lock (_sync) {
            return epoch == _numberingEpoch && TryBeginBuild(key, index);
        }
    }

    /// <summary>
    /// <see cref="TryBeginBuildUnder"/> for a stand-in's rebuild, which runs on a thread of its own
    /// through the instance that registered the stand-in: only while that instance still owns the
    /// worker (<see cref="IsOwnedBy"/>). One FanControl has closed, or a later instance has
    /// succeeded, opens nothing: its rebuild would hold the device against the next instance's scan
    /// for the length of an open no scan would adopt, and that scan would stand in for the device
    /// instead of opening it. Checked and claimed under one lock, so a rebuild thread started
    /// before the close and reaching this after it is refused whatever the timing.
    /// </summary>
    public bool TryBeginRebuild(object owner, int epoch, string key, int index) {
        if (owner is null) {
            throw new ArgumentNullException(nameof(owner));
        }

        lock (_sync) {
            return IsOwnedBy(owner) && TryBeginBuildUnder(epoch, key, index);
        }
    }

    /// <summary>
    /// Start a build of the controller at <paramref name="key"/> at <paramref name="index"/>: false,
    /// starting nothing, when one is already running, whichever scan started it. The index is held, and no
    /// other build of the device starts, until <see cref="EndBuild"/>.
    /// </summary>
    public bool TryBeginBuild(string key, int index) {
        if (key is null) {
            throw new ArgumentNullException(nameof(key));
        }

        lock (_sync) {
            if (_building.ContainsKey(key)) {
                return false;
            }

            _building[key] = index;
            return true;
        }
    }

    /// <summary>The build of the controller at <paramref name="key"/> finished, however it ended.</summary>
    public void EndBuild(string key) {
        lock (_sync) {
            _ = _building.Remove(key);
            _ = _unnumberedBuilds.Remove(key);
        }
    }

    /// <summary>
    /// Ask for a FanControl refresh, because the devices changed in a way only a refresh can show:
    /// a new one appeared, or one finished opening after the scan had moved on. Safe from any
    /// thread; the request is raised by the owning instance on FanControl's own thread.
    /// </summary>
    public void RequestRefresh(string reason, ILog log) {
        if (reason is null) {
            throw new ArgumentNullException(nameof(reason));
        }

        if (log is null) {
            throw new ArgumentNullException(nameof(log));
        }

        bool first;
        lock (_sync) {
            first = _refreshReason is null;
            _refreshReason ??= reason;
        }

        if (first) {
            log.Write("refresh wanted: " + reason);
        }
    }

    /// <summary>
    /// Take a pending refresh request on behalf of <paramref name="owner"/>: true, with the reason,
    /// when one is pending, the owner is the running instance, and the last request was long enough
    /// ago. A request made while another instance owns the runtime waits for that instance.
    /// </summary>
    public bool TryTakeRefresh(object owner, out string reason) {
        lock (_sync) {
            DateTime now = _clock.UtcNow;
            if (_refreshReason is null
                || !ReferenceEquals(_owner, owner)
                || (_lastRefresh.HasValue && ClockSpan.Since(now, _lastRefresh.Value) < RefreshSpacing)) {
                reason = string.Empty;
                return false;
            }

            reason = _refreshReason;
            _refreshReason = null;
            _lastRefresh = now;
            return true;
        }
    }

    /// <summary>How many controllers the process has built and remembers.</summary>
    public int RememberedCount {
        get {
            lock (_sync) {
                return _remembered.Count;
            }
        }
    }

    // The log a save made while running is given once one has failed and been logged: the same
    // failure is not written again every quarter of an hour (operational-awareness.md, "Log
    // Volume"), and its end is logged by PersistIfDue.
    private sealed class DiscardedLog : ILog {
        public static readonly DiscardedLog Instance = new DiscardedLog();

        public void Write(string message) {
        }
    }
}
