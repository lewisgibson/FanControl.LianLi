using System;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Devices;

/// <summary>
/// Keeps the replies of a WinUSB device that answers every command with one packet (a FLEX
/// receiver, the HydroShift II OLED Curve's pump MCU) in turn with the commands. A reply that comes
/// later than the read waits for it stays in the device's IN endpoint, where the next exchange reads
/// it as its own reply and leaves its own behind, and so on for good: the write's
/// <c>WinUsb_FlushPipe</c> drops only what WinUSB has already taken from the device. L-Connect reads
/// the pipe empty after every reply it reads (LibUsbDotNet's <c>ReadFlush</c>, called by
/// <c>WinUsbLed.Led_ReadStrict</c>, <c>WinUsb.Led_Read</c> and the pump's <c>WinUsb.Read</c>), so a
/// late reply costs it one exchange. The plugin drains only once its owner has seen a slip (a reply
/// that did not come, or one echoing another command), since every read that finds the pipe empty
/// costs the pipe's whole timeout: the next exchange begins by reading and discarding packets
/// until a read comes back empty. Worker-thread only, like the controller that owns it.
/// </summary>
internal sealed class StaleReplyDrain {
    /// <summary>
    /// The most packets one drain discards. <c>ReadFlush</c> reads up to 128 of 10 ms each; a device
    /// that answers each command with one packet has at most a few waiting, and one still sending
    /// after this many is drained again at the next slip rather than holding the worker here.
    /// </summary>
    public const int MaximumPackets = 8;

    private readonly IDeviceTransport _transport;
    private readonly int _packetLength;

    public StaleReplyDrain(IDeviceTransport transport, int packetLength) {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        if (packetLength <= 0) {
            throw new ArgumentOutOfRangeException(nameof(packetLength), "A packet is at least one byte.");
        }

        _packetLength = packetLength;
    }

    /// <summary>Whether a slip has been seen since the last drain, so the next exchange drains first.</summary>
    public bool IsSlipped { get; private set; }

    /// <summary>A reply did not come, or came out of turn: the next exchange drains the pipe first.</summary>
    public void Slipped() => IsSlipped = true;

    /// <summary>
    /// When a slip has been seen, read and discard packets until a read finds none, at most
    /// <see cref="MaximumPackets"/>, and return how many were discarded; null when there was no
    /// slip to drain. A read that fails for any other reason than finding nothing propagates, and
    /// the next exchange drains again.
    /// </summary>
    public int? DrainIfSlipped() {
        if (!IsSlipped) {
            return null;
        }

        int drained = 0;
        while (drained < MaximumPackets) {
            try {
                _ = _transport.Read(_packetLength);
            } catch (DeviceReplyMissingException) {
                // The empty pipe the drain reads towards, not a failure: the owner logs what was discarded.
                break;
            }

            drained++;
        }

        IsSlipped = false;
        return drained;
    }
}
