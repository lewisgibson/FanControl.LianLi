using System;
using System.Globalization;

namespace FanControl.LianLi.Devices;

/// <summary>
/// One wired channel's RPM as its controller caches it: the last plausible reading and the poll that
/// took it (<see cref="PolledReading"/>), and whether the last read was rejected as garbage
/// (<see cref="ChannelReadDecision"/>). A rejected read keeps the last good value. The start of a run
/// of rejected reads and its end are each handed back once, as the failure (null for the end) and the
/// line for the controller to record in its runs (<see cref="RunLog"/>), outside its lock. Guarded by
/// the owning controller's lock, like the rest of its readings.
/// </summary>
internal sealed class RpmReading {
    private readonly string _label;
    private PolledReading _reading;
    private bool _implausible;

    // label: the channel as its controller's lines name it ("C0:1", "T0:1/2", "G0:1", "H0:pump", "U0:1").
    public RpmReading(string label) {
        _label = label ?? throw new ArgumentNullException(nameof(label));
    }

    /// <summary>The reading as of poll <paramref name="currentPoll"/>; see <see cref="PolledReading.ValueAt"/>.</summary>
    public float? ValueAt(long currentPoll) => _reading.ValueAt(currentPoll);

    /// <summary>Drop the reading, keeping whether the last read was rejected.</summary>
    public void Forget() => _reading = default;

    /// <summary>
    /// Take a decoded reading (the Uni families decode a <see cref="float"/>), taken by poll
    /// <paramref name="poll"/>; returns the change to record, or null.
    /// </summary>
    public (string? Failure, string Line)? Take(float rpm, long poll) {
        if (ChannelReadDecision.IsPlausible(rpm)) {
            _reading = new PolledReading(rpm, poll);
            return Recovered(rpm);
        }

        return Rejected(rpm, ChannelReadDecision.DescribeImplausible(rpm));
    }

    /// <summary>
    /// Take a whole-number reading (the TL hub, the Galahad II, the HydroShift II OLED Curve's pump).
    /// The lines name it as the integer it is; the failure text the runs sum up names it converted to a
    /// <see cref="float"/>, as <see cref="ChannelReadDecision.DescribeImplausible"/> takes it, which can
    /// be written differently for a large value (unlike the hub's, below).
    /// </summary>
    public (string? Failure, string Line)? Take(int rpm, long poll) {
        if (ChannelReadDecision.IsPlausible(rpm)) {
            _reading = new PolledReading(rpm, poll);
            return Recovered(rpm);
        }

        return Rejected(rpm, ChannelReadDecision.DescribeImplausible(rpm));
    }

    /// <summary>
    /// Take the original Uni Hub's reading, null for a reply too short to hold one ("(short reply)");
    /// the lines and the failure text both name it as the integer it is.
    /// </summary>
    public (string? Failure, string Line)? Take(int? rpm, long poll) {
        if (rpm.HasValue && ChannelReadDecision.IsPlausible(rpm.Value)) {
            _reading = new PolledReading(rpm.Value, poll);
            return Recovered(rpm.Value);
        }

        if (_implausible) {
            return null;
        }

        string reading = rpm.HasValue ? rpm.Value.ToString(CultureInfo.InvariantCulture) : "(short reply)";
        return Rejected(reading, "implausible rpm " + reading);
    }

    // The reading is formatted in its own type (a boxed float, int or string), as each controller's
    // lines always have been.
    private (string? Failure, string Line)? Recovered(object rpm) {
        if (!_implausible) {
            return null;
        }

        _implausible = false;
        return (null, string.Format(CultureInfo.InvariantCulture, "{0} rpm recovered ({1})", _label, rpm));
    }

    private (string? Failure, string Line)? Rejected(object rpm, string failure) {
        if (_implausible) {
            return null;
        }

        _implausible = true;
        return (failure, string.Format(
            CultureInfo.InvariantCulture, "{0} implausible rpm {1} ignored, keeping {2}", _label, rpm, ChannelReadDecision.Describe(_reading.Last)));
    }
}
