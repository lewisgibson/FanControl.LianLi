#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Plugin;

/// <summary>
/// The Lighting build's saved looks: reads the looks L-Connect saved (<see cref="ReadLooks"/>), and
/// applies the one saved for a device to it, at setup and on every reconnect (<see cref="Apply"/>),
/// choosing the encoder by the device's product id and deciding what to log. Opt-in and isolated: a
/// look that cannot be read or written costs only that look, never fan control. Holds nothing that
/// changes, so the scan's builds and a stand-in's rebuild may use it at once.
/// </summary>
internal sealed class SavedLookApplier {
    // How many unusable L-Connect settings one lighting read logs a line each for.
    private const int MaximumSkippedLines = 16;

    private readonly ILog _log;
    private readonly LConnectLocations _lConnect;
    private readonly IClock _clock;

    // log: where the reads and the applies are logged. lConnect: where L-Connect's saved documents are.
    // clock: what the read times its budget by (LConnectConfigurationReader.ReadBudget).
    public SavedLookApplier(ILog log, LConnectLocations lConnect, IClock clock) {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _lConnect = lConnect ?? throw new ArgumentNullException(nameof(lConnect));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    // Read L-Connect's saved look directly from its own config directory. Opt-in and
    // optional: if L-Connect is not installed the directory is absent and no lighting is
    // driven; an unreadable setting file is logged and skipped, as L-Connect skips it, and any
    // other fault is logged and disables lighting. Fan control is never affected either way.
    // L-Connect's folder is writable by any local account, so the reader bounds what it reads
    // (LConnectConfigurationReader) and this logs only the first MaximumSkippedLines unusable
    // files of a read in full and counts the rest in one line: a real install has none.
    public IReadOnlyList<LConnectControllerConfiguration> ReadLooks() {
        try {
            int skippedFiles = 0;
            IReadOnlyList<LConnectControllerConfiguration> configurations =
                LConnectConfigurationReader.Read(
                    _lConnect.DeviceDirectory,
                    _clock,
                    (file, ex) => {
                        if (++skippedFiles <= MaximumSkippedLines) {
                            _log.Write(string.Format(
                                CultureInfo.InvariantCulture, "Lighting: saved setting unusable, skipped ({0}): {1}: {2}", file, ex.GetType().Name, ex.Message));
                        }
                    },
                    reason => _log.Write("Lighting: " + reason));
            if (skippedFiles > MaximumSkippedLines) {
                _log.Write(string.Format(
                    CultureInfo.InvariantCulture,
                    "Lighting: {0} more unusable saved settings skipped without a line each",
                    skippedFiles - MaximumSkippedLines));
            }

            if (configurations.Count > 0) {
                _log.Write(string.Format(
                    CultureInfo.InvariantCulture, "Lighting: read {0} L-Connect controller look(s)", configurations.Count));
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
    // instance token, or, for an LCD cooler, by the product id its model name stands for: L-Connect
    // saves and loads those five only under the model name, so a look under a cooler's path is
    // never its own. No match -> no lighting. It is called only for the products the scan builds
    // with a lighting replay, every one of which has its own case below or is a Uni fan family
    // (UniFanLightingProfiles.ForProduct, which throws for any other id rather than send another
    // family's bytes), so no product reaches it without an encoder. A controller
    // whose L-Connect "sync to motherboard" switch is on gets what L-Connect gives it instead of its
    // look: the Uni families and the Strimer Plus their ARGB-sync register (the report the ARGB
    // build sends every Uni controller), the Galahad II Trinity its look with the motherboard as the
    // signal source, and the TL nothing at all, since L-Connect writes a TL no lighting then. A TL
    // hub's saved look is never written either way (see its case below). The Galahad II Vision and
    // the HydroShift LCD have no such switch in L-Connect and get whichever halves of their look
    // were saved; a Vision screen ring that follows a live sensor in L-Connect is left as found,
    // since the plugin has no sensor reading to colour it from. The same runs on every reconnect,
    // as L-Connect's resume does. Returns true once the device's lighting is done - applied, or
    // nothing to apply - and false when the writes failed, so the controller's reconnect replay
    // keeps the look owed and tries it again; attempts logs a run of failed writes once, and the
    // apply that ends it says how many failed, for the first three runs in an hour, and sums up the
    // rest (AttemptLog). What was done is logged for the first three looks done
    // in any hour (applies), so a device that keeps coming back writes its look's lines for its first
    // three reconnects in an hour and its loop sums up the rest (operational-awareness.md, "Log Volume").
    public bool Apply(
        IDeviceTransport transport,
        LocatedDevice info,
        IReadOnlyList<LConnectControllerConfiguration> configurations,
        AttemptLog attempts,
        RepeatWindow applies) {
        var notes = new List<string>();
        bool done = TryApply(transport, info, configurations, attempts, notes);
        if (done && notes.Count > 0 && applies.IsLogged()) {
            foreach (string note in notes) {
                _log.Write(note);
            }
        }

        return done;
    }

    // Apply's work: the lines of an apply that went through, or of a look left alone, go to notes
    // for Apply to write or not; a failed apply is logged here, through attempts.
    private static bool TryApply(
        IDeviceTransport transport,
        LocatedDevice info,
        IReadOnlyList<LConnectControllerConfiguration> configurations,
        AttemptLog attempts,
        List<string> notes) {
        LConnectControllerConfiguration? match = Galahad2Protocol.IsLcdCooler(info.ProductId)
            ? configurations.FirstOrDefault(configuration => configuration.ProductId == info.ProductId)
            : configurations.FirstOrDefault(configuration => configuration.ProductId is null
                && info.DevicePath.IndexOf(configuration.InstanceToken, StringComparison.OrdinalIgnoreCase) >= 0);

        if (match is null) {
            return true;
        }

        // Choose the encoder by the located device's hardware-read product id (authoritative),
        // not one parsed from the config file. An unsupported family is left as-is. The products
        // with an encoder of their own are the SL-Infinity and SL-Infinity N, the lighting-only
        // Strimer Plus, and the 0x0416 controllers (Uni Fan TL, Galahad II Trinity and Vision,
        // HydroShift LCD); the other Uni fan families share one encoder
        // (UniFanLightingProfiles.ForProduct). L-Connect's SL-Infinity N device class inherits every
        // lighting method of the SL-Infinity's unchanged, so the two share an encoder.
        IReadOnlyList<LightingTransfer> transfers;
        switch (info.ProductId) {
            case DeviceCatalog.SlInfinityProductId:
            case DeviceCatalog.SlInfinityNProductId:
                transfers = SlInfinityLightingEncoder.Encode(match.Ports, match.Quantity, match.MotherboardArgbSync, match.MergeOrder);
                break;
            case DeviceCatalog.StrimerPlusProductId:
                transfers = StrimerPlusLightingEncoder.Encode(match.Ports, match.MotherboardArgbSync);
                break;
            case DeviceCatalog.TlFanProductId:
                if (match.MotherboardArgbSync) {
                    notes.Add(string.Format(
                        CultureInfo.InvariantCulture, "  lighting left to the motherboard for {0}: L-Connect writes a TL hub nothing when its sync switch is on", match.InstanceToken));
                    return true;
                }

                // L-Connect places each per-fan look by the hub's real fan count in every group on the
                // port, grouped groups included, and applies only the merged look while merging is on
                // (TLFanController.setLightConfig). The saved look does not carry those counts, so a
                // replay from it alone could light the wrong fans; until it can be placed as L-Connect
                // places it, a TL hub's lighting is left as found.
                notes.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "  lighting left as found for {0}: a TL hub's saved look cannot yet be placed on the fans L-Connect places it on",
                    match.InstanceToken));
                return true;
            case DeviceCatalog.Galahad2PerformanceProductId:
            case DeviceCatalog.Galahad2RegularProductId:
                if (match.MotherboardArgbSync) {
                    // With the switch on the look is not what shows, only the source byte on each
                    // light is: L-Connect writes whatever it holds for a half that was never saved,
                    // its own default look, so the handover does not depend on a saved look.
                    Galahad2FanLightingState fan = match.GalahadFan ?? Galahad2FanLightingState.LConnectDefault;
                    IReadOnlyList<Galahad2PumpLightingState> pumps = match.GalahadPumps ?? new[] { Galahad2PumpLightingState.LConnectDefault };
                    if (match.GalahadFan is null || match.GalahadPumps is null) {
                        notes.Add(string.Format(
                            CultureInfo.InvariantCulture,
                            "  lighting handed to the motherboard for {0} with L-Connect's default {1} light, since none was saved",
                            match.InstanceToken,
                            match.GalahadFan is null ? (match.GalahadPumps is null ? "fan and pump" : "fan") : "pump"));
                    }

                    transfers = Galahad2LightingEncoder.Encode(fan, pumps, motherboardArgbSync: true);
                    break;
                }

                if (match.GalahadFan is null || match.GalahadPumps is null) {
                    notes.Add(string.Format(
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
                    notes.Add(string.Format(
                        CultureInfo.InvariantCulture, "  screen ring left as found for {0}: its saved look follows a live sensor in L-Connect", match.InstanceToken));
                    screen = null;
                }

                if (match.GalahadFan is null && screen is null) {
                    notes.Add(string.Format(
                        CultureInfo.InvariantCulture, "  lighting skipped for {0}: no Vision look saved", match.InstanceToken));
                    return true;
                }

                transfers = Galahad2LightingEncoder.EncodeVision(match.GalahadFan, screen);
                break;
            case Galahad2Protocol.HydroShiftLcdProductId:
            case Galahad2Protocol.HydroShiftLcdRgbProductId:
            case Galahad2Protocol.HydroShiftLcdTlProductId:
                if (match.GalahadFan is null) {
                    notes.Add(string.Format(
                        CultureInfo.InvariantCulture, "  lighting skipped for {0}: no HydroShift LCD fan look saved", match.InstanceToken));
                    return true;
                }

                transfers = Galahad2LightingEncoder.EncodeHydroShiftLcd(match.GalahadFan);
                break;
            default:
                transfers = EncodeUniLook(UniFanLightingProfiles.ForProduct(info.ProductId), match);
                break;
        }

        // A lighting write the device rejects must not drop the device: lighting is opt-in and
        // isolated, so disable it for this device and let fan control (if any) proceed.
        try {
            LightingReplay.Apply(transport, transfers);
        }
#pragma warning disable CA1031 // opt-in feature: a lighting write fault disables lighting for this controller, never breaks its fan control
        catch (Exception ex) {
            attempts.Failed(ex.Message, string.Format(
                CultureInfo.InvariantCulture,
                "  lighting apply failed for {0}, fan control continues: {1}",
                match.InstanceToken,
                ex.Message));
            return false;
        }
#pragma warning restore CA1031

        int failed = attempts.Succeeded();
        notes.Add(string.Format(
            CultureInfo.InvariantCulture,
            match.MotherboardArgbSync ? "  lighting left to the motherboard for {0} ({1} writes{2})" : "  lighting applied for {0} ({1} writes{2})",
            match.InstanceToken,
            transfers.Count,
            failed > 0
                ? string.Format(CultureInfo.InvariantCulture, ", after {0} failed attempt(s)", failed)
                : string.Empty));
        return true;
    }

    // The Uni families share one encoder; the profile is the only thing that differs by product id.
    private static IReadOnlyList<LightingTransfer> EncodeUniLook(UniFanLightingProfile profile, LConnectControllerConfiguration match)
        => UniFanLightingEncoder.Encode(profile, match.Ports, match.Quantity, match.MotherboardArgbSync, match.MergeOrder);
}
#endif
