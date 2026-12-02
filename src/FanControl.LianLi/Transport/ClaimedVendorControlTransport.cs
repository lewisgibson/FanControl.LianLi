using System;

namespace FanControl.LianLi.Transport;

/// <summary>
/// A <see cref="ClaimedTransport"/> over a vendor-control transport (the original Uni Hub's): the
/// claim is held and released exactly as for any other device, and the vendor transfers go straight
/// through to the transport underneath, which a plain claimed wrapper would hide.
/// </summary>
internal sealed class ClaimedVendorControlTransport : IVendorControlTransport {
    private readonly IVendorControlTransport _inner;
    private readonly ClaimedTransport _claimed;

    /// <summary>Wrap <paramref name="inner"/>, calling <paramref name="release"/> once it is closed.</summary>
    public ClaimedVendorControlTransport(IVendorControlTransport inner, Action release) {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _claimed = new ClaimedTransport(inner, release);
    }

    /// <summary>The transport the claim is held for.</summary>
    public IVendorControlTransport Inner => _inner;

    public bool CanWrite => _claimed.CanWrite;

    public int Generation => _claimed.Generation;

    public bool IsFaulted => _claimed.IsFaulted;

    public void VendorWrite(ushort index, byte[] data) => _inner.VendorWrite(index, data);

    public byte[] VendorRead(ushort index, int length) => _inner.VendorRead(index, length);

    public void Write(byte[] report) => _claimed.Write(report);

    public void SetFeature(byte[] report) => _claimed.SetFeature(report);

    public byte[] GetInputReport(byte reportId, int length) => _claimed.GetInputReport(reportId, length);

    public byte[] Read(int length) => _claimed.Read(length);

    public void Dispose() => _claimed.Dispose();
}
