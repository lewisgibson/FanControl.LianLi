using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Plugin;

/// <summary>
/// Keeps the remembered controllers in a small JSON file beside the plugin's log. It is the
/// plugin's own record of what it has seen, not a setting: nothing in it is meant to be edited,
/// and a file that is missing, unreadable or not what this writes is logged and treated as empty,
/// costing nothing but the head start it gives after a reboot. Written whole to a temporary file
/// and then swapped in, so a power cut mid-write leaves the previous file, not half of one.
/// </summary>
internal sealed class RememberedControllerFile : IRememberedControllerStore {
    // Bumped when the layout changes; a file of another version is not read.
    private const int FormatVersion = 1;

    // Generous next to any real file - a machine has a handful of controllers - and small enough
    // that a file which is not what this writes is not read into memory whole.
    private const long MaximumBytes = 1024 * 1024;

    private const string FileName = "remembered-controllers.json";

    private readonly string _directory;
    private readonly string _path;

    /// <summary>Keep the controllers in a file in <paramref name="directory"/>.</summary>
    public RememberedControllerFile(string directory) {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _path = Path.Combine(directory, FileName);
    }

    /// <summary>The file beside the plugin's log, under the local application data of the account that runs FanControl.</summary>
    public static RememberedControllerFile Machine => new RememberedControllerFile(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanControl.LianLi"));

    /// <summary>The file the controllers are kept in.</summary>
    public string FilePath => _path;

    /// <inheritdoc />
    public IReadOnlyList<StoredController>? Load(ILog log, out DateTime? savedUtc) {
        if (log is null) {
            throw new ArgumentNullException(nameof(log));
        }

        savedUtc = null;
        try {
            if (!File.Exists(_path)) {
                return Array.Empty<StoredController>();
            }

            if (new FileInfo(_path).Length > MaximumBytes) {
                throw new FormatException("the file is larger than " + MaximumBytes + " bytes");
            }

            return Parse(JsonValue.Parse(File.ReadAllText(_path, Encoding.UTF8)), log, out savedUtc);
        } catch (FormatException ex) {
            log.Write("remembered controllers not read from " + _path + ": " + ex.Message + "; it is replaced at the next save");
            return Array.Empty<StoredController>();
        } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
            // Locked or unreadable for now (a scan holding it at boot, say): what it holds is still
            // wanted, so it is read again at the next scan and not overwritten before then.
            log.Write("remembered controllers not read from " + _path + " just now: " + ex.Message + "; tried again at the next scan");
            return null;
        }
    }

    /// <inheritdoc />
    public bool Save(IReadOnlyList<StoredController> controllers, DateTime savedUtc, ILog log) {
        if (controllers is null) {
            throw new ArgumentNullException(nameof(controllers));
        }

        if (log is null) {
            throw new ArgumentNullException(nameof(log));
        }

        string temporary = _path + ".tmp";
        try {
            Directory.CreateDirectory(_directory);
            byte[] bytes = new UTF8Encoding(false).GetBytes(Format(controllers, savedUtc));
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None)) {
                stream.Write(bytes, 0, bytes.Length);

                // On the disk, not only in the cache, before the swap: a power cut just after the
                // swap would otherwise leave the new name over contents never written.
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(_path)) {
                File.Replace(temporary, _path, null);
            } else {
                File.Move(temporary, _path);
            }

            return true;
        } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
            log.Write("remembered controllers not saved to " + _path + ": " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// The text this writes for <paramref name="controllers"/>, saved at <paramref name="savedUtc"/>.
    /// The time it was saved, and the indices kept for controllers let go, go in members of their
    /// own beside the controllers: a version that knows nothing of them reads the controllers as
    /// before and leaves the rest.
    /// </summary>
    internal static string Format(IReadOnlyList<StoredController> controllers, DateTime savedUtc) {
        var json = new StringBuilder();
        json.Append("{\"version\":").Append(FormatVersion.ToString(CultureInfo.InvariantCulture))
            .Append(",\"saved\":").Append(Time(savedUtc))
            .Append(",\"controllers\":[");
        AppendControllers(json, controllers, reservations: false);
        json.Append("],\"reserved\":[");
        AppendControllers(json, controllers, reservations: true);
        return json.Append("]}").ToString();
    }

    // Every controller that is, or is not, a reservation, as array elements.
    private static void AppendControllers(StringBuilder json, IReadOnlyList<StoredController> controllers, bool reservations) {
        bool first = true;
        foreach (StoredController stored in controllers) {
            if (stored.IsReservation != reservations) {
                continue;
            }

            if (!first) {
                json.Append(',');
            }

            first = false;
            RememberedController controller = stored.Controller;
            json.Append("{\"key\":").Append(Quote(stored.Key))
                .Append(",\"lastSeen\":").Append(Time(stored.LastSeenUtc))
                .Append(",\"kind\":").Append(Quote(controller.Plan.Kind.ToString()))
                .Append(",\"index\":").Append(controller.Index.ToString(CultureInfo.InvariantCulture))
                .Append(",\"devices\":[");
            for (int d = 0; d < controller.Plan.Devices.Count; d++) {
                LocatedDevice device = controller.Plan.Devices[d];
                json.Append(d > 0 ? "," : string.Empty)
                    .Append("{\"vendorId\":").Append(device.VendorId.ToString(CultureInfo.InvariantCulture))
                    .Append(",\"productId\":").Append(device.ProductId.ToString(CultureInfo.InvariantCulture))
                    .Append(",\"path\":").Append(Quote(device.DevicePath))
                    .Append(",\"containerId\":").Append(device.ContainerId is null ? "null" : Quote(device.ContainerId))
                    .Append(",\"maxOutputReportLength\":").Append(device.MaxOutputReportLength.ToString(CultureInfo.InvariantCulture))
                    .Append('}');
            }

            json.Append("],\"channels\":[");
            for (int c = 0; c < controller.Channels.Count; c++) {
                ChannelDescriptor channel = controller.Channels[c];
                json.Append(c > 0 ? "," : string.Empty)
                    .Append("{\"controlId\":").Append(Quote(channel.ControlId))
                    .Append(",\"controlName\":").Append(Quote(channel.ControlName))
                    .Append(",\"rpmId\":").Append(Quote(channel.RpmId))
                    .Append(",\"rpmName\":").Append(Quote(channel.RpmName))
                    .Append(",\"lastSeen\":").Append(Time(controller.LastSeenUtc(channel.ControlId)))
                    .Append('}');
            }

            json.Append("],\"fanSpeeds\":[");
            for (int f = 0; f < controller.FanSpeeds.Count; f++) {
                json.Append(f > 0 ? "," : string.Empty)
                    .Append("{\"id\":").Append(Quote(controller.FanSpeeds[f].Id))
                    .Append(",\"name\":").Append(Quote(controller.FanSpeeds[f].Name))
                    .Append(",\"lastSeen\":").Append(Time(controller.LastSeenUtc(controller.FanSpeeds[f].Id)))
                    .Append('}');
            }

            json.Append("],\"temperatures\":[");
            for (int t = 0; t < controller.Temperatures.Count; t++) {
                json.Append(t > 0 ? "," : string.Empty)
                    .Append("{\"id\":").Append(Quote(controller.Temperatures[t].Id))
                    .Append(",\"name\":").Append(Quote(controller.Temperatures[t].Name))
                    .Append(",\"lastSeen\":").Append(Time(controller.LastSeenUtc(controller.Temperatures[t].Id)))
                    .Append('}');
            }

            json.Append("]}");
        }
    }

    /// <summary>
    /// The controllers in a parsed file, and when it was saved: null for a file an earlier version
    /// wrote, which has no such time, or one whose time does not read (logged). Throws
    /// <see cref="FormatException"/> for a file of another version; one entry that does not read is
    /// logged and skipped, and the others kept.
    /// </summary>
    internal static IReadOnlyList<StoredController> Parse(JsonValue root, ILog log, out DateTime? savedUtc) {
        if (root.Member("version")?.AsInt() != FormatVersion) {
            throw new FormatException("not a version " + FormatVersion + " file");
        }

        savedUtc = ReadTime(root, "saved");
        if (savedUtc is null && root.Member("saved") != null) {
            log.Write("remembered controllers: the time they were saved does not read; they are aged from the newest time in them");
        }

        var controllers = new List<StoredController>();
        ParseControllers(root.Member("controllers"), "remembered controller", isReservation: false, controllers, log);
        ParseControllers(root.Member("reserved"), "kept index", isReservation: true, controllers, log);
        return controllers;
    }

    // The entries of one array, each logged and skipped if it does not read, added to controllers.
    private static void ParseControllers(JsonValue? array, string what, bool isReservation, List<StoredController> controllers, ILog log) {
        IReadOnlyList<JsonValue> entries = array?.Elements ?? Array.Empty<JsonValue>();
        for (int i = 0; i < entries.Count; i++) {
            StoredController? stored = ParseController(entries[i], isReservation);
            if (stored is null) {
                log.Write(string.Format(
                    CultureInfo.InvariantCulture, "{0} {1} skipped: not an entry this plugin writes", what, i));
                continue;
            }

            // Earlier versions took the original Uni Hub's HID interface for a Uni fan controller,
            // which the hub never answered; it is now found by its WinUSB interface, under another
            // path and kind, so the old entry is dropped rather than stood in for beside it.
            LocatedDevice first = stored.Controller.Plan.Devices[0];
            if (stored.Controller.Plan.Kind == DeviceKind.UniFan && LegacyUniHubProtocol.IsHub(first.VendorId, first.ProductId)) {
                log.Write(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} {1} dropped: the original Uni Hub at {2}, remembered by its HID interface, is driven over its WinUSB interface now",
                    what,
                    i,
                    first.DevicePath));
                continue;
            }

            controllers.Add(stored);
        }
    }

    private static StoredController? ParseController(JsonValue entry, bool isReservation) {
        string? key = entry.Member("key")?.AsString();
        DateTime? lastSeenUtc = ReadTime(entry, "lastSeen");
        string? kindText = entry.Member("kind")?.AsString();
        int? index = entry.Member("index")?.AsInt();
        if (key is null || kindText is null || index is null || index < 0 || lastSeenUtc is null
            || !Enum.TryParse(kindText, out DeviceKind kind)) {
            return null;
        }

        var devices = new List<LocatedDevice>();
        foreach (JsonValue device in entry.Member("devices")?.Elements ?? Array.Empty<JsonValue>()) {
            int? vendorId = device.Member("vendorId")?.AsInt();
            int? productId = device.Member("productId")?.AsInt();
            string? path = device.Member("path")?.AsString();
            if (vendorId is null || productId is null || path is null) {
                return null;
            }

            devices.Add(new LocatedDevice(
                vendorId.Value,
                productId.Value,
                path,
                null,
                device.Member("containerId")?.AsString(),
                device.Member("maxOutputReportLength")?.AsInt() ?? 0));
        }

        // A controller is remembered under its first device's path, which a stand-in's rebuild
        // remembers it under again: an entry keyed otherwise would become two controllers at one index.
        if (!IsBuildable(kind) || devices.Count != (kind == DeviceKind.WirelessTransmitter ? 2 : 1)
            || !string.Equals(key, devices[0].DevicePath, StringComparison.Ordinal)) {
            return null;
        }

        var plan = new ControllerPlan(kind, devices.ToArray());

        // A sensor id appears once per controller; a repeated one is not something this writes.
        var seen = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var channels = new List<ChannelDescriptor>();
        foreach (JsonValue channel in entry.Member("channels")?.Elements ?? Array.Empty<JsonValue>()) {
            string? controlId = channel.Member("controlId")?.AsString();
            string? controlName = channel.Member("controlName")?.AsString();
            string? rpmId = channel.Member("rpmId")?.AsString();
            string? rpmName = channel.Member("rpmName")?.AsString();
            if (controlId is null || controlName is null || rpmId is null || rpmName is null || !Seen(seen, controlId, channel)) {
                return null;
            }

            channels.Add(new ChannelDescriptor(controlId, controlName, rpmId, rpmName));
        }

        var fanSpeeds = new List<FanSpeedDescriptor>();
        foreach (JsonValue speed in entry.Member("fanSpeeds")?.Elements ?? Array.Empty<JsonValue>()) {
            if (!(speed.Member("id")?.AsString() is string id) || !(speed.Member("name")?.AsString() is string name) || !Seen(seen, id, speed)) {
                return null;
            }

            fanSpeeds.Add(new FanSpeedDescriptor(id, name));
        }

        var temperatures = new List<TemperatureDescriptor>();
        foreach (JsonValue temperature in entry.Member("temperatures")?.Elements ?? Array.Empty<JsonValue>()) {
            if (!(temperature.Member("id")?.AsString() is string id) || !(temperature.Member("name")?.AsString() is string name)
                || !Seen(seen, id, temperature)) {
                return null;
            }

            temperatures.Add(new TemperatureDescriptor(id, name));
        }

        return new StoredController(
            key,
            new RememberedController(plan, index.Value, channels, fanSpeeds, temperatures, seen),
            lastSeenUtc.Value,
            isReservation);
    }

    // Record when the sensor id in element was last seen; false when it has no time or is repeated.
    private static bool Seen(Dictionary<string, DateTime> seen, string id, JsonValue element) {
        DateTime? when = ReadTime(element, "lastSeen");
        if (when is null || seen.ContainsKey(id)) {
            return false;
        }

        seen[id] = when.Value;
        return true;
    }

    // A time member of an element, as UTC; null when it is missing or not a round-trip time.
    private static DateTime? ReadTime(JsonValue element, string member)
        => DateTime.TryParse(element.Member(member)?.AsString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime when)
            ? when.ToUniversalTime()
            : (DateTime?)null;

    // A time as a round-trip string.
    private static string Time(DateTime utc) => Quote(utc.ToString("o", CultureInfo.InvariantCulture));

    // The kinds a plan is ever made for.
    private static bool IsBuildable(DeviceKind kind)
        => kind == DeviceKind.UniFan
            || kind == DeviceKind.TlFan
            || kind == DeviceKind.Galahad2
            || kind == DeviceKind.HydroShiftCurve
            || kind == DeviceKind.LegacyUniHub
            || kind == DeviceKind.FlexReceiver
            || kind == DeviceKind.WirelessTransmitter;

    // A JSON string: quotes, backslashes and control characters escaped, everything else as is.
    private static string Quote(string text) {
        var quoted = new StringBuilder(text.Length + 2);
        quoted.Append('"');
        foreach (char c in text) {
            switch (c) {
                case '"':
                    quoted.Append("\\\"");
                    break;
                case '\\':
                    quoted.Append("\\\\");
                    break;
                default:
                    if (c < ' ') {
                        quoted.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    } else {
                        quoted.Append(c);
                    }

                    break;
            }
        }

        return quoted.Append('"').ToString();
    }
}
