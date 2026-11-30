#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;

namespace FanControl.LianLi.Plugin;

/// <summary>Migrates a saved TL Wireless topology and rendered scenes without starting L-Connect.</summary>
internal static class LightingEditorImport {
    public static int Import(LConnectLocations locations, LightingEditorStore store, ILog log) {
        string lockPath = Path.Combine(locations.WirelessDirectory, LConnectWirelessConfiguration.LockedDevicesFileName);
        string text = LConnectWirelessConfiguration.ReadLocalText(lockPath, LConnectWirelessConfiguration.MaxLockedDevicesDocument);
        JsonValue list = JsonValue.Parse(text);
        IReadOnlyList<JsonValue> entries = list.IsArray ? list.Elements : list.Member("$values")?.Elements ?? Array.Empty<JsonValue>();
        if (entries.Count == 0 || entries.Count > 13 || entries[0].Member("MasterMacStr")?.AsString() is not string address) {
            throw new FormatException("A saved L-Connect wireless group list is required.");
        }

        string master = LConnectWirelessConfiguration.NormaliseAddress(address);
        var devices = LConnectWirelessConfiguration.ParseLockedEntries(entries);
        var source = new LConnectWirelessConfiguration(locations.WirelessDirectory, locations.DeviceDirectory,
            locations.WirelessPumpSettingPath, locations.WirelessFanScreenSettingPath, true, log);
        var inventory = new LightingEditorStore.Inventory { Master = master, Channel = devices[0].Record.Channel, Locked = true };
        var styles = new Dictionary<string, LightingEditorStore.Lamp>(StringComparer.Ordinal);
        for (int index = 0; index < devices.Count; index++) {
            WirelessLockedDevice device = devices[index];
            WirelessDeviceRecord record = device.Record;
            if (record.Kind != WirelessDeviceKind.FanGroup || WirelessDeviceRecord.FormatMac(record.MasterMac) != master
                || record.Channel != inventory.Channel || record.FanCount == 0
                || record.FanTypes.Take(record.FanCount).Any(type => WirelessProtocol.FamilyOf(type) != WirelessFanFamily.TlV2)) {
                throw new FormatException("This importer requires TL Wireless groups from one transmitter.");
            }
            WirelessSavedEffect effect = source.FindEffect(record.MacText) ?? throw new FormatException("A group has no saved L-Connect effect.");
            if (effect.LedNum != record.FanCount * TlRgbEffect.LedsPerFan) {
                throw new FormatException("A saved effect does not match its TL Wireless group.");
            }
            inventory.Groups.Add(Group(device, effect, entries[index].Member("IsSyncMbLight")?.AsBool() == true
                || source.FindMotherboardArgbSync(record.MacText)));
            styles.Add(record.MacText, new LightingEditorStore.Lamp { Effect = "imported", Color = "#FFFFFF" });
        }
        store.Import(inventory, styles, log);
        return inventory.Groups.Count;
    }

    private static LightingEditorStore.Group Group(WirelessLockedDevice device, WirelessSavedEffect effect, bool motherboard) => new LightingEditorStore.Group {
        Id = device.Record.MacText,
        Fans = device.Record.FanCount,
        FanTypes = Convert.ToBase64String(device.Record.FanTypes),
        Receiver = device.Record.ReceiverType,
        TargetReceiver = device.TargetReceiverType,
        Pwm = Convert.ToBase64String(device.Record.Pwm),
        TargetPwm = Convert.ToBase64String(device.TargetPwm),
        Motherboard = motherboard,
        Original = new LightingEditorStore.OriginalEffect {
            Data = Convert.ToBase64String(effect.Data),
            Index = Convert.ToBase64String(effect.EffectIndex),
            Frames = effect.TotalFrame,
            SubFrames = effect.TotalSubFrame,
            Interval = effect.Interval,
            SubInterval = effect.SubInterval,
        },
    };
}
#endif
