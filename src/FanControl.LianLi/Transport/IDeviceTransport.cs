using System;

namespace FanControl.LianLi.Transport;

/// <summary>
/// The single seam through which the plugin performs USB I/O, over HID or WinUSB. Everything
/// above <c>Transport/</c> depends only on this interface, never on hid.dll or WinUSB,
/// which makes the protocol and worker layers trivially fakeable in tests.
/// </summary>
internal interface IDeviceTransport : IDisposable {
    /// <summary>True when the underlying stream accepts writes.</summary>
    bool CanWrite { get; }

    /// <summary>
    /// How many times the transport has lost its handle to the device (a USB re-enumeration
    /// across sleep/wake or hibernate, a device gone); <c>0</c> for a handle that has never
    /// faulted. It moves on the moment the handle faults, before the next transfer reopens the
    /// device inside its own call, so a controller sees it before anything reaches the reopened
    /// device, which may have reset or be another device on the same path. A controller compares
    /// it against the value it last set the device up (or identified it) under. One that
    /// identifies the device reads its identity first, whatever <see cref="IsFaulted"/> says, since
    /// that read is what reopens the path; one that sets the device up waits until
    /// <see cref="IsFaulted"/> is false again, so its setup writes (and any saved lighting) go to
    /// a device that is back. Read on the worker thread only.
    /// </summary>
    int Generation { get; }

    /// <summary>
    /// Whether the handle is known not to reach the device: a transfer faulted it and none has
    /// reopened it since. While true every transfer is refused fast, or reopens the device inside
    /// its own call on the backoff schedule. Read on the worker thread only.
    /// </summary>
    bool IsFaulted { get; }

    /// <summary>
    /// Write a raw output report. A write starts a new request/reply exchange, so both transports
    /// first discard whatever input is queued and unread: read the reply to one write before making
    /// the next. No-ops if the stream is not writable.
    /// </summary>
    void Write(byte[] report);

    /// <summary>
    /// Send a raw HID feature report (SET_REPORT(Feature) / <c>HidD_SetFeature</c>). This is the Uni
    /// family's whole control path: set-speed, manual-mode, the RPM primer, and ARGB sync are all
    /// feature reports, as are the lighting effect, fan-quantity, and frame-latch commands - only
    /// lighting colour data goes through <see cref="Write"/> as an output report. A short command
    /// prefix is padded up to the device's feature report length by the transport. No-ops if the
    /// stream is not writable.
    /// </summary>
    void SetFeature(byte[] report);

    /// <summary>
    /// Read an input report of <paramref name="length"/> bytes for the given
    /// <paramref name="reportId"/>. The returned buffer has byte 0 set to the
    /// report id, matching the controller's report layout.
    /// </summary>
    byte[] GetInputReport(byte reportId, int length);

    /// <summary>
    /// Read a raw interrupt-IN report of <paramref name="length"/> bytes from the
    /// device's input endpoint (an overlapped <c>ReadFile</c>), bounded by a read timeout so
    /// a silent device cannot freeze the caller. Used by the 0x0416 command-packet
    /// family, which answers a handshake or telemetry write on the interrupt-IN
    /// endpoint; the Uni 0x0CF2 family does not stream input reports and pulls RPM
    /// with <see cref="GetInputReport"/> instead.
    /// </summary>
    byte[] Read(int length);

    /// <summary>
    /// A USB vendor OUT control transfer on the default control pipe: <paramref name="data"/> sent
    /// with bRequest <paramref name="request"/> and wIndex <paramref name="index"/> (bmRequestType
    /// 0x40, vendor to the device; wValue 0). The request number is the device's, so the protocol that
    /// knows it passes it in. This is the original Uni Hub's whole control path: register writes on
    /// its WinUSB interface. Throws <see cref="System.IO.IOException"/> when the transfer fails or the
    /// device takes fewer bytes than were sent, and <see cref="NotSupportedException"/> from a
    /// transport whose device takes no control transfers (the HID and WinUSB pipe transports).
    /// </summary>
    void VendorWrite(byte request, ushort index, byte[] data);

    /// <summary>
    /// A USB vendor IN control transfer on the default control pipe: up to <paramref name="length"/>
    /// bytes read with bRequest <paramref name="request"/> and wIndex <paramref name="index"/>
    /// (bmRequestType 0xC0, vendor from the device; wValue 0). Returns what arrived, which may be
    /// shorter than asked. Throws as <see cref="VendorWrite"/> does.
    /// </summary>
    byte[] VendorRead(byte request, ushort index, int length);
}
