using System;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Transport;

/// <summary>
/// A vendor-control transport over a claimed path: the vendor transfers reach the transport (a plain
/// claimed wrapper would hide them), every other call passes through, and closing it lets go of the
/// claim, once.
/// </summary>
public sealed class ClaimedVendorControlTransportTests {
    [Fact]
    public void VendorCalls_AndEveryOtherCall_GoToTheTransport_AndClosingItReleasesTheClaimOnce() {
        var inner = new FakeDeviceTransport {
            VendorReplyFor = (index, length) => new byte[] { 0x57, 0x03 },
        };
        inner.ReadReplies.Enqueue(new byte[] { 7 });
        int released = 0;
        var claimed = new ClaimedVendorControlTransport(inner, () => released++);

        claimed.VendorWrite(0xE021, new byte[] { 0x31, 0xF0 });
        Assert.Equal(new byte[] { 0x57, 0x03 }, claimed.VendorRead(0xE800, 2));
        claimed.Write(new byte[] { 1 });
        claimed.SetFeature(new byte[] { 2 });
        _ = claimed.GetInputReport(0, 65);
        Assert.Equal(new byte[] { 7 }, claimed.Read(1));
        Assert.Equal(inner.CanWrite, claimed.CanWrite);
        inner.Generation = 3;
        Assert.Equal(3, claimed.Generation);
        inner.IsFaulted = true;
        Assert.True(claimed.IsFaulted);
        Assert.Same(inner, claimed.Inner);

        claimed.Dispose();
        claimed.Dispose();

        Assert.True(inner.IsDisposed);
        Assert.Equal(1, released);
        Assert.Equal((ushort)0xE021, Assert.Single(inner.VendorWrites).Key);
        Assert.Equal((ushort)0xE800, Assert.Single(inner.VendorReads));
    }

    [Fact]
    public void RejectsMissingParts() {
        Assert.Throws<ArgumentNullException>(() => new ClaimedVendorControlTransport(null!, () => { }));
        Assert.Throws<ArgumentNullException>(() => new ClaimedVendorControlTransport(new FakeDeviceTransport(), null!));
    }
}
