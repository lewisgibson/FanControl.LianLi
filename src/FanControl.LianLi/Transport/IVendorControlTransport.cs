namespace FanControl.LianLi.Transport;

/// <summary>
/// A transport that reaches its device with USB vendor control transfers on the default control
/// pipe, the only path the original Uni Hub takes (see <see cref="Protocol.LegacyUniHubProtocol"/>).
/// Like every transfer the plugin makes, each one is bounded, and one that shows the handle no
/// longer reaches the device faults it for a reopen on the backoff schedule.
/// </summary>
internal interface IVendorControlTransport : IDeviceTransport {
    /// <summary>
    /// A vendor OUT control transfer: <paramref name="data"/> to register <paramref name="index"/>
    /// (bmRequestType 0x40, bRequest 0x80, wValue 0). Throws <see cref="System.IO.IOException"/> when
    /// it fails or the device takes fewer bytes than were sent.
    /// </summary>
    void VendorWrite(ushort index, byte[] data);

    /// <summary>
    /// A vendor IN control transfer: up to <paramref name="length"/> bytes from register
    /// <paramref name="index"/> (bmRequestType 0xC0, bRequest 0x81, wValue 0). Returns what arrived,
    /// which may be shorter than asked; throws <see cref="System.IO.IOException"/> when it fails.
    /// </summary>
    byte[] VendorRead(ushort index, int length);
}
