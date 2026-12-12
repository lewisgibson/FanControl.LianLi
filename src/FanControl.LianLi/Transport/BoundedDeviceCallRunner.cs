using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using FanControl.LianLi.Logging;

namespace FanControl.LianLi.Transport;

/// <summary>
/// The production <see cref="IDeviceCallRunner"/>: <see cref="BoundedDeviceCall"/> on a real thread,
/// with a failure that lands after the caller gave up written to the plugin log. That failure is often
/// the only record of what the wedged device finally did - the open that failed, the close that threw -
/// once the timeout line has already been written. A device whose open keeps hanging is retried on
/// every backoff slot for as long as it stays wedged, so each failure is written the first time it is
/// seen for its operation (up to <see cref="MaximumTextsWritten"/> of them), and a repeat of one
/// already written, or any failure past that many, is only counted, then summed up in one line at most
/// once an hour.
/// </summary>
internal sealed class BoundedDeviceCallRunner : IDeviceCallRunner {
    // A repeat of a late failure already written is summed up at most this often.
    internal const long SummaryIntervalMilliseconds = LogVolume.HourMilliseconds;

    // The most distinct failure texts written for one operation. A failure whose text carries a count
    // or a time would otherwise be new every retry, written every time and kept for good; past this,
    // a new text is counted as a repeat and summed up with the rest.
    internal const int MaximumTextsWritten = 16;

    private readonly ILog _log;
    private readonly IDeviceCallClock _clock;

    // The late failures written so far and the repeats not yet summed up, by operation. Late
    // failures are reported on the abandoned calls' own threads, so this is guarded by itself.
    private readonly Dictionary<string, LateFailures> _late = new Dictionary<string, LateFailures>(StringComparer.Ordinal);

    public BoundedDeviceCallRunner(ILog log, IDeviceCallClock clock) {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public bool TryRun(
        string operation, Action<CancellationToken> call, int timeoutMilliseconds, Action onTimeout, Action onReturned) {
        if (operation is null) {
            throw new ArgumentNullException(nameof(operation));
        }

        return BoundedDeviceCall.TryRun(
            call,
            timeoutMilliseconds,
            onTimeout,
            failure => ReportLate(operation, timeoutMilliseconds, failure),
            onReturned);
    }

    // Runs on the abandoned call's thread, so it only takes the lock and writes to the log, neither of
    // which throws.
    private void ReportLate(string operation, int timeoutMilliseconds, Exception failure) {
        string text = failure.GetType().Name + ": " + failure.Message;
        string line;
        lock (_late) {
            long now = _clock.NowMilliseconds;
            if (!_late.TryGetValue(operation, out LateFailures? late)) {
                late = new LateFailures();
                _late.Add(operation, late);
            }

            if (late.Written.Count < MaximumTextsWritten && late.Written.Add(text)) {
                line = string.Format(
                    CultureInfo.InvariantCulture,
                    "  {0} failed after its {1} ms bound had already given up on it: {2}",
                    operation,
                    timeoutMilliseconds,
                    text);
            } else if (CountRepeat(late, now)) {
                line = string.Format(
                    CultureInfo.InvariantCulture,
                    "  {0} failed after its {1} ms bound had already given up on it {2} more time(s) since its last line, the last: {3}",
                    operation,
                    timeoutMilliseconds,
                    late.Repeats,
                    text);
                late.Repeats = 0;
            } else {
                return;
            }

            late.LastLineAt = now;
        }

        _log.Write(line);
    }

    // A repeat of a late failure already written: true when an hour has passed since the operation's
    // last line, so the repeats counted since are summed up now.
    private static bool CountRepeat(LateFailures late, long now) {
        late.Repeats++;
        return now - late.LastLineAt >= SummaryIntervalMilliseconds;
    }

    // One operation's late failures. Guarded by the runner's dictionary.
    private sealed class LateFailures {
        public HashSet<string> Written { get; } = new HashSet<string>(StringComparer.Ordinal);

        public int Repeats { get; set; }

        public long LastLineAt { get; set; }
    }
}
