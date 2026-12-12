using System;
using System.Threading;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

/// <summary>The plugin's log holding a scan's lines while they are the last scan's.</summary>
public sealed class ScanLogTests {
    private readonly FakeLogger _inner = new FakeLogger();

    [Fact]
    public void OutsideAScan_ALineGoesStraightThrough() {
        var log = new ScanLog(_inner);

        log.Write("Set C0:0 = 50%");

        Assert.Equal(new[] { "Set C0:0 = 50%" }, _inner.Messages);
        Assert.Empty(log.End(out bool same)); // no scan to end
        Assert.False(same);
    }

    // The first scan has nothing to match, so it is written as it happens.
    [Fact]
    public void AScanWithNothingBeforeIt_IsWrittenAsItHappens() {
        var log = new ScanLog(_inner);
        log.Begin(Array.Empty<string>());

        log.Write("Initialize: standard build");
        Assert.Equal(new[] { "Initialize: standard build" }, _inner.Messages);
        Assert.Equal(new[] { "Initialize: standard build" }, log.End(out bool same));
        Assert.False(same);
    }

    // Lines from any thread, in any order, that are the last scan's lines exactly: nothing is written.
    [Fact]
    public void AScanOfTheLastScansLines_InAnyOrder_FromAnyThread_WritesNothing() {
        var log = new ScanLog(_inner);
        log.Begin(new[] { "Initialize: standard build", "  controller a", "  controller a" });

        log.Write("  controller a");
        var build = new Thread(() => log.Write("Initialize: standard build"));
        build.Start();
        build.Join();
        log.Write("  controller a");
        log.WriteThrough("written now");

        Assert.Equal(new[] { "  controller a", "Initialize: standard build", "  controller a" }, log.End(out bool same));
        Assert.True(same);
        Assert.Equal(new[] { "written now" }, _inner.Messages);
        log.Write("after");
        Assert.Equal(new[] { "written now", "after" }, _inner.Messages);
    }

    // The first line the last scan did not write sends the held lines on, in order, and the rest go
    // straight through.
    [Fact]
    public void AScanThatDiffers_IsWrittenWhole_FromItsFirstNewLine() {
        var log = new ScanLog(_inner);
        log.Begin(new[] { "Initialize: 1 controller(s)", "  controller a" });

        log.Write("  controller a");
        Assert.Empty(_inner.Messages);
        log.Write("  open failed for b");
        log.Write("  controller a");

        Assert.Equal(new[] { "  controller a", "  open failed for b", "  controller a" }, _inner.Messages);
        _ = log.End(out bool same);
        Assert.False(same);
    }

    // A scan that wrote only some of the last scan's lines is written whole at its end.
    [Fact]
    public void AScanWithFewerLines_IsWrittenWholeAtItsEnd() {
        var log = new ScanLog(_inner);
        log.Begin(new[] { "Initialize: 2 controller(s)", "  controller a", "  controller b" });

        log.Write("  controller a");
        Assert.Empty(_inner.Messages);
        _ = log.End(out bool same);

        Assert.False(same);
        Assert.Equal(new[] { "  controller a" }, _inner.Messages);
    }

    [Fact]
    public void RejectsMissingArguments() {
        Assert.Throws<ArgumentNullException>(() => new ScanLog(null!));
        Assert.Throws<ArgumentNullException>(() => new ScanLog(_inner).Begin(null!));
    }
}
