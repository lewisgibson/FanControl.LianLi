using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
    private readonly ILog _log;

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
    private DateTime _lastHardwareProbe;
    private static readonly TimeSpan HardwareProbeInterval = TimeSpan.FromSeconds(2);
    private volatile bool _waitingForHardware;

    // Where L-Connect's saved documents are: the machine's own in the host, a fixture in a test.
    private readonly LConnectLocations _lConnect;

#if ENABLE_LIGHTING
    // Wired looks are read on demand once per scan, including for a later stand-in, by
    // the builds and by any stand-in rebuilding a controller later.
    private volatile Lazy<IReadOnlyList<LConnectControllerConfiguration>> _lightingConfigurations;
    private readonly string? _nativeWirelessDirectory;
    private readonly Func<object?> _desktopApplication;
    private FanControlRgbMenu? _rgbMenu;
    private volatile WirelessLcdConfiguration? _lcdConfiguration;
    private volatile WirelessLcdWorker? _lcd;
    private string[] _detectedLcdPanels = Array.Empty<string>();

    internal IReadOnlyList<string> LcdPanels => _lcd?.PanelIds ?? Volatile.Read(ref _detectedLcdPanels);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, WirelessController> _wirelessManagement =
        new System.Collections.Concurrent.ConcurrentDictionary<string, WirelessController>(StringComparer.Ordinal);
    private volatile Dictionary<string, string?> _radioPartners = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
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
        : this(new WindowsDeviceEnumerator(log, new HardwareSession(() => HardwareSession.Open(HardwareSession.Name))),
            new DeviceCatalog(), new SystemClock(), new SystemDelay(), log, LConnectLocations.Machine, PluginRuntime.Process, PluginCopyGuard.Process) {
#if ENABLE_LIGHTING
        _nativeWirelessDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FanControl.LianLi");
#endif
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
        PluginCopyGuard guard
#if ENABLE_LIGHTING
        , string? nativeWirelessDirectory = null, Func<object?>? desktopApplication = null
#endif
        ) {
        _enumerator = enumerator ?? throw new ArgumentNullException(nameof(enumerator));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _delay = delay ?? throw new ArgumentNullException(nameof(delay));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _lConnect = lConnect ?? throw new ArgumentNullException(nameof(lConnect));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
#if ENABLE_LIGHTING
        _lightingConfigurations = new Lazy<IReadOnlyList<LConnectControllerConfiguration>>(ReadLConnectLighting);
        _nativeWirelessDirectory = nativeWirelessDirectory;
        _desktopApplication = desktopApplication ?? FanControlLcdSensor.DesktopApplication;
#endif
    }

    /// <summary>Plugin name shown in the FanControl UI. Each build variant advertises a
    /// distinct name so a user can tell which DLL is loaded at a glance.</summary>
    // Each shippable variant advertises a distinct name so a user (and the plugin log)
    // can tell at a glance which DLL is loaded. Note the name is part of FanControl's
    // sensor identifiers, so switching variants re-keys the controls: existing
    // fan-curve bindings must be re-pointed (or the config remapped) on a swap.
#if ENABLE_ARGB
    public string Name => "Lian Li Uni (ARGB)";
#elif ENABLE_LIGHTING
    public string Name => "Lian Li Uni (Lighting)";
#else
    public string Name => "Lian Li Uni";
#endif

    /// <summary>
    /// Scan for controllers, build a <see cref="FanController"/> for each known
    /// device, and start the keepalive worker. Safe to call repeatedly: any
    /// previous state is torn down first. When another copy of the plugin is loaded and drives the
    /// controllers (see <see cref="PluginCopyGuard"/>), this one stops anything it was running and
    /// stays idle instead.
    /// </summary>
    public void Initialize() {
        lock (_sync) {
            _waitingForHardware = false;
            _idle = !Activate();
            Reset();
            if (_idle) {
                return;
            }

            if (_enumerator is WindowsDeviceEnumerator windows) {
                if (!windows.TryStart()) {
                    _lastHardwareProbe = _clock.UtcNow;
                    _waitingForHardware = true;
                    return;
                }
                _runtime.SetHardwareShutdown(this, windows.Stop);
            }

            try {
                InitializeLocked();
            } catch {
                Reset();
                _guard.Release(this);
                throw;
            }
        }
    }

    /// <summary>
    /// How long a scan's controller builds may keep FanControl waiting. FanControl holds the lock
    /// that serialises every device it drives while it initialises a plugin, so this is time the
    /// whole application stands still; each build is bounded on its own (a 2 s open, a handshake),
    /// and side by side they fit. It is one of three bounds on an Initialize - stopping the previous
    /// worker (2 s) and the scan (5 s) come first - so the worst case is about 12 s, once. Settable so a test can see the deadline pass without waiting it out.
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
            return _guard.TryActivate(this, _log);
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
        _runtime.StopHardwareAdmission();
        _runtime.Stop();
#if ENABLE_LIGHTING
        _rgbMenu?.Dispose();
        _rgbMenu = null;
        _lcd = null;
        _lcdConfiguration = null;
        Volatile.Write(ref _detectedLcdPanels, Array.Empty<string>());
        _wirelessManagement.Clear();
#endif
        _controllers.Clear();
        _lateStandIns.Clear();
        _mayStillRegister = false;
        _standInKeys.Clear();
    }

    private void InitializeLocked() {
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
        _lightingConfigurations = new Lazy<IReadOnlyList<LConnectControllerConfiguration>>(ReadLConnectLighting);
#endif

        // Every build also locates the 0x0416 command-packet controllers (Uni Fan TL, Galahad II),
        // the wireless dongles, the HydroShift II OLED Curve's pump MCU and the FLEX receivers; the
        // Lighting build also locates lighting-only products (Strimer Plus) to drive their
        // RGB. The enumerator requires both vendor and product to match, so listing a product id
        // here is what opts a family into discovery.
        IReadOnlyList<int> vendorIds = _catalog.VendorIds;
        var productIds = new List<int>(_catalog.ProductIds);
        productIds.AddRange(_catalog.CommandPacketProductIds);
        productIds.AddRange(_catalog.WirelessProductIds);
        productIds.AddRange(_catalog.HydroShiftCurveProductIds);
        productIds.AddRange(_catalog.FlexReceiverProductIds);
#if ENABLE_LIGHTING
        productIds.AddRange(_catalog.LightingProductIds);
        productIds.Add(WirelessLcdProtocol.ProductId);
        vendorIds = new List<int>(vendorIds) { WirelessLcdProtocol.VendorId };
#endif

        IReadOnlyList<LocatedDevice> located;
        bool scanFailed = false;
        try {
            located = _enumerator.Locate(vendorIds, productIds);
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
#if ENABLE_LIGHTING
        // Share the normal initialization scan with the editor before HID deduplication or fan numbering.
        var lcdIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fanInterfaces = new List<LocatedDevice>(located.Count);
        foreach (LocatedDevice device in located) {
            if (WirelessLcdProtocol.IsPanel(device.VendorId, device.ProductId)) {
                _ = lcdIds.Add(WirelessLcdPanelId.FromPath(device.DevicePath));
            } else {
                fanInterfaces.Add(device);
            }
        }
        Volatile.Write(ref _detectedLcdPanels, lcdIds.OrderBy(id => id, StringComparer.Ordinal).ToArray());
        located = fanInterfaces;
#endif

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
        // during the walk and planned once it is done.
        var plans = new List<ControllerPlan>();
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
                    plans.Add(new ControllerPlan(kind, info));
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
                    IReadOnlyList<LConnectControllerConfiguration> configurations = _lightingConfigurations.Value;
                    _runtime.LightingOnly.Schedule(info.DevicePath, () => DriveLightingOnlyDevice(info, configurations), _log);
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
        BuildAll(plans, scanFailed);
        _runtime.Persist(_log);
        _runtime.Start(this, _controllers.Select(controller => controller.Value).ToArray(), _log);
#if ENABLE_LIGHTING
        StartOptionalLighting(StartRgbMenu, "FanControl RGB editor menu unavailable");
        StartOptionalLighting(StartWirelessLcd, "TL Wireless LCD setup failed");
#endif
    }

    // The Lighting edition distinguishes every verifiable pair before opening a transport.
    // Standard and ARGB retain their upstream single-controller selection.
    private void PlanWirelessPair(List<LocatedDevice> transmitters, List<LocatedDevice> receivers, List<ControllerPlan> plans) {
#if ENABLE_LIGHTING
        // Separate USB containers are normal on a single kit. Several kits of the same generation
        // require a unique common container before we can route per-device ownership changes.
        var partnersByPath = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (transmitters.Count > 0 && receivers.Count > 0) {
            foreach (LocatedDevice endpoint in transmitters.Concat(receivers)) {
                partnersByPath[endpoint.DevicePath] = null;
            }
        }
        foreach (LocatedDevice tx in transmitters) {
            var sameGeneration = receivers.Where(rx => rx.VendorId == tx.VendorId).ToArray();
            LocatedDevice? rx = null;
            if (sameGeneration.Length == 1 && transmitters.Count(t => t.VendorId == tx.VendorId) == 1) {
                rx = sameGeneration[0];
            } else if (tx.ContainerId != null && transmitters.Count(t => t.VendorId == tx.VendorId
                && string.Equals(t.ContainerId, tx.ContainerId, StringComparison.OrdinalIgnoreCase)) == 1) {
                var partners = sameGeneration.Where(r => string.Equals(r.ContainerId, tx.ContainerId, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (partners.Length == 1) {
                    rx = partners[0];
                }
            }
            if (rx != null) {
                plans.Add(new ControllerPlan(DeviceKind.WirelessTransmitter, tx, rx) { HasVerifiedRadioRoute = true });
                partnersByPath[tx.DevicePath] = rx.DevicePath;
                partnersByPath[rx.DevicePath] = tx.DevicePath;
            }
        }
        _radioPartners = partnersByPath;
        if (partnersByPath.Count > 0) {
            foreach (var route in partnersByPath.Where(entry => entry.Value is null)) {
                _log.Write("  wireless interface without an unambiguous partner, skipped: " + route.Key);
            }
            return;
        }
        foreach (LocatedDevice endpoint in transmitters) {
            _log.Write("  wireless transmitter without a receiver, skipped: " + endpoint.DevicePath);
        }
        foreach (LocatedDevice endpoint in receivers) {
            _log.Write("  wireless receiver without a transmitter, skipped: " + endpoint.DevicePath);
        }
#else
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
#endif
    }

#if !ENABLE_LIGHTING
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
#endif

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
        var wirelessPlan = new WirelessPlanGate(owned.Count(i => plans[i].Kind == DeviceKind.WirelessTransmitter));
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
            _log);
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
#if ENABLE_LIGHTING
        // A remembered controller can outlive its scan. It must not reopen a mismatched or
        // ambiguous pair after updated device enumeration, including through a stand-in.
        var routes = _radioPartners;
        if (transmitterInfo.VendorId != receiverInfo.VendorId
            || (routes.TryGetValue(transmitterInfo.DevicePath, out string? rx) && !string.Equals(rx, receiverInfo.DevicePath, StringComparison.OrdinalIgnoreCase))
            || (routes.TryGetValue(receiverInfo.DevicePath, out string? tx) && !string.Equals(tx, transmitterInfo.DevicePath, StringComparison.OrdinalIgnoreCase))) {
            throw new InvalidOperationException("The wireless controller's current USB pair is ambiguous.");
        }
#endif
        // Every build reads the saved channel, pump and fan screen settings, so the master stays on
        // the user's channel and driving a wireless pump or an LCD FLEX group leaves its screens as
        // they set them. Only the Lighting build reads the saved effects and the per-device sync
        // switches. A bad file costs only its own feature.
#if ENABLE_LIGHTING
        IWirelessConfigurationSource configuration = (IWirelessConfigurationSource?)ReadNativeWireless() ?? CreateWirelessConfiguration();
#else
        IWirelessConfigurationSource configuration = CreateWirelessConfiguration();
#endif

        // The controller owns both dongles once it is made. Until then they are closed here on any
        // failure - the receiver refusing to open, or the controller's first reads throwing - since
        // WinUSB lets a device be open only once and a leaked handle would fail every later open.
        IDeviceTransport transmitter = _enumerator.Open(transmitterInfo);
        IDeviceTransport? receiver = null;
        WirelessController controller;
        try {
            receiver = _enumerator.Open(receiverInfo);
            controller = new WirelessController(index, transmitter, receiver, configuration, _clock, _delay, _log,
#if ENABLE_LIGHTING
                _runtime.RadioStateFor(plan), _runtime.WirelessState, plan.HasVerifiedRadioRoute);
#else
                _runtime.WirelessState);
#endif
        } catch {
            receiver?.Dispose();
            transmitter.Dispose();
            throw;
        }

        controller.TopologyChanged += (_, _) => OnSensorsReported(plan, index, controller, "a wireless device checked in after the scan");
#if ENABLE_LIGHTING
        _wirelessManagement[plan.Key] = controller;
#endif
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

    private LConnectWirelessConfiguration CreateWirelessConfiguration() => new LConnectWirelessConfiguration(
        _lConnect.WirelessDirectory, _lConnect.DeviceDirectory, _lConnect.WirelessPumpSettingPath, _lConnect.WirelessFanScreenSettingPath,
#if ENABLE_LIGHTING
        true,
#else
        false,
#endif
        _log);

    // Open a Uni 0x0CF2 controller and apply its saved lighting (Lighting build). A device that
    // fails to open throws to Register, which skips it instead of crashing the host; once the
    // controller exists, its setup writes and population probe are guarded individually so a
    // rejected write degrades the feature, never the controller.
    private FanController BuildUniController(int index, LocatedDevice info, IFanProtocol protocol) {
        bool[] startStopEnabled = ReadStartStop(info, protocol.ChannelCount);

        // The transport goes straight to the controller, which owns and disposes it from here; its
        // constructor does no I/O, so the device still sees the look first, then the fan setup. A
        // device that will not open throws to the caller with nothing left to release.
        IDeviceTransport transport = _enumerator.Open(info);
        var controller = new FanController(index, transport, protocol, startStopEnabled, _clock, _log);
#if ENABLE_LIGHTING
        // Re-apply L-Connect's saved look before fan setup, for a controller that has a matching
        // saved config. No match -> no lighting, leaving the device as another tool
        // (OpenRGB, the motherboard) left it. The look is volatile on the device, so it is also
        // replayed whenever the transport reconnects a re-enumerated (possibly reset) controller -
        // the same guarded apply, driven on the worker thread through the controller's replay.
        _ = ApplyLighting(transport, info, _lightingConfigurations.Value);
        controller.ReplayOnReconnect(() => ApplyLighting(transport, info, _lightingConfigurations.Value));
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

    // Open the HydroShift II OLED Curve's pump MCU, a WinUSB device, and take the pump off the
    // motherboard's PWM header so the host owns its speed. The controller's constructor does no
    // I/O and owns the transport from there; a device that will not open throws to the caller with
    // nothing left to release. No lighting is driven for it in any build: the MCU's lighting is a
    // stream of frames L-Connect renders on the PC, not a look the device keeps.
    private HydroShiftCurveController BuildHydroShiftCurveController(int index, LocatedDevice info) {
        IDeviceTransport transport = _enumerator.Open(info);
        var controller = new HydroShiftCurveController(index, transport, _clock, _log);
        AssertSoftwareControl(controller, info);
        _log.Write(string.Format(
            CultureInfo.InvariantCulture,
            "  controller pid=0x{0:x4} kind={1} pump and liquid temperature path={2}",
            info.ProductId,
            DeviceKind.HydroShiftCurve,
            info.DevicePath));
        return controller;
    }

    // Assert software control of the HydroShift II OLED Curve's pump, the counterpart of the Uni
    // manual-mode assert: a rejected setup write must not lose the controller, and the worker
    // sends it again when the pump reports it is following the header, and after every reconnect.
    // The fault is isolated here at the composition root and logged.
    private void AssertSoftwareControl(HydroShiftCurveController controller, LocatedDevice info) {
        try {
            controller.AssertSoftwareControl();
        }
#pragma warning disable CA1031 // host boundary: a rejected setup write degrades to worker-time re-asserts, never loses the controller
        catch (Exception ex) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  software-control assert failed for {0}: {1}; the worker re-asserts it when the pump reports it follows the motherboard",
                info.DevicePath,
                ex.Message));
        }
#pragma warning restore CA1031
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
                index, transport, FlexReceiverProtocol.FamilyOf(info.ProductId), _clock, _log, _runtime.WirelessState);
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
                _log.Write("  " + plan.Key + ": " + Describe(change) + " while this plugin instance is closing; left to the next one");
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
    // shows up here as a read timeout, thrown to Register, which skips it instead of crashing the host.
    private IFanDevice BuildCommandPacketController(ControllerPlan plan, int index, LocatedDevice info) {
        DeviceKind kind = plan.Kind;
        IDeviceTransport? transport = null;
        try {
            transport = _enumerator.Open(info);
            IFanDevice controller;
            if (kind == DeviceKind.Galahad2) {
                controller = new Galahad2Controller(index, transport, info.ProductId, _clock, _log);
            } else {
                var hub = new TlFanController(index, transport, _clock, _log);
                hub.TopologyChanged += (_, _) => OnSensorsReported(plan, index, hub, "a TL fan answered after the scan");
                controller = hub;
            }
#if ENABLE_LIGHTING
            // The controller owns the transport now, so clear the local BEFORE the lighting step: a
            // throw from ApplyLighting must not make the catch dispose a handle the controller will
            // also dispose. The borrowed reference drives the one-time replay, applied AFTER the
            // discovery handshake (the TL constructor reads it) so fan discovery never waits behind
            // the lighting writes; their acks are dropped by the transport before the next write, and
            // a poll only ever takes the reply that echoes its handshake. ApplyLighting never throws.
            IDeviceTransport ownedTransport = transport;
            transport = null;
            _ = ApplyLighting(ownedTransport, info, _lightingConfigurations.Value);
            // And again whenever the transport reconnects a re-enumerated (possibly reset) device.
            controller.ReplayOnReconnect(() => ApplyLighting(ownedTransport, info, _lightingConfigurations.Value));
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
        // whose sensors FanControl shows.
        if (_idle) {
            return;
        }

        if (_waitingForHardware) {
            container.TempSensors.Add(new WaitingSensor());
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
#if ENABLE_LIGHTING
        var lcdTemperatures = new List<TemperatureSensor>();
        var labels = ReadWirelessLabels();
#endif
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
                        container.FanSensors.Add(new FanSpeedSensor(speeds, f
#if ENABLE_LIGHTING
                            , LabelFor(labels, speeds.DescribeFanSpeed(f).Id, reading: true)
#endif
                            ));
                    }
                }
            }

            // A device that also measures temperatures (a wireless water block's coolant) gets a
            // temperature sensor per reading, usable as a curve source.
            if (controller is ITemperatureSource temperatures) {
                for (int t = 0; t < temperatures.TemperatureCount; t++) {
                    if (Registers(entry.Key, temperatures.DescribeTemperature(t).Id, owners, registered)) {
                        var sensor = new TemperatureSensor(temperatures, t);
                        container.TempSensors.Add(sensor);
#if ENABLE_LIGHTING
                        lcdTemperatures.Add(sensor);
#endif
                    }
                }
            }
        }

#if ENABLE_LIGHTING
        _lcdConfiguration?.BindLocal(lcdTemperatures.Cast<IPluginSensor>().Concat(container.FanSensors), Name);
#endif

        // FanControl identifies a plugin's sensor by the plugin's name, a slash and the sensor's own
        // id, and takes a control's paired fan sensor as that whole identifier, compared as it stands.
        foreach (KeyValuePair<IFanDevice, int> control in controls) {
            ChannelDescriptor descriptor = control.Key.Describe(control.Value);
            bool hasReading = registered.ContainsKey(descriptor.RpmId);
            if (!hasReading) {
                _log.Write("  " + descriptor.ControlId + " has no fan speed registered, so FanControl is given no pairing for it");
            }

            container.ControlSensors.Add(new ControlSensor(
                control.Key, control.Value, _runtime.Wake, _runtime.WirelessState, hasReading ? Name + "/" + descriptor.RpmId : null
#if ENABLE_LIGHTING
                , LabelFor(labels, descriptor.ControlId, reading: false)
#endif
                ));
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
        // and for a correction already asked for above, which would otherwise never arrive.
        if (registered.Count == 0 && (_mayStillRegister || correctionPending)) {
            container.TempSensors.Add(new WaitingSensor());
            _log.Write(correctionPending
                ? "nothing to register yet but a refresh is already wanted; a placeholder sensor is registered so FanControl hears it"
                : "nothing to register yet but a device is still to come; a placeholder sensor is registered so FanControl hears the refresh that follows it");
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
    /// copy the fans (see <see cref="PluginCopyGuard.OwnFileRemoved"/>).
    /// </summary>
    public void Update() {
        if (_idle) {
            return;
        }

        if (_waitingForHardware) {
            RetryHardware();
            return;
        }

#if ENABLE_LIGHTING
        _lcdConfiguration?.Publish(_clock.UtcNow);
#endif

        if (_guard.OwnFileRemoved()) {
            _runtime.RequestRefresh("a newer copy of the plugin removed this copy's file, so a refresh hands it the fans", _log);
        }

        if (_runtime.TryTakeRefresh(this, out string reason)) {
            _log.Write("requesting a FanControl refresh: " + reason);
            RefreshRequested?.Invoke();
        }
    }

    private void RetryHardware() {
        bool available;
        lock (_sync) {
            DateTime now = _clock.UtcNow;
            if (!_waitingForHardware || ClockSpan.Since(now, _lastHardwareProbe) < HardwareProbeInterval) { return; }
            _lastHardwareProbe = now;
            // A new scan must register the real fan sensors. Probe briefly and release so the
            // plugin instance created by FanControl can take the claim in Initialize.
            // Only an enumerator with a hardware session can enter this path.
            var windows = (WindowsDeviceEnumerator)_enumerator;
            available = windows.TryStart();
            if (available) { windows.Stop(); }
        }
        if (available) { RefreshRequested?.Invoke(); }
    }

    /// <summary>Stop the worker and release the controllers, and the claim on driving them, if this instance is the one running them.</summary>
    public void Close() {
        lock (_sync) {
            _waitingForHardware = false;
            _runtime.StopHardwareAdmission(this);
            _runtime.StopIfOwnedBy(this);
#if ENABLE_LIGHTING
            _rgbMenu?.Dispose();
            _rgbMenu = null;
            _lcd = null;
            _lcdConfiguration = null;
            Volatile.Write(ref _detectedLcdPanels, Array.Empty<string>());
            _wirelessManagement.Clear();
#endif
            _guard.Release(this);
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

#if ENABLE_LIGHTING
    private void StartOptionalLighting(Action<string> start, string failure) {
        try {
            if (_nativeWirelessDirectory is string directory) {
                start(directory);
            }
        }
#pragma warning disable CA1031 // Optional features must fail independently after the cooling worker starts.
        catch (Exception ex) {
            _log.Write(failure + ": " + ex.Message);
        }
#pragma warning restore CA1031
    }

    private void StartRgbMenu(string directory) {
        object? application = _desktopApplication();
        if (application is null) { return; }
        _rgbMenu = FanControlRgbMenu.Start(application, () => {
            object? owner = WpfLightingView.Get(application, "MainWindow");
            LightingEditorWindow.Open(owner, directory, _lConnect, FanControlLcdSensor.DesktopTemperatures(application, _log),
                RequestLightingRefresh, _log, CurrentWirelessDevices, lcdPanels: CurrentLcdPanels, lcdFirmware: CurrentLcdFirmware,
                lcdStatus: CurrentLcdStatus);
        }, _log);
    }

    private void RequestLightingRefresh() => _runtime.RequestRefresh("Lighting settings saved", _log);
    private WirelessDeviceOverview[] WirelessDevices() => _wirelessManagement.Values.SelectMany(controller => controller.ManagementDevices).ToArray();
    private IReadOnlyList<WirelessDeviceOverview> CurrentWirelessDevices() => _runtime.ActivePlugin?.WirelessDevices() ?? Array.Empty<WirelessDeviceOverview>();
    private IReadOnlyList<string> CurrentLcdPanels() => _runtime.ActivePlugin?.LcdPanels ?? Array.Empty<string>();
    private string? CurrentLcdFirmware(string id) => _runtime.ActivePlugin?._lcd?.Firmware(id);
    private (DateTime? Frame, DateTime? Sample, bool Off) CurrentLcdStatus(string? id) => _runtime.ActivePlugin?._lcd?.Status(id) ?? default;

    private Dictionary<string, LightingEditorStore.DeviceLabel> ReadWirelessLabels() {
        try {
            if (_nativeWirelessDirectory is string directory) { return new LightingEditorStore(directory).ReadDeviceLabels(); }
        } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException) {
            _log.Write("Wireless display names unavailable: " + ex.Message);
        }
        return new Dictionary<string, LightingEditorStore.DeviceLabel>(StringComparer.Ordinal);
    }

    internal static string? LabelFor(Dictionary<string, LightingEditorStore.DeviceLabel> labels, string id, bool reading) {
        if (labels.Count == 0) { return null; }
        foreach (var label in labels) {
            if (string.IsNullOrWhiteSpace(label.Value.Name)) { continue; }
            if (!reading && id == WirelessSensorIds.GroupControlId(label.Key)) { return label.Value.Name; }
            if (reading) {
                for (int slot = 0; slot < WirelessProtocol.SlotsPerGroup; slot++) {
                    if (id == WirelessSensorIds.FanId(label.Key, slot)) {
                        string fan = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de" ? "Lüfter" : "Fan";
                        return label.Value.Name + " · " + fan + " " + (slot + 1).ToString(CultureInfo.CurrentCulture);
                    }
                }
            }
        }
        return null;
    }

    private NativeWirelessConfiguration? ReadNativeWireless() {
        if (_nativeWirelessDirectory is not string directory
            || !File.Exists(Path.Combine(directory, NativeWirelessConfiguration.InventoryName))) {
            return null;
        }

        try {
            NativeWirelessConfiguration configuration = NativeWirelessConfiguration.Open(directory, _log, CreateWirelessConfiguration);
            configuration.Refresh(_clock.UtcNow);
            _log.Write("Using the native TL Wireless RGB inventory.");
            return configuration;
        }
#pragma warning disable CA1031 // An invalid optional inventory must not interrupt fans.
        catch (Exception ex) {
            _log.Write("Native wireless RGB inventory could not open: " + ex.Message);
            return null;
        }
#pragma warning restore CA1031
    }

    private void StartWirelessLcd(string directory) {
        // Resolve WPF only if a desktop-backed sensor is used; retain the result between samples.
        var desktop = new Lazy<object?>(_desktopApplication);
        var configuration = new WirelessLcdConfiguration(new LightingEditorStore(directory), () => desktop.Value, _clock, _log, () => Volatile.Read(ref RefreshRequested));
        if (configuration.Configured) {
            _lcd = _runtime.StartLcd(this, () => new WirelessLcdWorker(_enumerator, _clock, _delay, _log, configuration.Select));
            _lcdConfiguration = _lcd != null ? configuration : null;
        }
    }

    // The product ids this build drives lighting for: the Uni fan families (SL, AL, SL-Infinity,
    // SL v2, AL v2, and the Redragon SL variant), the lighting-only Strimer Plus, and the 0x0416
    // controllers (Uni Fan TL, Galahad II Trinity and Vision, HydroShift LCD). A located device of
    // any other family is left untouched, not driven with unverified bytes.
    private const int SlProductId = 0xA100;
    private const int AlProductId = 0xA101;
    private const int SlInfinityProductId = 0xA102;
    private const int SlV2ProductId = 0xA103;
    private const int AlV2ProductId = 0xA104;
    private const int SlV2AlternateProductId = 0xA105;
    private const int SlRedragonProductId = 0xA106;
    private const int StrimerPlusProductId = 0xA200;
    private const int TlFanProductId = 0x7372;
    private const int Galahad2PerformanceProductId = 0x7371;
    private const int Galahad2RegularProductId = 0x7373;

    // Read L-Connect's saved look directly from its own config directory. Opt-in and
    // optional: if L-Connect is not installed the directory is absent and no lighting is
    // driven; an unreadable config is logged and lighting is disabled instead of risking a
    // wrong look. Fan control is never affected either way.
    private IReadOnlyList<LConnectControllerConfiguration> ReadLConnectLighting() {
        try {
            IReadOnlyList<LConnectControllerConfiguration>? local = _nativeWirelessDirectory is string directory
                ? new LightingEditorStore(directory).ReadWiredLooks() : null;
            IReadOnlyList<LConnectControllerConfiguration> configurations = local ?? LConnectConfigurationReader.Read(_lConnect.DeviceDirectory);
            if (configurations.Count > 0) {
                _log.Write(string.Format(
                    CultureInfo.InvariantCulture, "Lighting: read {0} wired controller look(s) from {1}", configurations.Count,
                    local is null ? "L-Connect" : "the local lighting inventory"));
            }

            return configurations;
        }
#pragma warning disable CA1031 // opt-in feature: a bad lighting config disables lighting, never breaks fan control
        catch (Exception ex) {
            _log.Write("Lighting: config read failed, lighting disabled: " + ex.Message);
            return Array.Empty<LConnectControllerConfiguration>();
        }
#pragma warning restore CA1031
    }

    // Re-apply the saved look for one located controller, matched to its L-Connect config by
    // instance token. No match -> no lighting. A matched controller of an unsupported family
    // is logged and skipped (its lighting is left as-is), never driven with guessed bytes. A
    // controller whose L-Connect "sync to motherboard" switch is on gets what L-Connect gives it
    // instead of its look: the Uni families and the Strimer Plus their ARGB-sync register (the
    // report the ARGB build sends every Uni controller), the Galahad II Trinity its look with the
    // motherboard as the signal source, and the TL nothing at all, since L-Connect writes a TL no
    // lighting then. The Galahad II Vision and the HydroShift LCD have no such switch in L-Connect
    // and get whichever halves of their look were saved; a Vision screen ring that follows a live
    // sensor in L-Connect is left as found, since the plugin has no sensor reading to colour it
    // from. The same runs on every reconnect, as L-Connect's resume does. Returns true once the
    // device's lighting is done - applied, or nothing to apply - and false when the writes
    // failed, so the controller's reconnect replay keeps the look owed and tries it again.
    private bool ApplyLighting(
        IDeviceTransport transport, LocatedDevice info, IReadOnlyList<LConnectControllerConfiguration> configurations) {
        LConnectControllerConfiguration? match = null;
        string? instance = LConnectConfigurationReader.ExtractInstanceToken(info.DevicePath);
        foreach (LConnectControllerConfiguration configuration in configurations) {
            if (string.Equals(instance, configuration.InstanceToken, StringComparison.OrdinalIgnoreCase)) {
                if (match != null) {
                    _log.Write("lighting skipped: multiple saved looks match the same device instance");
                    return true;
                }
                match = configuration;
            }
        }

        if (match is null) {
            return true;
        }

        // Choose the encoder by the located device's hardware-read product id (authoritative),
        // not one parsed from the config file. An unsupported family is left as-is.
        IReadOnlyList<LightingTransfer> transfers;
        switch (info.ProductId) {
            case SlInfinityProductId:
                transfers = SlInfinityLightingEncoder.Encode(match.Ports, match.Quantity, match.MotherboardArgbSync, match.MergeOrder);
                break;
            case SlProductId:
            case SlRedragonProductId:
                transfers = EncodeUniLook(UniFanLightingProfiles.Sl, match);
                break;
            case AlProductId:
                transfers = EncodeUniLook(UniFanLightingProfiles.Al, match);
                break;
            case SlV2ProductId:
            case SlV2AlternateProductId:
                transfers = EncodeUniLook(UniFanLightingProfiles.SlV2, match);
                break;
            case AlV2ProductId:
                transfers = EncodeUniLook(UniFanLightingProfiles.AlV2, match);
                break;
            case StrimerPlusProductId:
                transfers = StrimerPlusLightingEncoder.Encode(match.Ports, match.MotherboardArgbSync);
                break;
            case TlFanProductId:
                if (match.MotherboardArgbSync) {
                    _log.Write(string.Format(
                        CultureInfo.InvariantCulture, "  lighting left to the motherboard for {0}: L-Connect writes a TL hub nothing when its sync switch is on", match.InstanceToken));
                    return true;
                }

                if (match.TlFans is null || match.TlFans.Count == 0) {
                    // Only per-fan TL looks replay; a purely grouped/merged saved look carries no
                    // per-fan address here, so there is nothing to drive.
                    _log.Write(string.Format(
                        CultureInfo.InvariantCulture, "  lighting skipped for {0}: no per-fan TL look saved", match.InstanceToken));
                    return true;
                }

                transfers = TlFanLightingEncoder.Encode(match.TlFans);
                break;
            case Galahad2PerformanceProductId:
            case Galahad2RegularProductId:
                if (match.MotherboardArgbSync) {
                    // With the switch on the look is not what shows, only the source byte on each
                    // light is: L-Connect writes whatever it holds for a half that was never saved,
                    // its own default look, so the handover does not depend on a saved look.
                    Galahad2FanLightingState fan = match.GalahadFan ?? Galahad2FanLightingState.LConnectDefault;
                    IReadOnlyList<Galahad2PumpLightingState> pumps = match.GalahadPumps ?? new[] { Galahad2PumpLightingState.LConnectDefault };
                    if (match.GalahadFan is null || match.GalahadPumps is null) {
                        _log.Write(string.Format(
                            CultureInfo.InvariantCulture,
                            "  lighting handed to the motherboard for {0} with L-Connect's default {1} light, since none was saved",
                            match.InstanceToken,
                            match.GalahadFan is null ? (match.GalahadPumps is null ? "fan and pump" : "fan") : "pump"));
                    }

                    transfers = Galahad2LightingEncoder.Encode(fan, pumps, motherboardArgbSync: true);
                    break;
                }

                if (match.GalahadFan is null || match.GalahadPumps is null) {
                    _log.Write(string.Format(
                        CultureInfo.InvariantCulture, "  lighting skipped for {0}: incomplete Galahad look saved", match.InstanceToken));
                    return true;
                }

                transfers = Galahad2LightingEncoder.Encode(match.GalahadFan, match.GalahadPumps);
                break;
            case Galahad2Protocol.VisionProductId:
            case Galahad2Protocol.VisionV2ProductId:
                Galahad2ScreenLightingState? screen = match.GalahadScreen;
                if (screen != null && screen.IsDynamicMode) {
                    // L-Connect recolours a dynamic ring every second from a CPU, GPU, pump or
                    // coolant reading; with none to hand, the ring keeps whatever it shows.
                    _log.Write(string.Format(
                        CultureInfo.InvariantCulture, "  screen ring left as found for {0}: its saved look follows a live sensor in L-Connect", match.InstanceToken));
                    screen = null;
                }

                if (match.GalahadFan is null && screen is null) {
                    _log.Write(string.Format(
                        CultureInfo.InvariantCulture, "  lighting skipped for {0}: no Vision look saved", match.InstanceToken));
                    return true;
                }

                transfers = Galahad2LightingEncoder.EncodeVision(match.GalahadFan, screen);
                break;
            case Galahad2Protocol.HydroShiftLcdProductId:
            case Galahad2Protocol.HydroShiftLcdRgbProductId:
            case Galahad2Protocol.HydroShiftLcdTlProductId:
                if (match.GalahadFan is null) {
                    _log.Write(string.Format(
                        CultureInfo.InvariantCulture, "  lighting skipped for {0}: no HydroShift LCD fan look saved", match.InstanceToken));
                    return true;
                }

                transfers = Galahad2LightingEncoder.EncodeHydroShiftLcd(match.GalahadFan);
                break;
            default:
                _log.Write(string.Format(
                    CultureInfo.InvariantCulture,
                    "  lighting skipped for {0}: family pid=0x{1:x4} not supported",
                    match.InstanceToken,
                    info.ProductId));
                return true;
        }

        // A lighting write the device rejects must not drop the device: lighting is opt-in and
        // isolated, so disable it for this device and let fan control (if any) proceed.
        try {
            LightingReplay.Apply(transport, transfers);
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                match.MotherboardArgbSync ? "  lighting left to the motherboard for {0} ({1} writes)" : "  lighting applied for {0} ({1} writes)",
                match.InstanceToken,
                transfers.Count));
            return true;
        }
#pragma warning disable CA1031 // opt-in feature: a lighting write fault disables lighting for this controller, never breaks its fan control
        catch (Exception ex) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  lighting apply failed for {0}, fan control continues: {1}",
                match.InstanceToken,
                ex.Message));
            return false;
        }
#pragma warning restore CA1031
    }

    // The Uni families share one encoder; the profile is the only thing that differs by product id.
    private static IReadOnlyList<LightingTransfer> EncodeUniLook(UniFanLightingProfile profile, LConnectControllerConfiguration match)
        => UniFanLightingEncoder.Encode(profile, match.Ports, match.Quantity, match.MotherboardArgbSync, match.MergeOrder);

    // Drive a lighting-only device (no fan protocol, e.g. Strimer Plus): open it, apply the saved
    // look, then dispose - nothing owns it afterwards since there is no fan control to keep alive.
    private void DriveLightingOnlyDevice(LocatedDevice info, IReadOnlyList<LConnectControllerConfiguration> configurations) {
        IDeviceTransport? transport = null;
        try {
            transport = _enumerator.Open(info);
            _ = ApplyLighting(transport, info, configurations);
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
        private int _remaining;

        public WirelessPlanGate(int remaining) {
            _remaining = remaining;
        }

        public void Settled() {
            lock (_gate) {
                _remaining--;
                Monitor.PulseAll(_gate);
            }
        }

        public void Await() {
            lock (_gate) {
                while (_remaining > 0) {
                    Monitor.Wait(_gate);
                }
            }
        }
    }

    // Order located devices by their OS device path (ordinal) so the same physical port keeps the
    // same controller index - and therefore the same sensor ids - across restarts.
    private static List<LocatedDevice> SortByDevicePath(IReadOnlyList<LocatedDevice> devices) {
        var sorted = new List<LocatedDevice>(devices);
        sorted.Sort((a, b) => string.CompareOrdinal(a.DevicePath, b.DevicePath));
        return sorted;
    }
}
