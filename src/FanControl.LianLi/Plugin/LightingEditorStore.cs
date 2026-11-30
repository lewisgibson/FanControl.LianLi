#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;

namespace FanControl.LianLi.Plugin;

/// <summary>Reads and writes the Lighting worker's profile and preview documents.</summary>
internal sealed class LightingEditorStore {
    private const int MaximumJsonBytes = 1024 * 1024;
    private const string LcdName = "tl-wireless-lcd.txt";
    private const string DeviceLabelsName = "wireless-device-labels.json";
    private const string WiredName = "wired-lighting.json";
    private readonly string _directory;
    private readonly string _previewOwner = Guid.NewGuid().ToString("N");
    private byte[]? _writtenPreview;

    public LightingEditorStore(string directory) => _directory = directory ?? throw new ArgumentNullException(nameof(directory));

    public Inventory? ReadInventory() => Read<Inventory>(NativeWirelessConfiguration.InventoryName);

    public Profiles? ReadProfiles() => Read<Profiles>(NativeWirelessConfiguration.ProfilesName);

    internal bool HasWiredLooks => File.Exists(Path.Combine(_directory, WiredName));

    internal IReadOnlyList<LConnectControllerConfiguration>? ReadWiredLooks() => Read<WiredLightingSnapshot>(WiredName)?.Restore();

    internal int ImportWiredLooks(LConnectLocations locations) {
        if (HasWiredLooks) {
            throw new InvalidOperationException("Wired lighting has already been imported.");
        }
        var looks = LConnectConfigurationReader.Read(locations.DeviceDirectory);
        if (looks.Count == 0) {
            throw new InvalidDataException("No saved wired controller lighting was found.");
        }
        var snapshot = WiredLightingSnapshot.Capture(looks);
        _ = snapshot.Restore();
        Directory.CreateDirectory(_directory);
        WriteFile(Path.Combine(_directory, WiredName), Serialize(snapshot), replace: false);
        return looks.Count;
    }

    internal bool SaveRadio(string master, int channel, bool locked, IReadOnlyList<WirelessDeviceOverview> devices, ILog log) {
        var inventory = ReadInventory();
        if (inventory is null || inventory.Master != master || channel < 1 || channel > 39) {
            throw new FormatException("Choose a channel from 1–39 for the configured controller.");
        }
        if (inventory.Channel == channel && inventory.Locked == locked) {
            return false;
        }
        bool changesChannel = inventory.Channel != channel;
        var owned = devices.Where(d => d.ControllerAddress == master && d.OwnedByThisController).ToArray();
        // Locking fixes both membership and slot targets; never omit another family or resurrect an old slot.
        if ((locked || changesChannel) && (owned.Length == 0 || owned.Any(d => !d.Connected || !d.VerifiedRoute)
            || (locked && (owned.Length != inventory.Groups.Count || inventory.Groups.Any(g =>
                !owned.Any(d => d.Address == g.Id && d.Receiver == g.TargetReceiver && d.FanCount == g.Fans)))))) {
            throw new FormatException("Refresh the device list and check that the saved inventory matches all paired groups.");
        }
        if (changesChannel) {
            // A partly visible network cannot be migrated without leaving an unseen group behind.
            if (inventory.Groups.Any(g => !owned.Any(d => d.Address == g.Id))
                || owned.Any(d => d.Channel != inventory.Channel)
                || devices.Any(d => d.Connected && !d.Unpaired && d.Channel == channel
                    && (d.ControllerAddress != master || !d.OwnedByThisController))) {
                throw new FormatException("The configured groups must be online together and the requested channel free.");
            }
            inventory.PreferChannel = true;
        }
        if (locked && !inventory.Locked) {
            foreach (Group group in inventory.Groups) {
                WirelessDeviceOverview source = owned.Single(d => d.Address == group.Id);
                group.Pwm = group.TargetPwm = source.Pwm;
                group.Discovered = group.Original is null;
            }
        }
        inventory.Channel = channel;
        inventory.Locked = locked;
        WriteInventory(inventory, log);
        return true;
    }

    /// <summary>Read local labels separately from the topology and saved effects.</summary>
    internal Dictionary<string, DeviceLabel> ReadDeviceLabels()
        => Read<Dictionary<string, DeviceLabel>>(DeviceLabelsName) ?? new Dictionary<string, DeviceLabel>(StringComparer.Ordinal);

    /// <summary>Save a display name and an optional local group for an observed address.</summary>
    internal void SaveDeviceLabel(string address, string name, string group, int? order = null) {
        if (address.Length != 12 || address.Any(character => !Uri.IsHexDigit(character)) || name.Length > 64 || group.Length > 64) {
            throw new FormatException("Device names and groups must be at most 64 characters and have a valid device address.");
        }
        if (order is < 1 or > 999) {
            throw new FormatException("The display position must be between 1 and 999.");
        }

        var labels = ReadDeviceLabels();
        if (name.Length == 0 && group.Length == 0 && order is null) {
            _ = labels.Remove(address);
        } else {
            labels[address] = new DeviceLabel { Name = name, Group = group, Order = order };
        }
        Write(DeviceLabelsName, Serialize(labels));
    }

    private static string LcdFile(string? panel) => panel is null ? LcdName : WirelessLcdPanelId.IsValid(panel)
        ? "tl-wireless-lcd-" + panel.ToUpperInvariant() + ".txt" : throw new FormatException("Invalid LCD panel selection.");

    internal IEnumerable<string> SavedLcdPanels() {
        if (!Directory.Exists(_directory)) {
            return Array.Empty<string>();
        }
        const string prefix = "tl-wireless-lcd-";
        return Directory.EnumerateFiles(_directory, prefix + "*.txt")
            .Select(file => Path.GetFileNameWithoutExtension(file).Substring(prefix.Length))
            .Where(WirelessLcdPanelId.IsValid).OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // Preserve the two optional local faces from earlier installations. An unreadable cache must not disable the display.
    internal string[] ReadLcdFonts(ILog log) {
        string directory = Path.Combine(_directory, "lcd-fonts");
        try {
            string? normal = Directory.EnumerateFiles(directory, "NotoSans-Regular*.ttf").FirstOrDefault();
            string? bold = Directory.EnumerateFiles(directory, "NotoSans-Bold*.ttf").FirstOrDefault();
            if (normal != null && bold != null) { return new[] { normal, bold }; }
        } catch (DirectoryNotFoundException) {
            // Fresh installations use the system font.
        } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
            log.Write("LCD font cache unavailable; using the system typeface: " + ex.Message);
        }
        return Array.Empty<string>();
    }

    internal byte[] ReadPicture(string id) {
        if (!WirelessLcdPanelId.IsValid(id)) { throw new InvalidDataException("Invalid picture reference."); }
        byte[] bytes = WirelessLcdPicture.Read(Path.Combine(_directory, "lcd-picture-" + id + ".jpg"), Protocol.WirelessLcdProtocol.FrameLength);
        if (!string.Equals(WirelessLcdPicture.Id(bytes), id, StringComparison.OrdinalIgnoreCase)) {
            throw new InvalidDataException("The stored LCD picture has changed.");
        }
        return bytes;
    }

    internal string SavePicture(byte[] jpeg) {
        WirelessLcdPicture.CheckInput(jpeg);
        string id = WirelessLcdPicture.Id(jpeg);
        Write("lcd-picture-" + id + ".jpg", jpeg);
        return id;
    }

    internal void ResetLcdPanel(string panel) => File.Delete(Path.Combine(_directory, LcdFile(panel)));

    public WirelessLcdSettings? ReadLcd(string? panel = null) {
        string path = Path.Combine(_directory, LcdFile(panel));
        return File.Exists(path) ? WirelessLcdSettings.Parse(ReadText(path, 2048)) : null;
    }

    public bool SaveLcd(WirelessLcdSettings settings, string? panel = null) {
        WirelessLcdSettings? current;
        try {
            current = ReadLcd(panel);
        } catch (Exception ex) when (ex is InvalidDataException || ex is FormatException) {
            // An explicit save in the editor can repair malformed LCD settings.
            current = null;
        }
        string serialized = settings.Serialize();
        if (string.Equals(current?.Serialize(), serialized, StringComparison.Ordinal)) {
            return false;
        }
        Write(LcdFile(panel), Encoding.UTF8.GetBytes(serialized));
        return true;
    }

    public Profiles SaveProfile(string name, Scene scene) {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64) {
            throw new FormatException("Enter a profile name of 1–64 characters.");
        }
        Profiles profiles = ReadProfiles() ?? new Profiles();
        profiles.Entries[name] = scene;
        profiles.Active = name;
        CancelPreview();
        SaveProfiles(profiles);
        return profiles;
    }

    public List<string> SaveSwatch(string color) {
        string normalized = LightingColor.Format(LightingColor.Parse(color));
        Profiles profiles = ReadProfiles() ?? new Profiles();
        var palette = profiles.Palette ?? new List<string>();
        palette.Remove(normalized);
        palette.Insert(0, normalized);
        profiles.Palette = palette.Take(24).ToList();
        SaveProfiles(profiles);
        return profiles.Palette;
    }

    internal List<string> RemoveSwatch(string color) {
        var profiles = ReadProfiles();
        var palette = profiles?.Palette ?? new List<string>();
        if (profiles != null && palette.Remove(color)) { SaveProfiles(profiles); }
        return palette;
    }

    internal void SaveProfiles(Profiles profiles) => Write(NativeWirelessConfiguration.ProfilesName, Serialize(profiles));

    internal long ProfileRevision => File.GetLastWriteTimeUtc(Path.Combine(_directory, NativeWirelessConfiguration.ProfilesName)).Ticks;

    public void Import(Inventory inventory, Dictionary<string, Lamp> lamps, ILog log) {
        InitializeInventory(inventory, lamps, "L-Connect", log);
    }

    /// <summary>Start a local RGB profile from active, already paired groups without replaying an effect.</summary>
    internal Inventory SaveDiscoveredInventory(IReadOnlyList<WirelessDeviceOverview> devices, ILog log) {
        var observed = devices.Where(device => device.OwnedByThisController && device.Connected && device.CanConfigureTlLighting).ToList();
        if (observed.Count == 0 || observed[0].ControllerAddress is not string controller) {
            throw new FormatException("No paired wireless groups were reported by the receiver.");
        }
        int channel = observed[0].Channel;
        var inventory = new Inventory { Master = controller, Channel = channel, Locked = false };
        var lamps = new Dictionary<string, Lamp>(StringComparer.Ordinal);
        var receivers = new HashSet<int>();
        foreach (WirelessDeviceOverview device in observed) {
            if (device.ControllerAddress != controller || device.Channel != channel
                || !receivers.Add(device.Receiver)) {
                throw new FormatException("Initial RGB setup requires active TL Wireless groups on one controller and channel.");
            }
            inventory.Groups.Add(new Group {
                Id = device.Address,
                Fans = device.FanCount,
                Receiver = device.Receiver,
                TargetReceiver = device.Receiver,
                FanTypes = device.FanTypes,
                Pwm = device.Pwm,
                TargetPwm = device.Pwm,
            });
            lamps.Add(device.Address, new Lamp { Effect = "keep", Color = "#FFFFFF" });
        }
        InitializeInventory(inventory, lamps, "Detected TL Wireless", log);
        return inventory;
    }

    internal Inventory AdoptGroups(string master, IReadOnlyList<WirelessDeviceOverview> devices, ILog log, string? address = null) {
        var inventory = ReadInventory();
        var owned = devices.Where(device => device.ControllerAddress == master && device.OwnedByThisController).ToList();
        if (owned.GroupBy(d => d.Receiver).Any(group => group.Count() != 1)) {
            throw new FormatException("Two devices report the same receiver slot.");
        }
        var eligible = owned.Where(device => device.VerifiedRoute && device.CanConfigureTlLighting && device.Connected).ToList();
        if (inventory is null) {
            if (address != null) {
                throw new InvalidOperationException("The saved RGB inventory is no longer available. Reopen the editor to set it up.");
            }
            return SaveDiscoveredInventory(eligible, log);
        }
        if (inventory.Master != master || (inventory.Locked && address == null)) {
            throw new FormatException("Unlock the configured controller's inventory before adding groups.");
        }
        var updates = eligible.Where(d => address == null ? NeedsInventoryUpdate(inventory, d)
            : d.Address == address && inventory.Groups.Any(g => g.Id == address && GeometryChanged(g, d))).ToList();
        if (updates.Count == 0) {
            return inventory;
        }
        foreach (WirelessDeviceOverview device in updates) {
            Group? saved = inventory.Groups.Find(group => group.Id == device.Address);
            if (!MatchesRoute(inventory, saved, device)
                || inventory.Groups.Any(g => g != saved && (g.Receiver == device.Receiver || g.TargetReceiver == device.Receiver))) {
                throw new FormatException("An updated group has a conflicting channel or receiver slot.");
            }
            if (saved is null) {
                saved = inventory.Removed?.Find(group => group.Id == device.Address)
                    ?? new Group { Id = device.Address, Discovered = true };
                _ = inventory.Removed?.Remove(saved);
                saved.Receiver = saved.TargetReceiver = device.Receiver;
                inventory.Groups.Add(saved);
            }
            // An imported stream still describes its original LED count. Retain it for a later
            // return to that layout, and never label it with the resized group's geometry.
            if (saved.Original is { Fans: null } original) { original.Fans = saved.Fans; }
            saved.Fans = device.FanCount;
            saved.FanTypes = device.FanTypes;
            saved.Pwm = device.Pwm;
            saved.TargetPwm = device.Pwm;
        }
        WriteInventory(inventory, log);
        return inventory;
    }

    private void WriteInventory(Inventory inventory, ILog log) {
        byte[] data = Serialize(inventory);
        _ = new NativeWirelessConfiguration(_directory, Encoding.UTF8.GetString(data), log);
        Write(NativeWirelessConfiguration.InventoryName, data);
    }

    internal static bool NeedsInventoryUpdate(Inventory? inventory, WirelessDeviceOverview device) {
        if (inventory is null) { return true; }
        if (inventory.Locked || inventory.Master != device.ControllerAddress) { return false; }
        Group? saved = inventory.Groups.Find(group => group.Id == device.Address);
        return saved is null || GeometryChanged(saved, device);
    }

    internal static bool GeometryChanged(Group saved, WirelessDeviceOverview device) =>
        saved.Fans != device.FanCount || saved.FanTypes != device.FanTypes;

    internal static bool MatchesRoute(Inventory inventory, Group? group, WirelessDeviceOverview device)
        => inventory.Channel == device.Channel && (group is null
            || (group.Receiver == device.Receiver && group.TargetReceiver == device.Receiver));

    internal static IReadOnlyList<Group> OfflineGroups(Inventory? inventory, IReadOnlyList<WirelessDeviceOverview> devices)
        => inventory?.Groups.Where(group => devices.All(device => device.Address != group.Id || !device.Connected)).ToArray()
            ?? Array.Empty<Group>();

    internal static bool CanRemoveOfflineGroup(Inventory? inventory, Group? group, IReadOnlyList<WirelessDeviceOverview> devices)
        => inventory is { Locked: false } && group != null && inventory.Groups.Count > 1
            && devices.All(device => device.Address != group.Id || !device.Connected)
            && devices.Any(device => device.ControllerAddress == inventory.Master && device.OwnedByThisController && device.Connected && device.VerifiedRoute);

    internal Inventory RemoveOfflineGroup(string address, IReadOnlyList<WirelessDeviceOverview> devices, ILog log) {
        var inventory = ReadInventory();
        var group = inventory?.Groups.Find(saved => saved.Id == address);
        if (inventory is null || group is null || !CanRemoveOfflineGroup(inventory, group, devices)) {
            throw new InvalidOperationException("The group must still be offline, with the controller online and the inventory unlocked.");
        }
        if (ReadProfiles()?.Entries.Values.Any(scene => scene.Synchronized && scene.Leader == address) == true) {
            throw new InvalidOperationException("Choose another synchronization source in the profiles that use this group, then try again.");
        }
        _ = inventory.Groups.Remove(group);
        inventory.Removed ??= new List<Group>();
        inventory.Removed.Add(group);
        WriteInventory(inventory, log);
        return inventory;
    }

    private void InitializeInventory(Inventory inventory, Dictionary<string, Lamp> lamps, string name, ILog log) {
        if (ReadInventory() != null) {
            throw new InvalidOperationException("An RGB inventory already exists.");
        }
        Profiles profiles = ReadProfiles() ?? new Profiles();
        string initialName = name;
        for (int copy = 2; profiles.Entries.ContainsKey(initialName); copy++) {
            initialName = name + " (" + copy.ToString(CultureInfo.InvariantCulture) + ")";
        }
        profiles.Entries.Add(initialName, new Scene { Groups = lamps });
        profiles.Active = initialName;
        byte[] document = Serialize(inventory);
        _ = new NativeWirelessConfiguration(_directory, Encoding.UTF8.GetString(document), log);
        byte[] profileDocument = Serialize(profiles);
        string inventoryPath = Path.Combine(_directory, NativeWirelessConfiguration.InventoryName);
        Directory.CreateDirectory(_directory);
        // Claim a previously absent inventory. A second editor cannot replace the winner's topology.
        WriteFile(inventoryPath, document, replace: false);
        try {
            Write(NativeWirelessConfiguration.ProfilesName, profileDocument);
        } catch {
            // The profile writer replaces atomically. Release our new inventory so setup can retry.
            File.Delete(inventoryPath);
            throw;
        }
    }

    public void Preview(Scene scene, DateTimeOffset now) {
        var profiles = ReadProfiles();
        if (profiles != null && profiles.Entries.TryGetValue(profiles.Active, out var saved)) {
            foreach (var group in scene.Groups.Keys) {
                string previous = saved.Synchronized && saved.Leader != null ? saved.Leader : group;
                string next = scene.Synchronized && scene.Leader != null ? scene.Leader : group;
                if ((!saved.Groups.ContainsKey(group) || !saved.Groups.TryGetValue(previous, out var baseline) || baseline.Effect == "keep")
                    && scene.Groups[next].Effect != "keep") {
                    throw new InvalidOperationException("Save an initial effect before previewing a group with unknown lighting.");
                }
            }
        }
        WritePreview(scene, now.AddMinutes(15));
    }

    internal bool CanIdentify(WirelessDeviceOverview? device) => IdentificationScene(device) != null;

    internal bool Identify(WirelessDeviceOverview device, DateTimeOffset now) {
        var scene = IdentificationScene(device);
        var preview = Read<PreviewDocument>(NativeWirelessConfiguration.PreviewName);
        if (scene is null || preview?.Expires > now.ToUnixTimeSeconds()) {
            return false;
        }
        if (scene.Synchronized) {
            // Expand only members of the saved scene, preserving each other group's effective look.
            var source = scene.Groups[scene.Leader!]; // IdentificationScene validates the leader.
            foreach (string group in scene.Groups.Keys.ToArray()) {
                scene.Groups[group] = source.Copy();
            }
            scene.Synchronized = false;
        }
        var lamp = scene.Groups[device.Address];
        lamp.Color = string.Equals(lamp.Color, "#00D1B2", StringComparison.OrdinalIgnoreCase) ? "#FF4D94" : "#00D1B2";
        lamp.Effect = "solid";
        lamp.Brightness = 80;
        WritePreview(scene, now.AddSeconds(5));
        return true;
    }

    private Scene? IdentificationScene(WirelessDeviceOverview? device) {
        if (device is not { VerifiedRoute: true, Connected: true, OwnedByThisController: true, CanConfigureTlLighting: true }
            || ReadInventory() is not Inventory inventory || inventory.Master != device.ControllerAddress
            || !inventory.Groups.Any(g => g.Id == device.Address && g.Fans == device.FanCount)
            || ReadProfiles() is not Profiles profiles || !profiles.Entries.TryGetValue(profiles.Active, out var scene)
            || !scene.Groups.ContainsKey(device.Address)) {
            return null;
        }
        string? source = scene.Synchronized ? scene.Leader : device.Address;
        // Keep means the controller has a look that the plugin cannot reconstruct after identifying it.
        return source != null && scene.Groups.TryGetValue(source, out Lamp? lamp) && lamp.Effect != "keep" ? scene : null;
    }

    private void WritePreview(Scene scene, DateTimeOffset until) {
        var preview = new PreviewDocument { Expires = until.ToUnixTimeSeconds(), Profile = scene, Owner = _previewOwner };
        byte[] document = Serialize(preview);
        Write(NativeWirelessConfiguration.PreviewName, document);
        _writtenPreview = document;
    }

    public void CancelPreview() {
        if (_writtenPreview is null) { return; }
        string path = Path.Combine(_directory, NativeWirelessConfiguration.PreviewName);
        if (File.Exists(path)) {
            // Only our exact publication can be cancelled. A damaged or replaced preview
            // belongs to no action in this editor and must not block saving its profile.
            bool matches;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var reader = new BinaryReader(stream)) {
                matches = stream.Length == _writtenPreview.Length && reader.ReadBytes(_writtenPreview.Length).SequenceEqual(_writtenPreview);
            }
            if (matches) { File.Delete(path); }
        }
        _writtenPreview = null;
    }

    private T? Read<T>(string name) where T : class {
        string path = Path.Combine(_directory, name);
        if (!File.Exists(path)) {
            return null;
        }
        using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(ReadText(path, MaximumJsonBytes)));
        return Serializer<T>().ReadObject(bytes) as T ?? throw new InvalidDataException(name + " is not a settings object.");
    }

    private static string ReadText(string path, int maximumBytes) {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > maximumBytes) {
            throw new InvalidDataException("Lighting settings file is too large.");
        }
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static byte[] Serialize<T>(T value) {
        using var bytes = new MemoryStream();
        Serializer<T>().WriteObject(bytes, value);
        return bytes.ToArray();
    }

    private static DataContractJsonSerializer Serializer<T>()
        => new DataContractJsonSerializer(typeof(T), new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });

    private void Write(string name, byte[] bytes) {
        Directory.CreateDirectory(_directory);
        WriteFile(Path.Combine(_directory, name), bytes);
    }

    internal static void WriteFile(string path, byte[] bytes, bool replace = true) {
        if (bytes.Length > MaximumJsonBytes) {
            throw new InvalidDataException("Lighting settings file is too large.");
        }
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            File.WriteAllBytes(temporary, bytes);
            if (replace && File.Exists(path)) {
                File.Replace(temporary, path, null);
            } else {
                File.Move(temporary, path);
            }
        } finally {
            File.Delete(temporary);
        }
    }

    [DataContract]
    internal sealed class DeviceLabel {
        [DataMember(Name = "order", EmitDefaultValue = false)] public int? Order { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; } = string.Empty;
        [DataMember(Name = "group")] public string Group { get; set; } = string.Empty;
    }

    [DataContract]
    internal sealed class Inventory {
        [DataMember(Name = "version")] public int Version { get; set; } = 1;
        [DataMember(Name = "master")] public string Master { get; set; } = string.Empty;
        [DataMember(Name = "channel")] public int Channel { get; set; }
        [DataMember(Name = "locked")] public bool Locked { get; set; }
        [DataMember(Name = "preferChannel", EmitDefaultValue = false)] public bool PreferChannel { get; set; }
        [DataMember(Name = "groups", IsRequired = true)] public List<Group> Groups { get; set; } = new List<Group>();
        [DataMember(Name = "removed", EmitDefaultValue = false)] public List<Group>? Removed { get; set; }
    }

    [DataContract]
    internal sealed class Group {
        [DataMember(Name = "discovered", EmitDefaultValue = false)] public bool Discovered { get; set; }
        [DataMember(Name = "id", IsRequired = true)] public string Id { get; set; } = string.Empty;
        [DataMember(Name = "name", EmitDefaultValue = false)] public string? Name { get; set; }
        [DataMember(Name = "fans", IsRequired = true)] public int Fans { get; set; }
        [DataMember(Name = "fanTypes")] public string FanTypes { get; set; } = string.Empty;
        [DataMember(Name = "receiver")] public int Receiver { get; set; }
        [DataMember(Name = "targetReceiver")] public int TargetReceiver { get; set; }
        [DataMember(Name = "pwm")] public string Pwm { get; set; } = string.Empty;
        [DataMember(Name = "targetPwm")] public string TargetPwm { get; set; } = string.Empty;
        [DataMember(Name = "motherboard")] public bool Motherboard { get; set; }
        [DataMember(Name = "original", EmitDefaultValue = false)] public OriginalEffect? Original { get; set; }
    }

    [DataContract]
    internal sealed class OriginalEffect {
        [DataMember(Name = "fans", EmitDefaultValue = false)] public int? Fans { get; set; }
        [DataMember(Name = "data")] public string Data { get; set; } = string.Empty;
        [DataMember(Name = "index")] public string Index { get; set; } = string.Empty;
        [DataMember(Name = "frames")] public int Frames { get; set; }
        [DataMember(Name = "subFrames")] public int SubFrames { get; set; }
        [DataMember(Name = "interval")] public double Interval { get; set; }
        [DataMember(Name = "subInterval")] public double SubInterval { get; set; }
    }

    [DataContract]
    internal sealed class Profiles {
        [DataMember(Name = "version", IsRequired = true)] public int Version { get; set; } = 1;
        [DataMember(Name = "active", IsRequired = true)] public string Active { get; set; } = string.Empty;
        [DataMember(Name = "profiles", IsRequired = true)] public Dictionary<string, Scene> Entries { get; set; } = new Dictionary<string, Scene>(StringComparer.Ordinal);
        [DataMember(Name = "palette", EmitDefaultValue = false)] public List<string>? Palette { get; set; }
    }

    [DataContract]
    internal sealed class Scene {
        [DataMember(Name = "sync", IsRequired = true)] public bool Synchronized { get; set; }
        [DataMember(Name = "leader", EmitDefaultValue = false)] public string? Leader { get; set; }
        [DataMember(Name = "groups", IsRequired = true)] public Dictionary<string, Lamp> Groups { get; set; } = new Dictionary<string, Lamp>(StringComparer.Ordinal);

        public Scene Copy() => new Scene {
            Synchronized = Synchronized,
            Leader = Leader,
            Groups = Groups.ToDictionary(pair => pair.Key, pair => pair.Value.Copy(), StringComparer.Ordinal),
        };
    }

    [DataContract]
    internal sealed class Lamp {
        [DataMember(Name = "effect", IsRequired = true)] public string Effect { get; set; } = "solid";
        [DataMember(Name = "color", EmitDefaultValue = false)] public string? Color { get; set; }
        [DataMember(Name = "secondary", EmitDefaultValue = false)] public string? Secondary { get; set; }
        [DataMember(Name = "pixels", EmitDefaultValue = false)] public List<string>? Pixels { get; set; }
        [DataMember(Name = "brightness")] public int Brightness { get; set; } = 100;
        [DataMember(Name = "speed")] public int Speed { get; set; } = 50;
        [DataMember(Name = "reverse")] public bool Reverse { get; set; }
        public Lamp Copy() {
            var copy = (Lamp)MemberwiseClone();
            copy.Pixels = Pixels?.ToList();
            return copy;
        }
    }

    [DataContract]
    private sealed class PreviewDocument {
        [DataMember(Name = "version")] public int Version { get; set; } = 1;
        [DataMember(Name = "expires")] public long Expires { get; set; }
        [DataMember(Name = "profile")] public Scene? Profile { get; set; }
        [DataMember(Name = "owner", EmitDefaultValue = false)] public string? Owner { get; set; }
    }
}
#endif
