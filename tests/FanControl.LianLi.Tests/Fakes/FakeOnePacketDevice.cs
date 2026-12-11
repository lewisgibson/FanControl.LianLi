using System;
using System.Collections.Generic;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Tests.Fakes;

/// <summary>
/// A WinUSB device that answers every command with one packet (a FLEX receiver, the HydroShift II
/// OLED Curve's pump MCU) as its IN endpoint behaves: each write puts its reply in the endpoint, where
/// it waits until a read takes it, and a read that finds nothing fails as
/// <see cref="WinUsbTransport.Read"/> does, with <see cref="DeviceReplyMissingException"/>. A reply made
/// late (<see cref="LateReplies"/>) is not there for the read that waits for it, but stays for the next.
/// </summary>
internal sealed class FakeOnePacketDevice : IDeviceTransport {
    /// <summary>The device's answer to each command written; null for a command it does not answer.</summary>
    public Func<byte[], byte[]?> Answer { get; set; } = _ => null;

    /// <summary>How many of the next reads find nothing although a packet is waiting: replies that come later than the read.</summary>
    public int LateReplies { get; set; }

    /// <summary>
    /// The commands whose reply comes later than the read made right after them: that read finds
    /// nothing, and the reply stays for the next.
    /// </summary>
    public Func<byte[], bool> LateReplyFor { get; set; } = _ => false;

    /// <summary>Whether the device answers at all: while false a write puts nothing in the endpoint.</summary>
    public bool Answers { get; set; } = true;

    /// <summary>The packets waiting in the endpoint, oldest first.</summary>
    public Queue<byte[]> Endpoint { get; } = new Queue<byte[]>();

    public List<byte[]> Writes { get; } = new List<byte[]>();

    public int Reads { get; private set; }

    // Whether the reply to the last command written is late for the read after it.
    private bool _replyLate;

    public bool CanWrite => true;

    public int Generation => 0;

    public bool IsFaulted => false;

    public void Write(byte[] report) {
        Writes.Add((byte[])report.Clone());
        byte[]? reply = Answers ? Answer(report) : null;
        if (reply != null) {
            var packet = new byte[64];
            Array.Copy(reply, packet, Math.Min(reply.Length, packet.Length));
            Endpoint.Enqueue(packet);
            _replyLate = LateReplyFor(report);
        }
    }

    public byte[] Read(int length) {
        Reads++;
        if (_replyLate) {
            _replyLate = false;
            throw new DeviceReplyMissingException("WinUSB interrupt-IN read returned no data.");
        }

        if (LateReplies > 0 && Endpoint.Count > 0) {
            LateReplies--;
            throw new DeviceReplyMissingException("WinUSB interrupt-IN read returned no data.");
        }

        if (Endpoint.Count == 0) {
            throw new DeviceReplyMissingException("WinUSB interrupt-IN read returned no data.");
        }

        var buffer = new byte[length];
        byte[] packet = Endpoint.Dequeue();
        Array.Copy(packet, buffer, Math.Min(packet.Length, length));
        return buffer;
    }

    public void SetFeature(byte[] report) => throw new NotSupportedException();

    public byte[] GetInputReport(byte reportId, int length) => throw new NotSupportedException();

    public void VendorWrite(byte request, ushort index, byte[] data) => throw new NotSupportedException();

    public byte[] VendorRead(byte request, ushort index, int length) => throw new NotSupportedException();

    public void Dispose() {
    }
}
