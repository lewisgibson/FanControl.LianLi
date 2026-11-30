#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;

namespace FanControl.LianLi.Devices;

/// <summary>Local routing and RGB profiles for the TL Wireless groups, with an expiring live preview.</summary>
internal sealed class NativeWirelessConfiguration : IWirelessConfigurationSource {
    public const string InventoryName = "rgb-inventory.json";
    public const string ProfilesName = "rgb-profiles.json";
    public const string PreviewName = "rgb-preview.json";
    private const int MaxDocumentBytes = 1024 * 1024;
    private readonly string _master;
    private readonly byte _channel;
    private readonly bool _locked;
    private readonly IReadOnlyList<WirelessLockedDevice> _routes;
    private readonly Dictionary<string, (WirelessSavedEffect Effect, bool Motherboard)> _imported;
    private readonly Dictionary<string, int> _groupSizes = new Dictionary<string, int>(StringComparer.Ordinal);
    private readonly HashSet<string> _discovered = new HashSet<string>(StringComparer.Ordinal);
    private readonly HashSet<string> _resizedImports = new HashSet<string>(StringComparer.Ordinal);
    private readonly FileInfo _profileFile;
    private readonly FileInfo _previewFile;
    private readonly ILog _log;
    private readonly Lazy<IWirelessConfigurationSource>? _otherDevices;
    private (DateTime, long)? _profileStamp;
    private (DateTime, long)? _previewStamp;
    private DateTimeOffset _previewUntil;
    private Dictionary<string, (WirelessSavedEffect Effect, bool Motherboard)> _saved;
    private Dictionary<string, (WirelessSavedEffect Effect, bool Motherboard)>? _preview;

    public NativeWirelessConfiguration(string directory, string inventory, ILog log, Func<IWirelessConfigurationSource>? otherDevices = null) {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _otherDevices = otherDevices is null ? null : new Lazy<IWirelessConfigurationSource>(otherDevices);
        _profileFile = new FileInfo(Path.Combine(directory, ProfilesName));
        _previewFile = new FileInfo(Path.Combine(directory, PreviewName));
        JsonValue root = VersionOne(inventory);
        _master = Text(root, "master");
        byte[] master = Address(_master);
        _channel = (byte)Number(root, "channel", 0, 39);
        _locked = Flag(root, "locked");
        UsePreferredChannel = root.Member("preferChannel")?.AsBool() == true;
        var routes = new List<WirelessLockedDevice>();
        _imported = new Dictionary<string, (WirelessSavedEffect, bool)>(StringComparer.Ordinal);
        JsonValue? groups = root.Member("groups");
        if (groups?.IsArray != true || groups.Elements.Count < 1 || groups.Elements.Count > 13) {
            throw new FormatException("The RGB inventory must contain 1–13 groups.");
        }

        foreach (JsonValue group in groups.Elements) {
            string id = Text(group, "id");
            int fans = Number(group, "fans", 1, WirelessProtocol.SlotsPerGroup);
            byte[] types = FrameBytes(group, "fanTypes", WirelessProtocol.SlotsPerGroup);
            if (types.Take(fans).Any(type => WirelessProtocol.FamilyOf(type) != WirelessFanFamily.TlV2)) {
                throw new FormatException("The RGB inventory requires TL Wireless groups.");
            }

            if (_groupSizes.ContainsKey(id)) {
                throw new FormatException("The RGB inventory repeats group " + id + ".");
            }
            _groupSizes.Add(id, fans);
            if (group.Member("discovered")?.AsBool() == true) {
                _ = _discovered.Add(id);
            }

            JsonValue? original = group.Member("original");
            byte[] identity = new byte[WirelessProtocol.EffectIndexLength];
            if (original != null) {
                identity = FrameBytes(original, "index", WirelessProtocol.EffectIndexLength);
                int originalFans = original.Member("fans") is null ? fans : Number(original, "fans", 1, WirelessProtocol.SlotsPerGroup);
                var effect = new WirelessSavedEffect(
                    FrameBytes(original, "data", null), identity, Number(original, "frames", 1, ushort.MaxValue),
                    Number(original, "subFrames", 0, ushort.MaxValue), (byte)(originalFans * TlRgbEffect.LedsPerFan),
                    Duration(original, "interval"), Duration(original, "subInterval"));
                bool motherboard = Flag(group, "motherboard");
                if (originalFans == fans) { _imported.Add(id, (effect, motherboard)); } else { _ = _resizedImports.Add(id); }
            } else if (_locked && group.Member("discovered")?.AsBool() != true) {
                throw Missing("original");
            }
            var record = new WirelessDeviceRecord(
                Address(id), master, _channel, (byte)Number(group, "receiver", 1, 15), 0, 0, fans, identity,
                types, new int[WirelessProtocol.SlotsPerGroup], FrameBytes(group, "pwm", WirelessProtocol.SlotsPerGroup),
                0, false, 0, false);
            routes.Add(new WirelessLockedDevice(record, (byte)Number(group, "targetReceiver", 1, 15),
                FrameBytes(group, "targetPwm", WirelessProtocol.SlotsPerGroup)));
        }

        _routes = routes;
        _saved = _imported;
    }

    /// <summary>Open the machine's own inventory before the worker takes over.</summary>
    public static NativeWirelessConfiguration Open(string directory, ILog log, Func<IWirelessConfigurationSource>? otherDevices = null)
        => new NativeWirelessConfiguration(directory, Read(Path.Combine(directory, InventoryName)), log, otherDevices);

    /// <summary>Whether the current look is a temporary preview and must stay out of a flash save.</summary>
    public bool IsPreview => _preview != null;

    internal long ProfileRevision { get; private set; }

    /// <summary>Reload only when a local file changes. Malformed edits keep the last saved profile.</summary>
    public void Refresh(DateTime nowUtc) {
        var now = new DateTimeOffset(nowUtc, TimeSpan.Zero);
        if (TryReadChanged(_profileFile, ref _profileStamp, out string? saved)) {
            try {
                if (saved is null) {
                    _saved = _imported;
                    ProfileRevision = 0;
                } else {
                    JsonValue root = VersionOne(saved);
                    string active = Text(root, "active");
                    JsonValue profile = root.Member("profiles")?.Member(active) ?? throw Missing("active profile");
                    _saved = Render(profile);
                    ProfileRevision = _profileStamp.GetValueOrDefault().Item1.Ticks;
                    _log.Write("Native wireless RGB profile loaded: " + active);
                }
            } catch (FormatException ex) {
                _log.Write("Native wireless RGB profile kept after invalid edit: " + ex.Message);
            }
        }

        if (TryReadChanged(_previewFile, ref _previewStamp, out string? preview)) {
            _preview = null;
            try {
                if (preview != null) {
                    JsonValue root = VersionOne(preview);
                    double seconds = root.Member("expires")?.AsDouble() ?? throw Missing("expires");
                    long nowSeconds = now.ToUnixTimeSeconds();
                    if (seconds > nowSeconds && seconds <= nowSeconds + 900) {
                        _previewUntil = DateTimeOffset.FromUnixTimeSeconds((long)seconds);
                        var effects = Render(root.Member("profile") ?? throw Missing("profile"));
                        if (effects.Keys.Any(group => !_saved.ContainsKey(group))) {
                            throw new FormatException("Save an initial effect before previewing a group with unknown lighting.");
                        }
                        _preview = effects;
                        _log.Write("Native wireless RGB preview loaded.");
                    }
                }
            } catch (FormatException ex) {
                _log.Write("Native wireless RGB preview ignored: " + ex.Message);
            }
        }

        if (now >= _previewUntil) {
            _preview = null;
        }
    }

    private Dictionary<string, (WirelessSavedEffect Effect, bool Motherboard)> Render(JsonValue profile) {
        var result = new Dictionary<string, (WirelessSavedEffect, bool)>(StringComparer.Ordinal);
        bool sync = Flag(profile, "sync");
        JsonValue groups = profile.Member("groups") ?? throw Missing("groups");
        string? leader = sync ? Text(profile, "leader") : null;
        if (leader != null && !_groupSizes.ContainsKey(leader)) {
            throw new FormatException("Unknown RGB synchronization group.");
        }

        foreach (var group in _groupSizes) {
            // A scene saved before adoption has no consent to change the new group's running look,
            // even if older groups in that scene are synchronized.
            if (_discovered.Contains(group.Key) && groups.Member(group.Key) is null) {
                continue;
            }
            string source = leader ?? group.Key;
            JsonValue setting = groups.Member(source) ?? throw Missing(source);
            string mode = Text(setting, "effect");
            switch (mode) {
                case "keep":
                    if (sync) {
                        throw new FormatException("Select a native effect for group synchronization.");
                    }
                    break;
                case "imported":
                    if (sync) {
                        throw new FormatException("Select a native effect for group synchronization.");
                    }

                    if (!_imported.TryGetValue(group.Key, out var original)) {
                        if (_resizedImports.Contains(group.Key)) { break; }
                        throw Missing("original");
                    }
                    result.Add(group.Key, original);
                    break;
                default:
                    if (TlRgbMode.Find(mode) is null) {
                        throw new FormatException("Unknown RGB effect " + mode + ".");
                    }
                    int color = ParseColor(Text(setting, "color"));
                    int? secondary = setting.Member("secondary")?.AsString() is string accent ? ParseColor(accent) : (int?)null;
                    int?[]? pixels = null;
                    if (mode == "pixels" && setting.Member("pixels") is JsonValue map) {
                        if (!map.IsArray || map.Elements.Count > WirelessProtocol.SlotsPerGroup * TlRgbEffect.LedsPerFan) {
                            throw new FormatException("Invalid TL LED map.");
                        }
                        pixels = map.Elements.Select(item => item.AsString() is string hex && hex.Length == 0
                            ? (int?)null : ParseColor(item.AsString() ?? throw Missing("pixel color"))).ToArray();
                    }

                    result.Add(group.Key, (TlRgbEffect.Render(mode, color, Number(setting, "brightness", 0, 100),
                        Number(setting, "speed", 0, 100), Flag(setting, "reverse"), group.Value, secondary, pixels), false));
                    break;
            }
        }

        return result;
    }

    private static int ParseColor(string hex) {
        if (hex.Length != 7 || hex[0] != '#'
            || !int.TryParse(hex.Substring(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int color)) {
            throw new FormatException("RGB color must be #RRGGBB.");
        }
        return color;
    }

    private bool TryReadChanged(FileInfo file, ref (DateTime, long)? stamp, out string? text) {
        text = null;
        try {
            file.Refresh();
            if (!file.Exists) {
                bool removed = stamp.HasValue;
                stamp = null;
                return removed;
            }

            var current = (file.LastWriteTimeUtc, file.Length);
            if (stamp.HasValue && stamp.Value.Equals(current)) {
                return false;
            }

            text = Read(file.FullName);
            stamp = current;
            return true;
        } catch (Exception ex) when (LConnectWirelessConfiguration.IsSettingsFault(ex)) {
            _log.Write("Native wireless RGB could not read " + file.Name + ": " + ex.Message);
            return false;
        }
    }

    private static string Read(string path) {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length > MaxDocumentBytes) {
            throw new FormatException("RGB document is too large.");
        }

        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }

    private static JsonValue VersionOne(string document) {
        JsonValue root = JsonValue.Parse(document);
        _ = Number(root, "version", 1, 1);
        return root;
    }

    private static string Text(JsonValue parent, string name) => parent.Member(name)?.AsString() ?? throw Missing(name);

    private static bool Flag(JsonValue parent, string name) => parent.Member(name)?.AsBool() ?? throw Missing(name);

    private static int Number(JsonValue parent, string name, int minimum, int maximum) {
        double value = parent.Member(name)?.AsDouble() ?? throw Missing(name);
        if (value < minimum || value > maximum || value != Math.Floor(value)) {
            throw new FormatException("Invalid RGB setting " + name + ".");
        }

        return (int)value;
    }

    private static double Duration(JsonValue parent, string name) {
        double value = parent.Member(name)?.AsDouble() ?? throw Missing(name);
        if (!(value >= 0 && value < 40000)) {
            throw new FormatException("Invalid wireless timing " + name + ".");
        }

        return value;
    }

    private static byte[] Address(string address) {
        if (address.Length != 12 || address.Any(c => !(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f'))) {
            throw new FormatException("Invalid wireless group or master address.");
        }

        var bytes = new byte[6];
        for (int i = 0; i < bytes.Length; i++) {
            bytes[i] = byte.Parse(address.Substring(i * 2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        }

        return bytes;
    }

    private static byte[] FrameBytes(JsonValue parent, string name, int? length) {
        byte[] bytes = Convert.FromBase64String(Text(parent, name));
        if (length is int exact ? bytes.Length != exact : bytes.Length == 0 || bytes.Length > 254 * 220) {
            throw new FormatException("Invalid RGB data " + name + ".");
        }

        return bytes;
    }

    private static FormatException Missing(string name) => new FormatException("Missing RGB setting " + name + ".");

    public bool HasGroup(string macText, int fans)
        => _groupSizes.TryGetValue(macText, out int fanCount) && fanCount == fans;

    public bool OwnsGroup(string address) => _groupSizes.ContainsKey(address);

    public IWirelessConfigurationSource ForMaster(string masterMacText)
        => masterMacText != _master && _otherDevices != null ? _otherDevices.Value : this;

    internal bool UsePreferredChannel { get; }

    internal IReadOnlyList<WirelessLockedDevice> InventoryRoutes(string master) => master == _master ? _routes : Array.Empty<WirelessLockedDevice>();


    public int? FindChannel(string masterMacText) => masterMacText == _master ? _channel : _otherDevices?.Value.FindChannel(masterMacText);

    public WirelessSavedEffect? FindEffect(string macText) => OwnsGroup(macText)
        ? ((_preview ?? _saved).TryGetValue(macText, out var entry) ? entry.Effect : null) : _otherDevices?.Value.FindEffect(macText);

    public bool FindMotherboardArgbSync(string macText) => OwnsGroup(macText)
        ? (_preview ?? _saved).TryGetValue(macText, out var entry) && entry.Motherboard : _otherDevices?.Value.FindMotherboardArgbSync(macText) == true;

    public WirelessAioPresentation? FindPumpPresentation(string macText) => _otherDevices?.Value.FindPumpPresentation(macText);

    public WirelessFanScreenPresentation? FindFanScreenPresentation(string macText) => _otherDevices?.Value.FindFanScreenPresentation(macText);

    public IReadOnlyList<WirelessLockedDevice>? FindLockedDevices(string masterMacText) => masterMacText == _master
        ? (_locked ? _routes : null) : _otherDevices?.Value.FindLockedDevices(masterMacText);
}
#endif
