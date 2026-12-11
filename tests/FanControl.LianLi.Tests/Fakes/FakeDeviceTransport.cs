using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Tests.Fakes;

internal sealed class FakeDeviceTransport : IDeviceTransport {
    private readonly object _lock = new object();

    public List<byte[]> Writes { get; } = new List<byte[]>();

    /// <summary>Feature reports passed to <see cref="SetFeature"/>, in order.</summary>
    public List<byte[]> Features { get; } = new List<byte[]>();

    /// <summary>
    /// Every transfer in order across both report kinds: <c>true</c> = feature
    /// report (<see cref="SetFeature"/>), <c>false</c> = output report
    /// (<see cref="Write"/>). Lets a test assert the exact replay sequence.
    /// </summary>
    public List<KeyValuePair<bool, byte[]>> Transfers { get; } = new List<KeyValuePair<bool, byte[]>>();

    /// <summary>Number of <see cref="GetInputReport"/> calls, for asserting a read did or did not happen.</summary>
    public int ReadCount { get; private set; }

    /// <summary>
    /// Replies dequeued in order from <see cref="Read"/>, simulating the 0x0416
    /// interrupt-IN answers a device sends after a command write. A reply shorter than
    /// the requested length is zero-padded; an empty queue yields an all-zero buffer. The real
    /// transports empty their input queue before every write, so the replies held here stand for what
    /// arrives after the write; the fake does not model the flush.
    /// </summary>
    public Queue<byte[]> ReadReplies { get; } = new Queue<byte[]>();

    /// <summary>Number of <see cref="Read"/> (interrupt-IN) calls.</summary>
    public int InterruptReadCount { get; private set; }

    /// <summary>
    /// When set, <see cref="Read"/> answers with what this returns for the last report written,
    /// whenever <see cref="ReadReplies"/> is empty: a device that answers every request, for a test
    /// that runs the worker for longer than a queue of replies would last.
    /// </summary>
    public Func<byte[], byte[]>? ReplyFor { get; set; }

    private byte[]? _lastWrite;

    /// <summary>
    /// When set, a <see cref="Read"/> with nothing queued throws <see cref="DeviceReplyMissingException"/>,
    /// as the real transports do for a reply that never comes, instead of yielding zeros.
    /// </summary>
    public bool MissingRepliesThrow { get; set; }

    /// <summary>
    /// When set, <see cref="GetInputReport"/> and <see cref="Read"/> block on this event before
    /// returning, letting a test hold a tick mid-read (simulating the slow post-hibernate HID read
    /// that stalls the keepalive thread while it holds the tick gate, or a dongle slow to answer).
    /// </summary>
    public ManualResetEventSlim? BlockReadsUntil { get; set; }

    /// <summary>Buffer returned (copied) from <see cref="GetInputReport"/>.</summary>
    public byte[] InputReport { get; set; } = new byte[65];

    /// <summary>When set, <see cref="GetInputReport"/> throws, simulating a device fault.</summary>
    public bool FailReads { get; set; }

    /// <summary>When set, <see cref="Write"/> throws - the output-report path (e.g. lighting colours).</summary>
    public bool FailWrites { get; set; }

    /// <summary>When set, <see cref="Write"/> throws for each report it returns true for.</summary>
    public Func<byte[], bool>? FailWrite { get; set; }

    /// <summary>When set, <see cref="SetFeature"/> throws - the feature-report path (fan control and lighting effects).</summary>
    public bool FailFeatures { get; set; }

    public bool IsDisposed { get; private set; }

    public bool CanWrite => true;

    /// <summary>
    /// Settable so a test can simulate the transport having reopened the device after a handle
    /// fault (a sleep/wake) and assert that the controller replays its setup on the next tick.
    /// </summary>
    public int Generation { get; set; }

    /// <summary>
    /// Settable so a test can simulate the transport having lost its handle and not reopened it yet
    /// (the device is off the bus), and assert that the controller replays nothing until it is back.
    /// </summary>
    public bool IsFaulted { get; set; }

    public void Write(byte[] report) {
        if (FailWrites || (FailWrite?.Invoke(report) ?? false)) {
            throw new IOException("simulated device write failure");
        }

        lock (_lock) {
            var copy = (byte[])report.Clone();
            Writes.Add(copy);
            Transfers.Add(new KeyValuePair<bool, byte[]>(false, copy));
            _lastWrite = copy;
        }
    }

    public void SetFeature(byte[] report) {
        if (FailFeatures) {
            throw new IOException("simulated device feature-report failure");
        }

        lock (_lock) {
            var copy = (byte[])report.Clone();
            Features.Add(copy);
            Transfers.Add(new KeyValuePair<bool, byte[]>(true, copy));
        }
    }

    public byte[] GetInputReport(byte reportId, int length) {
        if (FailReads) {
            throw new IOException("simulated device read failure");
        }

        byte[] buffer;
        lock (_lock) {
            ReadCount++;
            buffer = new byte[length];
            Array.Copy(InputReport, buffer, Math.Min(InputReport.Length, length));
        }

        // Block outside the lock so a test holding a tick mid-read does not deadlock the fake's own
        // bookkeeping. The counters above already reflect that the read started before it blocks.
        BlockReadsUntil?.Wait();
        return buffer;
    }

    public byte[] Read(int length) {
        if (FailReads) {
            throw new IOException("simulated device read failure");
        }

        byte[] buffer;
        lock (_lock) {
            InterruptReadCount++;
            if (MissingRepliesThrow && ReadReplies.Count == 0) {
                throw new DeviceReplyMissingException("simulated reply that never came");
            }

            buffer = new byte[length];
            byte[]? reply = ReadReplies.Count > 0
                ? ReadReplies.Dequeue()
                : _lastWrite is byte[] written ? ReplyFor?.Invoke(written) : null;
            if (reply != null) {
                Array.Copy(reply, buffer, Math.Min(reply.Length, length));
            }
        }

        // Outside the lock, as GetInputReport blocks: the counters show the read started.
        BlockReadsUntil?.Wait();
        return buffer;
    }

    /// <summary>
    /// A copy of <see cref="Transfers"/> taken under the fake's lock, for a test that reads the log
    /// while the keepalive worker is still appending to it.
    /// </summary>
    public KeyValuePair<bool, byte[]>[] SnapshotTransfers() {
        lock (_lock) {
            return Transfers.ToArray();
        }
    }

    public void Clear() {
        lock (_lock) {
            Writes.Clear();
            Features.Clear();
            Transfers.Clear();
            ReadCount = 0;
            InterruptReadCount = 0;
        }
    }

    /// <summary>Every vendor OUT transfer, in order: the register and the data written to it.</summary>
    public List<KeyValuePair<ushort, byte[]>> VendorWrites { get; } = new List<KeyValuePair<ushort, byte[]>>();

    /// <summary>A snapshot of <see cref="VendorWrites"/>, safe to take while a worker is writing.</summary>
    public KeyValuePair<ushort, byte[]>[] VendorWritesSnapshot() {
        lock (_lock) {
            return VendorWrites.ToArray();
        }
    }

    /// <summary>The registers vendor IN transfers read, in order.</summary>
    public List<ushort> VendorReads { get; } = new List<ushort>();

    /// <summary>The bRequest of every vendor transfer, writes and reads, in order.</summary>
    public List<byte> VendorRequests { get; } = new List<byte>();

    /// <summary>What a vendor read of a register answers with; null (or unset) answers zeros of the length asked.</summary>
    public Func<ushort, int, byte[]?>? VendorReplyFor { get; set; }

    /// <summary>When set, every vendor transfer throws <see cref="IOException"/>.</summary>
    public bool FailVendor { get; set; }

    /// <summary>When set, a vendor write to a register it matches throws <see cref="IOException"/>.</summary>
    public Func<ushort, bool>? FailVendorWriteWhen { get; set; }

    /// <summary>When set, a vendor write whose register and data it matches throws <see cref="IOException"/>.</summary>
    public Func<ushort, byte[], bool>? FailVendorWriteOf { get; set; }

    public void VendorWrite(byte request, ushort index, byte[] data) {
        lock (_lock) {
            if (FailVendor || (FailVendorWriteWhen?.Invoke(index) ?? false) || (FailVendorWriteOf?.Invoke(index, data) ?? false)) {
                throw new IOException("simulated vendor write failure");
            }

            VendorRequests.Add(request);
            VendorWrites.Add(new KeyValuePair<ushort, byte[]>(index, (byte[])data.Clone()));
        }
    }

    public byte[] VendorRead(byte request, ushort index, int length) {
        lock (_lock) {
            if (FailVendor) {
                throw new IOException("simulated vendor read failure");
            }

            VendorRequests.Add(request);
            VendorReads.Add(index);
            return VendorReplyFor?.Invoke(index, length) ?? new byte[length];
        }
    }

    /// <summary>When set, <see cref="Dispose"/> throws this after marking the transport disposed.</summary>
    public Exception? DisposeFault { get; set; }

    public void Dispose() {
        IsDisposed = true;
        if (DisposeFault != null) {
            throw DisposeFault;
        }
    }
}
