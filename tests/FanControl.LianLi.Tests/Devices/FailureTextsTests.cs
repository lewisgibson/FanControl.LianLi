using FanControl.LianLi.Devices;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>The different failure texts one run writes: each once, and no more than a few.</summary>
public sealed class FailureTextsTests {
    [Fact]
    public void ATextIsNewOnce_TwoTakingTurnsAreNewOnceEach_AndAClearedRunStartsAgain() {
        var texts = new FailureTexts();

        Assert.True(texts.IsNew("reopen pending"));
        Assert.True(texts.IsNew("reopen failed"));
        Assert.False(texts.IsNew("reopen pending"));
        Assert.False(texts.IsNew("reopen failed"));

        texts.Clear();
        Assert.True(texts.IsNew("reopen pending"));
    }

    [Fact]
    public void PastTheMaximum_NoTextIsNew_ThoseSeenIncluded() {
        var texts = new FailureTexts();
        for (int i = 0; i < FailureTexts.MaximumWritten; i++) {
            Assert.True(texts.IsNew("reply 13 " + i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        Assert.False(texts.IsNew("reply 13 ff"));
        Assert.False(texts.IsNew("reply 13 0"));
    }
}
