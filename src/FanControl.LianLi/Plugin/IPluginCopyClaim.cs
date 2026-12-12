namespace FanControl.LianLi.Plugin;

/// <summary>
/// The process-wide claim on driving the controllers that at most one copy of the plugin holds. A
/// seam so a test can decide whether another copy holds it without a named kernel object.
/// </summary>
internal interface IPluginCopyClaim {
    /// <summary>Take the claim if nothing holds it; true when this now holds it (or already did).</summary>
    bool TryTake();

    /// <summary>Give the claim up, if this holds it. Safe to call when it does not.</summary>
    void Release();

    /// <summary>
    /// Asked when <see cref="TryTake"/> fails: whether what holds the claim may be another copy of
    /// the plugin in this process. False only when no other copy here has ever tried to take it, so
    /// the holder is some other program that took the name first.
    /// </summary>
    bool MayBeHeldByACopy();
}
