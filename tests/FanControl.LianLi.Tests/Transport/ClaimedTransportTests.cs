using System;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Transport;

/// <summary>A transport over a claimed path: every call passes through, and closing it lets go of the claim, once.</summary>
public sealed class ClaimedTransportTests {
    [Fact]
    public void EveryCall_GoesToTheTransport_AndClosingItReleasesTheClaimOnce() {
        var inner = new FakeDeviceTransport();
        inner.ReadReplies.Enqueue(new byte[] { 7 });
        int released = 0;
        var claimed = new ClaimedTransport(inner, () => released++);

        claimed.Write(new byte[] { 1 });
        claimed.SetFeature(new byte[] { 2 });
        _ = claimed.GetInputReport(0, 65);
        Assert.Equal(new byte[] { 7 }, claimed.Read(1));
        inner.VendorReplyFor = (index, length) => new byte[] { 0x57, 0x03 };
        claimed.VendorWrite(0x80, 0xE021, new byte[] { 0x31, 0xF0 });
        Assert.Equal(new byte[] { 0x57, 0x03 }, claimed.VendorRead(0x81, 0xE800, 2));
        Assert.Equal(new byte[] { 0x80, 0x81 }, inner.VendorRequests);
        Assert.Equal(0xE021, Assert.Single(inner.VendorWrites).Key);
        Assert.Equal(new ushort[] { 0xE800 }, inner.VendorReads);
        Assert.Equal(inner.CanWrite, claimed.CanWrite);
        Assert.Equal(inner.Generation, claimed.Generation);
        inner.IsFaulted = true;
        Assert.True(claimed.IsFaulted);
        Assert.Same(inner, claimed.Inner);

        claimed.Dispose();
        claimed.Dispose();

        Assert.True(inner.IsDisposed);
        Assert.Equal(1, released);
        Assert.Single(inner.Writes);
    }

    [Fact]
    public void RejectsMissingParts() {
        Assert.Throws<ArgumentNullException>(() => new ClaimedTransport(null!, () => { }));
        Assert.Throws<ArgumentNullException>(() => new ClaimedTransport(new FakeDeviceTransport(), null!));
    }

    // A vendor control transfer to a device that takes none is refused by its transport, as any
    // other call its device does not take is, and the claim passes the refusal on.
    [Fact]
    public void AVendorTransfer_ToATransportThatTakesNone_IsNotSupported() {
        var claimed = new ClaimedTransport(new FakeWirelessDongle(), () => { });

        Assert.Throws<NotSupportedException>(() => claimed.VendorWrite(0x80, 0xE021, new byte[] { 0x31, 0xF0 }));
        Assert.Throws<NotSupportedException>(() => claimed.VendorRead(0x81, 0xE800, 2));
        claimed.Dispose();
    }
}
