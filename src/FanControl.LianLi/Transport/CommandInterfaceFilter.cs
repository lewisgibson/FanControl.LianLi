using FanControl.LianLi.Protocol;

namespace FanControl.LianLi.Transport;

/// <summary>
/// Decides which HID interface of a device to keep during location. The 0x0416 command-packet
/// family (Uni Fan TL, Galahad II Trinity) exposes several interfaces but accepts its command packets
/// only on the vendor-defined usage page 0xFF1B; binding a controller to any other interface would
/// give a device that never answers a handshake. The LCD coolers (Galahad II Vision, HydroShift LCD)
/// are the exception: L-Connect applies no usage filter to them, and they expose a single collection
/// on page 0xFF1A that carries the command packets and the screen data together, so they skip the
/// page test and the output-report de-duplication picks their interface. The Uni 0x0CF2 family needs
/// no usage filtering and is always kept. Pure decision logic so the rule is testable without real
/// hardware.
/// </summary>
internal static class CommandInterfaceFilter {
    // Vendor and usage page of the command-packet family. Duplicated from the device catalog
    // because the Transport layer cannot depend upward on Devices; each layer needs it for its own
    // concern (the catalog to classify, this to pick the interface). The LCD coolers' ids are defined
    // once, in the Protocol layer beneath both (Galahad2Protocol), and used from there.
    private const int CommandPacketVendorId = 0x0416;
    private const int CommandUsagePage = 0xFF1B;

    /// <summary>
    /// Whether a device needs its interface usage page probed and filtered: every 0x0416 device
    /// except the LCD coolers, which L-Connect matches on vendor and product id alone.
    /// </summary>
    public static bool RequiresUsageFilter(int vendorId, int productId)
        => vendorId == CommandPacketVendorId && !Galahad2Protocol.IsLcdCooler(productId);

    /// <summary>
    /// Whether an interface should be located. A filtered interface is kept only when its usage page
    /// is the command page; an unknown page (the probe failed) is kept so location falls back to the
    /// output-report de-duplication instead of dropping an otherwise usable device.
    /// </summary>
    public static bool Keep(int vendorId, int productId, int? usagePage) {
        if (!RequiresUsageFilter(vendorId, productId)) {
            return true;
        }

        return usagePage is null || usagePage == CommandUsagePage;
    }
}
