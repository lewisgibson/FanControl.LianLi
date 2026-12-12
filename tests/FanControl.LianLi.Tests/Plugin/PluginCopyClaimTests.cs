using System;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Tests.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

/// <summary>
/// The claim as the real named semaphore, which only Windows has. Each test claims a name of its
/// own, so the tests never contend with each other or with a FanControl on the machine.
/// </summary>
public class PluginCopyClaimTests {
    private static string UniqueName() => "FanControl.LianLi.Test." + Guid.NewGuid().ToString("N");

    [Fact]
    public void Constructor_RejectsAMissingName() {
        Assert.Throws<ArgumentException>(() => new PluginCopyClaim(null!));
        Assert.Throws<ArgumentException>(() => new PluginCopyClaim(string.Empty));
    }

    [Fact]
    public void NameFor_IsPerProcess() {
        Assert.Equal("FanControl.LianLi.Driving.42", PluginCopyClaim.NameFor(42));
        Assert.NotEqual(PluginCopyClaim.NameFor(42), PluginCopyClaim.NameFor(43));
    }

    [WindowsFact]
    public void OneClaimHoldsTheName_UntilItIsReleased() {
        string name = UniqueName();
        using var first = new PluginCopyClaim(name);
        using var second = new PluginCopyClaim(name);

        Assert.True(first.TryTake());
        Assert.True(first.TryTake());
        Assert.False(second.TryTake());

        first.Release();
        Assert.True(second.TryTake());
        Assert.False(first.TryTake());
    }

    [WindowsFact]
    public void AClaimAnotherCopyHasTried_MayBeHeldByThatCopy() {
        string name = UniqueName();
        using var first = new PluginCopyClaim(name);
        using var second = new PluginCopyClaim(name);

        Assert.True(first.TryTake());
        Assert.False(second.TryTake());

        Assert.True(second.MayBeHeldByACopy());
    }

    // What any process can do before the plugin starts, or between a Close and the next Initialize:
    // create the semaphore first and never release it. No copy in this process has tried the claim
    // but this one, so its holder is not a copy of the plugin.
    [WindowsFact]
    public void AClaimNoOtherCopyHasTried_IsNotHeldByACopy() {
        string name = UniqueName();
        using var squatter = new System.Threading.Semaphore(0, 1, name);
        using var claim = new PluginCopyClaim(name);
        using var unrelated = new PluginCopyClaim(name + "0");

        Assert.True(unrelated.TryTake());
        Assert.False(claim.TryTake());

        Assert.False(claim.MayBeHeldByACopy());
    }

    [WindowsFact]
    public void ReleaseAndDispose_AreSafeWithoutTheClaim_AndDisposeGivesItUp() {
        string name = UniqueName();
        var first = new PluginCopyClaim(name);
        using var second = new PluginCopyClaim(name);
        first.Release();

        Assert.True(first.TryTake());
        first.Dispose();
        first.Dispose();

        Assert.True(second.TryTake());
    }
}
