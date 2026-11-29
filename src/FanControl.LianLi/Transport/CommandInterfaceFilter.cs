namespace FanControl.LianLi.Transport;

/// <summary>
/// Decides which HID interface of a device to keep during location. Most 0x0416 controllers accept
/// command packets on usage page 0xFF1B. Other interfaces can enumerate successfully and never
/// answer a handshake. The Uni 0x0CF2 family needs no usage filtering.
/// </summary>
internal static class CommandInterfaceFilter {
    // Vendor and usage page of the command-packet family. Duplicated from the device catalog
    // because the Transport layer cannot depend upward on Devices; each layer needs it for its own
    // concern (the catalog to classify, this to pick the interface).
    private const int CommandPacketVendorId = 0x0416;
    private const int CommandUsagePage = 0xFF1B;

    // The HydroShift LCD v1.3 exposes one HID collection, on page 0xFF1A, usage 0x93.
    private const int HydroShiftLcdProductId = 0x7398;
    private const int SingleCollectionUsagePage = 0xFF1A;

    /// <summary>Whether a device of this vendor needs its interface usage page probed and filtered.</summary>
    public static bool RequiresUsageFilter(int vendorId) => vendorId == CommandPacketVendorId;

    /// <summary>
    /// Whether an interface uses a command page for this product. An unknown page is kept so
    /// location can fall back to output-report de-duplication when the probe fails.
    /// </summary>
    public static bool Keep(int vendorId, int productId, int? usagePage) {
        if (!RequiresUsageFilter(vendorId)) {
            return true;
        }

        return usagePage is null || usagePage == CommandUsagePage
            || (usagePage == SingleCollectionUsagePage && productId == HydroShiftLcdProductId);
    }
}
