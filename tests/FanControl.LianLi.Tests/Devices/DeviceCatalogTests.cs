using System;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Protocol;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

public class DeviceCatalogTests {
    // The expected family is passed as its name (a public string) because the
    // DeviceFamily enum is internal and cannot appear in a public test signature.
    [Theory]
    [InlineData(0xA100, "Sl")]
    [InlineData(0xA101, "Al")]
    [InlineData(0xA102, "SlInfinity")]
    [InlineData(0xA103, "SlV2")]
    [InlineData(0xA104, "AlV2")]
    [InlineData(0xA105, "SlV2")]
    [InlineData(0xA106, "Sl")] // Uni SL (Redragon OEM variant)
    [InlineData(0x5254, "SlInfinity")] // Uni SL-Infinity N: L-Connect drives it as an SL-Infinity
    public void ProtocolFor_MapsKnownPidsToFamily(int pid, string expectedFamily)
        => Assert.Equal(expectedFamily, new DeviceCatalog().ProtocolFor(pid).Family.ToString());

    [Theory]
    [InlineData(0x1234)] // arbitrary unknown
    [InlineData(0xA200)] // Strimer L Connect - not a fan controller
    [InlineData(0x8050)] // Universal Screen LED - not a fan controller
    [InlineData(0x7373)] // Galahad II Trinity - different VID, not a fan controller
    [InlineData(0x7750)] // the original Uni Hub - driven over WinUSB, no IFanProtocol
    public void ProtocolFor_RejectsUnknownAndOutOfScopePids(int pid)
        => Assert.Throws<ArgumentException>(() => new DeviceCatalog().ProtocolFor(pid));

    [Fact]
    public void VendorIds_ContainBothFamiliesTheWirelessAlternateAndTheReceivers() {
        var catalog = new DeviceCatalog();
        Assert.Equal(new[] { 0x0CF2, 0x0416, 0x1A86, 0x43A8 }, catalog.VendorIds);
    }

    [Fact]
    public void FlexReceiverProductIds_ContainTheReceiversLConnectDrivesOverUsb() {
        var catalog = new DeviceCatalog();
        Assert.Equal(new[] { 0x0101, 0x0102, 0x0104, 0x0105 }, catalog.FlexReceiverProductIds);
        Assert.DoesNotContain(0x0103, catalog.FlexReceiverProductIds); // SL-INF FLEX: no wired fan control in L-Connect
        Assert.DoesNotContain(0x0106, catalog.FlexReceiverProductIds); // SL FLEX
        Assert.DoesNotContain(0x0107, catalog.FlexReceiverProductIds); // CL FLEX
    }

    [Fact]
    public void WirelessProductIds_ContainBothDonglesOfBothVendorPairs() {
        var catalog = new DeviceCatalog();
        Assert.Equal(new[] { 0x8040, 0x8041, 0xE304, 0xE305 }, catalog.WirelessProductIds);
    }

    [Fact]
    public void HydroShiftCurveProductIds_ContainThePumpMcuAlone() {
        var catalog = new DeviceCatalog();
        Assert.Equal(new[] { 0x8051 }, catalog.HydroShiftCurveProductIds);
        Assert.DoesNotContain(0x8051, catalog.CommandPacketProductIds); // a WinUSB device, not a HID one
    }

    [Fact]
    public void ProductIds_ContainEverySupportedPid() {
        var catalog = new DeviceCatalog();
        foreach (int pid in new[] { 0xA100, 0xA101, 0xA102, 0xA103, 0xA104, 0xA105, 0xA106, 0x5254 }) {
            Assert.Contains(pid, catalog.ProductIds);
        }

        Assert.DoesNotContain(0xA200, catalog.ProductIds);
        Assert.DoesNotContain(0x8050, catalog.ProductIds);
        Assert.DoesNotContain(0x7750, catalog.ProductIds); // the original Uni Hub is its own WinUSB kind
        // The 0x0416 ids are located separately - they have no IFanProtocol.
        Assert.DoesNotContain(0x7372, catalog.ProductIds);
    }

    [Fact]
    public void CommandPacketProductIds_ContainTheTlAndGalahadPids() {
        var catalog = new DeviceCatalog();
        Assert.Equal(
            new[] { 0x7372, 0x7371, 0x7373, 0x7391, 0x7395, 0x7398, 0x7399, 0x739A },
            catalog.CommandPacketProductIds);
    }

    // The expected kind is passed as its name (a public string) because the DeviceKind enum is
    // internal and cannot appear in a public test signature.
    [Theory]
    [InlineData(0x0CF2, 0xA102, "UniFan")]   // SL-Infinity fan controller
    [InlineData(0x0CF2, 0xA106, "UniFan")]   // Redragon OEM SL
    [InlineData(0x0CF2, 0x5254, "UniFan")]   // SL-Infinity N fan controller
    [InlineData(0x0CF2, 0xA200, "LightingOnly")] // Strimer Plus
    [InlineData(0x0416, 0x7372, "TlFan")]    // Uni Fan TL
    [InlineData(0x0416, 0x7371, "Galahad2")] // Galahad II Trinity (performance)
    [InlineData(0x0416, 0x7373, "Galahad2")] // Galahad II Trinity (regular)
    [InlineData(0x0416, 0x7391, "Galahad2")] // Galahad II Vision LCD
    [InlineData(0x0416, 0x7395, "Galahad2")] // Galahad II Vision LCD (alternate pid)
    [InlineData(0x0416, 0x7398, "Galahad2")] // HydroShift LCD
    [InlineData(0x0416, 0x739A, "Galahad2")] // HydroShift LCD (alternate pid)
    [InlineData(0x0416, 0x8051, "HydroShiftCurve")] // HydroShift II OLED Curve pump MCU
    [InlineData(0x0416, 0x8052, "Unknown")]  // its bootloader, never opened
    [InlineData(0x0CF2, 0x8051, "Unknown")]  // right pid, wrong vendor for the pump
    [InlineData(0x43A8, 0x0101, "FlexReceiver")] // TL FLEX receiver
    [InlineData(0x43A8, 0x0102, "FlexReceiver")] // TL FLEX LCD receiver
    [InlineData(0x43A8, 0x0104, "FlexReceiver")] // SL-INF FLEX LCD receiver
    [InlineData(0x43A8, 0x0105, "FlexReceiver")] // P28 V2 receiver
    [InlineData(0x43A8, 0x0103, "Unknown")]      // SL-INF FLEX receiver: L-Connect gives it no wired fan control
    [InlineData(0x0416, 0x0101, "Unknown")]      // right pid, wrong vendor for a receiver
    [InlineData(0x0416, 0x8040, "WirelessTransmitter")] // L-Wireless transmitter dongle
    [InlineData(0x0416, 0x8041, "WirelessReceiver")]    // L-Wireless receiver dongle
    [InlineData(0x1A86, 0xE304, "WirelessTransmitter")] // alternate vendor pair
    [InlineData(0x1A86, 0xE305, "WirelessReceiver")]
    [InlineData(0x1A86, 0x8040, "Unknown")]  // right pid, wrong vendor for the dongle
    [InlineData(0x0CF2, 0x9999, "Unknown")]  // unknown Uni-vendor pid
    [InlineData(0x0416, 0x9999, "Unknown")]  // unknown 0x0416 pid
    [InlineData(0x1234, 0xA102, "Unknown")]  // right pid, wrong vendor
    public void Classify_MapsVendorAndPidToKind(int vendorId, int productId, string expectedKind) {
        var catalog = new DeviceCatalog();
        Assert.Equal(expectedKind, catalog.Classify(vendorId, productId).ToString());
    }

    [Fact]
    public void Classify_TheOriginalUniHub_AsItsOwnWinUsbKind() {
        var catalog = new DeviceCatalog();

        Assert.Equal(DeviceKind.LegacyUniHub, catalog.Classify(0x0CF2, 0x7750));
        Assert.Equal(new[] { 0x7750 }, catalog.LegacyUniHubProductIds);
        Assert.Equal(DeviceKind.UniFan, catalog.Classify(0x0CF2, 0xA100));
    }
}
