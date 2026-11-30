#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;

namespace FanControl.LianLi.Plugin;

/// <summary>Native editor for the active RGB profile and the wireless LCD artwork.</summary>
internal sealed class LightingEditorWindow {
    // WPF windows are created, used and closed on FanControl's desktop dispatcher.
    private static LightingEditorWindow? _current;
    private static readonly string[] Effects = TlRgbMode.All.Select(mode => mode.Id).ToArray();
    private static readonly int[] Rotations = { 0, 90, 180, 270 };
    private static readonly string[] RotationLabels = { "0°", "90°", "180°", "270°" };
    private static readonly string[] EnglishDirections = { "Forward", "Reverse" };
    private static readonly string[] GermanDirections = { "Vorwärts", "Rückwärts" };
    private static readonly string[] EnglishDesigns = { "Temperature gauge", "Numeric display", "Double ring", "Dial", "Halo", "Segments", "Date and time", "Two sensor readings", "Picture" };
    private static readonly string[] GermanDesigns = { "Temperaturbogen", "Zahlenanzeige", "Doppelring", "Skala", "Halo", "Segmente", "Datum und Uhrzeit", "Zwei Sensorwerte", "Bild" };
    private static readonly string[] LcdTextFields = { "LcdHex", "LcdBrightness", "LcdLabel", "LcdSecondLabel" };
    private static readonly string[] LcdDraftFields = { "Sensor", "SecondSensor", "LcdHex", "LcdBrightness", "LcdLabel", "LcdSecondLabel", "LcdBacklight" };
    private string[] _lcdPanels = Array.Empty<string>();
    private WirelessLcdSettings? _selectedLcd;
    private readonly Lazy<string[]> _lcdFonts;
    private byte[]? _picture;
    private string? _pictureId;
    private bool _listingPanels;
    private Func<IReadOnlyList<string>>? _readPanels;
    private Func<string, string?>? _readFirmware;
    private Func<string?, (DateTime? Frame, DateTime? Sample, bool Off)>? _readLcdStatus;
    private readonly WpfLightingView _view;
    private readonly LightingEditorStore _store;
    private IReadOnlyList<LightingEditorStore.Group> _groups = Array.Empty<LightingEditorStore.Group>();
    private IReadOnlyList<LightingEditorStore.Group> _offlineGroups = Array.Empty<LightingEditorStore.Group>();
    private readonly ILog _log;
    private readonly Action _refresh;
    private readonly Func<bool> _confirmDiscard;
    private readonly bool _rgbSettingsAvailable;
    private readonly LConnectLocations _locations;
    private readonly IReadOnlyList<FanControlLcdSensor.TemperatureChoice> _temperatureChoices;
    private readonly bool _german;
    private Func<IReadOnlyList<WirelessDeviceOverview>> _wirelessDevices = Array.Empty<WirelessDeviceOverview>;
    private readonly object _lcdTimer;
    private readonly object _liveTimer;
    private LightingEditorStore.Inventory? _inventory;
    private string _savedRgb = string.Empty;
    private string _savedLcd = string.Empty;
    private string? _loadedPanel;
    private string? _removedSwatch;
    private long _savedRevision;
    private DateTime? _waitForLcdSince;
    private LightingEditorStore.Scene _draft = new LightingEditorStore.Scene();
    private LightingEditorStore.Lamp? _copiedGroup;
    private int _group = -1;
    private int _editorTab;
    private bool _populating;

    private LightingEditorWindow(object? owner, LightingEditorStore store, LConnectLocations locations,
        IReadOnlyList<FanControlLcdSensor.TemperatureChoice> temperatures, Action refresh, ILog log, Func<object, object?, object?>? showDialog,
        Func<bool>? confirmDiscard) {
        _store = store;
        _locations = locations;
        _lcdFonts = new Lazy<string[]>(() => store.ReadLcdFonts(log));
        _temperatureChoices = temperatures;
        _refresh = refresh;
        _log = log;
        _german = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de";
        _view = new WpfLightingView(owner, showDialog);
        _view.Choices("Effect", TlRgbMode.All.Select(mode => _german ? mode.German : mode.English).ToArray());
        _view.Choices("Direction", _german ? GermanDirections : EnglishDirections);
        _view.Choices("Sensor", _temperatureChoices);
        _view.Choices("SecondSensor", _temperatureChoices);
        _view.Choices("Design", _german ? GermanDesigns : EnglishDesigns);
        _view.Choices("Rotation", RotationLabels);
        Localize();
        _confirmDiscard = confirmDiscard ?? (() => _view.Confirm(
            T("Discard the unsaved changes?", "Nicht gespeicherte Änderungen verwerfen?"),
            T("Unsaved changes", "Nicht gespeicherte Änderungen")));
        _rgbSettingsAvailable = Run(ReadInventory);
        if (!_rgbSettingsAvailable) {
            _view.Enable("RgbPage", false);
            Status(T("RGB settings could not be read. Check the plugin log and reopen the editor after repairing the files.",
                "Die RGB-Einstellungen konnten nicht gelesen werden. Prüfe das Plugin-Protokoll und öffne den Editor nach der Dateireparatur erneut."));
        }
        ReadLcd();

        _view.On("Group", "SelectionChanged", () => Run(ChangeGroup));
        _view.On("Effect", "SelectionChanged", UpdateEffectControls);
        _view.On("RgbHex", "TextChanged", () => Run(UpdateSwatch));
        _view.On("Palette", "SelectionChanged", () => Run(SelectPalette));
        _view.On("LoadProfile", "Click", () => Run(LoadProfile));
        _view.On("ImportRgb", "Click", () => Run(ImportRgb));
        _view.On("ExportCombined", "Click", () => Run(ExportCombined));
        _view.Enable("ImportWired", !_store.HasWiredLooks && Directory.Exists(_locations.DeviceDirectory));
        _view.On("ImportWired", "Click", () => Run(() => {
            int count = _store.ImportWiredLooks(_locations);
            _view.Enable("ImportWired", false);
            Status(string.Format(CultureInfo.CurrentCulture, T("Wired lighting saved locally for {0} controller(s).",
                "Beleuchtung für {0} kabelgebundene Controller lokal gespeichert."), count));
        }));
        _view.On("ImportCombined", "Click", () => Run(ImportCombined));
        _view.On("SaveSwatch", "Click", () => Run(SaveSwatch));
        _view.On("RemoveSwatch", "Click", () => Run(RemoveSwatch));
        _view.On("UndoSwatch", "Click", () => Run(UndoSwatch));
        _view.On("PickColor", "Click", () => Run(PickColor));
        _view.On("Preview", "Click", () => Run(Preview));
        _view.On("CancelPreview", "Click", () => Run(CancelPreview));
        _view.On("SaveRgb", "Click", () => Run(SaveRgb));
        _view.On("CopyGroup", "Click", () => Run(CopyGroup));
        _view.On("PasteGroup", "Click", () => Run(PasteGroup));
        _view.On("Synchronize", "Checked", () => {
            _view.Visible("SyncSourceFields", true);
            if (!_populating) {
                _view.Index("SyncSource", _group);
            }
        });
        _view.On("Synchronize", "Unchecked", () => _view.Visible("SyncSourceFields", false));
        _view.On("Pixel", "SelectionChanged", ShowPixel);
        _view.On("SetPixel", "Click", () => Run(() => SetPixel(false)));
        _view.On("ClearPixel", "Click", () => Run(() => SetPixel(true)));
        _view.On("DrawRgbFrame", "Click", () => Run(DrawRgbFrame));
        _view.On("FramePosition", "ValueChanged", () => Run(DrawRgbFrame));
        _view.Enable("PasteGroup", false);
        _lcdTimer = WpfLightingView.CreateTimer(TimeSpan.FromMilliseconds(180), () => Run(RefreshLcdPreview));
        foreach (string name in LcdTextFields) {
            _view.On(name, "TextChanged", ScheduleLcdPreview);
        }
        _view.On("Design", "SelectionChanged", () => {
            UpdateLcdSourceControls();
            ScheduleLcdPreview();
        });
        _view.On("Rotation", "SelectionChanged", ScheduleLcdPreview);
        _view.On("Sensor", "SelectionChanged", () => Run(() => {
            if (WpfLightingView.Get(_view.Element("Sensor"), "SelectedItem") is FanControlLcdSensor.TemperatureChoice choice
                && choice.Metric != WirelessLcdMetric.Temperature && ((WirelessLcdDesign)_view.Index("Design")) != WirelessLcdDesign.Pair) {
                _view.Index("Design", (int)WirelessLcdDesign.Numeric);
            }
            ScheduleLcdPreview();
        }));
        _view.On("SecondSensor", "SelectionChanged", ScheduleLcdPreview);
        _view.On("LcdPanel", "SelectionChanged", () => {
            if (!_listingPanels) { Run(ChangeLcdPanel); }
        });
        _view.On("ResetLcdPanel", "Click", () => Run(ResetLcdPanel));
        _view.On("PickLcdPicture", "Click", () => Run(PickLcdPicture));
        _view.On("EditorTabs", "SelectionChanged", () => {
            int selected = _view.Index("EditorTabs");
            if (selected == _editorTab) {
                return;
            }
            _editorTab = selected;
            if (Equals(WpfLightingView.Get(_view.Element("LcdTab"), "IsSelected"), true)) {
                Run(RefreshLcdPanels);
                ScheduleLcdPreview();
            }
            if (Equals(WpfLightingView.Get(_view.Element("DevicesTab"), "IsSelected"), true)) {
                Run(RefreshDevices);
            }
            Run(ShowLiveStatus);
        });
        _view.On("WirelessDevice", "SelectionChanged", () => Run(ShowDevice));
        _view.On("RefreshDevices", "Click", () => Run(RefreshDevices));
        _view.On("OfflineGroup", "SelectionChanged", () => Run(ShowOfflineGroup));
        _view.On("RemoveOfflineGroup", "Click", () => Run(RemoveOfflineGroup));
        _view.On("SaveDeviceLabel", "Click", () => Run(SaveDeviceLabel));
        _view.On("ChangePairing", "Click", () => Run(ChangeWirelessPairing));
        _view.On("SaveRadio", "Click", () => Run(SaveRadio));
        _view.On("IdentifyWireless", "Click", () => Run(IdentifyWireless));
        _view.On("SetupDiscovered", "Click", () => Run(SetupDiscovered));
        _view.On("ApplyRgbTopology", "Click", () => Run(ApplyRgbTopology));
        _view.On("PreviewLcd", "Click", () => Run(PreviewLcd));
        _view.On("SaveLcd", "Click", () => Run(SaveLcd));
        _liveTimer = WpfLightingView.CreateTimer(TimeSpan.FromSeconds(1), () => Run(ShowLiveStatus));
        _view.OnClosing(() => !HasUnsavedChanges() || _confirmDiscard());
        _view.OnClosed(() => {
            WpfLightingView.TimerEnabled(_lcdTimer, false);
            WpfLightingView.TimerEnabled(_liveTimer, false);
            _current = null;
            Run(_store.CancelPreview);
        });
    }

    public static void Open(object? owner, string directory, LConnectLocations locations,
        IReadOnlyList<FanControlLcdSensor.TemperatureChoice> temperatures, Action refresh, ILog log,
        Func<IReadOnlyList<WirelessDeviceOverview>>? wirelessDevices = null, Func<IReadOnlyList<string>>? lcdPanels = null, Func<string, string?>? lcdFirmware = null,
        Func<object, object?, object?>? showDialog = null,
        Func<string?, (DateTime? Frame, DateTime? Sample, bool Off)>? lcdStatus = null, Func<bool>? confirmDiscard = null) {
        if (_current != null) {
            _current._wirelessDevices = wirelessDevices ?? Array.Empty<WirelessDeviceOverview>;
            _current._readPanels = lcdPanels;
            _current._readFirmware = lcdFirmware;
            _current._readLcdStatus = lcdStatus;
            _current._view.Activate();
            return;
        }
        var editor = new LightingEditorWindow(owner, new LightingEditorStore(directory), locations, temperatures, refresh, log, showDialog, confirmDiscard) {
            _wirelessDevices = wirelessDevices ?? Array.Empty<WirelessDeviceOverview>,
            _readPanels = lcdPanels,
            _readFirmware = lcdFirmware,
            _readLcdStatus = lcdStatus,
        };
        editor._view.Show();
        _current = editor;
        editor.Run(editor.ShowLiveStatus);
        WpfLightingView.TimerEnabled(editor._liveTimer, true);
    }

    private void RefreshDevices() {
        var selected = SelectedDevice()?.Device;
        var labels = _rgbSettingsAvailable ? _store.ReadDeviceLabels() : new Dictionary<string, LightingEditorStore.DeviceLabel>();
        var devices = _wirelessDevices();
        var inventory = _rgbSettingsAvailable ? _store.ReadInventory() : null;
        var removed = inventory?.Removed;
        var rows = devices.Where(device => device.Connected || removed?.Exists(group => group.Id == device.Address) != true)
            .Select(device => new DeviceRow(device, labels.TryGetValue(device.Address, out var label) ? label : null))
            .OrderBy(row => row.Label?.Order ?? int.MaxValue).ToList();
        foreach (var sightings in rows.GroupBy(row => row.Device.Address).Where(group => group.Count() > 1)) {
            foreach (var row in sightings) {
                row.ShowController = true;
            }
        }
        _view.Choices("WirelessDevice", rows);
        _view.Index("WirelessDevice", rows.Count == 0 ? -1 : Math.Max(0, rows.FindIndex(row => selected != null && row.Device.Address == selected.Address
            && row.Device.ControllerAddress == selected.ControllerAddress)));
        ShowDevice();
        string? offline = _offlineGroups.ElementAtOrDefault(_view.Index("OfflineGroup"))?.Id;
        _offlineGroups = LightingEditorStore.OfflineGroups(inventory, devices);
        _view.Visible("OfflineGroups", _offlineGroups.Count != 0);
        _view.Choices("OfflineGroup", _offlineGroups.Select((group, index) => labels.TryGetValue(group.Id, out var label) && !string.IsNullOrWhiteSpace(label.Name)
            ? label.Name : GroupTitle(group, index)).ToArray());
        _view.Index("OfflineGroup", _offlineGroups.Select(group => group.Id).ToList().IndexOf(offline ?? string.Empty));
        ShowOfflineGroup();
    }

    private void ShowOfflineGroup() {
        var inventory = _rgbSettingsAvailable ? _store.ReadInventory() : null;
        var group = _offlineGroups.ElementAtOrDefault(_view.Index("OfflineGroup"));
        _view.Enable("RemoveOfflineGroup", LightingEditorStore.CanRemoveOfflineGroup(inventory, group, _wirelessDevices()));
        _view.Text("OfflineGroupHint", inventory?.Locked == true
            ? T("Unlock the device list above before removing an offline group.", "Entsperre oben die Geräteliste, um eine Offline-Gruppe zu entfernen.")
            : T("Select a group while this controller is online. Keep at least one configured group.", "Wähle eine Gruppe aus, während dieser Controller online ist. Mindestens eine konfigurierte Gruppe muss bleiben."));
    }

    private void RemoveOfflineGroup() {
        var group = _offlineGroups.ElementAtOrDefault(_view.Index("OfflineGroup"));
        if (group is null || !_view.Confirm(
            T("Remove the selected offline group from the lighting setup? Its saved name and look can be restored when you adopt the group again.",
              "Die ausgewählte Offline-Gruppe aus der Beleuchtung entfernen? Bei erneuter Übernahme bleiben Name und gespeicherte Beleuchtung verfügbar."),
            T("Remove offline group", "Offline-Gruppe entfernen"))) {
            return;
        }
        CaptureGroup();
        string? current = _groups.ElementAtOrDefault(_group)?.Id;
        _inventory = _store.RemoveOfflineGroup(group.Id, _wirelessDevices(), _log);
        _groups = _inventory.Groups;
        _group = Math.Max(0, _inventory.Groups.FindIndex(item => item.Id == current));
        RefreshGroupTitles();
        ShowGroup(_group);
        RefreshDevices();
        _refresh();
        Status(T("Offline group removed from the lighting setup.", "Offline-Gruppe aus der Beleuchtung entfernt."));
    }

    private void SetupDiscovered() {
        if (SelectedDevice()?.Device.ControllerAddress is not string master) {
            return;
        }
        bool edited = RgbFingerprint() != _savedRgb;
        CaptureGroup(); // Reject invalid draft fields before writing the new inventory.
        var draft = _draft;
        string name = _view.Text("Profile");
        string? selected = _groups.ElementAtOrDefault(_group)?.Id;
        _store.AdoptGroups(master, _wirelessDevices(), _log);
        _populating = true;
        try {
            ReadInventory();
            if (edited) {
                // ReadInventory established the new saved baseline. Merge its new groups into
                // the open draft without activating, persisting or discarding any pending edits.
                foreach (var group in _draft.Groups) {
                    if (!draft.Groups.ContainsKey(group.Key)) { draft.Groups.Add(group.Key, group.Value); }
                }
                _draft = draft;
                _view.Text("Profile", name);
                int index = Math.Max(0, _groups.ToList().FindIndex(group => group.Id == selected));
                _populating = true;
                _view.Index("Group", index);
                ShowGroup(index);
            }
            RefreshDevices();
        } finally {
            _populating = false;
        }
        _refresh();
        Status(T("Detected groups updated. For resized groups, choose a native effect if the previous look was imported.",
            "Erkannte Gruppen aktualisiert. Verwende bei geänderter Lüfterzahl einen nativen Effekt, falls der bisherige Effekt importiert war."));
    }

    private DeviceRow? SelectedDevice() => WpfLightingView.Get(_view.Element("WirelessDevice"), "SelectedItem") as DeviceRow;

    private void ShowDevice() {
        DeviceRow? selected = SelectedDevice();
        _view.Visible("IdentifyWireless", _rgbSettingsAvailable && _store.CanIdentify(selected?.Device));
        _view.Visible("WirelessOwnership", _rgbSettingsAvailable && selected?.Device.Request != null);
        var inventory = _rgbSettingsAvailable ? _store.ReadInventory() : null;
        var candidates = _wirelessDevices();
        _view.Enable("SetupDiscovered", _rgbSettingsAvailable && candidates.Any(d => d.ControllerAddress == selected?.Device.ControllerAddress && d.OwnedByThisController
            && d.VerifiedRoute && d.Connected && d.CanConfigureTlLighting && LightingEditorStore.NeedsInventoryUpdate(inventory, d)));
        bool canConfigure = inventory != null && selected?.Device is { VerifiedRoute: true, OwnedByThisController: true } item
            && item.ControllerAddress == inventory.Master;
        _view.Visible("WirelessRadio", canConfigure);
        if (canConfigure) {
            _view.Text("RadioChannel", inventory!.Channel.ToString(CultureInfo.CurrentCulture)); // canConfigure requires the matching inventory.
            _view.Checked("RadioLock", inventory.Locked);
        }
        _view.Text("WirelessConfirmAddress", string.Empty);
        _view.Enable("SaveDeviceLabel", _rgbSettingsAvailable && selected != null);
        _view.Text("WirelessAlias", selected?.Label?.Name ?? string.Empty);
        _view.Text("WirelessGroup", selected?.Label?.Group ?? string.Empty);
        _view.Text("WirelessOrder", selected?.Label?.Order?.ToString(CultureInfo.CurrentCulture) ?? string.Empty);
        if (selected is null) {
            _view.Text("WirelessDeviceDetails", T("No wireless devices reported yet.", "Noch keine Funkgeräte gemeldet."));
            return;
        }

        WirelessDeviceOverview device = selected.Device;
        _view.Content("ChangePairing", device.Unpaired ? T("Pair device", "Gerät koppeln") : T("Unpair device", "Gerät entkoppeln"));
        string connection = device.Connected ? T("In range", "In Reichweite") : T("Offline", "Offline");
        string pairing = device.Unpaired ? T("Unpaired", "Nicht gekoppelt") : device.OwnedByThisController
            ? T("This controller", "Dieser Controller") : T("Other controller", "Anderer Controller");
        _view.Text("WirelessDeviceDetails", string.Format(CultureInfo.CurrentCulture,
            T("{0} · {1} · {2}\nAddress {3} · Channel {4} · Slot {5} · Fans {6}\nLocal controller {7}",
              "{0} · {1} · {2}\nAdresse {3} · Kanal {4} · Slot {5} · Lüfter {6}\nLokaler Controller {7}"),
            connection, pairing, device.DeviceType, device.Address, device.Channel, device.Receiver, device.FanCount, device.ControllerAddress ?? "—")
            + string.Format(CultureInfo.CurrentCulture, "\nFirmware TX {0} · RX {1}",
                device.TransmitterFirmware?.ToString("X4", CultureInfo.InvariantCulture) ?? "—",
                device.ReceiverFirmware?.ToString("X4", CultureInfo.InvariantCulture) ?? "—") + BindingStatus(device.BindingResult));
    }

    private string BindingStatus(WirelessBinding.Result? result) {
        switch (result) {
            case null: return string.Empty;
            case WirelessBinding.Result.Waiting: return T("\nWaiting for radio readback.", "\nWarte auf Funkbestätigung.");
            case WirelessBinding.Result.Confirmed: return T("\nPairing state confirmed and save command sent.", "\nKopplungsstatus bestätigt und Speicherbefehl gesendet.");
            case WirelessBinding.Result.Timeout: return T("\nNo confirmation before timeout. Refresh to check ownership.", "\nKeine Bestätigung innerhalb der Frist. Zur Statusprüfung aktualisieren.");
            case WirelessBinding.Result.Conflict: return T("\nNo unambiguous free route.", "\nKein eindeutig freier Funkplatz.");
            case WirelessBinding.Result.SaveFailed: return T("\nRadio state confirmed. The save command failed.", "\nFunkstatus bestätigt. Der Speicherbefehl ist fehlgeschlagen.");
            case WirelessBinding.Result.WriteFailed: return T("\nTransfer failed. Refresh to check ownership.", "\nÜbertragung fehlgeschlagen. Zur Statusprüfung aktualisieren.");
            default: return T("\nDevice or controller state changed. Refresh and check the selection.", "\nGeräte- oder Controllerstatus geändert. Ansicht aktualisieren und Auswahl prüfen.");
        }
    }

    private void ChangeWirelessPairing() {
        if (SelectedDevice()?.Device is not WirelessDeviceOverview device || device.Request is null) {
            return;
        }
        if (!string.Equals(_view.Text("WirelessConfirmAddress").Trim(), device.Address, StringComparison.OrdinalIgnoreCase)) {
            Status(T("Enter the selected device's 12-digit hexadecimal address.", "Die zwölfstellige Hex-Adresse des ausgewählten Geräts eingeben."));
            return;
        }
        bool queued = device.Request(device, device.Unpaired);
        _view.Text("WirelessConfirmAddress", string.Empty);
        Status(queued ? T("Request queued. Refresh to see the receiver's result.", "Auftrag eingereiht. Aktualisieren zeigt das Ergebnis des Empfängers.")
            : T("Controller busy or selection expired. Refresh and retry.", "Controller beschäftigt oder Auswahl abgelaufen. Aktualisieren und erneut versuchen."));
    }

    private void SaveRadio() {
        string? master = SelectedDevice()?.Device.ControllerAddress;
        if (master is null) {
            return;
        }
        try {
            int channel = int.Parse(_view.Text("RadioChannel").Trim(), NumberStyles.None, CultureInfo.CurrentCulture);
            if (_store.SaveRadio(master, channel, _view.Checked("RadioLock"), _wirelessDevices(), _log)) {
                _refresh();
            }
            Status(T("Controller settings saved.", "Controller-Einstellungen gespeichert."));
        } finally {
            _inventory = _store.ReadInventory();
            _view.Checked("RadioLock", _inventory?.Locked == true);
            ShowOfflineGroup();
        }
    }

    private void IdentifyWireless() {
        var selected = SelectedDevice()?.Device;
        if (selected != null) {
            Status(_store.Identify(selected, DateTimeOffset.UtcNow)
                ? T("The group shows an identification color for five seconds.", "Die Gruppe zeigt fünf Sekunden lang eine Erkennungsfarbe.")
                : T("Finish the active preview and check the group's saved effect.", "Aktive Vorschau beenden und gespeicherten Gruppeneffekt prüfen."));
        }
    }

    private void SaveDeviceLabel() {
        if (SelectedDevice() is DeviceRow row) {
            string position = _view.Text("WirelessOrder").Trim();
            int? order = position.Length == 0 ? (int?)null : int.Parse(position, NumberStyles.None, CultureInfo.CurrentCulture);
            string name = _view.Text("WirelessAlias").Trim();
            _store.SaveDeviceLabel(row.Device.Address, name, _view.Text("WirelessGroup").Trim(), order);
            RefreshGroupTitles();
            RefreshDevices();
            if (name != (row.Label?.Name ?? string.Empty)) { _refresh(); }
            Status(T("Local device label saved.", "Lokaler Gerätename gespeichert."));
        }
    }

    private sealed class DeviceRow {
        public DeviceRow(WirelessDeviceOverview device, LightingEditorStore.DeviceLabel? label) { Device = device; Label = label; }
        public WirelessDeviceOverview Device { get; }
        public LightingEditorStore.DeviceLabel? Label { get; }
        public bool ShowController { get; set; }
        public override string ToString() {
            string name = string.IsNullOrWhiteSpace(Label?.Name) ? Device.Family + " · " + Device.Address : Label!.Name;
            return ShowController && Device.ControllerAddress != null ? name + " · " + Device.ControllerAddress : name;
        }
    }

    private void ReadInventory() {
        _inventory = _store.ReadInventory();
        _groups = _inventory?.Groups ?? (IReadOnlyList<LightingEditorStore.Group>)Array.Empty<LightingEditorStore.Group>();
        _view.Enable("ImportRgb", _inventory is null);
        RefreshGroupTitles();
        PopulateProfiles();
        _savedRgb = RgbFingerprint();
    }

    private void RefreshGroupTitles() {
        var labels = _store.ReadDeviceLabels();
        string[] options = _groups.Select((group, index) => labels.TryGetValue(group.Id, out var label) && !string.IsNullOrWhiteSpace(label.Name)
            ? label.Name : GroupTitle(group, index)).ToArray();
        int selection = _group;
        int syncSource = _view.Index("SyncSource");
        bool populating = _populating;
        _populating = true;
        _view.Choices("Group", options);
        _view.Choices("SyncSource", options);
        _view.Index("Group", selection);
        _view.Index("SyncSource", syncSource);
        _populating = populating;
    }

    private WirelessDeviceOverview? SelectedRgbDevice() {
        string? master = _inventory?.Master;
        return _groups.ElementAtOrDefault(_group) is LightingEditorStore.Group group
            ? _wirelessDevices().FirstOrDefault(device => device.Address == group.Id && device.OwnedByThisController
                && device.ControllerAddress == master) : null;
    }

    private void ApplyRgbTopology() {
        if (SelectedRgbDevice() is not { Connected: true, VerifiedRoute: true, CanConfigureTlLighting: true } device) {
            return;
        }
        CaptureGroup();
        _inventory = _store.AdoptGroups(_inventory!.Master, _wirelessDevices(), _log, device.Address);
        _groups = _inventory.Groups;
        RefreshGroupTitles();
        ShowGroup(_group);
        _refresh();
        ShowLiveStatus();
        Status(T("Detected layout saved. FanControl is updating the group.", "Erkannter Aufbau gespeichert. FanControl aktualisiert die Gruppe."));
    }

    internal void ShowLiveStatus() {
        if (_editorTab == 0 && _rgbSettingsAvailable) { ShowRgbStatus(); }
        if (_editorTab == 1) { ShowLcdStatus(); }
    }

    private void ShowRgbStatus() {
        var group = _groups.ElementAtOrDefault(_group);
        var device = SelectedRgbDevice();
        bool changed = group != null && device is { Connected: true, VerifiedRoute: true, CanConfigureTlLighting: true }
            && LightingEditorStore.GeometryChanged(group, device);
        _view.Visible("RgbTopology", changed);
        if (changed) {
            string text = group!.Fans == device!.FanCount ? T("Fan types changed in this group.", "Die Lüftertypen dieser Gruppe haben sich geändert.")
                : string.Format(CultureInfo.CurrentCulture,
                    T("Detected fans: {0} · Saved fans: {1}", "Lüfter erkannt: {0} · Lüfter gespeichert: {1}"), device.FanCount, group.Fans);
            bool sameRoute = LightingEditorStore.MatchesRoute(_inventory!, group, device);
            _view.Text("RgbTopologyMessage", sameRoute ? text
                : text + "\n" + T("The receiver slot or channel also changed. Check the group in Devices.", "Auch Funkplatz oder Kanal hat sich geändert. Prüfe die Gruppe im Geräte-Tab."));
            _view.Enable("ApplyRgbTopology", sameRoute);
        }
        string status = string.Empty;
        if (group != null) {
            var state = device?.Lighting ?? WirelessDeviceOverview.LightingState.Offline;
            if (device is { Connected: true } && device.ProfileRevision < _savedRevision) {
                state = WirelessDeviceOverview.LightingState.Waiting;
            }
            status = state switch {
                WirelessDeviceOverview.LightingState.Active => device!.Preview
                    ? T("Preview confirmed by receiver", "Vorschau vom Empfänger bestätigt") : T("Active · confirmed by receiver", "Aktiv · vom Empfänger bestätigt"),
                WirelessDeviceOverview.LightingState.Waiting => T("Waiting for receiver confirmation", "Warte auf Bestätigung vom Empfänger"),
                WirelessDeviceOverview.LightingState.NoReply => T("Receiver did not confirm the effect", "Empfänger hat den Effekt nicht bestätigt"),
                WirelessDeviceOverview.LightingState.Motherboard => T("Lighting controlled by motherboard", "Mainboard steuert die Beleuchtung"),
                WirelessDeviceOverview.LightingState.NoEffect => T("No effect sent by this plugin", "Plugin sendet keinen Effekt"),
                _ => T("Device unavailable", "Gerät nicht erreichbar"),
            };
        }
        _view.Text("RgbDeviceStatus", status);
    }

    private void ShowLcdStatus() {
        var (frame, sample, off) = _readLcdStatus?.Invoke(SelectedPanel) ?? default;
        string status = frame is DateTime sent && (!_waitForLcdSince.HasValue || sent >= _waitForLcdSince.Value)
            ? off ? T("Display off command sent", "Befehl zum Ausschalten gesendet") : T("Frame sent to display", "Bild ans Display gesendet")
            : _waitForLcdSince.HasValue ? T("Waiting for the display", "Warte auf das Display") : T("No display confirmation yet", "Noch keine Rückmeldung vom Display");
        if (sample is DateTime value) {
            long seconds = Math.Max(0, (long)(DateTime.UtcNow - value).TotalSeconds);
            status += "\n" + string.Format(CultureInfo.CurrentCulture, T("Last valid sensor value {0} s ago", "Letzter gültiger Sensorwert vor {0} s"), seconds);
        }
        _view.Text("LcdDeviceStatus", status);
    }

    private void ImportRgb() {
        _ = LightingEditorImport.Import(_locations, _store, _log);
        _populating = true;
        try {
            ReadInventory();
        } finally {
            _populating = false;
        }
        _refresh();
        Status(T("Saved L-Connect lighting imported.", "Gespeicherte Beleuchtung aus L-Connect importiert."));
    }

    private string GroupTitle(LightingEditorStore.Group group, int index) {
        string? label = group.Name;
        if (string.IsNullOrWhiteSpace(label) || label!.IndexOf(group.Id, StringComparison.OrdinalIgnoreCase) >= 0) {
            return string.Format(CultureInfo.CurrentCulture, T("Group {0} · {1} fans", "Gruppe {0} · {1} Lüfter"), index + 1, group.Fans);
        }
        return label!; // A missing label takes the localized fallback above.
    }

    private void PopulateProfiles() {
        LightingEditorStore.Profiles? profiles = _store.ReadProfiles();
        _view.Choices("Profile", profiles?.Entries.Keys.ToArray() ?? Array.Empty<string>());
        PopulatePalette(profiles?.Palette);
        if (profiles != null && profiles.Entries.TryGetValue(profiles.Active, out LightingEditorStore.Scene? active)) {
            _draft = active.Copy();
            _view.Text("Profile", profiles.Active);
        }
        foreach (LightingEditorStore.Group group in _groups) {
            if (!_draft.Groups.ContainsKey(group.Id)) {
                _draft.Groups.Add(group.Id, new LightingEditorStore.Lamp {
                    Effect = group.Original is null ? "keep" : "imported",
                    Color = "#FFFFFF",
                });
            }
        }
        _view.Enable("RgbFields", _groups.Count > 0);
        if (_groups.Count == 0) {
            Status(T("No editable wireless RGB groups are recorded.", "Keine bearbeitbaren Wireless-RGB-Gruppen erfasst."));
        } else {
            _view.Index("Group", 0);
            ShowGroup(0);
        }
    }

    private void ChangeGroup() {
        if (_populating) {
            return;
        }
        int next = _view.Index("Group");
        try {
            CaptureGroup();
        } catch (FormatException) {
            _populating = true;
            _view.Index("Group", _group);
            _populating = false;
            throw;
        }
        ShowGroup(next);
        ShowLiveStatus();
    }

    private void ShowGroup(int index) {
        if (_groups.ElementAtOrDefault(index) is null) {
            _group = -1;
            return;
        }
        _populating = true;
        _group = index;
        var lamp = _draft.Groups[_groups[index].Id];
        _view.Index("Effect", Math.Max(0, Array.IndexOf(Effects, lamp.Effect)));
        _view.Index("Direction", lamp.Reverse ? 1 : 0);
        _view.Text("RgbHex", lamp.Color ?? "#FFFFFF");
        _view.Text("RgbSecondaryHex", lamp.Secondary ?? "#FFFFFF");
        _view.Text("RgbBrightness", Number(lamp.Brightness));
        _view.Text("Speed", Number(lamp.Speed));
        _view.Checked("Synchronize", _draft.Synchronized);
        _view.Visible("SyncSourceFields", _draft.Synchronized);
        _view.Index("SyncSource", _draft.Synchronized ? _groups.ToList().FindIndex(group => group.Id == _draft.Leader) : _group);
        _view.Choices("Pixel", Enumerable.Range(0, _groups[index].Fans * TlRgbEffect.LedsPerFan).Select(i =>
            string.Format(CultureInfo.CurrentCulture, T("Fan {0} · {1} · LED {2}", "Lüfter {0} · {1} · LED {2}"),
                i / TlRgbEffect.LedsPerFan + 1, i % TlRgbEffect.LedsPerFan < 13 ? "A" : "B", i % 13 + 1)).ToArray());
        _view.Index("Pixel", 0);
        _populating = false;
        ShowPixel();
        UpdateSwatch();
        UpdateEffectControls();
    }

    private void UpdateEffectControls() {
        int selected = _view.Index("Effect");
        var mode = selected < 0 ? null : TlRgbMode.All[selected];
        _view.Enable("RgbAccent", mode?.SecondColor == true);
        _view.Enable("PixelEditor", mode?.Id == "pixels");
        _view.Enable("Speed", mode?.Animated == true);
        _view.Enable("Direction", mode?.Direction == true);
        _view.Enable("RgbFramePreview", mode?.Native == true);
        _view.Enable("FramePosition", mode?.Animated == true);
        WpfLightingView.Set(_view.Element("RgbImage"), "Source", null);
    }

    private void DrawRgbFrame() {
        if (_group < 0) {
            return;
        }
        CaptureGroup();
        var lamp = _draft.Groups[_groups[_group].Id];
        var mode = TlRgbMode.All[_view.Index("Effect")];
        int color = LightingColor.Parse(_view.Text("RgbHex"));
        var pixels = lamp.Pixels?.Select(value => value.Length == 0 ? (int?)null : LightingColor.Parse(value)).ToArray();
        double frame = (double)WpfLightingView.Get(_view.Element("FramePosition"), "Value")!;
        _view.RgbFrame(TlRgbEffect.Preview(mode, color, lamp.Secondary == null ? color : LightingColor.Parse(lamp.Secondary),
            lamp.Brightness, lamp.Reverse, _groups[_group].Fans, pixels, (int)frame));
    }

    private void ShowPixel() {
        int index = _view.Index("Pixel");
        if (!_populating && _group >= 0 && index >= 0) {
            var colors = _draft.Groups[_groups[_group].Id].Pixels;
            string? color = colors != null && index < colors.Count ? colors[index] : null;
            _view.Text("PixelHex", string.IsNullOrEmpty(color) ? _view.Text("RgbHex") : color!);
        }
    }

    private void SetPixel(bool clear) {
        int index = _view.Index("Pixel");
        if (index < 0) {
            return;
        }
        var lamp = _draft.Groups[_groups[_group].Id];
        string color = clear ? string.Empty : LightingColor.Format(LightingColor.Parse(_view.Text("PixelHex")));
        var colors = lamp.Pixels ?? new List<string>();
        while (colors.Count <= index) {
            colors.Add(string.Empty);
        }
        colors[index] = color;
        int last = colors.FindLastIndex(value => value.Length > 0);
        lamp.Pixels = last < 0 ? null : colors.GetRange(0, last + 1);
        ShowPixel();
    }

    private void CaptureGroup() {
        if (_group < 0) {
            return;
        }
        int selected = _view.Index("Effect");
        if (selected < 0) {
            throw new FormatException(T("Choose an RGB effect.", "Wähle einen RGB-Effekt."));
        }
        string id = _groups[_group].Id;
        var lamp = _draft.Groups[id];
        string color = LightingColor.Format(LightingColor.Parse(_view.Text("RgbHex")));
        string effect = Effects[selected];
        if (effect == "imported" && _groups[_group].Original is null) {
            throw new FormatException(T("This group has no imported effect.", "Für diese Gruppe ist kein importierter Effekt vorhanden."));
        }
        lamp.Color = color;
        if (TlRgbMode.All[selected].SecondColor) {
            lamp.Secondary = LightingColor.Format(LightingColor.Parse(_view.Text("RgbSecondaryHex")));
        }
        lamp.Effect = effect;
        lamp.Brightness = Percent("RgbBrightness");
        lamp.Speed = Percent("Speed");
        lamp.Reverse = _view.Index("Direction") == 1;
        _draft.Synchronized = _view.Checked("Synchronize");
        _draft.Leader = _draft.Synchronized ? _groups.ElementAtOrDefault(_view.Index("SyncSource"))?.Id : null;
    }

    private void CopyGroup() {
        CaptureGroup();
        var lamp = _draft.Groups[_groups[_group].Id];
        if (lamp.Effect == "imported" || lamp.Effect == "keep") {
            throw new FormatException(T("Select a native effect before copying.", "Wähle vor dem Kopieren einen nativen Effekt."));
        }
        _copiedGroup = lamp.Copy();
        _view.Enable("PasteGroup", true);
        Status(T("Group settings copied.", "Gruppeneinstellungen kopiert."));
    }

    private void PasteGroup() {
        if (_group >= 0 && _copiedGroup is not null) {
            _draft.Groups[_groups[_group].Id] = _copiedGroup.Copy();
            ShowGroup(_group);
            Status(T("Group settings pasted. Save or preview to apply them.", "Gruppeneinstellungen eingefügt. Wähle Speichern oder Vorschau."));
        }
    }

    private void UpdateSwatch() {
        if (LightingColor.TryParse(_view.Text("RgbHex"), out int value)) {
            string hex = LightingColor.Format(value);
            _view.Swatch(hex);
            // Editing a color in an imported animation means switching to a native effect.
            int effect = _view.Index("Effect");
            if (!_populating && _group >= 0 && effect >= 0 && (Effects[effect] == "imported" || Effects[effect] == "keep")
                && !string.Equals(hex, _draft.Groups[_groups[_group].Id].Color ?? "#FFFFFF", StringComparison.OrdinalIgnoreCase)) {
                _view.Index("Effect", 2);
            }
        }
    }

    private void LoadProfile() {
        string name = _view.Text("Profile").Trim();
        LightingEditorStore.Profiles? profiles = _store.ReadProfiles();
        if (profiles is null || !profiles.Entries.TryGetValue(name, out LightingEditorStore.Scene? profile)) {
            throw new FormatException(T("Choose a saved profile.", "Wähle ein gespeichertes Profil."));
        }
        _draft = profile.Copy();
        foreach (LightingEditorStore.Group group in _groups) {
            if (!_draft.Groups.ContainsKey(group.Id)) {
                _draft.Groups.Add(group.Id, new LightingEditorStore.Lamp { Effect = group.Original is null ? "keep" : "imported", Color = "#FFFFFF" });
            }
        }
        CancelPreview();
        ShowGroup(_group);
    }

    private void ExportCombined() {
        PrepareScene();
        var lcd = CaptureLcd(preview: true);
        var picture = lcd.PictureId is string id ? _picture ?? _store.ReadPicture(id) : null;
        var profile = LightingPortableProfile.Capture(_groups, _draft, lcd, picture);
        if (_view.ChooseProfilePath(save: true) is string path) {
            profile.Save(path);
            Status(T("RGB and LCD appearance exported. Imported looks stay local.", "RGB und LCD-Design exportiert. Importierte Looks bleiben lokal."));
        }
    }

    private void ImportCombined() {
        if (_view.ChooseProfilePath(save: false) is string path) {
            var imported = LightingPortableProfile.Read(path).Restore(_groups, _draft);
            _draft = imported.Scene;
            if (_draft.Leader is string leader) {
                int index = _groups.ToList().FindIndex(group => group.Id == leader);
                _populating = true;
                _view.Index("Group", index);
                _populating = false;
                _group = index;
            }
            ShowGroup(_group);
            _picture = imported.Picture;
            _pictureId = _picture is null ? null : WirelessLcdPicture.Id(_picture);
            _view.Text("LcdSecondLabel", imported.SecondLabel);
            _view.Text("LcdHex", imported.Color is int color ? LightingColor.Format(color) : string.Empty);
            _view.Text("LcdBrightness", Number(imported.Appearance.Brightness));
            _view.Text("LcdLabel", imported.Appearance.Label);
            _view.Index("Design", (int)imported.Appearance.Design);
            _view.Index("Rotation", Array.IndexOf(Rotations, imported.Appearance.Rotation));
            Status(T("Profile opened by group order. Review both tabs and save the settings you want to apply.",
                "Profil nach Gruppenreihenfolge geöffnet. Prüfe beide Tabs und speichere die gewünschten Einstellungen."));
        }
    }

    private void SaveSwatch() {
        PopulatePalette(_store.SaveSwatch(_view.Text("RgbHex")));
        _view.Index("Palette", 0);
        Status(T("Color saved to the palette.", "Farbe in der Palette gespeichert."));
    }

    private void PopulatePalette(List<string>? colors) {
        bool hasColors = colors is { Count: > 0 };
        _view.Choices("Palette", colors?.Select(hex => new PaletteColor(hex)).ToArray() ?? Array.Empty<PaletteColor>());
        _view.Enable("Palette", hasColors);
        _view.Enable("RemoveSwatch", false);
        _view.Text("PaletteHint", hasColors ? T("Choose a saved color", "Gespeicherte Farbe wählen")
            : T("No saved colors yet", "Noch keine gespeicherten Farben"));
    }

    private void SelectPalette() {
        var color = WpfLightingView.Get(_view.Element("Palette"), "SelectedItem") as PaletteColor;
        _view.Enable("RemoveSwatch", color != null);
        if (color != null) {
            _view.Text("RgbHex", color.Hex);
        }
    }

    private void RemoveSwatch() {
        if (WpfLightingView.Get(_view.Element("Palette"), "SelectedItem") is PaletteColor color) {
            PopulatePalette(_store.RemoveSwatch(color.Hex));
            _removedSwatch = color.Hex;
            _view.Visible("UndoSwatch", true);
            Status(T("Color removed from the palette.", "Farbe aus der Palette entfernt."));
        }
    }

    private void UndoSwatch() {
        if (_removedSwatch is string hex) {
            PopulatePalette(_store.SaveSwatch(hex));
            _removedSwatch = null;
            _view.Visible("UndoSwatch", false);
            Status(T("Color restored to the palette.", "Farbe in der Palette wiederhergestellt."));
        }
    }

    private sealed class PaletteColor {
        internal PaletteColor(string hex) {
            Hex = hex;
            Color = WpfLightingView.Brush(hex);
        }

        public string Hex { get; }
        public object Color { get; }
        public override string ToString() => Hex;
    }

    private void PickColor() {
        var palette = _store.ReadProfiles()?.Palette;
        int[] colors = palette?.Take(16).Select(color => ToWindowsColor(LightingColor.Parse(color))).ToArray() ?? Array.Empty<int>();
        if (_view.ChooseColor(colors) is int rgb) {
            _view.Text("RgbHex", LightingColor.Format(rgb));
            SaveSwatch();
        }
    }

    private static int ToWindowsColor(int rgb) => ((rgb & 255) << 16) | (rgb & 0xFF00) | ((rgb >> 16) & 255);

    private void Preview() {
        PrepareScene();
        _store.Preview(_draft, DateTimeOffset.UtcNow);
        Status(T("Live preview active. Cancel to restore the saved profile.", "Live-Vorschau aktiv. Abbrechen stellt das gespeicherte Profil wieder her."));
    }

    private void CancelPreview() {
        _store.CancelPreview();
        Status(T("Preview canceled. Returning to the saved profile.", "Vorschau beendet. Das gespeicherte Profil wird wieder angewendet."));
    }

    private void PrepareScene() {
        CaptureGroup();
        if (_draft.Synchronized) {
            if (_draft.Leader is not string id || !_draft.Groups.TryGetValue(id, out var source)
                || source.Effect == "imported" || source.Effect == "keep") {
                throw new FormatException(T("Choose a native effect for synchronization.", "Wähle einen nativen Effekt für die Synchronisierung."));
            }
        }
    }

    private void SaveRgb() {
        PrepareScene();
        string name = _view.Text("Profile").Trim();
        var saved = _store.SaveProfile(name, _draft);
        _view.Choices("Profile", saved.Entries.Keys.ToArray());
        _view.Text("Profile", name);
        _savedRevision = _store.ProfileRevision;
        _savedRgb = RgbFingerprint();
        ShowLiveStatus();
        Status(T("RGB profile saved. The group status shows the receiver's response.", "RGB-Profil gespeichert. Der Gruppenstatus zeigt die Rückmeldung des Empfängers."));
    }

    private string? SelectedPanel => _lcdPanels.ElementAtOrDefault(_view.Index("LcdPanel") - 1);

    private void RefreshLcdPanels() {
        string[] panels = (_readPanels?.Invoke() ?? Array.Empty<string>()).Concat(_store.SavedLcdPanels())
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray();
        if (_view.Index("LcdPanel") >= 0 && _lcdPanels.SequenceEqual(panels, StringComparer.OrdinalIgnoreCase)) {
            ShowFirmware();
            return;
        }
        string? selected = SelectedPanel;
        if (selected != null && !panels.Contains(selected) && LcdFingerprint() != _savedLcd && !_confirmDiscard()) {
            // Keep the editable target when a panel disappears while its draft is on screen.
            return;
        }
        _listingPanels = true;
        try {
            _lcdPanels = panels;
            _view.Choices("LcdPanel", new[] { T("Default for all panels", "Standard für alle Displays") }
                .Concat(panels.Select(id => "TL Wireless LCD · " + id.Substring(0, 8))).ToArray());
            _view.Index("LcdPanel", selected is null ? 0 : Array.IndexOf(panels, selected) + 1);
        } finally {
            _listingPanels = false;
        }
        if (selected != SelectedPanel) { ReadLcd(); }
    }

    private void ResetLcdPanel() {
        if (SelectedPanel is string id) {
            _store.ResetLcdPanel(id);
            ReadLcd();
            _refresh();
            Status(T("Panel now uses the default settings.", "Das Display verwendet jetzt die Standardeinstellungen."));
        }
    }

    private void ShowFirmware() {
        string? version = SelectedPanel is string id ? _readFirmware?.Invoke(id) : null;
        _view.Text("LcdFirmware", version is null ? string.Empty : "Firmware · " + version);
        _view.Visible("LcdFirmware", version != null);
    }

    private void ReadLcd() {
        _loadedPanel = SelectedPanel;
        ShowFirmware();
        WirelessLcdSettings? settings = null;
        try {
            settings = _store.ReadLcd(SelectedPanel);
            _view.Enable("ResetLcdPanel", SelectedPanel != null && settings != null);
            if (settings is null && SelectedPanel != null) {
                settings = _store.ReadLcd();
            }
        } catch (Exception ex) when (ex is InvalidDataException || ex is FormatException) {
            _log.Write("Lighting editor rejected the saved LCD settings: " + ex.Message);
            Status(T("The saved LCD settings are invalid. Choose a temperature source and save again.",
                "Die gespeicherten LCD-Einstellungen sind ungültig. Wähle eine Temperaturquelle und speichere erneut."));
        }
        WirelessLcdAppearance appearance = settings?.Appearance ?? WirelessLcdAppearance.Default;
        _pictureId = settings?.PictureId;
        _picture = null;
        _selectedLcd = settings;
        SetSensorChoice("Sensor", settings?.SensorId, settings?.Metric);
        SetSensorChoice("SecondSensor", settings?.SecondSensor, settings?.SecondMetric);
        _view.Text("LcdSecondLabel", settings?.SecondLabel ?? "GPU");
        _view.Text("LcdBacklight", settings?.Backlight?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
        _view.Text("LcdHex", settings?.Argb is int color ? LightingColor.Format(color) : string.Empty);
        _view.Text("LcdBrightness", Number(appearance.Brightness));
        _view.Text("LcdLabel", appearance.Label);
        _view.Index("Design", (int)appearance.Design);
        _view.Index("Rotation", Array.IndexOf(Rotations, appearance.Rotation));
        UpdateLcdSourceControls();
        _savedLcd = LcdFingerprint();
    }

    private void ChangeLcdPanel() {
        if (LcdFingerprint() != _savedLcd && !_confirmDiscard()) {
            _listingPanels = true;
            try {
                _view.Index("LcdPanel", Array.IndexOf(_lcdPanels, _loadedPanel) + 1);
            } finally {
                _listingPanels = false;
            }
            return;
        }
        ReadLcd();
    }

    private void SetSensorChoice(string field, string? id, WirelessLcdMetric? metric) {
        var selected = _temperatureChoices.FirstOrDefault(choice => choice.Metric == metric && string.Equals(choice.Id, id, StringComparison.OrdinalIgnoreCase));
        _view.Index(field, -1);
        if (selected is null) {
            _view.Text(field, id ?? string.Empty);
        } else {
            WpfLightingView.Set(_view.Element(field), "SelectedItem", selected);
        }
    }

    private void UpdateLcdSourceControls() {
        bool showsClock = _view.Index("Design") == (int)WirelessLcdDesign.Clock;
        bool picture = _view.Index("Design") == (int)WirelessLcdDesign.Picture;
        _view.Visible("PickLcdPicture", picture);
        _view.Enable("Sensor", !showsClock && !picture);
        _view.Enable("LcdLabel", !picture);
        _view.Enable("LcdHex", !picture);
        bool pair = _view.Index("Design") == (int)WirelessLcdDesign.Pair;
        _view.Visible("SecondReading", pair);
        _view.Text("LcdSampleLabel", showsClock ? T("Local date and time", "Lokales Datum und Uhrzeit")
            : picture ? T("Picture preview", "Bildvorschau") : T("Sample readings", "Beispielwerte"));
    }

    private WirelessLcdSettings CaptureLcd(bool preview = false) {
        string color = _view.Text("LcdHex");
        int? argb = string.IsNullOrWhiteSpace(color) ? (int?)null : unchecked((int)0xFF000000) | LightingColor.Parse(color);
        int index = Math.Max(0, _view.Index("Rotation"));
        var first = ReadChoice("Sensor", _selectedLcd?.SensorId, _selectedLcd?.Metric);
        string sensor = preview && first.Id.Length == 0 ? "preview" : first.Id;
        var second = ReadChoice("SecondSensor", _selectedLcd?.SecondSensor, _selectedLcd?.SecondMetric);
        var design = (WirelessLcdDesign)Math.Max(0, _view.Index("Design"));
        if ((design == WirelessLcdDesign.Clock || design == WirelessLcdDesign.Picture) && string.IsNullOrWhiteSpace(sensor)) {
            sensor = design.ToString().ToLowerInvariant();
        }
        return new WirelessLcdSettings(sensor, argb,
            new WirelessLcdAppearance(Percent("LcdBrightness"), Rotations[index], design, _view.Text("LcdLabel").Trim()), first.Metric,
            design == WirelessLcdDesign.Pair ? preview && second.Id.Length == 0 ? "preview" : second.Id : null,
            second.Metric, _view.Text("LcdSecondLabel").Trim(),
            string.IsNullOrWhiteSpace(_view.Text("LcdBacklight")) ? (int?)null : Percent("LcdBacklight"), design == WirelessLcdDesign.Picture ? _pictureId : null);

        FanControlLcdSensor.TemperatureChoice ReadChoice(string field, string? oldId, WirelessLcdMetric? oldMetric) {
            string text = _view.Text(field).Trim();
            var byLabel = _temperatureChoices.FirstOrDefault(choice => string.Equals(choice.Label, text, StringComparison.Ordinal));
            if (byLabel != null) { return byLabel; }
            var matches = _temperatureChoices.Where(choice => string.Equals(choice.Id, text, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 1) {
                throw new FormatException(T("Several types use that ID. Choose the named sensor from the list.",
                    "Mehrere Sensortypen verwenden diese ID. Wähle den benannten Sensor aus der Liste."));
            }
            return matches.FirstOrDefault() ?? new FanControlLcdSensor.TemperatureChoice(text, text,
                string.Equals(text, oldId, StringComparison.OrdinalIgnoreCase) ? oldMetric.GetValueOrDefault() : WirelessLcdMetric.Temperature);
        }
    }

    private void PreviewLcd() {
        var settings = CaptureLcd(preview: true);
        DrawLcdPreview(settings);
        Status(settings.Appearance.Design == WirelessLcdDesign.Clock ? T("Local date and time preview.", "Vorschau von lokalem Datum und Uhrzeit.")
            : settings.Appearance.Design == WirelessLcdDesign.Picture ? T("Picture preview.", "Bildvorschau.")
            : T("LCD preview uses sample readings.", "LCD-Vorschau mit Beispielwerten."));
    }

    private void PickLcdPicture() {
        if (_view.ChooseFile(false, "JPEG, PNG|*.jpg;*.jpeg;*.png", ".jpg") is string path) {
            byte[] source = WirelessLcdPicture.Read(path, WirelessLcdPicture.MaxInputBytes);
            _picture = WindowsLcdGaugeRenderer.RenderPicture(source, WirelessLcdAppearance.Default);
            _pictureId = WirelessLcdPicture.Id(_picture);
            PreviewLcd();
        }
    }

    private void DrawLcdPreview(WirelessLcdSettings settings) {
        if (settings.Appearance.Design == WirelessLcdDesign.Picture && settings.PictureId is string id) {
            _picture ??= _store.ReadPicture(id);
            _view.PreviewImage(WindowsLcdGaugeRenderer.RenderPicture(_picture, settings.Appearance));
        } else {
            _view.PreviewImage(WindowsLcdGaugeRenderer.RenderAppearance(52, settings.Argb, null, settings.Appearance, DateTime.Now,
                settings.Metric, 63, settings.SecondMetric, settings.SecondLabel, _lcdFonts.Value));
        }
    }

    private void ScheduleLcdPreview() {
        WpfLightingView.TimerEnabled(_lcdTimer, false);
        WpfLightingView.TimerEnabled(_lcdTimer, true);
    }

    private void RefreshLcdPreview() {
        WpfLightingView.TimerEnabled(_lcdTimer, false);
        try {
            var settings = CaptureLcd(preview: true);
            DrawLcdPreview(settings);
        } catch (ArgumentException) {
            // Leave the last valid image visible while the user edits a field.
        } catch (FormatException) { }
    }

    private void SaveLcd() {
        _selectedLcd = CaptureLcd();
        if (_selectedLcd.Appearance.Design == WirelessLcdDesign.Picture && _picture != null) {
            _ = _store.SavePicture(_picture);
        }
        if (_store.SaveLcd(_selectedLcd, SelectedPanel)) {
            _view.Enable("ResetLcdPanel", SelectedPanel != null);
            _waitForLcdSince = DateTime.UtcNow;
            _refresh();
        }
        _savedLcd = LcdFingerprint();
        ShowLiveStatus();
        Status(T("LCD settings saved.", "LCD-Einstellungen gespeichert."));
    }

    private string LcdFingerprint() => string.Join("\0", LcdDraftFields.Select(_view.Text))
        + "\0" + _view.Index("Design") + "\0" + _view.Index("Rotation") + "\0" + _pictureId;

    private string RgbFingerprint() {
        LightingEditorStore.Scene original = _draft;
        try {
            _draft = original.Copy();
            CaptureGroup();
            return Convert.ToBase64String(LightingEditorStore.Serialize(_draft)) + "\0" + _view.Text("Profile");
        } catch (FormatException) {
            return "invalid\0" + string.Join("\0", _view.Text("RgbHex"), _view.Text("RgbSecondaryHex"), _view.Text("RgbBrightness"),
                _view.Text("Speed"), _view.Text("Profile")) + "\0" + _view.Index("Effect");
        } finally {
            _draft = original;
        }
    }

    private bool HasUnsavedChanges() => (_rgbSettingsAvailable && RgbFingerprint() != _savedRgb) || LcdFingerprint() != _savedLcd;

    private int Percent(string name) {
        if (!int.TryParse(_view.Text(name), NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value > 100) {
            throw new FormatException(T("Use a whole percentage from 0 to 100.", "Gib einen ganzzahligen Prozentwert von 0 bis 100 ein."));
        }
        return value;
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
    private string T(string english, string german) => _german ? german : english;
    private void Status(string status) => _view.Text("Status", status);

    private bool Run(Action action) {
        try {
            action();
            return true;
        }
#pragma warning disable CA1031 // A settings or desktop failure must stay inside this optional editor.
        catch (Exception ex) {
            string message = (ex.InnerException ?? ex).Message;
            _log.Write("Lighting editor: " + message);
            Status(message);
            return false;
        }
#pragma warning restore CA1031
    }

    private void Localize() {
        if (!_german) {
            return;
        }
        _view.Text("ProfileLabel", "Profil");
        _view.Text("GroupLabel", "Lüftergruppe");
        _view.Text("EffectLabel", "Effekt");
        _view.Text("DirectionLabel", "Richtung");
        _view.Text("ColorLabel", "Farbe · #RRGGBB");
        _view.Text("RgbSecondaryLabel", "Zweite Farbe · #RRGGBB");
        _view.Text("PixelLabel", "Einzelne LED");
        _view.Content("SetPixel", "LED setzen");
        _view.Content("ClearPixel", "Grundfarbe verwenden");
        _view.Content("DrawRgbFrame", "Einzelbild anzeigen");
        _view.Content("CopyGroup", "Gruppe kopieren");
        _view.Content("PasteGroup", "In Gruppe einfügen");
        _view.Text("PaletteLabel", "Gespeicherte Farben");
        _view.Text("BrightnessLabel", "Helligkeit (%)");
        _view.Text("SpeedLabel", "Tempo (%)");
        _view.Text("LcdPanelLabel", "Display");
        _view.Content("ResetLcdPanel", "Standard übernehmen");
        _view.Content("PickLcdPicture", "Bild auswählen");
        _view.Text("SensorLabel", "Sensorquelle");
        _view.Text("SecondSensorLabel", "Zweite Sensorquelle");
        _view.Text("SecondCaptionLabel", "Zweite Beschriftung");
        _view.Text("BacklightLabel", "Hintergrundlicht (%, 0 = aus, leer = beibehalten)");
        _view.Text("LcdLabelLabel", "Anzeigenbeschriftung");
        _view.Text("LcdColorLabel", "Farbe · #RRGGBB");
        _view.Text("LcdBrightnessLabel", "Bildhelligkeit (%)");
        _view.Text("DesignLabel", "Anzeigedesign");
        _view.Text("RotationLabel", "Ausrichtung");
        _view.Content("LoadProfile", "Öffnen");
        _view.Content("ImportRgb", "L-Connect importieren");
        _view.Content("ExportCombined", "RGB + LCD exportieren");
        _view.Content("ImportCombined", "RGB + LCD öffnen");
        _view.Content("ImportWired", "Kabelgebundene Beleuchtung importieren");
        _view.Content("PickColor", "Farbe wählen");
        _view.Content("SaveSwatch", "Farbe speichern");
        _view.Content("RemoveSwatch", "Farbe entfernen");
        _view.Content("UndoSwatch", "Entfernen rückgängig machen");
        _view.Content("ApplyRgbTopology", "Aufbau übernehmen");
        _view.Content("Synchronize", "Alle Gruppen synchronisieren");
        _view.Text("SyncSourceLabel", "Quelle für die Synchronisierung");
        _view.Content("Preview", "Live-Vorschau");
        _view.Content("CancelPreview", "Vorschau abbrechen");
        _view.Content("SaveRgb", "Speichern und aktivieren");
        _view.Content("PreviewLcd", "Vorschau aktualisieren");
        _view.Content("SaveLcd", "LCD speichern");
        _view.Text("LcdPreviewLabel", "Anzeigevorschau");
        _view.Text("LcdSampleLabel", "Beispieltemperatur · 52 °C");
        _view.Text("CommunityNotice", "Inoffizielles Community-Plugin");
        WpfLightingView.Set(_view.Element("DevicesTab"), "Header", "Geräte");
        _view.Text("DeviceInstructions", "Verbinde den Funkdongle und versorge die Lüfter mit Strom. Wähle Aktualisieren, um die Geräte in Reichweite anzuzeigen.");
        _view.Text("WirelessDeviceLabel", "Erkannte Funkgeräte");
        _view.Text("WirelessAliasLabel", "Anzeigename");
        _view.Text("WirelessGroupLabel", "Lokale Anzeigegruppe");
        _view.Content("RefreshDevices", "Aktualisieren");
        _view.Text("OfflineGroupsLabel", "Gespeicherte Offline-Gruppen");
        _view.Content("RemoveOfflineGroup", "Offline-Gruppe entfernen");
        _view.Text("WirelessConfirmLabel", "Zum Ändern der Kopplung die Geräteadresse oben eingeben. Entkoppeln beendet die FanControl-Steuerung dieser Gruppe.");
        _view.Text("WirelessOrderLabel", "Anzeigeposition (1–999, optional)");
        _view.Text("RadioChannelLabel", "Funkkanal des Controllers (1–39)");
        _view.Content("RadioLock", "Konfigurierte Geräteliste sperren");
        _view.Text("RadioLockHint", "Zum Sperren müssen Funkplatz und Lüfterzahl aller gekoppelten Gruppen stimmen. Den Aufbau bekannter Gruppen kannst du im RGB-Tab weiterhin übernehmen.");
        _view.Content("SaveRadio", "Controller-Einstellungen übernehmen");
        _view.Content("IdentifyWireless", "Gruppe identifizieren");
        _view.Content("SaveDeviceLabel", "Name und Gruppe speichern");
        _view.Content("SetupDiscovered", "Erkannte TL-Gruppen übernehmen");
    }
}
#endif
