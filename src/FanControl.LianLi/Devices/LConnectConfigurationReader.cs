#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using FanControl.LianLi.Protocol;

namespace FanControl.LianLi.Devices;

/// <summary>
/// Reads L-Connect's own saved lighting configuration directly from its config directory and
/// groups it into a per-controller <see cref="LConnectControllerConfiguration"/>. There is no
/// intermediary export file: the Lighting plugin reproduces whatever look L-Connect last
/// saved. Each setting is a gzipped JSON file holding <c>{ DeviceID, Type, Data }</c>; the
/// reader keeps the look settings (<c>LightingPort*</c>, <c>FanQuantity</c>, <c>MergeOrder</c> and
/// the other families' equivalents) and the per-controller <c>MotherboardARGBSync</c> switch, and
/// ignores the rest (fan curves, screen settings). Files that are not device settings are skipped by
/// content, and an unreadable file is reported and skipped, as L-Connect's own
/// <c>DeviceSettingManager.LoadAll</c> skips it, so one truncated save costs only that setting.
/// </summary>
internal static class LConnectConfigurationReader {
    // L-Connect's folder under ProgramData is writable by every local account, so everything in it
    // is read as untrusted. The bounds below sit far above any real install (one measured: 6
    // folders, at most 14 files in one, the largest 292 bytes), and each costs only lighting when it
    // bites: the devices read in full before it are still replayed, and fan control never waits on
    // it. A device whose folder a bound cut off is left out whole, never replayed from part of its
    // settings: its file names are hashes, so which were read is arbitrary, and a look without its
    // MotherboardARGBSync, FanQuantity or MergeOrder would be written to a controller the user gave
    // to the motherboard, or placed on the wrong fans.

    // A real DeviceID is a HID device path, about 100 characters. The instance-segment regex below
    // scans to the end of the string from every "mi_" it finds, so a long one costs the square of
    // its length; refused before any regex sees it.
    internal const int MaximumDeviceIdLength = 1024;

    // A regex given a DeviceID within the cap ends in well under a millisecond; the timeout only
    // stops one that something has gone badly wrong with.
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    // One folder per device L-Connect has seen, one file per setting of that device.
    internal const int MaximumFolders = 64;
    internal const int MaximumFilesPerFolder = 64;

    // The whole read runs on FanControl's Initialize thread, so it stops at this, keeping what it
    // has read. A real install's few dozen small files read in well under a second; this leaves
    // room for a cold start on a spinning disk with a virus scanner looking at every file.
    internal static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(5);

    // DeviceID looks like "...&mi_01#d&71d6ab5&0&0000#{...}". The instance token is the first
    // long hex run inside the HID-interface instance segment. The interface number varies by
    // device (SL-Infinity is mi_01; the Strimer Plus may differ), so match any mi_NN.
    private static readonly Regex InstanceSegment = new Regex(@"mi_[0-9a-fA-F]+#(.*?)#\{", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex HexToken = new Regex("[0-9a-fA-F]{5,}", RegexOptions.CultureInvariant, MatchTimeout);

    // Strimer Plus saves its per-port look under settings named "Port0".."Port11" (vs the Uni
    // fans' "LightingPort0"..). Both carry the same Port/Mode/Speed/Direction/Brightness/Colors
    // shape, so the reader treats them identically; the encoder is chosen later by device pid.
    private static readonly Regex StrimerPortType = new Regex("^Port[0-9]+$", RegexOptions.CultureInvariant, MatchTimeout);

    // The five LCD coolers are saved under their ControllerTypeID name instead of a device path:
    // L-Connect's service keys their settings by DeviceKey, which is TypeID.ToString()
    // (Galahad2VisionController and HydroShiftLCDController). One look per model, matched to a
    // located cooler by its product id.
    private static readonly Dictionary<string, int> FixedDeviceKeys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) {
        ["Galahad2LCD"] = Galahad2Protocol.VisionProductId,
        ["Galahad2LCDV2"] = Galahad2Protocol.VisionV2ProductId,
        ["HydroShiftLCD"] = Galahad2Protocol.HydroShiftLcdProductId,
        ["HydroShiftLCDRGB"] = Galahad2Protocol.HydroShiftLcdRgbProductId,
        ["HydroShiftLCDTL"] = Galahad2Protocol.HydroShiftLcdTlProductId,
    };

    /// <summary>
    /// Read every controller's saved look from <paramref name="directory"/>. Returns an empty
    /// list when the directory is absent (L-Connect not installed). A file that cannot be read or
    /// parsed (<see cref="LConnectWirelessConfiguration.IsSettingsFault"/>), or whose DeviceID is
    /// longer than any device path (<see cref="MaximumDeviceIdLength"/>), is handed to
    /// <paramref name="skipped"/> with the reason and left out; any other fault propagates. The read
    /// takes at most <see cref="MaximumFolders"/> folders, <see cref="MaximumFilesPerFolder"/> files
    /// in each and <see cref="ReadBudget"/> by <paramref name="clock"/>, keeping the devices whose
    /// folders it read in full and leaving out every device a folder cut off by a bound had touched,
    /// and tells <paramref name="stopped"/> once for each bound it reaches.
    /// </summary>
    public static IReadOnlyList<LConnectControllerConfiguration> Read(
        string directory, IClock clock, Action<string, Exception> skipped, Action<string> stopped) {
        if (clock is null) {
            throw new ArgumentNullException(nameof(clock));
        }

        if (skipped is null) {
            throw new ArgumentNullException(nameof(skipped));
        }

        if (stopped is null) {
            throw new ArgumentNullException(nameof(stopped));
        }

        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) {
            return Array.Empty<LConnectControllerConfiguration>();
        }

        var builders = new Dictionary<string, Builder>(StringComparer.OrdinalIgnoreCase);
        DateTime startUtc = clock.UtcNow;
        int folders = 0;
        bool filesCapped = false;

        // Enumerated, not listed, so a folder holding a great many entries costs only the ones read.
        foreach (string folder in Directory.EnumerateDirectories(directory)) {
            if (++folders > MaximumFolders) {
                stopped(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} holds more than {1} folders, more than any L-Connect install; only the first {1} were read",
                    directory,
                    MaximumFolders));
                break;
            }

            int files = 0;
            var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.EnumerateFiles(folder, "*.0")) {
                // A clock stepped back mid-read counts as no time passed (ClockSpan.IsOlderThan);
                // the folder and file caps still bound the read.
                if (ClockSpan.IsOlderThan(clock.UtcNow, startUtc, ReadBudget)) {
                    stopped(string.Format(
                        CultureInfo.InvariantCulture,
                        "reading {0} took more than {1} seconds; stopped before {2}, keeping only the looks of the devices read in full",
                        directory,
                        ReadBudget.TotalSeconds,
                        file));
                    LeaveOut(builders, touched);
                    return Build(builders);
                }

                if (++files > MaximumFilesPerFolder) {
                    if (!filesCapped) {
                        filesCapped = true;
                        stopped(string.Format(
                            CultureInfo.InvariantCulture,
                            "{0} holds more than {1} settings, more than any L-Connect device has; the look of the device it was read for is left out",
                            folder,
                            MaximumFilesPerFolder));
                    }

                    LeaveOut(builders, touched);
                    break;
                }

                ReadSetting(file, builders, touched, skipped);
            }
        }

        return Build(builders);
    }

    // Drop every device a folder cut off by a bound had touched, so none is replayed from part of its settings.
    private static void LeaveOut(Dictionary<string, Builder> builders, HashSet<string> touched) {
        foreach (string token in touched) {
            _ = builders.Remove(token);
        }
    }

    private static void ReadSetting(
        string file, Dictionary<string, Builder> builders, HashSet<string> touched, Action<string, Exception> skipped) {
        JsonValue root;
        string? token;
        int? productId = null;
        try {
            root = LConnectFile.Read(file);
            string? deviceId = root.Member("DeviceID")?.AsString();
            if (deviceId is null) {
                return;
            }

            if (FixedDeviceKeys.TryGetValue(deviceId, out int fixedProductId)) {
                productId = fixedProductId;
                token = deviceId;
            } else if (deviceId.Length > MaximumDeviceIdLength) {
                throw new FormatException(string.Format(
                    CultureInfo.InvariantCulture,
                    "its DeviceID is {0} characters, longer than any device path ({1} at most)",
                    deviceId.Length,
                    MaximumDeviceIdLength));
            } else {
                token = ExtractInstanceToken(deviceId);
            }
        } catch (Exception ex) when (IsUnreadable(ex)) {
            // L-Connect saves in place, so an interrupted save leaves a truncated file;
            // it skips such a file and so does the plugin, keeping every other look.
            skipped(file, ex);
            return;
        }

        string? type = root.Member("Type")?.AsString();
        if (token is null || type is null) {
            return;
        }

        _ = touched.Add(token);
        if (!builders.TryGetValue(token, out Builder? builder)) {
            builder = new Builder(token, productId);
            builders[token] = builder;
        }

        JsonValue? data = root.Member("Data");
        if (data is null) {
            return;
        }

        if (type.StartsWith("LightingPort", StringComparison.Ordinal) || StrimerPortType.IsMatch(type)) {
            builder.AddPort(ReadPort(data));
        } else if (type == "FanQuantity") {
            builder.SetQuantity(ReadIntArray(data));
        } else if (type == "MergeOrder") {
            // Uni SL-Infinity, SL v2 and AL v2: the order the four fan groups chain in a
            // merge effect, written to the controller on every start.
            builder.SetMergeOrder(ReadIntArray(data));
        } else if (type == "FanLEDLighting") {
            // Galahad II Trinity and Vision, HydroShift LCD: a single FanLightingSetting object.
            builder.SetGalahadFan(ReadGalahadFan(data));
        } else if (type == "ScreenLEDLighting") {
            // Galahad II Vision: the ring of LEDs around its screen, a ScreenLEDLightingSetting.
            builder.SetGalahadScreen(ReadGalahadScreen(data));
        } else if (type == "PumpLEDLighting") {
            // Galahad II pump: an array of PumpLightingSetting, one for the whole cap or,
            // in L-Connect's individual mode, one each for the Inner and Outer scopes.
            builder.SetGalahadPumps(ReadGalahadPumps(data));
        } else if (type == "Lighting") {
            // Uni Fan TL: a nested LightingConfigCollection of per-fan looks.
            builder.AddTlFans(ReadTlFans(data));
        } else if (type == "MotherboardARGBSync") {
            // L-Connect keeps its "sync to motherboard" switch per controller, as a
            // bare JSON bool saved beside that controller's look (the Uni families, TL,
            // Galahad II Trinity and Strimer Plus write it). A value that is not a bool
            // is read as off, which is what L-Connect's own TryParseData falls back to.
            builder.SetMotherboardArgbSync(data.AsBool() ?? false);
        }
    }

    /// <summary>
    /// Whether <paramref name="ex"/> means a saved setting cannot be used, so it is skipped: a
    /// settings fault (<see cref="LConnectWirelessConfiguration.IsSettingsFault"/>), or a DeviceID a
    /// regex gave up on.
    /// </summary>
    internal static bool IsUnreadable(Exception ex)
        => LConnectWirelessConfiguration.IsSettingsFault(ex) || ex is RegexMatchTimeoutException;

    private static List<LConnectControllerConfiguration> Build(Dictionary<string, Builder> builders) {
        var configurations = new List<LConnectControllerConfiguration>();
        foreach (Builder builder in builders.Values) {
            LConnectControllerConfiguration? configuration = builder.Build();
            if (configuration != null) {
                configurations.Add(configuration);
            }
        }

        return configurations;
    }

    private static LightingPortState? ReadPort(JsonValue data) {
        int? port = data.Member("Port")?.AsInt();
        int? mode = data.Member("Mode")?.AsInt();
        if (port is null || mode is null) {
            return null;
        }

        int speed = data.Member("Speed")?.AsInt() ?? 0;
        int direction = data.Member("Direction")?.AsInt() ?? 0;
        int brightness = data.Member("Brightness")?.AsInt() ?? 0;

        return new LightingPortState(port.Value, mode.Value, speed, direction, brightness, ReadColors(data.Member("Colors")));
    }

    // L-Connect persists colours as {"R":..,"G":..,"B":..} for every family (System.Windows.Media.Color).
    private static List<RgbColor> ReadColors(JsonValue? colorArray) {
        var colors = new List<RgbColor>();
        if (colorArray != null) {
            foreach (JsonValue color in colorArray.Elements) {
                colors.Add(ReadColor(color));
            }
        }

        return colors;
    }

    private static RgbColor ReadColor(JsonValue color) {
        int r = color.Member("R")?.AsInt() ?? 0;
        int g = color.Member("G")?.AsInt() ?? 0;
        int b = color.Member("B")?.AsInt() ?? 0;
        return new RgbColor((byte)r, (byte)g, (byte)b);
    }

    private static Galahad2FanLightingState ReadGalahadFan(JsonValue data) {
        int mode = data.Member("Mode")?.AsInt() ?? 0;
        int brightness = data.Member("Brightness")?.AsInt() ?? 0;
        int speed = data.Member("Speed")?.AsInt() ?? 0;
        int direction = data.Member("Direction")?.AsInt() ?? 0;
        int numberOfLed = data.Member("NumberOfLED")?.AsInt() ?? 24; // L-Connect's default ring size
        bool syncToPump = data.Member("SyncToPump")?.AsBool() ?? false;
        return new Galahad2FanLightingState(mode, speed, direction, brightness, numberOfLed, syncToPump, ReadFanColors(data));
    }

    // The Trinity and the HydroShift LCD save the fan colours as a Colors array; the Vision's
    // FanLightingSetting has four named members, Color1 to Color4, instead. Either way the encoder
    // writes them in order, so the named ones are read into the same list.
    private static List<RgbColor> ReadFanColors(JsonValue data) {
        JsonValue? colorArray = data.Member("Colors");
        if (colorArray != null) {
            return ReadColors(colorArray);
        }

        var colors = new List<RgbColor>();
        for (int i = 1; i <= 4; i++) {
            JsonValue? color = data.Member("Color" + i.ToString(CultureInfo.InvariantCulture));
            if (color is null) {
                break;
            }

            colors.Add(ReadColor(color));
        }

        return colors;
    }

    // The Vision's ScreenLEDLightingSetting: the ring mode, whether it follows a live sensor
    // (IsDynamicMode, with the DynamicHigh/DynamicLow looks the plugin cannot drive), and the
    // static look's colours and 0 to 100 sliders. A missing slider is read as L-Connect's own
    // "unset" (int.MinValue), which the encoder writes as 0.
    private static Galahad2ScreenLightingState ReadGalahadScreen(JsonValue data) {
        int mode = data.Member("Mode")?.AsInt() ?? 0;
        bool isDynamicMode = data.Member("IsDynamicMode")?.AsBool() ?? false;
        JsonValue? staticLook = data.Member("Static");
        int speed = staticLook?.Member("Speed")?.AsInt() ?? int.MinValue;
        int brightness = staticLook?.Member("Brightness")?.AsInt() ?? int.MinValue;
        int direction = staticLook?.Member("Direction")?.AsInt() ?? 0;
        return new Galahad2ScreenLightingState(mode, isDynamicMode, speed, brightness, direction, ReadColors(staticLook?.Member("Colors")));
    }

    // Every saved pump setting, in its saved order: Galahad2TrinityController.setPumpLEDLighting
    // writes each one, so an individual-mode look (Inner then Outer) needs both replayed.
    private static List<Galahad2PumpLightingState> ReadGalahadPumps(JsonValue data) {
        var pumps = new List<Galahad2PumpLightingState>();
        foreach (JsonValue element in data.Elements) {
            int scope = element.Member("Scope")?.AsInt() ?? 0;
            int mode = element.Member("Mode")?.AsInt() ?? 0;
            int brightness = element.Member("Brightness")?.AsInt() ?? 0;
            int speed = element.Member("Speed")?.AsInt() ?? 0;
            int direction = element.Member("Direction")?.AsInt() ?? 0;
            pumps.Add(new Galahad2PumpLightingState(scope, mode, speed, direction, brightness, ReadColors(element.Member("Colors"))));
        }

        return pumps;
    }

    // Parse a TL LightingConfigCollection into per-fan looks. The structure is
    // LightingConfigs[port] -> { PortType -> GroupElement[] }; the LED port (PortType 1) carries the
    // fan lighting. Only per-fan (non-grouped) elements give an absolute fan index - one Config per
    // fan, accumulated across groups. A grouped element holds a single whole-group look without a
    // per-fan count here, so it is skipped not addressed by guesswork.
    private static List<TlFanLightingState> ReadTlFans(JsonValue data) {
        var fans = new List<TlFanLightingState>();
        JsonValue? ports = data.Member("LightingConfigs");
        if (ports is null) {
            return fans;
        }

        int port = 0;
        foreach (JsonValue portEntry in ports.Elements) {
            // The LED port's groups. System.Text.Json writes an enum dictionary key by its name, so
            // L-Connect's Dictionary<PortType, GroupElement[]> saves PortType.LED as "LED".
            JsonValue? ledGroups = portEntry.Member("LED");
            if (ledGroups != null) {
                int fanIndex = 0;
                foreach (JsonValue group in ledGroups.Elements) {
                    bool isGrouping = group.Member("IsGrouping")?.AsBool() ?? false;
                    JsonValue? configurations = group.Member("Configs");
                    if (isGrouping || configurations is null) {
                        continue;
                    }

                    foreach (JsonValue configuration in configurations.Elements) {
                        fans.Add(ReadTlFan(port, fanIndex, configuration));
                        fanIndex++;
                    }
                }
            }

            port++;
        }

        return fans;
    }

    private static TlFanLightingState ReadTlFan(int port, int fanIndex, JsonValue configuration) {
        int mode = configuration.Member("Mode")?.AsInt() ?? 0;
        int speed = configuration.Member("Speed")?.AsInt() ?? 0;
        int direction = configuration.Member("Direction")?.AsInt() ?? 0;
        int brightness = configuration.Member("Brightness")?.AsInt() ?? 0;
        return new TlFanLightingState(port, fanIndex, mode, speed, direction, brightness, ReadColors(configuration.Member("Colors")));
    }

    private static List<int> ReadIntArray(JsonValue data) {
        var values = new List<int>();
        foreach (JsonValue value in data.Elements) {
            values.Add(value.AsInt() ?? 0);
        }

        return values;
    }

    private static string? ExtractInstanceToken(string deviceId) {
        Match segment = InstanceSegment.Match(deviceId);
        string inner = segment.Success ? segment.Groups[1].Value : WithoutInterfaceClass(deviceId);
        Match token = HexToken.Match(inner);
        return token.Success ? token.Value : null;
    }

    // The device interface class GUID ends every HID path and is the same for every controller, so a
    // hex run found in it would match them all; only the part before it can carry the instance token.
    private static string WithoutInterfaceClass(string deviceId) {
        int classStart = deviceId.IndexOf("#{", StringComparison.Ordinal);
        return classStart >= 0 ? deviceId.Substring(0, classStart) : deviceId;
    }

    // Accumulates the settings that share one instance token into a single controller look.
    private sealed class Builder {
        private readonly string _token;
        private readonly int? _productId;
        private readonly List<LightingPortState> _ports = new List<LightingPortState>();
        private readonly List<TlFanLightingState> _tlFans = new List<TlFanLightingState>();
        private IReadOnlyList<int>? _quantity;
        private IReadOnlyList<int>? _mergeOrder;
        private Galahad2FanLightingState? _galahadFan;
        private IReadOnlyList<Galahad2PumpLightingState>? _galahadPumps;
        private Galahad2ScreenLightingState? _galahadScreen;
        private bool _motherboardArgbSync;

        public Builder(string token, int? productId) {
            _token = token;
            _productId = productId;
        }

        // One look per port, the last read winning: each port's look is its own setting, so a port
        // read twice was saved twice (under two device folders, or a file added beside L-Connect's),
        // and writing every copy to the device would cost a write per copy for one port's look.
        public void AddPort(LightingPortState? port) {
            if (port != null) {
                _ports.RemoveAll(existing => existing.Port == port.Port);
                _ports.Add(port);
            }
        }

        public void SetQuantity(IReadOnlyList<int> quantity) {
            _quantity = quantity;
        }

        public void SetMergeOrder(IReadOnlyList<int> mergeOrder) {
            _mergeOrder = mergeOrder;
        }

        public void SetGalahadFan(Galahad2FanLightingState fan) {
            _galahadFan = fan;
        }

        // An empty array is no pump look: L-Connect's own handler keeps its current settings then.
        public void SetGalahadPumps(List<Galahad2PumpLightingState> pumps) {
            if (pumps.Count > 0) {
                _galahadPumps = pumps;
            }
        }

        public void SetGalahadScreen(Galahad2ScreenLightingState screen) {
            _galahadScreen = screen;
        }

        public void AddTlFans(IEnumerable<TlFanLightingState> fans) {
            _tlFans.AddRange(fans);
        }

        public void SetMotherboardArgbSync(bool motherboardArgbSync) {
            _motherboardArgbSync = motherboardArgbSync;
        }

        // A controller with the switch on is a configuration even with no look saved: L-Connect
        // hands its LEDs to the motherboard whether or not a look was ever applied to it.
        public LConnectControllerConfiguration? Build() {
            bool hasLook = _ports.Count > 0 || _tlFans.Count > 0 || _galahadFan != null || _galahadPumps != null || _galahadScreen != null;
            if (!hasLook && !_motherboardArgbSync) {
                return null;
            }

            return new LConnectControllerConfiguration(
                _token,
                _ports,
                _quantity,
                _tlFans.Count > 0 ? _tlFans : null,
                _galahadFan,
                _galahadPumps,
                _motherboardArgbSync,
                _galahadScreen,
                _mergeOrder,
                _productId);
        }
    }
}
#endif
