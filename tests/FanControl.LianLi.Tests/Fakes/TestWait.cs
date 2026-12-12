using System;

namespace FanControl.LianLi.Tests.Fakes;

/// <summary>
/// How long a test waits for something another thread is sure to do: a loop's first tick, a
/// background build finishing, an abandoned call returning once released. A wait like that returns
/// the moment the thing happens, so the bound is only ever reached when the code under test is
/// broken; it is long because a loaded CI runner can starve a thread for seconds, and a test that
/// fails there has proved nothing about the code. A wait whose shortness is the point (a bound the
/// plugin itself must keep) states its own bound instead.
/// </summary>
internal static class TestWait {
    /// <summary>The bound on a wait for something that must happen.</summary>
    public static readonly TimeSpan Eventually = TimeSpan.FromSeconds(60);

    /// <summary><see cref="Eventually"/> in milliseconds, for the waits that take an int.</summary>
    public const int EventuallyMilliseconds = 60_000;
}
