using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Transport;

/// <summary>
/// The interface-selection rule for the 0x0416 command-packet family: keep only its command-page
/// interface, never filter the Uni family or the LCD coolers, and keep an interface whose page could
/// not be probed.
/// </summary>
public class CommandInterfaceFilterTests {
    [Theory]
    [InlineData(0x0416, 0x7372, true)]  // Uni Fan TL needs filtering
    [InlineData(0x0416, 0x7371, true)]  // Galahad II Trinity (performance)
    [InlineData(0x0416, 0x7373, true)]  // Galahad II Trinity (regular)
    [InlineData(0x0416, 0x1234, true)]  // any other 0x0416 id keeps the default
    [InlineData(0x0416, 0x7391, false)] // Galahad II Vision LCD: L-Connect applies no usage filter
    [InlineData(0x0416, 0x7395, false)]
    [InlineData(0x0416, 0x7398, false)] // HydroShift LCD
    [InlineData(0x0416, 0x7399, false)]
    [InlineData(0x0416, 0x739A, false)]
    [InlineData(0x0CF2, 0xA102, false)] // Uni family does not
    [InlineData(0x1234, 0x7372, false)] // anything else does not
    public void RequiresUsageFilter_ForTheCommandPacketVendorBarItsLcdCoolers(int vendorId, int productId, bool expected) {
        Assert.Equal(expected, CommandInterfaceFilter.RequiresUsageFilter(vendorId, productId));
    }

    [Theory]
    [InlineData(0x0CF2, 0xA102, 0x000C, true)]  // Uni interface is always kept, any page
    [InlineData(0x0CF2, 0xA102, null, true)]
    [InlineData(0x0416, 0x7372, 0xFF1B, true)]  // the command page is kept
    [InlineData(0x0416, 0x7372, 0x000C, false)] // a non-command 0x0416 interface is dropped
    [InlineData(0x0416, 0x7372, 0x0001, false)]
    [InlineData(0x0416, 0x7372, 0xFF1A, false)] // a TL never on the LCD coolers' page
    [InlineData(0x0416, 0x7372, null, true)]    // unknown page -> kept, falls back to output-report dedup
    [InlineData(0x0416, 0x7371, 0xFF1B, true)]  // the Trinity keeps the same rule
    [InlineData(0x0416, 0x7373, 0xFF1A, false)]
    [InlineData(0x0416, 0x7371, 0x000C, false)]
    [InlineData(0x0416, 0x1234, 0xFF1A, false)] // as does every other 0x0416 id
    [InlineData(0x0416, 0x7391, 0xFF1A, true)]  // an LCD cooler's single collection is kept
    [InlineData(0x0416, 0x7395, 0xFF1A, true)]
    [InlineData(0x0416, 0x7398, 0xFF1A, true)]
    [InlineData(0x0416, 0x7399, 0xFF1A, true)]
    [InlineData(0x0416, 0x739A, 0xFF1A, true)]
    [InlineData(0x0416, 0x7398, 0x000C, true)]  // and any other page of it, for the de-duplicator to rank
    [InlineData(0x0416, 0x7395, null, true)]
    public void Keep_FiltersOnlyKnownNonCommandPagesOfTheFilteredDevices(int vendorId, int productId, int? usagePage, bool expected) {
        Assert.Equal(expected, CommandInterfaceFilter.Keep(vendorId, productId, usagePage));
    }
}
