using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;

namespace FanControl.LianLi.Transport;

/// <summary>
/// Locates the plugin's WinUSB devices: the L-Wireless dongles, the HydroShift II OLED Curve's
/// pump MCU, the FLEX receivers and the original Uni Hub's interface 0. Windows binds them to
/// WinUSB, so <see cref="HidDeviceLocator"/> does not list them (the original Uni Hub's other
/// interface is HID, but refuses every report, and is passed over there), and the way to one is
/// not the generic USB device interface but the interface GUID WinUSB registered for it in its
/// hardware key, which is what Lian Li's own USB library reads (docs/wireless.md). So this walks
/// the present USB device instances, keeps the ones whose ids are one of those devices'
/// (<see cref="IsWinUsbDevice"/>), reads <c>DeviceInterfaceGUIDs</c> from each one's hardware key,
/// and resolves that interface to the path <see cref="WinUsbTransport"/> (for the original Uni Hub,
/// <see cref="WinUsbControlTransport"/>) opens. A device with no
/// interface GUID is not WinUSB-bound - Lian Li's driver was never installed - and is skipped
/// not opened and failed. Every native failure along the way is logged with the call, the
/// device and the code, so "the dongles are not found" can always be told apart from "Windows
/// would not say". The walk runs inside the bounded device scan, so it checks the scan's token
/// before every native call and stops the moment the scan has been given up on.
/// </summary>
internal sealed class WinUsbDeviceLocator {
    // CONFIGRET codes. A list can grow between the call that sizes it and the call that fills it (a
    // device arriving mid-scan), which the fill reports as CR_BUFFER_SMALL; the list is then sized
    // again, a bounded number of times, as Microsoft's own sample for these calls does (and as
    // DeviceInterfaceListReader does for the interface lists).
    private const int CrSuccess = 0;
    private const int CrBufferSmall = 26;
    private const int ListAttempts = 3;

    // CM_LOCATE_DEVNODE_NORMAL: only a device node that is present.
    private const uint LocateDeviceNodeNormal = 0;

    // CM_GETIDLIST_FILTER_ENUMERATOR | CM_GETIDLIST_FILTER_PRESENT: the present devices under one
    // enumerator branch. "USB" is every USB device; the ids are filtered afterwards.
    private const uint IdListFilterEnumerator = 0x00000001;
    private const uint IdListFilterPresent = 0x00000100;
    private const string UsbEnumerator = "USB";

    // CM_REGISTRY_HARDWARE: the device node's own "Device Parameters" key, where a WinUSB INF writes
    // the interface GUID. RegDisposition_OpenExisting: never create it. KEY_READ: read access only.
    private const uint RegistryHardware = 0x00000000;
    private const uint RegDispositionOpenExisting = 0x00000001;
    private const int KeyRead = 0x20019;

    // A composite device's interface, in its instance id ("USB\VID_0CF2&PID_7750&MI_00\..."). The
    // original Uni Hub's parent and both its interfaces carry its ids; interface 0 is the one its
    // own WCID descriptor binds to WinUSB, the one L-Connect 1 opens.
    private const string InterfaceMarker = "&MI_";
    private const string LegacyUniHubInterface = "&MI_00";

    // How every device interface path the configuration manager lists begins; an instance id does not.
    private const string InterfacePathPrefix = @"\\?\";

    // The hardware profile argument: 0 is the current one.
    private const uint CurrentHardwareProfile = 0;

    // The value a WinUSB INF writes: a REG_MULTI_SZ of interface GUIDs, or the older single string.
    private const string InterfaceGuidsValue = "DeviceInterfaceGUIDs";
    private const string InterfaceGuidValue = "DeviceInterfaceGuid";
    private const int RegSz = 1;
    private const int RegMultiSz = 7;

    // Win32 codes from the registry, which are not CONFIGRET codes: ERROR_MORE_DATA (234) is what
    // RegQueryValueExW returns when its buffer is too small for the value.
    private const int ErrorSuccess = 0;
    private const int ErrorFileNotFound = 2;
    private const int ErrorMoreData = 234;

    private readonly IConfigurationManagerApi _configurationManager;
    private readonly ContainerIdResolver _containers;
    private readonly ILog _log;

    public WinUsbDeviceLocator(IConfigurationManagerApi configurationManager, ContainerIdResolver containers, ILog log) {
        _configurationManager = configurationManager ?? throw new ArgumentNullException(nameof(configurationManager));
        _containers = containers ?? throw new ArgumentNullException(nameof(containers));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>
    /// Whether a vendor/product pair is a device the plugin reaches over WinUSB - one of the
    /// L-Wireless dongles, the HydroShift II OLED Curve's pump MCU, a FLEX receiver or the original
    /// Uni Hub - so the scan lists it here, not as a HID device, and the enumerator opens it over WinUSB.
    /// </summary>
    public static bool IsWinUsbDevice(int vendorId, int productId)
        => WirelessProtocol.IsDongle(vendorId, productId)
            || HydroShiftCurveProtocol.IsPump(vendorId, productId)
            || FlexReceiverProtocol.IsReceiver(vendorId, productId)
            || LegacyUniHubProtocol.IsHub(vendorId, productId);

    /// <summary>
    /// Every present WinUSB device of the plugin's whose vendor and product id appear in both
    /// allow-lists, as the path to its WinUSB interface. Throws
    /// <see cref="OperationCanceledException"/> once <paramref name="token"/> is cancelled, before
    /// the next native call.
    /// </summary>
    public IReadOnlyList<LocatedDevice> Locate(
        IReadOnlyList<int> vendorIds, IReadOnlyList<int> productIds, CancellationToken token) {
        if (vendorIds is null) {
            throw new ArgumentNullException(nameof(vendorIds));
        }

        if (productIds is null) {
            throw new ArgumentNullException(nameof(productIds));
        }

        var located = new List<LocatedDevice>();
        var hubs = new List<string>();
        int hubInterfaces = 0;
        foreach (string instanceId in ListUsbDeviceInstances(token)) {
            if (!UsbDevicePath.TryParseIds(instanceId, out int vendorId, out int productId)
                || !IsWinUsbDevice(vendorId, productId)
                || !Contains(vendorIds, vendorId)
                || !Contains(productIds, productId)) {
                continue;
            }

            bool isHub = LegacyUniHubProtocol.IsHub(vendorId, productId);
            if (isHub) {
                if (instanceId.IndexOf(InterfaceMarker, StringComparison.OrdinalIgnoreCase) < 0) {
                    hubs.Add(instanceId);
                    continue;
                }

                if (instanceId.IndexOf(LegacyUniHubInterface, StringComparison.OrdinalIgnoreCase) < 0) {
                    continue;
                }

                hubInterfaces++;
            }

            string? path = ResolveInterfacePath(Role(vendorId, productId), instanceId, token);
            if (path != null) {
                located.Add(new LocatedDevice(vendorId, productId, path, null, _containers.Resolve(path, token)));
            } else if (isHub) {
                located.Add(Unresolved(instanceId));
            }
        }

        // A hub whose interface 0 Windows never listed would otherwise go without a word: its
        // parent is skipped above, and its HID interface is passed over by the HID scan.
        if (hubs.Count > hubInterfaces) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  Uni Hub(s) {0} present with only {1} interface 0 (&MI_00) listed; a hub without one is not driven",
                string.Join(", ", hubs),
                hubInterfaces));

            // Which parent lacks the interface cannot be told from the ids, and only the count
            // matters for the numbering.
            for (int missing = hubInterfaces; missing < hubs.Count; missing++) {
                located.Add(Unresolved(hubs[missing]));
            }
        }

        return located;
    }

    /// <summary>
    /// Whether a located device's path is a device interface path Windows will open, rather than the
    /// instance id a hub that could not be resolved is located under (see <see cref="Locate"/>).
    /// </summary>
    public static bool IsInterfacePath(string devicePath)
        => devicePath.StartsWith(InterfacePathPrefix, StringComparison.Ordinal);

    // An original Uni Hub that is present but whose WinUSB interface could not be resolved is still
    // located, under its instance id, so it takes its controller number as earlier versions' HID
    // scan always gave it one: otherwise every Uni controller after it would move down by one when
    // nothing is remembered, and their curves land on the wrong fans. Its open fails with a line
    // of its own (IsInterfacePath), and the next scan looks again.
    private static LocatedDevice Unresolved(string instanceId)
        => new LocatedDevice(LegacyUniHubProtocol.VendorId, LegacyUniHubProtocol.ProductId, instanceId, null, null);

    // How a device is named in the log, so a line about the pump MCU or a receiver does not call it
    // a dongle.
    private static string Role(int vendorId, int productId) {
        if (WirelessProtocol.IsDongle(vendorId, productId)) {
            return "wireless dongle";
        }

        if (LegacyUniHubProtocol.IsHub(vendorId, productId)) {
            return "Uni Hub";
        }

        return FlexReceiverProtocol.IsReceiver(vendorId, productId)
            ? FlexReceiverProtocol.ProductName(FlexReceiverProtocol.FamilyOf(productId)) + " receiver"
            : "HydroShift II OLED Curve pump";
    }

    private IReadOnlyList<string> ListUsbDeviceInstances(CancellationToken token) {
        const uint flags = IdListFilterEnumerator | IdListFilterPresent;
        for (int attempt = 0; attempt < ListAttempts; attempt++) {
            token.ThrowIfCancellationRequested();
            int sizing = _configurationManager.GetDeviceIdListSize(out uint length, UsbEnumerator, flags);
            if (sizing != CrSuccess) {
                Failed("sizing the USB device list", UsbEnumerator, sizing);
                return Array.Empty<string>();
            }

            if (length == 0) {
                return Array.Empty<string>();
            }

            var buffer = new char[length];
            token.ThrowIfCancellationRequested();
            int result = _configurationManager.GetDeviceIdList(UsbEnumerator, buffer, length, flags);
            if (result == CrSuccess) {
                return UsbDevicePath.SplitNullTerminatedList(buffer, (int)length);
            }

            if (result != CrBufferSmall) {
                Failed("listing the USB devices", UsbEnumerator, result);
                return Array.Empty<string>();
            }
        }

        Failed("listing the USB devices (it kept growing)", UsbEnumerator, CrBufferSmall);
        return Array.Empty<string>();
    }

    // The interface path for a device instance: read the GUIDs its driver registered, then ask for
    // that interface class filtered to this instance. The first path a GUID yields is the device.
    private string? ResolveInterfacePath(string role, string instanceId, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        int located = _configurationManager.LocateDeviceNode(out uint deviceInstance, instanceId, LocateDeviceNodeNormal);
        if (located != CrSuccess) {
            Failed("locating the device node", instanceId, located);
            return null;
        }

        IReadOnlyList<string> guids = ReadInterfaceGuids(deviceInstance, instanceId, token);
        foreach (string guidText in guids) {
            if (!Guid.TryParse(guidText, out Guid interfaceGuid)) {
                _log.Write("  " + role + " " + instanceId + ": registered interface GUID '" + guidText + "' is not a GUID");
                continue;
            }

            string? path = FirstInterfacePath(interfaceGuid, instanceId, token);
            if (path != null) {
                return path;
            }
        }

        _log.Write(guids.Count == 0
            ? "  " + role + " " + instanceId + " has no WinUSB interface registered: Windows has not bound it to WinUSB, so L-Connect cannot reach it either"
            : "  " + role + " " + instanceId + " has a WinUSB interface registered but none present: it may still be starting, and the next scan looks again");
        return null;
    }

    private IReadOnlyList<string> ReadInterfaceGuids(uint deviceInstance, string instanceId, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        int opened = _configurationManager.OpenDeviceNodeKey(
            deviceInstance, KeyRead, CurrentHardwareProfile, RegDispositionOpenExisting, out IntPtr key, RegistryHardware);
        if (opened != CrSuccess) {
            Failed("opening the hardware key", instanceId, opened);
            return Array.Empty<string>();
        }

        // The key is closed even when the scan has been given up on: a registry handle left open
        // would leak for the life of the host process.
        try {
            IReadOnlyList<string> guids = ReadStringValue(key, InterfaceGuidsValue, instanceId, token);
            return guids.Count > 0 ? guids : ReadStringValue(key, InterfaceGuidValue, instanceId, token);
        } finally {
            _configurationManager.CloseKey(key);
        }
    }

    // Read one REG_SZ or REG_MULTI_SZ value as a list of strings; anything else reads as nothing. The
    // sizing call passes no buffer, which RegQueryValueExW documents as returning ERROR_SUCCESS with
    // the size; ERROR_MORE_DATA also carries the size, so either is taken as sized.
    // A value that is not there (ERROR_FILE_NOT_FOUND) is the normal case for one of the two
    // names; any other failure is logged.
    private IReadOnlyList<string> ReadStringValue(IntPtr key, string name, string instanceId, CancellationToken token) {
        uint size = 0;
        token.ThrowIfCancellationRequested();
        int sizing = _configurationManager.QueryValue(key, name, out int type, null, ref size);
        if (sizing != ErrorSuccess && sizing != ErrorMoreData) {
            if (sizing != ErrorFileNotFound) {
                Failed("reading " + name, instanceId, sizing);
            }

            return Array.Empty<string>();
        }

        if (size == 0 || (type != RegSz && type != RegMultiSz)) {
            return Array.Empty<string>();
        }

        // The size is in bytes; one spare character keeps an odd byte count and an unterminated value
        // inside the buffer.
        var buffer = new char[(size / sizeof(char)) + 1];
        token.ThrowIfCancellationRequested();
        int read = _configurationManager.QueryValue(key, name, out _, buffer, ref size);
        if (read != ErrorSuccess) {
            Failed("reading " + name, instanceId, read);
            return Array.Empty<string>();
        }

        return UsbDevicePath.SplitNullTerminatedList(buffer, (int)(size / sizeof(char)));
    }

    private string? FirstInterfacePath(Guid interfaceGuid, string instanceId, CancellationToken token) {
        IReadOnlyList<string>? paths = DeviceInterfaceListReader.Read(
            _configurationManager, interfaceGuid, instanceId, (step, code) => Failed(step, instanceId, code), token);

        // Only present, enabled interfaces are listed, so any entry reaches the device; the first is
        // the one a device with a single WinUSB interface - both dongles - has.
        return paths?.Count > 0 ? paths[0] : null;
    }

    private void Failed(string operation, string subject, int code)
        => _log.Write(string.Format(
            CultureInfo.InvariantCulture, "  WinUSB device scan: {0} failed for {1} (code {2})", operation, subject, code));

    private static bool Contains(IReadOnlyList<int> list, int value) {
        for (int i = 0; i < list.Count; i++) {
            if (list[i] == value) {
                return true;
            }
        }

        return false;
    }
}
