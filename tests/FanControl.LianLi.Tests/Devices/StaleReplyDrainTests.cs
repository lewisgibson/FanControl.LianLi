using System;
using System.IO;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>
/// The drain of a one-packet-per-command device's IN pipe: nothing read until a slip is seen, then
/// packets read and discarded until a read finds none, at most eight, and the slip kept for the
/// next exchange when a read fails for another reason.
/// </summary>
public sealed class StaleReplyDrainTests {
    [Fact]
    public void WithNoSlip_ReadsNothing() {
        var device = new FakeOnePacketDevice();
        device.Endpoint.Enqueue(new byte[64]);
        var drain = new StaleReplyDrain(device, 64);

        Assert.Null(drain.DrainIfSlipped());
        Assert.Equal(0, device.Reads);
        Assert.Single(device.Endpoint);
    }

    [Fact]
    public void AfterASlip_ReadsUntilThePipeIsEmpty_OnceOnly() {
        var device = new FakeOnePacketDevice();
        device.Endpoint.Enqueue(new byte[] { 0x12 });
        device.Endpoint.Enqueue(new byte[] { 0x13 });
        var drain = new StaleReplyDrain(device, 64);

        drain.Slipped();
        Assert.True(drain.IsSlipped);
        Assert.Equal(2, drain.DrainIfSlipped());
        Assert.Equal(3, device.Reads); // the third found nothing
        Assert.Empty(device.Endpoint);
        Assert.False(drain.IsSlipped);
        Assert.Null(drain.DrainIfSlipped());
        Assert.Equal(3, device.Reads);
    }

    [Fact]
    public void AfterASlip_WithNothingLeftOver_DrainsNothing() {
        var device = new FakeOnePacketDevice();
        var drain = new StaleReplyDrain(device, 64);

        drain.Slipped();

        Assert.Equal(0, drain.DrainIfSlipped());
        Assert.Equal(1, device.Reads);
    }

    // A device still sending after eight packets is left for the next slip, not read for ever.
    [Fact]
    public void DiscardsAtMostEightPackets() {
        var device = new FakeDeviceTransport { ReplyFor = _ => new byte[] { 0x12 } };
        device.Write(new byte[] { 0x12 });
        var drain = new StaleReplyDrain(device, 64);

        drain.Slipped();

        Assert.Equal(StaleReplyDrain.MaximumPackets, drain.DrainIfSlipped());
        Assert.Equal(8, device.InterruptReadCount);
        Assert.False(drain.IsSlipped);
    }

    [Fact]
    public void AReadThatFailsForAnotherReason_Propagates_AndTheNextExchangeDrainsAgain() {
        var device = new FakeDeviceTransport { FailReads = true };
        var drain = new StaleReplyDrain(device, 64);
        drain.Slipped();

        Assert.Equal("simulated device read failure", Assert.Throws<IOException>(() => drain.DrainIfSlipped()).Message);

        Assert.True(drain.IsSlipped);
    }

    [Fact]
    public void Constructor_RejectsNoTransport_AndAnEmptyPacket() {
        Assert.Throws<ArgumentNullException>(() => new StaleReplyDrain(null!, 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StaleReplyDrain(new FakeOnePacketDevice(), 0));
    }
}
