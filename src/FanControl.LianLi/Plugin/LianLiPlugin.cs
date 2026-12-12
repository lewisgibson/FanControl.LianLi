using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Transport;
using FanControl.LianLi.Worker;
using FanControl.Plugins;

namespace FanControl.LianLi.Plugin;

/// <summary>
/// FanControl entry point for Lian Li controllers. This is the only public type in
/// the assembly: it composes the transports, the per-device protocol encoders, the
/// injectable clock and the keepalive worker, and exposes the
/// <see cref="IPlugin3"/> surface to the host. FanControl creates a new one of these
/// on every refresh, so what must outlive it is kept in <see cref="PluginRuntime"/>.
/// The host's threads only touch in-memory state, apart from the bounded device
/// scan and builds in <see cref="Initialize"/>; every other USB transfer happens on
/// the worker thread.
/// </summary>
public sealed class LianLiPlugin : IPlugin3, IDisposable {
    private readonly IDeviceEnumerator _enumerator;
    private readonly DeviceCatalog _catalog;
    private readonly IClock _clock;
    private readonly IDelay _delay;
    // Everything the plugin builds writes through it, and a scan's lines are held in it until the
    // scan is over, then written only when they differ from the last scan's (WriteScan).
    private readonly ScanLog _log;

    // FanControl calls Initialize/Update/Close on its own threads. This serializes them, so a
    // Close cannot tear down what a concurrent Initialize is still building.
    private readonly object _sync = new object();

    // What this instance registers, each under the key it is remembered by, in index order.
    private readonly List<KeyValuePair<string, IFanDevice>> _controllers = new List<KeyValuePair<string, IFanDevice>>();

    // The stand-in registered for each plan whose build was still running at the deadline, so the
    // controller that build produces is given to it instead of opened a second time.
    private readonly Dictionary<string, ReconnectingFanDevice> _lateStandIns = new Dictionary<string, ReconnectingFanDevice>(StringComparer.Ordinal);

    // Whether a sensor may still turn up after Load: a wireless pair is driven (built, stood in for,
    // or still opening) whose devices may check in, or a build was still running at the deadline.
    // Only then is a WaitingSensor registered when nothing else is.
    private bool _mayStillRegister;

    // The runtime's numbering epoch this instance's scan ran under. A controller this instance built
    // or rebuilt is remembered only while it still holds: once the saved controllers have been read
    // late, its index may be one the file gives another controller.
    private volatile int _numberingEpoch;

    // The key of every stand-in this scan registered: one that took its controller before Load ran
    // may have learned sensors Load never saw, which Load checks for.
    private readonly List<string> _standInKeys = new List<string>();

    // What must outlive this instance - the running worker and the controllers remembered across
    // scans - is kept in the process-wide runtime, because FanControl creates a new plugin object on
    // every refresh and never closes one that registered no sensors.
    private readonly PluginRuntime _runtime;

    // Which copy of the plugin drives the controllers when FanControl has loaded more than one.
    private readonly PluginCopyGuard _guard;

    // Set by Initialize when another copy of the plugin drives the controllers: this instance then
    // registers nothing and leaves the devices alone. Read by Load and Update on FanControl's threads.
    private volatile bool _idle;

    // What the claim on driving the fans is held for: a new object at each Initialize, so a release
    // the stop of an earlier activation still owes (Close, below) can only give up that activation's
    // claim, never the claim of an Initialize on this same object since. Read by Update.
    private volatile object _claimToken = new object();

    // The activation whose claim the stop of its worker still owes a release: a second Close (or a
    // Dispose after Close) before that stop is done leaves the release to it rather than give the
    // claim up with a device still open. Under _sync.
    private object? _releaseOwedFor;

    // An idle instance waiting for another copy to let the claim go (PluginCopyGuard.ClaimFreed):
    // when it last looked, and when it last asked FanControl for the refresh that hands it the fans,
    // so it looks every ClaimProbeInterval and asks at most once every ClaimRefreshInterval. Reset
    // by Initialize; read and written by Update, which FanControl never runs beside Initialize.
    private DateTime _lastClaimProbeUtc = DateTime.MinValue;
    private DateTime? _claimRefreshUtc;

    // Often enough that the fans are without a driver for a few seconds at most; the claim is a
    // named semaphore, so a look costs a kernel call.
    internal static readonly TimeSpan ClaimProbeInterval = TimeSpan.FromSeconds(5);

    // Longer than a refresh takes, so a refresh already on its way is not asked for again.
    internal static readonly TimeSpan ClaimRefreshInterval = TimeSpan.FromSeconds(30);

    // Where L-Connect's saved documents are: the machine's own in the host, a fixture in a test.
    private readonly LConnectLocations _lConnect;

#if ENABLE_LIGHTING || ENABLE_ARGB
    // The log of each step a controller's reconnect replay retries (the Lighting build's look, the
    // ARGB build's hub handover): summed up from Update, on FanControl's thread, once an hour, and
    // written out when the controllers are stopped. The builds add to it from their own threads.
    private readonly List<AttemptLog> _attemptLogs = new List<AttemptLog>();
    private readonly object _attemptLogsGate = new object();
#endif

#if ENABLE_LIGHTING
    // L-Connect's saved looks, read at the start of each Initialize and only read after that, by
    // the builds and by any stand-in rebuilding a controller later.
    private volatile IReadOnlyList<LConnectControllerConfiguration> _lightingConfigurations = Array.Empty<LConnectControllerConfiguration>();

    // Reads those looks, and applies one to a device built with it.
    private readonly SavedLookApplier _looks;
#endif

    /// <summary>
    /// Host-injected constructor. The plugin logs to its own file, <c>plugin.log</c>, which keeps
    /// to a bounded size; FanControl's logger is told only where that file is.
    /// </summary>
    public LianLiPlugin(IPluginLogger logger)
        : this(logger, new FileLogger()) {
    }

    // Every line used to go to FanControl's log as well, so each was written to disk twice. FanControl
    // now gets one line per plugin object, which it creates at start and on each refresh: enough for
    // anyone reading its log to find this one. The file log is also where a failure of the host's
    // logger is told.
    private LianLiPlugin(IPluginLogger logger, FileLogger file)
        : this((ILog)file) {
        new PluginLoggerLog(logger, file).Write("Lian Li plugin log: " + file.FilePath);
    }

    // Wire the real HID enumerator with the same log the rest of the plugin uses, so an
    // enumeration probe that fails leaves a trace. A separate ctor because the enumerator and the
    // log are siblings the public ctor cannot reference from a single chained call.
    private LianLiPlugin(ILog log)
        : this(new WindowsDeviceEnumerator(log), new DeviceCatalog(), new SystemClock(), new SystemDelay(), log, LConnectLocations.Machine, PluginRuntime.Process, PluginCopyGuard.Process) {
    }

    /// <summary>Composition/test constructor that accepts fakes for every dependency.</summary>
    internal LianLiPlugin(
        IDeviceEnumerator enumerator,
        DeviceCatalog catalog,
        IClock clock,
        IDelay delay,
        ILog log,
        LConnectLocations lConnect,
        PluginRuntime runtime,
        PluginCopyGuard guard) {
        _enumerator = enumerator ?? throw new ArgumentNullException(nameof(enumerator));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _delay = delay ?? throw new ArgumentNullException(nameof(delay));
        _log = new ScanLog(log ?? throw new ArgumentNullException(nameof(log)));
        _lConnect = lConnect ?? throw new ArgumentNullException(nameof(lConnect));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
#if ENABLE_LIGHTING
        _looks = new SavedLookApplier(_log, _lConnect, _clock);
#endif
    }

    /// <summary>
    /// Plugin name shown in the FanControl UI. Each shippable variant advertises a distinct name so
    /// a user (and the plugin log) can tell at a glance which DLL is loaded. The name is part of
    /// FanControl's sensor identifiers, so switching variants re-keys the controls: existing
    /// fan-curve bindings must be re-pointed (or the config remapped) on a swap.
    /// </summary>
#if ENABLE_ARGB
    public string Name => "Lian Li Uni (ARGB)";
#elif ENABLE_LIGHTING
    public string Name => "Lian Li Uni (Lighting)";
#else
    public string Name => "Lian Li Uni";
#endif

    /// <summary>
    /// Scan for controllers, build the controller each known device kind needs (the wired Uni,
    /// TL, Galahad II and Uni Hub controllers, the HydroShift II OLED Curve's pump, the FLEX
    /// receivers and the wireless dongle pair), and start the keepalive worker. Safe to call repeatedly: any
    /// previous state is torn down first. When another copy of the plugin is loaded and drives the
    /// controllers (see <see cref="PluginCopyGuard"/>), this one stops anything it was running and
    /// stays idle instead.
    /// </summary>
    public void Initialize() {
        lock (_sync) {
            _claimToken = new object();
            _lastClaimProbeUtc = DateTime.MinValue;
            _claimRefreshUtc = null;
            _idle = !Activate();
            if (_idle) {
                Reset();
                return;
            }

            InitializeLocked();
        }
    }

    /// <summary>
    /// How long a scan's controller builds may keep FanControl waiting. FanControl holds the lock
    /// that serialises every device it drives while it initialises a plugin, so this is time the
    /// whole application stands still; each build is bounded on its own (a 2 s open, a handshake),
    /// and side by side they fit. It is one of three bounds on an Initialize - stopping the previous
    /// worker (2 s) and the scan (5 s) come first - so the worst case is about 12 s, once. Settable
    /// so a test can see the deadline pass without waiting it out.
    /// </summary>
    internal int BuildDeadlineMilliseconds { get; set; } = 5000;

    /// <summary>
    /// Raised on FanControl's thread, from <see cref="Update"/>, when the devices changed in a way
    /// only a refresh can show: a wireless device checked in after the scan, or a controller
    /// finished opening after the scan had moved on.
    /// </summary>
    public event Action? RefreshRequested;

    // Whether this copy drives the controllers. A failure to decide (the claim's kernel object, a
    // file time, the assembly scan) must not cost the fans, so it is logged and this copy drives:
    // the guard exists to stop two copies fighting, and a single copy has to fail open.
    private bool Activate() {
        try {
            return _guard.TryActivate(_claimToken, _log);
        }
#pragma warning disable CA1031 // host boundary: failing to decide is logged, and the plugin drives the fans as a lone copy would
        catch (Exception ex) {
#pragma warning restore CA1031
            _log.Write("could not check for another copy of the plugin, so this copy drives the fans: " + ex.ToString());
            return true;
        }
    }

    // Whatever is running goes first: this instance's own last run, or an earlier instance's
    // that FanControl never closed because it had registered no sensors.
    private void Reset() {
        _runtime.Stop();
#if ENABLE_LIGHTING || ENABLE_ARGB
        FlushAttemptLogs();
#endif
        _controllers.Clear();
        _lateStandIns.Clear();
        _mayStillRegister = false;
        _standInKeys.Clear();
    }

    // The scan's lines are written in full when they differ from the last scan the process wrote
    // (ScanLog), and otherwise one line, for the first three such scans in an hour, so a FanControl
    // that refreshes again and again does not write the same scan each time.
    private void InitializeLocked() {
        Reset();
        _log.Begin(_runtime.LastScan);
        try {
            ScanAndBuild();
        } finally {
            EndScan();
        }

        _runtime.Start(this, _controllers.ToArray(), _log);
    }

    private void EndScan() {
        IReadOnlyList<string> lines = _log.End(out bool same);
        if (!same) {
            _runtime.LastScan = lines;
            return;
        }

        if (_runtime.LogBudgets.Window("scan", _clock).IsLogged()) {
            _log.WriteThrough(string.Format(
                CultureInfo.InvariantCulture,
                "Initialize: the scan found what the last one did; its {0} line(s) are not written again",
                lines.Count));
        }
    }

    private void ScanAndBuild() {
        _runtime.Restore(_log);
        _numberingEpoch = _runtime.NumberingEpoch;
        _runtime.ForgetExpired(_log);

        // Compile-time variant tag, logged so a user's log file reveals which DLL is installed.
#if ENABLE_ARGB
        const string buildVariant = "ARGB";
#elif ENABLE_LIGHTING
        const string buildVariant = "Lighting";
#else
        const string buildVariant = "standard";
#endif

#if ENABLE_LIGHTING
        // Lighting build only: read L-Connect's own saved look from its config directory
        // (opt-in). Absent (L-Connect not installed) or unreadable config means no looks, so
        // no lighting is driven at all.
        _lightingConfigurations = _looks.ReadLooks();
#endif

        // Every build also locates the 0x0416 command-packet controllers (Uni Fan TL, Galahad II),
        // the wireless dongles, the HydroShift II OLED Curve's pump MCU and the FLEX receivers; the
        // Lighting build also locates lighting-only products (Strimer Plus) to drive their
        // RGB. The enumerator requires both vendor and product to match, so listing a product id
        // here is what opts a family into discovery.
        var productIds = new List<int>(_catalog.ProductIds);
        productIds.AddRange(_catalog.CommandPacketProductIds);
        productIds.AddRange(_catalog.WirelessProductIds);
        productIds.AddRange(_catalog.HydroShiftCurveProductIds);
        productIds.AddRange(_catalog.FlexReceiverProductIds);
        productIds.AddRange(_catalog.LegacyUniHubProductIds);
#if ENABLE_LIGHTING
        productIds.AddRange(_catalog.LightingProductIds);
#endif

        IReadOnlyList<LocatedDevice> located;
        bool scanFailed = false;
        try {
            located = _enumerator.Locate(_catalog.VendorIds, productIds);
        }
#pragma warning disable CA1031 // host boundary: a device scan failure must not crash FanControl
        catch (Exception ex) {
            // The scan asks Windows' configuration manager and HID stack for every candidate
            // interface, any of which can fail in some host or session contexts. Degrade to the
            // remembered controllers and log it instead of letting the exception propagate into the
            // host - the same host-boundary resilience the per-device open catch below applies, one
            // level up.
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "Initialize: device scan failed: {0}; standing in for the {1} controller(s) remembered from earlier scans",
                ex.Message,
                _runtime.RememberedCount));
            located = Array.Empty<LocatedDevice>();
            scanFailed = true;
        }
#pragma warning restore CA1031

        int interfaceCount = located.Count;

        // Collapse the several HID interfaces one physical controller can expose into a single
        // logical device, so one controller does not register a duplicate set of channel sensors.
        located = HidDeviceDeduplicator.Deduplicate(located);

        // Order controllers by a stable per-device token (the OS device path) instead of the OS
        // enumeration order, which can shift across reboot/sleep/hibernate. Sensor ids are keyed on
        // the resulting index, so a stable order keeps a user's saved fan-curve bindings pointing at
        // the same physical channel run to run.
        located = SortByDevicePath(located);

        _log.Write(string.Format(
            CultureInfo.InvariantCulture,
            "Initialize: {0} build, scan located {1} HID interface(s), {2} controller(s)",
            buildVariant,
            interfaceCount,
            located.Count));

        // The wireless dongles come in pairs that make one controller, so they are collected
        // during the walk and planned once it is done. The SL-Infinity N is planned after the pair
        // (see SlInfinityNSortPrefix), so adding one moves no other controller's number.
        var plans = new List<ControllerPlan>();
        var plannedLast = new List<ControllerPlan>();
        var transmitters = new List<LocatedDevice>();
        var receivers = new List<LocatedDevice>();
        foreach (LocatedDevice info in located) {
            DeviceKind kind = _catalog.Classify(info.VendorId, info.ProductId);
            switch (kind) {
                case DeviceKind.UniFan:
                case DeviceKind.TlFan:
                case DeviceKind.Galahad2:
                case DeviceKind.HydroShiftCurve:
                case DeviceKind.FlexReceiver:
                case DeviceKind.LegacyUniHub:
                    (IsSlInfinityN(info) ? plannedLast : plans).Add(new ControllerPlan(kind, info));
                    break;
                case DeviceKind.WirelessTransmitter:
                    transmitters.Add(info);
                    break;
                case DeviceKind.WirelessReceiver:
                    receivers.Add(info);
                    break;
#if ENABLE_LIGHTING
                case DeviceKind.LightingOnly:
                    // A lighting-only device (e.g. Strimer Plus) has no fan control: drive its saved
                    // look once, never registering a controller or worker for it. Nothing waits on
                    // it, so it runs on a thread of its own instead of inside FanControl's
                    // Initialize, where a wedged one would hold the whole application up.
                    IReadOnlyList<LConnectControllerConfiguration> configurations = _lightingConfigurations;
                    new Thread(() => DriveLightingOnlyDevice(info, configurations)) { IsBackground = true, Name = "LianLiLightingOnly" }.Start();
                    break;
#endif
                default:
                    _log.Write(string.Format(
                        CultureInfo.InvariantCulture,
                        "  skipped unrecognised device pid=0x{0:x4} path={1}",
                        info.ProductId,
                        info.DevicePath));
                    break;
            }
        }

        PlanWirelessPair(transmitters, receivers, plans);
        plans.AddRange(plannedLast);
        BuildAll(plans, scanFailed);
        _runtime.Persist(_log);
    }

    // L-Connect drives one transmitter and one receiver - the first of each it finds - and so does
    // the plugin; a dongle without a partner, or beyond the first pair, is logged and left alone.
    // Where two kits are plugged in, the first transmitter and receiver by path may belong to
    // different kits, and a receiver names no device of another kit's master. So the pair is the
    // first transmitter and receiver Windows puts in the same physical device (their container),
    // and only when no two share one, the first of each, as L-Connect takes them.
    private void PlanWirelessPair(List<LocatedDevice> transmitters, List<LocatedDevice> receivers, List<ControllerPlan> plans) {
        LocatedDevice? transmitter = null;
        LocatedDevice? receiver = null;
        foreach (LocatedDevice candidate in transmitters) {
            receiver = receivers.FirstOrDefault(r => candidate.ContainerId != null && r.ContainerId == candidate.ContainerId);
            if (receiver != null) {
                transmitter = candidate;
                break;
            }
        }

        if (transmitter is null && transmitters.Count > 0 && receivers.Count > 0) {
            transmitter = transmitters[0];
            receiver = receivers[0];
        }

        if (transmitter != null) {
            plans.Add(new ControllerPlan(DeviceKind.WirelessTransmitter, transmitter, receiver!)); // set with the transmitter
        }

        LogUnused(transmitters, transmitter, receivers.Count > 0, "transmitter", "receiver");
        LogUnused(receivers, receiver, transmitters.Count > 0, "receiver", "transmitter");
    }

    private void LogUnused(List<LocatedDevice> dongles, LocatedDevice? used, bool paired, string role, string partner) {
        foreach (LocatedDevice dongle in dongles) {
            if (ReferenceEquals(dongle, used)) {
                continue;
            }

            _log.Write(paired
                ? "  wireless " + role + " not used (one pair is driven, as L-Connect does): " + dongle.DevicePath
                : "  wireless " + role + " without a " + partner + ", skipped: " + dongle.DevicePath);
        }
    }

    // An original Uni Hub the scan found without its WinUSB interface is planned under its instance
    // id only to hold its controller number when nothing remembers it (WinUsbDeviceLocator.Locate).
    // A remembered hub this scan did not find where it was already holds that number, and its
    // stand-in opens the hub at its interface path by itself once Windows lists it; the placeholder
    // would instead take that entry over (TakeOverMoved), leaving the stand-in only the instance id,
    // which never opens. So one placeholder is dropped for each remembered hub missing from the scan.
    private void DropUnresolvedHubsThatAreRemembered(List<ControllerPlan> plans, HashSet<string> plannedKeys) {
        int missing = _runtime.CountMissing(DeviceKind.LegacyUniHub, LegacyUniHubProtocol.ProductId, plannedKeys);
        for (int i = plans.Count - 1; i >= 0 && missing > 0; i--) {
            ControllerPlan plan = plans[i];
            if (plan.Kind != DeviceKind.LegacyUniHub || WinUsbDeviceLocator.IsInterfacePath(plan.Devices[0].DevicePath)) {
                continue;
            }

            plans.RemoveAt(i);
            _ = plannedKeys.Remove(plan.Key);
            missing--;
            _log.Write("  " + plan.Key + " has no WinUSB interface yet; the remembered Uni Hub keeps its controller number and is opened at its interface once Windows lists it");
        }
    }

    // Build every planned controller side by side under one deadline, at the index it keeps for
    // the life of the process, and register it; remember each one built, so a later scan that
    // cannot reach it can stand in for it. A device that failed, or was still opening at the
    // deadline, is stood in for if an earlier scan built it and skipped otherwise, never crashing
    // the host. So is every remembered controller this scan did not find at all - a scan that
    // failed, or a device that had not re-appeared yet - so the user's curves stay bound to it.
    // First, a planned device on a path nothing is remembered under takes over a remembered one
    // that is the same device moved (PluginRuntime.TakeOverMoved), so a move to another port keeps
    // its sensors instead of registering them twice.
    private void BuildAll(List<ControllerPlan> plans, bool scanFailed) {
        var plannedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (ControllerPlan plan in plans) {
            _ = plannedKeys.Add(plan.Key);
        }

        DropUnresolvedHubsThatAreRemembered(plans, plannedKeys);

        foreach (ControllerPlan plan in plans) {
            if (_runtime.TakeOverMoved(plan, plannedKeys) is string moved) {
                _log.Write("  " + plan.Key + " is taken as " + moved + " on a new path; it keeps that controller's sensors");
            }
        }

        // A device whose build from an earlier scan (or a stand-in's rebuild) is still running is not
        // opened a second time: it counts as still opening, and is stood in for until that finishes.
        var taken = new HashSet<int>();
        var indices = new int[plans.Count];
        var owned = new List<int>();
        for (int i = 0; i < plans.Count; i++) {
            indices[i] = _runtime.IndexFor(plans[i].Key, taken);
            if (_runtime.TryBeginBuildUnder(_numberingEpoch, plans[i].Key, indices[i])) {
                owned.Add(i);
            } else {
                _log.Write("  " + plans[i].Key + " is still being opened by an earlier build; not opened again");
            }
        }

        // A FLEX receiver opens and identifies itself side by side with everything else, but decides
        // whether its chain is driven here only once the wireless pair this scan is building has
        // read its list, since that is when whether the radio has the chain is known: a receiver
        // that decided earlier would take a chain the pair is about to record as its own, then hand
        // it back a tick later through a refresh. The wait ends however the pair's build ends; a
        // pair that runs past the deadline takes the receivers past it too, and they are passed on
        // late like any other. A pair another scan is still building is not waited for (the gate
        // starts settled): what it has recorded so far decides, and its own report puts anything
        // else right (OnSensorsReported).
        var wirelessPlan = new WirelessPlanGate(!owned.Any(i => plans[i].Kind == DeviceKind.WirelessTransmitter));
        var builds = new Func<IFanDevice>[owned.Count];
        for (int b = 0; b < owned.Count; b++) {
            ControllerPlan plan = plans[owned[b]];
            int index = indices[owned[b]];
            if (plan.Kind == DeviceKind.WirelessTransmitter) {
                builds[b] = () => {
                    try {
                        return Build(plan, index);
                    } finally {
                        wirelessPlan.Settled();
                    }
                };
            } else if (plan.Kind == DeviceKind.FlexReceiver) {
                builds[b] = () => Build(plan, index, wirelessPlan.Await);
            } else {
                builds[b] = () => Build(plan, index);
            }
        }

        BuildOutcome[] ownedOutcomes = ControllerBuilder.Run(
            builds,
            BuildDeadlineMilliseconds,
            (b, controller) => OnLateController(plans[owned[b]], indices[owned[b]], controller),
            (b, error) => OnLateFailure(plans[owned[b]], error),
            _log);
        var outcomes = new BuildOutcome[plans.Count];
        for (int i = 0; i < plans.Count; i++) {
            outcomes[i] = BuildOutcome.Late();
        }

        for (int b = 0; b < owned.Count; b++) {
            outcomes[owned[b]] = ownedOutcomes[b];
            if (ownedOutcomes[b].Controller != null || ownedOutcomes[b].Error != null) {
                _runtime.EndBuild(plans[owned[b]].Key);
            }
        }

        // Every controller built is remembered before any is registered: a sensor id belongs to one
        // controller (PluginRuntime.Remember), so a chain the wireless pair drives is taken from
        // its USB receiver's memory first, whichever is remembered first, and the receiver then
        // registers without it instead of standing in with the pair's ids beside it. Whether each
        // was new is read before anything is remembered.
        var currents = new RememberedController?[plans.Count];
        var wasNew = new bool[plans.Count];
        for (int i = 0; i < plans.Count; i++) {
            wasNew[i] = _runtime.IsNew(plans[i].Key);
            if (outcomes[i].Controller is IFanDevice controller) {
                var current = new RememberedController(plans[i], indices[i], controller, _runtime.UtcNow);
                currents[i] = current;
                _ = _runtime.Remember(plans[i].Key, current);
            }
        }

        // Keyed by index, so the controllers register in index order; each under its key.
        var built = new SortedDictionary<int, IFanDevice>();
        var keys = new Dictionary<int, string>();
        for (int i = 0; i < plans.Count; i++) {
            ControllerPlan plan = plans[i];
            BuildOutcome outcome = outcomes[i];
            // A pair whose receiver has reported nothing yet, or that may still come - stood in for,
            // or still opening - can have devices check in after Load; one whose receiver already
            // reported devices, or whose open failed, has nothing more to wait for. A TL hub whose
            // handshake reported no fan yet is waiting the same way: its fans are added as they answer.
            // So is a FLEX receiver with no control yet: its chain has no fan reported, or is the
            // radio's for now. Each waits only while the controller is new to the plugin (IsNew): one
            // an earlier run remembered with nothing - a pair that only hears a neighbour's kit, say -
            // must not show the placeholder indefinitely. A failed open waits only for a pair, hub or
            // receiver already remembered.
            bool isNew = wasNew[i];
            bool mayCheckIn = isNew && (outcome.Controller is WirelessController wireless
                ? !wireless.HasHeardDevices
                : outcome.Controller is TlFanController hub
                    ? hub.ChannelCount == 0
                    : outcome.Controller is FlexReceiverController receiver
                        ? receiver.ChannelCount == 0
                        : outcome.Error is null || _runtime.Recall(plan.Key) != null);
            _mayStillRegister |= (GainsSensorsAfterLoad(plan.Kind) && mayCheckIn)
                || (outcome.Controller is null && outcome.Error is null && isNew);
            if (outcome.Controller is IFanDevice device && currents[i] is RememberedController current) {
                built.Add(indices[i], Registered(plan, device, current));
                keys[indices[i]] = plan.Key;
                continue;
            }

            // A build this scan did not start (another still had the device) was logged above; its
            // result goes to the scan that started it, and the stand-in rebuilds once that has finished.
            bool startedHere = owned.Contains(i);
            if (outcome.Error != null) {
                _log.Write(string.Format(CultureInfo.InvariantCulture, "  open failed for {0}: {1}", plan.Key, outcome.Error.Message));
            } else if (startedHere) {
                _log.Write(string.Format(
                    CultureInfo.InvariantCulture,
                    "  {0} still opening after {1} ms; it is used as soon as it finishes",
                    plan.Key,
                    BuildDeadlineMilliseconds));
            }

            RememberedController? remembered = _runtime.Recall(plan.Key);
            if (remembered != null) {
                ReconnectingFanDevice standIn = StandIn(remembered);
                if (outcome.Error is null && startedHere) {
                    _lateStandIns[plan.Key] = standIn;
                }

                built.Add(remembered.Index, standIn);
                keys[remembered.Index] = plan.Key;
            }
        }

        // One wireless pair is driven, as L-Connect drives one: a remembered pair other than the
        // one this scan chose (the dongles re-enumerated in another order, or a second pair was
        // unplugged) is not reopened alongside it.
        bool wirelessPlanned = plans.Any(p => p.Kind == DeviceKind.WirelessTransmitter);
        foreach (KeyValuePair<string, RememberedController> entry in _runtime.Remembered()) {
            if (plannedKeys.Contains(entry.Key)) {
                continue;
            }

            if (entry.Value.Plan.Kind == DeviceKind.WirelessTransmitter) {
                if (wirelessPlanned) {
                    _log.Write("  wireless pair " + entry.Key + " from an earlier scan not used: another pair is driven");
                    continue;
                }

                wirelessPlanned = true;
            }

            if (GainsSensorsAfterLoad(entry.Value.Plan.Kind)) {
                _mayStillRegister |= _runtime.IsNew(entry.Key);
            }

            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  {0} not found by this scan{1}",
                entry.Key,
                scanFailed ? " (the scan failed)" : string.Empty));
            built.Add(entry.Value.Index, StandIn(entry.Value));
            keys[entry.Value.Index] = entry.Key;
        }

        foreach (KeyValuePair<int, IFanDevice> entry in built) {
            _controllers.Add(new KeyValuePair<string, IFanDevice>(keys[entry.Key], entry.Value));
        }
    }

    // Choose what registers for a controller that has just been built and remembered (as
    // current): the controller itself when it reports every sensor remembered for it, or else a
    // stand-in around it carrying the union of what is remembered and what it reports, so a curve
    // bound to a sensor it came back without is not dropped. A sensor it reports that the memory
    // gives another controller (a FLEX chain the wireless pair drives, retained by its receiver) is
    // in that union too: whose it is is decided by Load against the memory as it stands then, so a
    // chain that changes hands between now and Load is registered under whichever of the two
    // drives it by then, and Load registers each id once, so exposing it on both costs nothing.
    // The memory is read again here, since a controller remembered after this one may have taken
    // sensors from it.
    private IFanDevice Registered(ControllerPlan plan, IFanDevice controller, RememberedController current) {
        RememberedController merged = _runtime.Recall(plan.Key)!; // remembered by BuildAll just before, and nothing forgets it in between
        if (current.Covers(merged)) {
            return controller;
        }

        // The wrapper's sensors are fixed here; one the controller learns before Load (a wireless
        // device checking in) is caught by Load's check of the memory.
        RememberedController exposed = current.MergedWith(merged, _runtime.UtcNow, PluginRuntime.ForgetAfter);
        _standInKeys.Add(plan.Key);
        return ReconnectingFanDevice.Around(
            controller, current.Index, exposed.Channels, exposed.FanSpeeds, exposed.Temperatures, () => Rebuild(plan, current.Index), _log);
    }

    // A controller reported sensors after the scan: a wireless device checked in, a fan answered,
    // or a stand-in took the controller it was standing in for, which may have more than was
    // remembered. They are remembered and saved first - the refresh that registers them closes
    // this instance, and the next one may not reach the device at once, so it must stand in with
    // them - and a refresh is asked for only when the host's sensors no longer match: a sensor
    // Load has not registered, or one it registered under another controller that this one now
    // drives (a FLEX chain the radio has just taken from its receiver). What Load has registered
    // is read as the sensors are remembered, under the one lock: a claim remembered before Load
    // published its set is Load's to put right (it compares the memory against its pass after
    // publishing), and one remembered after is this one's, so each is asked for once and none is
    // lost between the two. This runs on the worker's or a rebuild's thread, so nothing may escape
    // it.
    internal void OnSensorsReported(ControllerPlan plan, int index, IFanDevice controller, string reason) {
        try {
            if (_runtime.RememberUnder(
                    _numberingEpoch,
                    plan.Key,
                    new RememberedController(plan, index, controller, _runtime.UtcNow),
                    out IReadOnlyCollection<string> claimed,
                    out Dictionary<string, string>? registered) is null) {
                _log.Write("  " + plan.Key + ": its sensors were numbered before the saved controllers were read; not remembered");
                return;
            }

            _runtime.Persist(_log);
            if (HasUnregisteredSensor(SensorIds(controller), registered)) {
                _runtime.RequestRefresh(reason, _log);
            } else if (IsRegistered(claimed, registered)) {
                _runtime.RequestRefresh(HandOverReason(controller), _log);
            }
        }
#pragma warning disable CA1031 // resilience: this runs on a thread of the plugin's own, where an escaping exception ends FanControl's process
        catch (Exception ex) {
            _log.Write("  " + plan.Key + ": the sensors it reported could not be remembered: " + ex.Message);
        }
#pragma warning restore CA1031
    }

    // The refresh reason when a controller claims ids the host has registered under another: a
    // FLEX chain changed hands, and who took it says which way.
    private static string HandOverReason(IFanDevice controller)
        => controller is FlexReceiverController
            ? "a FLEX chain on a USB receiver is driven over USB"
            : "a FLEX chain on a USB receiver is now the L-Wireless controller's";

    // The kinds whose sensors can arrive after Load: a wireless pair's devices check in over radio,
    // a TL hub's fans are added as they answer, and a FLEX receiver's chain gets its sensors once
    // a fan is reported and the radio has let it go.
    private static bool GainsSensorsAfterLoad(DeviceKind kind)
        => kind == DeviceKind.WirelessTransmitter || kind == DeviceKind.TlFan || kind == DeviceKind.FlexReceiver;

    // Whether any of ids is one Load did not register. Before Load has run (registered null) there
    // is nothing to refresh for: Load itself registers whatever the controller has by then.
    internal static bool HasUnregisteredSensor(IEnumerable<string> ids, Dictionary<string, string>? registered)
        => registered != null && ids.Any(id => !registered.ContainsKey(id));

    // Whether any of ids is one Load registered: for ids a controller has just claimed from
    // another, under that other. Before Load has run (registered null) it registers each id under
    // the controller whose it is by then, so there is nothing to put right.
    private static bool IsRegistered(IEnumerable<string> ids, Dictionary<string, string>? registered)
        => registered != null && ids.Any(registered.ContainsKey);

    // Whether any of ids is registered under the controller at key (underKey true), or under some
    // other controller (underKey false): whether a chain that changed hands has the host's control
    // on the controller that no longer drives it. Nothing before Load has run.
    private static bool IsRegisteredUnder(IEnumerable<string> ids, string key, bool underKey, Dictionary<string, string>? registered)
        => registered != null && ids.Any(
            id => registered.TryGetValue(id, out string? owner) && string.Equals(owner, key, StringComparison.Ordinal) == underKey);

    // Every sensor id a remembered controller's stand-in registers.
    private static IEnumerable<string> SensorIds(RememberedController remembered)
        => remembered.Channels.Select(c => c.ControlId)
            .Concat(remembered.FanSpeeds.Select(f => f.Id))
            .Concat(remembered.Temperatures.Select(t => t.Id));

    // Every sensor id a controller would have Load register for it.
    private static IEnumerable<string> SensorIds(IFanDevice controller) {
        for (int ch = 0; ch < controller.ChannelCount; ch++) {
            if (controller.IsChannelPopulated(ch)) {
                yield return controller.Describe(ch).ControlId;
            }
        }

        if (controller is IFanSpeedSource speeds) {
            for (int f = 0; f < speeds.FanSpeedCount; f++) {
                yield return speeds.DescribeFanSpeed(f).Id;
            }
        }

        if (controller is ITemperatureSource temperatures) {
            for (int t = 0; t < temperatures.TemperatureCount; t++) {
                yield return temperatures.DescribeTemperature(t).Id;
            }
        }
    }

    // A build that finished after the deadline is remembered, so every later scan stands in for it
    // if it is slow again, and then goes to the stand-in this scan registered for it, if there is
    // one and it has not connected by itself meanwhile. Only a controller no scan had built before
    // - one with no stand-in - needs a FanControl refresh to be registered at all, and a refresh
    // restarts every FanControl source, not just this plugin, so it is asked for only then: once
    // per new device, however often it is slow. Under the instance's lock, which Initialize holds
    // until the stand-ins are recorded; this runs on the build's own thread, so waiting costs
    // FanControl nothing.
    private void OnLateController(ControllerPlan plan, int index, IFanDevice controller) {
        bool known;
        bool tookRegistered = false;
        lock (_sync) {
            known = _runtime.Recall(plan.Key) != null;
            if (controller is FlexReceiverController && !_runtime.IsOwnedBy(this)) {
                // A receiver finishing after this instance closed decided whose its chain is
                // against a pair this instance may already have closed, which to the receiver looks
                // just like the radio letting the chain go (as it does to one mid-poll, see
                // OnFlexReceiverChanged). So nothing it decided is remembered, and the next
                // instance's scan decides again. The index is let go of like any other late build's.
                _runtime.EndBuild(plan.Key);
                _log.Write("  " + plan.Key + " finished opening after this plugin instance closed; whose its chain is, is left to the next one");
            } else {
                RememberedController? remembered = _runtime.RememberUnder(
                    _numberingEpoch,
                    plan.Key,
                    new RememberedController(plan, index, controller, _runtime.UtcNow),
                    out IReadOnlyCollection<string> claimed,
                    out Dictionary<string, string>? registered);

                // A late pair that drives a chain its receiver registered has taken the chain's ids
                // from the receiver's memory; the host's control for the chain is on the receiver.
                tookRegistered = IsRegistered(claimed, registered);

                // Only now that the index is remembered may it stop being held for the build.
                _runtime.EndBuild(plan.Key);
                if (remembered is null) {
                    // Numbered before the saved controllers were read, so the index may be another's: it
                    // is built again by the next scan, under the saved numbering.
                    _log.Write("  " + plan.Key + " finished opening after the scan, numbered before the saved controllers were read; built again by the next scan");
                } else {
                    _runtime.Persist(_log);
                    if (_lateStandIns.TryGetValue(plan.Key, out ReconnectingFanDevice? standIn) && standIn.Offer(controller)) {
                        _log.Write("  " + plan.Key + " finished opening after the scan; its stand-in took it");
                        if (tookRegistered) {
                            _runtime.RequestRefresh(HandOverReason(controller), _log);
                        }

                        return;
                    }
                }
            }
        }

        controller.Dispose();
        if (!known) {
            _runtime.RequestRefresh("a controller finished opening after the scan", _log);
        } else if (tookRegistered) {
            _runtime.RequestRefresh(HandOverReason(controller), _log);
        }
    }

    private void OnLateFailure(ControllerPlan plan, Exception error) {
        _runtime.EndBuild(plan.Key);
        _log.Write("  " + plan.Key + ": the build that ran past the deadline failed: " + error.Message);
    }

    // Build the controller a plan describes, at index. Throws when the device will not open or
    // answer, for BuildAll (or a stand-in's rebuild) to handle. A FLEX receiver decides whose its
    // chain is only after awaitWirelessPlan returns: a scan's wait for the pair it is building, or
    // nothing on a rebuild.
    private IFanDevice Build(ControllerPlan plan, int index, Action? awaitWirelessPlan = null) {
        LocatedDevice first = plan.Devices[0];
        switch (plan.Kind) {
            case DeviceKind.UniFan:
                return BuildUniController(index, first, _catalog.ProtocolFor(first.ProductId));
            case DeviceKind.WirelessTransmitter:
                return BuildWirelessController(plan, index);
            case DeviceKind.HydroShiftCurve:
                return BuildHydroShiftCurveController(index, first);
            case DeviceKind.LegacyUniHub:
                return BuildLegacyUniHubController(index, first);
            case DeviceKind.FlexReceiver:
                return BuildFlexReceiverController(plan, index, first, awaitWirelessPlan);
            default:
                return BuildCommandPacketController(plan, index, first);
        }
    }

    // A stand-in with the remembered controller's sensors, rebuilding it in the background through
    // this instance - the plan says what to build, so the instance that remembered it need not exist.
    private ReconnectingFanDevice StandIn(RememberedController remembered) {
        _log.Write(string.Format(
            CultureInfo.InvariantCulture,
            "  kept {0} channel(s) of {1} from an earlier scan; reconnecting in the background",
            remembered.Channels.Count,
            remembered.Plan.Key));
        var standIn = new ReconnectingFanDevice(
            remembered.Index,
            remembered.Channels,
            remembered.FanSpeeds,
            remembered.Temperatures,
            () => Rebuild(remembered.Plan, remembered.Index),
            _log,
            _runtime.LogBudgets.Window("C" + remembered.Index.ToString(CultureInfo.InvariantCulture) + " stand-in failures", _clock));
        standIn.Adopted += (_, controller) => OnSensorsReported(
            remembered.Plan, remembered.Index, controller, "a controller came back with sensors the scan did not have");
        _standInKeys.Add(remembered.Plan.Key);
        return standIn;
    }

    // A stand-in's rebuild takes the device's build ownership like a scan's build does, so it never
    // opens a device another build still has; that attempt fails, and the backoff tries again. It
    // runs on the stand-in's own thread, so it may reach here after FanControl has closed this
    // instance and the next one is scanning: then it opens nothing, since holding the device for
    // an open no scan would adopt would make that scan stand in for the device instead.
    internal IFanDevice Rebuild(ControllerPlan plan, int index) {
        if (!_runtime.TryBeginRebuild(this, _numberingEpoch, plan.Key, index)) {
            // Either another build still has the device, or this instance numbered it before the
            // saved controllers were read and the next scan opens it under the saved numbering, or
            // this instance has closed.
            throw new InvalidOperationException(plan.Key + " is still being opened by another build, or by the next scan, or this plugin instance has closed");
        }

        try {
            return Build(plan, index);
        } finally {
            _runtime.EndBuild(plan.Key);
        }
    }

    private WirelessController BuildWirelessController(ControllerPlan plan, int index) {
        LocatedDevice transmitterInfo = plan.Devices[0];
        LocatedDevice receiverInfo = plan.Devices[1];
        // Every build reads the saved channel, pump and fan screen settings, so the master stays on
        // the user's channel and driving a wireless pump or an LCD FLEX group leaves its screens as
        // they set them. Only the Lighting build reads the saved effects and the per-device sync
        // switches. A bad file costs only its own feature.
#if ENABLE_LIGHTING
        const bool readsEffects = true;
#else
        const bool readsEffects = false;
#endif

        // The controller owns both dongles once it is made. Until then they are closed here on any
        // failure - the receiver refusing to open, the settings read, or the controller's first
        // reads throwing - since WinUSB lets a device be open only once and a leaked handle would
        // fail every later open. Both dongles are opened before the settings are read, so a stand-in
        // retrying a missing pair every thirty seconds writes none of the settings' lines each time.
        IDeviceTransport transmitter = _enumerator.Open(transmitterInfo);
        IDeviceTransport? receiver = null;
        WirelessController controller;
        try {
            receiver = _enumerator.Open(receiverInfo);
            var configuration = new LConnectWirelessConfiguration(
                _lConnect.WirelessDirectory,
                _lConnect.DeviceDirectory,
                _lConnect.WirelessPumpSettingPath,
                _lConnect.WirelessFanScreenSettingPath,
                readsEffects,
                _log);
            controller = new WirelessController(index, transmitter, receiver, configuration, _clock, _delay, _log, _runtime.WirelessState, _runtime.LogBudgets);
        } catch {
            receiver?.Dispose();
            transmitter.Dispose();
            throw;
        }

        controller.TopologyChanged += (_, _) => OnSensorsReported(plan, index, controller, "a wireless device checked in after the scan");
        _log.Write(string.Format(
            CultureInfo.InvariantCulture,
            "  controller wireless master={0} channel={1} devices={2} controls={3} fans={4} lit={5} transmitter={6} receiver={7}",
            controller.MasterMacText ?? "not answering yet",
            controller.Channel,
            controller.DeviceCount,
            controller.ChannelCount,
            controller.FanSpeedCount,
            controller.LitDeviceCount,
            transmitterInfo.DevicePath,
            receiverInfo.DevicePath));
        return controller;
    }

    // Open a Uni 0x0CF2 controller and apply its saved lighting (Lighting build). A device that
    // fails to open throws to the build that asked for it (BuildAll through ControllerBuilder.Run,
    // or a stand-in's Rebuild), which skips it instead of crashing the host; once the
    // controller exists, its setup writes and population probe are guarded individually so a
    // rejected write degrades the feature, never the controller.
    private FanController BuildUniController(int index, LocatedDevice info, IFanProtocol protocol) {
        // The transport goes straight to the controller, which owns and disposes it from here; its
        // constructor does no I/O, so the device still sees the look first, then the fan setup. A
        // device that will not open throws to the caller with nothing left to release. The device is
        // opened before the start/stop profile is read, so a stand-in retrying a missing controller
        // every thirty seconds writes no profile line each time; the read cannot throw, so the open
        // transport is never left without an owner.
        IDeviceTransport transport = _enumerator.Open(info);
        bool[] startStopEnabled = ReadStartStop(info, protocol.ChannelCount);
        var controller = new FanController(index, transport, protocol, startStopEnabled, _clock, _log, _runtime.LogBudgets);
#if ENABLE_LIGHTING
        // Re-apply L-Connect's saved look before fan setup, for a controller that has a matching
        // saved config. No match -> no lighting, leaving the device as another tool
        // (OpenRGB, the motherboard) left it. The look is volatile on the device, so it is also
        // replayed whenever the transport reconnects a re-enumerated (possibly reset) controller -
        // the same guarded apply, driven on the worker thread through the controller's replay.
        AttemptLog lightingAttempts = NewAttemptLog("lighting for " + info.DevicePath);
        RepeatWindow lightingApplies = LookWindow(info);
        _ = _looks.Apply(transport, info, _lightingConfigurations, lightingAttempts, lightingApplies);
        controller.ReplayOnReconnect(() => _looks.Apply(transport, info, _lightingConfigurations, lightingAttempts, lightingApplies));
#endif
        AssertManualMode(controller, info);
        DetectPopulation(controller, info);
        _log.Write(string.Format(
            CultureInfo.InvariantCulture,
            "  controller pid=0x{0:x4} family={1} startStop={2} path={3}",
            info.ProductId,
            protocol.Family,
            FormatStartStop(startStopEnabled),
            info.DevicePath));
        return controller;
    }

    // Assert manual (software) mode on the registered Uni controller so the host owns the speed. A
    // rejected setup write must not lose the controller: the worker re-asserts manual mode before
    // every speed write, so control recovers on the first accepted write. The fault is isolated here
    // at the composition root - the same host-boundary resilience intent as the per-device open guard -
    // and logged.
    private void AssertManualMode(FanController controller, LocatedDevice info) {
        try {
            controller.AssertManualMode();
        }
#pragma warning disable CA1031 // host boundary: a rejected setup write degrades to worker-time re-asserts, never loses the controller
        catch (Exception ex) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  manual-mode assert failed for {0}: {1}; the worker re-asserts before each write",
                info.DevicePath,
                ex.Message));
        }
#pragma warning restore CA1031
    }

    // Probe the Uni controller for which channels have a fan, so an empty slot is not shown as a
    // dead sensor. A probe read fault must not lose the controller (it stays with all channels
    // shown), so the fault is isolated here at the composition root - the same host-boundary resilience
    // intent as the per-device open guard - and logged. The controller defaults to
    // all-populated until this narrows it.
    private void DetectPopulation(FanController controller, LocatedDevice info) {
        try {
            controller.DetectPopulation();
        }
#pragma warning disable CA1031 // host boundary: a probe read fault leaves all channels shown, never loses the controller
        catch (Exception ex) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  population probe failed for {0}: {1}; showing all channels",
                info.DevicePath,
                ex.Message));
        }
#pragma warning restore CA1031
    }

    // Read L-Connect's per-group start/stop toggle for this Uni controller. A missing profile is
    // the normal "L-Connect not installed / no saved profile" case and yields all-off; a corrupt
    // profile must not stop the controller loading, so it degrades to all-off and logs - the same
    // isolate-the-fault intent as the lighting guard, applied at the composition root.
    private bool[] ReadStartStop(LocatedDevice info, int channelCount) {
        try {
            // Log whether the profile file was located, so "start/stop does nothing" can be told apart
            // from "profile found but the toggle is off" without guessing at the MD5 filename mapping.
            // Inside the guard: ProfileFileName's MD5 can itself throw (a FIPS-enforced .NET Framework
            // host rejects MD5.Create), and that must disable start/stop, never drop the controller.
            string profilePath = System.IO.Path.Combine(
                _lConnect.ProfileDirectory, StartStopConfigurationReader.ProfileFileName(info.DevicePath));
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  start/stop profile {0}: {1}",
                System.IO.File.Exists(profilePath) ? "found" : "absent",
                profilePath));

            return StartStopConfigurationReader.Read(
                _lConnect.ProfileDirectory, info.DevicePath, channelCount);
        }
#pragma warning disable CA1031 // resilience: a bad start/stop profile disables the feature, never blocks the controller
        catch (Exception ex) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  start/stop profile unreadable for {0}: {1}",
                info.DevicePath,
                ex.Message));
            return new bool[channelCount];
        }
#pragma warning restore CA1031
    }

    // Compact "ch0,ch2" list of the channels with start/stop enabled, or "none" - a diagnostic so a
    // misread toggle is visible in the log without dumping the whole profile.
    private static string FormatStartStop(bool[] startStopEnabled) {
        var enabled = new List<string>();
        for (int channel = 0; channel < startStopEnabled.Length; channel++) {
            if (startStopEnabled[channel]) {
                enabled.Add("ch" + channel.ToString(CultureInfo.InvariantCulture));
            }
        }

        return enabled.Count == 0 ? "none" : string.Join(",", enabled);
    }

    // Open the HydroShift II OLED Curve's pump MCU, a WinUSB device. Nothing is written to it here:
    // the controller takes the pump off the motherboard's PWM header only with the first speed
    // FanControl gives it, as L-Connect takes it off the header only while its timer drives a
    // speed. The controller's constructor does no I/O and owns the transport from there; a device
    // that will not open throws to the caller with nothing left to release. No lighting is driven
    // for it in any build: the MCU's lighting is a stream of frames L-Connect renders on the PC,
    // not a look the device keeps.
    private HydroShiftCurveController BuildHydroShiftCurveController(int index, LocatedDevice info) {
        IDeviceTransport transport = _enumerator.Open(info);
        var controller = new HydroShiftCurveController(index, transport, _clock, _log, _runtime.LogBudgets);
        _log.Write(string.Format(
            CultureInfo.InvariantCulture,
            "  controller pid=0x{0:x4} kind={1} pump and liquid temperature path={2}",
            info.ProductId,
            DeviceKind.HydroShiftCurve,
            info.DevicePath));
        return controller;
    }

    // Open the original Uni Hub's WinUSB interface and read its firmware version, which proves the
    // vendor transfers reach it and that it identifies as the hub; a hub that does not throws to the
    // caller with the transport released. The controller owns the transport from there, and its
    // population probe and (ARGB build) lighting handover are guarded individually, so a failed
    // transfer there degrades that feature, never the hub. No saved look is replayed for it in any
    // build: L-Connect 3 does not know the hub, so it has none.
    private LegacyUniHubController BuildLegacyUniHubController(int index, LocatedDevice info) {
        IDeviceTransport transport = _enumerator.Open(info);
        LegacyUniHubController controller;
        string firmware;
        try {
            controller = new LegacyUniHubController(index, transport, _clock, _delay, _log, _runtime.LogBudgets);
            firmware = controller.ReadFirmwareVersion();
        } catch {
            transport.Dispose();
            throw;
        }

#if ENABLE_ARGB
        // Registered first, so a handover the hub refuses now is owed at once and retried on the
        // keepalive interval, as it is after a reconnect.
        AttemptLog handover = NewAttemptLog("lighting handover to the motherboard for " + info.DevicePath);
        controller.ReplayOnReconnect(() => HandLightingToMotherboard(controller, info, handover));
        if (!HandLightingToMotherboard(controller, info, handover)) {
            controller.OweReplay();
        }
#endif
        ProbePopulation(controller, info);
        _log.Write(string.Format(
            CultureInfo.InvariantCulture,
            "  controller pid=0x{0:x4} kind={1} firmware={2} populated={3} path={4}",
            info.ProductId,
            DeviceKind.LegacyUniHub,
            firmware,
            PopulatedChannels(controller),
            info.DevicePath));
        return controller;
    }

    // Probe the original Uni Hub for which channels have a fan, guarded as DetectPopulation guards
    // the other Uni controllers' probe: a failed read leaves every channel shown, never loses the hub.
    private void ProbePopulation(LegacyUniHubController controller, LocatedDevice info) {
        try {
            controller.ProbePopulation();
        }
#pragma warning disable CA1031 // host boundary: a probe read fault leaves all channels shown, never loses the controller
        catch (Exception ex) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  population probe failed for {0}: {1}; showing all channels",
                info.DevicePath,
                ex.Message));
        }
#pragma warning restore CA1031
    }

#if ENABLE_ARGB
    // ARGB build: hand the original Uni Hub's lighting to the motherboard's ARGB header, the
    // counterpart of the ARGB sync every other Uni controller gets. A rejected write must not cost
    // the hub its fan control, so it is caught here and stays owed: true once the handover went
    // through, false to have the controller's reconnect replay try it again on the keepalive
    // interval. attempts logs a run of failures once, and the handover that ends it says how many
    // attempts failed; from the fourth run in an hour it sums the runs up instead (AttemptLog).
    private bool HandLightingToMotherboard(LegacyUniHubController controller, LocatedDevice info, AttemptLog attempts) {
        try {
            controller.HandLightingToMotherboard();
        }
#pragma warning disable CA1031 // opt-in feature: a rejected lighting write leaves the lighting as it was, never breaks fan control
        catch (Exception ex) {
            attempts.Failed(ex.Message, string.Format(
                CultureInfo.InvariantCulture,
                "  lighting handover to the motherboard failed for {0}, fan control continues and it is tried again: {1}",
                info.DevicePath,
                ex.Message));
            return false;
        }
#pragma warning restore CA1031

        int failed = attempts.Succeeded();
        if (failed > 0) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  lighting handed to the motherboard for {0} after {1} failed attempt(s)",
                info.DevicePath,
                failed));
        }

        return true;
    }
#endif

    // The populated channels as "ch0,ch2", for the controller's log line; never empty, since a probe
    // that finds no fan shows every channel (ChannelPopulationDecision).
    private static string PopulatedChannels(LegacyUniHubController controller) {
        var channels = new List<string>();
        for (int channel = 0; channel < controller.ChannelCount; channel++) {
            if (controller.IsChannelPopulated(channel)) {
                channels.Add("ch" + channel.ToString(CultureInfo.InvariantCulture));
            }
        }

        return string.Join(",", channels);
    }

    // Open a FLEX or P28 V2 chain's USB receiver, a WinUSB device. The controller's constructor
    // reads the receiver's status for its RF address and fan count, so a receiver that does not
    // answer, or answers with something else, throws here and is skipped instead of crashing the
    // host; it owns the transport from there. Whether the chain is driven here is decided only
    // once awaitWirelessPlan returns (see BuildAll). No lighting is driven for it in any build:
    // L-Connect renders a FLEX look on the PC and saves only its settings, so there is no look to
    // replay.
    private FlexReceiverController BuildFlexReceiverController(
        ControllerPlan plan, int index, LocatedDevice info, Action? awaitWirelessPlan) {
        IDeviceTransport transport = _enumerator.Open(info);
        FlexReceiverController controller;
        try {
            controller = new FlexReceiverController(
                index, transport, FlexReceiverProtocol.FamilyOf(info.ProductId), _clock, _log, _runtime.WirelessState, _runtime.LogBudgets);
        } catch {
            transport.Dispose();
            throw;
        }

        _log.Write(string.Format(
            CultureInfo.InvariantCulture,
            "  controller pid=0x{0:x4} kind={1} address={2} fans={3} path={4}",
            info.ProductId,
            DeviceKind.FlexReceiver,
            controller.MacText,
            controller.FanCount,
            info.DevicePath));

        awaitWirelessPlan?.Invoke();
        controller.SettleOwnership();
        controller.Changed += (_, change) => OnFlexReceiverChanged(plan, index, controller, change);
        return controller;
    }

    // A receiver noticed something on a poll. A chain the radio took, or let go, means the host's
    // control for it may be on the wrong controller now: a refresh is asked for when Load has the
    // chain's ids on the controller that no longer drives it (nothing before Load, which registers
    // them under whichever controller drives the chain by then). A chain driven here again is remembered first,
    // which takes its ids from the pair's memory; a chain the radio took is remembered by the pair
    // when it hears it, and asked for from that side as well. A fan reported later is a new sensor
    // only if the host does not already have it, which OnSensorsReported checks. Another receiver
    // answering on the path needs the path planned again, once. Nothing is done for an instance
    // that no longer runs the worker: its controllers are being closed for the refresh that
    // replaces it, and the wireless controller closing looks, to a receiver mid-poll, just like
    // the radio letting the chain go. Runs on the worker's thread, so nothing may escape it.
    internal void OnFlexReceiverChanged(
        ControllerPlan plan, int index, FlexReceiverController controller, FlexReceiverChange change) {
        try {
            if (!_runtime.IsOwnedBy(this)) {
                // A pair closed for a refresh looks like the radio letting the chain go, so this
                // comes with every refresh: its first three in an hour are logged.
                if (_runtime.LogBudgets.Window(plan.Key + " " + Describe(change) + " while closing", _clock).IsLogged()) {
                    _log.Write("  " + plan.Key + ": " + Describe(change) + " while this plugin instance is closing; left to the next one");
                }

                return;
            }

            switch (change) {
                case FlexReceiverChange.FanReported:
                    OnSensorsReported(plan, index, controller, "a FLEX fan was reported after the scan");
                    break;
                case FlexReceiverChange.ReleasedByRadio:
                    if (_runtime.RememberUnder(
                            _numberingEpoch,
                            plan.Key,
                            new RememberedController(plan, index, controller, _runtime.UtcNow),
                            out _,
                            out Dictionary<string, string>? registered) is null) {
                        _log.Write("  " + plan.Key + ": its sensors were numbered before the saved controllers were read; not remembered");
                        return;
                    }

                    _runtime.Persist(_log);
                    if (IsRegisteredUnder(SensorIds(controller), plan.Key, underKey: false, registered)) {
                        _runtime.RequestRefresh("a FLEX chain on a USB receiver is driven over USB", _log);
                    }

                    break;
                case FlexReceiverChange.TakenByRadio:
                    if (IsRegisteredUnder(SensorIds(controller), plan.Key, underKey: true, _runtime.Registered)) {
                        _runtime.RequestRefresh("a FLEX chain on a USB receiver is now the L-Wireless controller's", _log);
                    }

                    break;
                default:
                    _runtime.RequestRefresh("a USB receiver now answers as another chain", _log);
                    break;
            }
        }
#pragma warning disable CA1031 // resilience: this runs on a thread of the plugin's own, where an escaping exception ends FanControl's process
        catch (Exception ex) {
            _log.Write("  " + plan.Key + ": the change it reported could not be remembered: " + ex.Message);
        }
#pragma warning restore CA1031
    }

    private static string Describe(FlexReceiverChange change) {
        switch (change) {
            case FlexReceiverChange.FanReported:
                return "a fan was reported";
            case FlexReceiverChange.ReleasedByRadio:
                return "the radio let its chain go";
            case FlexReceiverChange.TakenByRadio:
                return "the radio took its chain";
            default:
                return "another receiver answered";
        }
    }

    // Open a 0x0416 command-packet controller (Uni Fan TL or Galahad II). The controller's
    // constructor performs the discovery handshake, so a wrong interface or an absent device
    // shows up here as a read timeout, thrown to the build that asked for it (BuildAll through
    // ControllerBuilder.Run, or a stand-in's Rebuild), which skips it instead of crashing the host.
    private IFanDevice BuildCommandPacketController(ControllerPlan plan, int index, LocatedDevice info) {
        DeviceKind kind = plan.Kind;
        IDeviceTransport? transport = null;
        try {
            transport = _enumerator.Open(info);
            IFanDevice controller;
            if (kind == DeviceKind.Galahad2) {
                controller = new Galahad2Controller(index, transport, info.ProductId, _clock, _log, _runtime.LogBudgets);
            } else {
                var hub = new TlFanController(index, transport, _clock, _log, _runtime.LogBudgets);
                hub.TopologyChanged += (_, _) => OnSensorsReported(plan, index, hub, "a TL fan answered after the scan");
                controller = hub;
            }
#if ENABLE_LIGHTING
            // The controller owns the transport now, so clear the local BEFORE the lighting step: a
            // throw from the look's apply must not make the catch dispose a handle the controller will
            // also dispose. The borrowed reference drives the one-time replay, applied AFTER the
            // discovery handshake (the TL constructor reads it) so fan discovery never waits behind
            // the lighting writes; their acks are dropped by the transport before the next write, and
            // a poll only ever takes the reply that echoes its handshake. The apply never throws for
            // these products, each of which has its own case in SavedLookApplier.
            IDeviceTransport ownedTransport = transport;
            transport = null;
            AttemptLog lightingAttempts = NewAttemptLog("lighting for " + info.DevicePath);
            RepeatWindow lightingApplies = LookWindow(info);
            _ = _looks.Apply(ownedTransport, info, _lightingConfigurations, lightingAttempts, lightingApplies);
            // And again whenever the transport reconnects a re-enumerated (possibly reset) device.
            controller.ReplayOnReconnect(() => _looks.Apply(ownedTransport, info, _lightingConfigurations, lightingAttempts, lightingApplies));
#else
            transport = null; // ownership passed to the controller, which disposes it
#endif
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  controller pid=0x{0:x4} kind={1} channels={2} path={3}",
                info.ProductId,
                kind,
                controller.ChannelCount,
                info.DevicePath));
            return controller;
        } catch {
            transport?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Raised from <see cref="Load"/> with each controller's key just before its sensors are read,
    /// so a test can have a device change hands between two controllers' registrations.
    /// </summary>
    internal event Action<string>? Registering;

    /// <summary>
    /// Register a control sensor and a fan sensor for every populated channel of every controller,
    /// each control paired with the fan sensor that reads its speed.
    /// </summary>
    public void Load(IPluginSensorsContainer container) {
        if (container is null) {
            throw new ArgumentNullException(nameof(container));
        }

        // An idle copy registers nothing, so the copy that drives the controllers is the only one
        // whose sensors FanControl shows. One waiting for another copy to let the claim go registers
        // the placeholder, since FanControl hears a plugin's refresh only once it has registered a
        // sensor, and that refresh is how it takes the fans when the claim frees (Update).
        if (_idle) {
            if (_guard.WaitsForClaim(_claimToken)) {
                container.TempSensors.Add(new WaitingSensor());
            }

            return;
        }

        // Each sensor id is registered once, under the controller it belongs to. A FLEX chain has
        // the same ids on its USB receiver and on the dongles, and between the scan and this call
        // the radio may have taken it or let it go; the controller that drives it now remembers it
        // as its own, so the memory says whose it is, and a controller that reports a sensor the
        // memory gives another leaves it to that one. Whose each id is is read once, here, for the
        // whole pass: the worker can move a chain between the two while the pass runs, and a pass
        // that asked the memory per id could then find it under neither, or under both. An id
        // nothing remembers - a controller numbered before the saved controllers were read - goes
        // to the first controller that reports it.
        Dictionary<string, string> owners = _runtime.Owners();
        var registered = new Dictionary<string, string>(StringComparer.Ordinal);

        // The controls of the pass, made once it has registered every fan reading: FanControl reads
        // which reading a control is paired with as soon as Load returns, a control may name only a
        // reading this pass registered, and its reading can be registered after it (a fan group's by
        // the loop below its channels, a FLEX chain's by the other controller that has its ids).
        var controls = new List<KeyValuePair<IFanDevice, int>>();
        foreach (KeyValuePair<string, IFanDevice> entry in _controllers) {
            Registering?.Invoke(entry.Key);
            IFanDevice controller = entry.Value;
            for (int ch = 0; ch < controller.ChannelCount; ch++) {
                // Skip a channel with no fan attached so an empty slot is not shown as a dead
                // sensor. The sensor id is keyed to the physical channel (see Describe), so the
                // populated channels keep their ids and the user's saved curve bindings survive;
                // FanControl greys out a binding whose sensor is absent and re-links it if the fan
                // reappears, instead of discarding the rest of the config.
                if (!controller.IsChannelPopulated(ch) || !Registers(entry.Key, controller.Describe(ch).ControlId, owners, registered)) {
                    continue;
                }

                controls.Add(new KeyValuePair<IFanDevice, int>(controller, ch));
                if (!(controller is IFanSpeedSource) && Registers(entry.Key, controller.Describe(ch).RpmId, owners, registered)) {
                    container.FanSensors.Add(new FanSensor(controller, ch));
                }
            }

            // A device with more fans than controls (a wireless group: one control, a reading per
            // fan) reports its fan speeds on their own.
            if (controller is IFanSpeedSource speeds) {
                for (int f = 0; f < speeds.FanSpeedCount; f++) {
                    if (Registers(entry.Key, speeds.DescribeFanSpeed(f).Id, owners, registered)) {
                        container.FanSensors.Add(new FanSpeedSensor(speeds, f));
                    }
                }
            }

            // A device that also measures temperatures (a wireless water block's coolant) gets a
            // temperature sensor per reading, usable as a curve source.
            if (controller is ITemperatureSource temperatures) {
                for (int t = 0; t < temperatures.TemperatureCount; t++) {
                    if (Registers(entry.Key, temperatures.DescribeTemperature(t).Id, owners, registered)) {
                        container.TempSensors.Add(new TemperatureSensor(temperatures, t));
                    }
                }
            }
        }

        // FanControl identifies a plugin's sensor by the plugin's name, a slash and the sensor's own
        // id, and takes a control's paired fan sensor as that whole identifier, compared as it stands.
        foreach (KeyValuePair<IFanDevice, int> control in controls) {
            ChannelDescriptor descriptor = control.Key.Describe(control.Value);
            bool hasReading = registered.ContainsKey(descriptor.RpmId);
            if (!hasReading) {
                _log.Write("  " + descriptor.ControlId + " has no fan speed registered, so FanControl is given no pairing for it");
            }

            container.ControlSensors.Add(new ControlSensor(
                control.Key, control.Value, _runtime.Wake, _runtime.WirelessState, hasReading ? Name + "/" + descriptor.RpmId : null));
        }

        // Published before the memory is compared against the pass, and under the memory's own
        // lock (PluginRuntime.Publish), so a claim remembered from here on is handed this set and
        // asks for its refresh itself (OnSensorsReported, OnFlexReceiverChanged), and one
        // remembered before it is in the memory the checks below read; the two can overlap, and
        // one request covers both.
        _runtime.Publish(registered);

        // A sensor the memory holds for a controller that this pass did not register: a stand-in
        // whose fixed sensors are behind the memory, or a controller that learned a sensor after
        // the pass read it (a wireless device checking in while a later controller was being
        // registered) and remembered it before the set above was published. Every registered
        // controller is remembered: built and remembered by this scan, or stood in for from the
        // memory.
        bool correctionPending = false;
        foreach (KeyValuePair<string, IFanDevice> entry in _controllers) {
            if (HasUnregisteredSensor(SensorIds(_runtime.Recall(entry.Key)!), registered)) {
                _runtime.RequestRefresh(
                    _standInKeys.Contains(entry.Key)
                        ? "a controller came back with sensors the scan did not have"
                        : "a controller reported sensors while they were being registered",
                    _log);
                correctionPending = true;
            }
        }

        // An id that changed hands while the pass ran (the radio took the chain, or let it go,
        // between the snapshot and its registration) is registered under the controller that no
        // longer drives it, and nothing asked for the refresh: the claim found nothing registered.
        foreach (string id in registered.Keys) {
            if (_runtime.OwnerOf(id) is string owner && !string.Equals(owner, owners[id], StringComparison.Ordinal)) {
                _runtime.RequestRefresh("a FLEX chain changed hands while the sensors were being registered", _log);
                correctionPending = true;
                break;
            }
        }

        // FanControl listens for a plugin's refresh only once it has registered a sensor, so with
        // nothing registered the placeholder is what lets it hear one: for a device still to come,
        // and for a correction already asked for above, which would otherwise never arrive. And it
        // closes only an instance that registered one, so a copy driving beside another copy of the
        // plugin registers it too: closed, it gives up the claim on driving the fans, which the other
        // copy needs once it has renamed this one's file away (PluginCopyGuard.DrivesBesideAnotherCopy).
        if (registered.Count == 0 && (_mayStillRegister || correctionPending || _guard.DrivesBesideAnotherCopy(_claimToken))) {
            container.TempSensors.Add(new WaitingSensor());
            _log.Write(correctionPending
                ? "nothing to register yet but a refresh is already wanted; a placeholder sensor is registered so FanControl hears it"
                : _mayStillRegister
                    ? "nothing to register yet but a device is still to come; a placeholder sensor is registered so FanControl hears the refresh that follows it"
                    : "nothing to register yet and another copy of the plugin is loaded; a placeholder sensor is registered so FanControl closes this one at its next refresh and the other copy can take over the fans");
        }
    }

    // Whether the controller remembered under key registers the sensor id now: not when the
    // memory, as read once for the pass (owners), gives the id to another controller. The memory
    // holds each id under one key (PluginRuntime.Remember), and an id under no key goes to the
    // first controller to report it for the rest of the pass, so an id is registered under one
    // key, once. Add, not the indexer: an id reaching here twice would mean that rule
    // failed, and a loud failure is better than a duplicate control the host cannot tell apart.
    private bool Registers(string key, string id, Dictionary<string, string> owners, Dictionary<string, string> registered) {
        if (!owners.TryGetValue(id, out string? owner)) {
            owners[id] = key;
            owner = key;
        }

        if (!string.Equals(owner, key, StringComparison.Ordinal)) {
            _log.Write("  " + key + ": " + id + " is registered under " + owner + ", which drives it");
            return false;
        }

        registered.Add(id, key);
        return true;
    }

    /// <summary>
    /// Host update tick. It does no device I/O - FanControl calls it holding the lock that
    /// serialises every device it drives, so the worker thread does all of that - and only raises
    /// <see cref="RefreshRequested"/> here, on FanControl's own thread, when a refresh is wanted.
    /// While another copy of the plugin is loaded beside a driving one, it also checks that this
    /// copy's file is still there: once the other copy has renamed it away, a refresh hands that
    /// copy the fans (see <see cref="PluginCopyGuard.OwnFileRemoved"/>). Every quarter of an hour the
    /// instance running the controllers also marks the ones answering as seen and saves what is
    /// remembered (<see cref="PluginRuntime.PersistIfDue"/>).
    /// </summary>
    public void Update() {
        if (_idle) {
            TakeOverOnceTheClaimFrees();
            return;
        }

        if (_guard.OwnFileRemoved()) {
            _runtime.RequestRefresh("a newer copy of the plugin removed this copy's file, so a refresh hands it the fans", _log);
        }

        if (_runtime.TryTakeRefresh(this, out string reason)) {
            _log.Write("requesting a FanControl refresh: " + reason);
            RefreshRequested?.Invoke();
        }

        // Every quarter of an hour the instance running the controllers saves what is remembered, so
        // a session FanControl ends without Close does not count as time the plugin was not running,
        // and a controller answering for longer than the thirty days is not let go.
        _runtime.PersistIfDue(this, _log);

#if ENABLE_LIGHTING || ENABLE_ARGB
        lock (_attemptLogsGate) {
            foreach (AttemptLog attempts in _attemptLogs) {
                attempts.SumUpIfDue();
            }
        }
#endif
    }

    // An instance left idle because another copy held the claim asks FanControl for a refresh once
    // the claim is free, which a copy whose loops were still inside a device call at its Close gives
    // up only when they return, with nothing then to refresh FanControl: the fans would otherwise be
    // driven by no copy until the next refresh. The first request is logged; one that brought no
    // refresh is asked for again, without a line.
    private void TakeOverOnceTheClaimFrees() {
        DateTime now = _clock.UtcNow;
        if ((_claimRefreshUtc is DateTime asked && ClockSpan.Since(now, asked) < ClaimRefreshInterval)
            || ClockSpan.Since(now, _lastClaimProbeUtc) < ClaimProbeInterval) {
            return;
        }

        _lastClaimProbeUtc = now;
        if (!_guard.ClaimFreed(_claimToken)) {
            return;
        }

        if (_claimRefreshUtc is null) {
            _log.Write("requesting a FanControl refresh: the other copy of the plugin has let the fans go, so this copy takes them over");
        }

        _claimRefreshUtc = now;
        RefreshRequested?.Invoke();
    }

    /// <summary>Stop the worker and release the controllers, and the claim on driving them, if this instance is the one running them.</summary>
    public void Close() {
        lock (_sync) {
            // The instance that ran the controllers saves once more as it stops, so the file says
            // when this account's plugin last ran: the time until the next start is then the time
            // it was not running, which is all a remembered controller's thirty days leave out.
            // The claim on driving the fans is what keeps another copy of the plugin (another
            // assembly, whose device-path claims are its own) off these devices, so the instance
            // that ran the controllers gives it up only once every loop has stopped and closed its
            // device: a loop still inside a device call after the bounded wait gives it up itself
            // when the call returns.
            // The release is keyed on this activation's token: an Initialize on this same object
            // since takes a new one, so a stop that ends late never gives up the claim it holds now.
            object token = _claimToken;
            bool owned = _runtime.StopIfOwnedBy(this, () => _guard.Release(token));
            if (owned) {
                _releaseOwedFor = token;
                _runtime.Persist(_log);
            }

#if ENABLE_LIGHTING || ENABLE_ARGB
            FlushAttemptLogs();
#endif
            // A Close that stopped nothing gives the claim up itself, unless the stop of this same
            // activation owes that release: a second Close, or a Dispose after Close, while a loop is
            // still inside a device call.
            if (!owned && !ReferenceEquals(_releaseOwedFor, token)) {
                _guard.Release(token);
            }

            _controllers.Clear();
            _standInKeys.Clear();
            _lateStandIns.Clear();
        }
    }

    /// <summary>Dispose the plugin. Equivalent to <see cref="Close"/>; safe to call more than once.</summary>
    public void Dispose() {
        Close();
        GC.SuppressFinalize(this);
    }

#if ENABLE_LIGHTING || ENABLE_ARGB
#if ENABLE_LIGHTING
    // The budget of a device's "lighting applied" and look lines: the process's, so a refresh, which
    // applies every look again, does not start it afresh.
    private RepeatWindow LookWindow(LocatedDevice info) => _runtime.LogBudgets.Window("look " + info.DevicePath, _clock);

#endif
    // A log for a step a controller's reconnect replay retries, summed up by Update until the
    // controllers are stopped.
    private AttemptLog NewAttemptLog(string subject) {
        var attempts = new AttemptLog(subject, _log, _clock, _runtime.LogBudgets);
        lock (_attemptLogsGate) {
            _attemptLogs.Add(attempts);
        }

        return attempts;
    }

    // The controllers are stopped: write what each log still has to sum up, and let them go.
    private void FlushAttemptLogs() {
        lock (_attemptLogsGate) {
            foreach (AttemptLog attempts in _attemptLogs) {
                attempts.Flush();
            }

            _attemptLogs.Clear();
        }
    }
#endif

#if ENABLE_LIGHTING
    // Drive a lighting-only device (no fan protocol, e.g. Strimer Plus): open it, apply the saved
    // look, then dispose - nothing owns it afterwards since there is no fan control to keep alive.
    private void DriveLightingOnlyDevice(LocatedDevice info, IReadOnlyList<LConnectControllerConfiguration> configurations) {
        IDeviceTransport? transport = null;
        try {
            transport = _enumerator.Open(info);
            _ = _looks.Apply(transport, info, configurations, new AttemptLog("lighting for " + info.DevicePath, _log, _clock, _runtime.LogBudgets), LookWindow(info));
        }
#pragma warning disable CA1031 // host boundary: a lighting-only device that fails to open is skipped, never fatal
        catch (Exception ex) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  lighting-only open failed pid=0x{0:x4}: {1}",
                info.ProductId,
                ex.Message));
        }
#pragma warning restore CA1031

        try {
            transport?.Dispose();
        }
#pragma warning disable CA1031 // host boundary: this runs on the plugin's own thread, where an escaping exception would end FanControl's process
        catch (Exception ex) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  lighting-only close failed pid=0x{0:x4}: {1}",
                info.ProductId,
                ex.Message));
        }
#pragma warning restore CA1031
    }
#endif

    // Whether the wireless pair a scan is building has read its list yet, for the scan's FLEX
    // receivers to wait on before deciding whose their chain is (see BuildAll). Settled from the
    // start when the scan builds no pair.
    private sealed class WirelessPlanGate {
        private readonly object _gate = new object();
        private bool _settled;

        public WirelessPlanGate(bool settled) {
            _settled = settled;
        }

        public void Settled() {
            lock (_gate) {
                _settled = true;
                Monitor.PulseAll(_gate);
            }
        }

        public void Await() {
            lock (_gate) {
                while (!_settled) {
                    Monitor.Wait(_gate);
                }
            }
        }
    }

    // Order located devices by their OS device path (ordinal) so the same physical port keeps the
    // same controller index - and therefore the same sensor ids - across restarts.
    private static List<LocatedDevice> SortByDevicePath(IReadOnlyList<LocatedDevice> devices) {
        var sorted = new List<LocatedDevice>(devices);
        sorted.Sort((a, b) => string.CompareOrdinal(SortKey(a), SortKey(b)));
        return sorted;
    }

    // Earlier versions located the original Uni Hub by its HID interface, whose path sorted among
    // the HID controllers'; its WinUSB path ("\\?\USB#VID_0CF2&PID_7750&MI_00#...") sorts before
    // all of them. Numbered by that path, the hub would take index 0 from whichever controller held
    // it when no remembered file says otherwise (a first run in the other account, or entries that
    // expired), and that controller's curves would land on the hub. So the hub sorts as its HID
    // interface did: the prefix only the hub's HID path ever had, which nothing the plugin locates
    // has now, then its own path to order two hubs.
    private const string LegacyUniHubSortPrefix = @"\\?\hid#vid_0cf2&pid_7750&mi_01#";

    // The SL-Infinity N (0x0CF2:0x5254) was never located before, and its path ("...pid_5254...")
    // sorts before every other Uni controller's ("pid_7750", "pid_a1xx"). Numbered by it, the N would
    // take index 0 when nothing is remembered, and every Uni controller after it would move up one,
    // with each one's curves landing on the next one's fans. So the N sorts after every path the
    // plugin locates, whatever it starts with: U+FFFF is the last character an ordinal compare can
    // meet, and its own path orders two of them. The wireless pair is planned after the walk, so the
    // N's plan is held back until the pair's is in, or the pair's number would move up by one.
    private const string SlInfinityNSortPrefix = "\uFFFF";

    private static string SortKey(LocatedDevice device) {
        if (LegacyUniHubProtocol.IsHub(device.VendorId, device.ProductId)) {
            return LegacyUniHubSortPrefix + device.DevicePath;
        }

        return IsSlInfinityN(device) ? SlInfinityNSortPrefix + device.DevicePath : device.DevicePath;
    }

    private static bool IsSlInfinityN(LocatedDevice device)
        => device.VendorId == DeviceCatalog.UniVendorId && device.ProductId == DeviceCatalog.SlInfinityNProductId;
}
