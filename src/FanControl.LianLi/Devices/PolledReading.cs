namespace FanControl.LianLi.Devices;

/// <summary>
/// A wired controller's last reading (a fan's RPM, a coolant temperature) with the number of the poll
/// that took it, which reads as nothing once more than <see cref="LifetimePolls"/> polls have passed
/// without a fresh one. A controller that stops answering already forgets its readings after thirty
/// failed polls; this covers the polls that do not fail but bring nothing new - a handshake nobody
/// answered, a TL fan missing from its hub's reply, a reply that echoes another command, a run of
/// garbage reads - so no reading is shown frozen for longer. The age is counted in polls, not by the
/// clock, so a sleep (no polls) or a clock change never ages a reading: after a wake the last readings
/// are kept through the reopen exactly as before. The default value is "nothing read yet".
/// </summary>
internal readonly struct PolledReading {
    /// <summary>
    /// How many polls a reading stays current without a fresh one: the thirty failed polls after which a
    /// controller that stops answering forgets its readings (<c>ControllerLoop</c>). Every answered poll
    /// refreshes every reading it carries, so only a reading that has really stopped coming reaches it.
    /// </summary>
    public const long LifetimePolls = 30;

    private readonly float? _value;
    private readonly long _poll;

    /// <summary>A reading of <paramref name="value"/> (null for one taken but not measured) taken by poll <paramref name="poll"/>.</summary>
    public PolledReading(float? value, long poll) {
        _value = value;
        _poll = poll;
    }

    /// <summary>The value as last read, however old, for a log line naming what is kept.</summary>
    public float? Last => _value;

    /// <summary>The value as of poll <paramref name="currentPoll"/>, or null once more than <see cref="LifetimePolls"/> polls old.</summary>
    public float? ValueAt(long currentPoll)
        => currentPoll - _poll > LifetimePolls ? null : _value;
}
