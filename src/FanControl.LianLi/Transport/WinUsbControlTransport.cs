using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using FanControl.LianLi.Logging;

namespace FanControl.LianLi.Transport;

/// <summary>
/// An <see cref="IDeviceTransport"/> over a WinUSB interface that takes vendor control transfers on
/// the default control pipe and nothing else - no pipes, no HID reports - which is all the original
/// Uni Hub takes (see <c>LegacyUniHubProtocol</c>). Unlike <see cref="WinUsbTransport"/> it sets up
/// no endpoint pipes, since the hub's WinUSB interface carries none the plugin uses. Every call that
/// reaches the device - transfer, reopen, close - is bounded, as in the other transports. A transfer
/// that runs out its bound or fails faults the handle, and the next transfer reopens it on the
/// <see cref="DoublingBackoff"/> schedule; the one exception is a stall, the device refusing that one
/// request, which faults the handle only when several come in a row. The open, the fault latch, the
/// reopen and the close are <see cref="WinUsbConnection"/>'s, shared with <see cref="WinUsbTransport"/>;
/// the one difference in the open is that a control pipe timeout Windows refuses is logged and the
/// open goes on, where <see cref="WinUsbTransport"/> fails the open, since its pipe reads rely on
/// their timeouts and every call here is bounded anyway.
/// </summary>
internal sealed class WinUsbControlTransport : IDeviceTransport {
    // The control pipe (endpoint 0) and the time one control transfer on it may take. A healthy hub
    // answers within milliseconds; this only runs out on one that is not answering.
    private const byte ControlPipe = 0x00;
    private const uint ControlTransferTimeoutMilliseconds = 1000;

    // The whole call is bounded around the pipe timeout, as WinUsbTransport bounds its transfers.
    private const int CallTimeoutMilliseconds = 1500;

    // bmRequestType of a vendor request to the device (USB 2.0, 9.3): host to device or device to
    // host, vendor type, device recipient.
    private const byte VendorOutRequestType = 0x40;
    private const byte VendorInRequestType = 0xC0;

    // ERROR_GEN_FAILURE, what WinUSB returns when the device stalls a control request: the device
    // refusing that one request, which a reopen would not change, so one alone leaves the handle be.
    private const int StallError = 31;

    // Which codes a handle left on a re-enumerated hub returns is not known (it may be any of 22, 31,
    // 433, 1167 and more), so every other failure faults the handle, and so does a run of stalls with
    // nothing going through between them. A reopen is cheap; a handle that never reopens holds the
    // fans at their last speed until FanControl restarts.
    private const int StallsBeforeFault = 3;

    // Added to an open refused because another process holds the interface: WinUSB lets one process
    // hold it at a time. FanControl's own app and its service hold it too, each in turn, while they
    // hand the plugin over to each other.
    private const string HeldElsewhereHint =
        "Another process has the Uni Hub open: OpenRGB, L-Connect 1, or FanControl's own app or service while they hand over to each other. Only one can drive it at a time.";

    private readonly IWinUsbApi _api;
    private readonly DeviceCallGate _calls;

    // The interface, its fault latch and its reopen, shared with WinUsbTransport.
    private readonly WinUsbConnection _connection;

    // Stalls in a row with nothing going through between them; a reopened handle starts its own run.
    // Worker-thread only.
    private int _consecutiveStalls;

    private WinUsbControlTransport(WinUsbConnection connection, IWinUsbApi api, DeviceCallGate calls) {
        _connection = connection;
        _api = api;
        _calls = calls;
    }

    /// <summary>
    /// Open the WinUSB interface at <paramref name="devicePath"/>. Throws <see cref="IOException"/>
    /// when Windows refuses, and <see cref="OperationCanceledException"/> once <paramref name="token"/>
    /// is cancelled, before its next native call. The caller bounds the open.
    /// </summary>
    public static WinUsbControlTransport Open(
        string devicePath, ILog log, IWinUsbApi api, DeviceCallGate calls, CancellationToken token) {
        if (string.IsNullOrEmpty(devicePath)) {
            throw new ArgumentException("Device path is required.", nameof(devicePath));
        }

        if (log is null) {
            throw new ArgumentNullException(nameof(log));
        }

        if (api is null) {
            throw new ArgumentNullException(nameof(api));
        }

        if (calls is null) {
            throw new ArgumentNullException(nameof(calls));
        }

        WinUsbConnection connection = WinUsbConnection.Open(
            devicePath,
            api,
            calls,
            log,
            new ControlPipeTimeout(devicePath, log, calls).Set,
            HeldElsewhereHint,
            token);
        return new WinUsbControlTransport(connection, api, calls);
    }

    public bool CanWrite => true;

    public int Generation => _connection.Generation;

    public bool IsFaulted => _connection.IsFaulted;

    public void VendorWrite(byte request, ushort index, byte[] data) {
        if (data is null) {
            throw new ArgumentNullException(nameof(data));
        }

        int transferred = Transfer(
            "vendor write 0x" + index.ToString("X4", CultureInfo.InvariantCulture),
            VendorOutRequestType,
            request,
            index,
            data);
        if (transferred != data.Length) {
            throw new IOException(string.Format(
                CultureInfo.InvariantCulture,
                "vendor write 0x{0:X4} took {1} of {2} bytes",
                index,
                transferred,
                data.Length));
        }
    }

    public byte[] VendorRead(byte request, ushort index, int length) {
        if (length <= 0) {
            throw new ArgumentOutOfRangeException(nameof(length), "A read asks for at least one byte.");
        }

        byte[] buffer = new byte[length];
        int transferred = Transfer(
            "vendor read 0x" + index.ToString("X4", CultureInfo.InvariantCulture),
            VendorInRequestType,
            request,
            index,
            buffer);
        if (transferred == length) {
            return buffer;
        }

        byte[] received = new byte[transferred];
        Array.Copy(buffer, received, transferred);
        return received;
    }

    public void Write(byte[] report)
        => throw new NotSupportedException("The Uni Hub's WinUSB interface takes only vendor control transfers.");

    public void SetFeature(byte[] report)
        => throw new NotSupportedException("The Uni Hub's WinUSB interface has no HID feature reports.");

    public byte[] GetInputReport(byte reportId, int length)
        => throw new NotSupportedException("The Uni Hub's WinUSB interface has no HID input reports.");

    public byte[] Read(int length)
        => throw new NotSupportedException("The Uni Hub's WinUSB interface takes only vendor control transfers.");

    // One control transfer under the call bound. Returns the bytes moved; throws IOException for a
    // transfer that failed, faulting the handle unless it was a stall short of a run of them.
    private int Transfer(string operation, byte requestType, byte request, ushort index, byte[] buffer) {
        _connection.EnsureOpen(operation);

        WinUsbConnection.Handles opened = _connection.Current;
        bool succeeded = false;
        int transferred = 0;
        int error = 0;
        string cancelOutcome = string.Empty;
        // A call the gate refuses (an earlier one to this device still stuck) cannot reach here: a
        // stuck transfer faults the handle, and the next transfer goes to the reopen first, which the
        // gate refuses in turn, so the refusal surfaces from EnsureOpen.
        bool completed = _calls.TryRun(
            _connection.DevicePath,
            _connection.Describe(operation),
            token => {
                token.ThrowIfCancellationRequested();
                succeeded = _api.ControlTransfer(
                    opened.Interface, requestType, request, 0, index, buffer, out transferred, out error);
            },
            CallTimeoutMilliseconds,
            () => cancelOutcome = CancelPending(opened));

        if (!completed) {
            Fault();
            throw new IOException(string.Format(
                CultureInfo.InvariantCulture,
                "{0} did not return within {1} ms; {2}; device unresponsive, handle faulted.",
                operation,
                CallTimeoutMilliseconds,
                cancelOutcome));
        }

        if (succeeded) {
            _consecutiveStalls = 0;
            return transferred;
        }

        if (error == StallError && ++_consecutiveStalls < StallsBeforeFault) {
            throw new IOException(string.Format(
                CultureInfo.InvariantCulture, "{0} failed (error {1}); the device refused it.", operation, error));
        }

        string run = error == StallError
            ? string.Format(CultureInfo.InvariantCulture, ", {0} in a row", _consecutiveStalls)
            : string.Empty;
        Fault();
        throw new IOException(string.Format(
            CultureInfo.InvariantCulture, "{0} failed (error {1}{2}); handle faulted for a reopen.", operation, error, run));
    }

    // A transfer that ran out its bound: cancel whatever the process has pending on the device
    // handle, which waits for nothing, and say how it went for the fault line.
    private string CancelPending(WinUsbConnection.Handles opened) {
        return _api.CancelPendingIo(opened.Device, out int error)
            ? "pending I/O cancelled"
            : string.Format(CultureInfo.InvariantCulture, "cancel of pending I/O failed (error {0})", error);
    }

    // A reopened handle starts its own run of stalls.
    private void Fault() {
        _consecutiveStalls = 0;
        _connection.Fault();
    }

    public void Dispose() => _connection.Dispose();

    // Give the control pipe its transfer timeout on a freshly bound interface, at the open and at
    // every reopen. A refused timeout is logged once per device for the process (DeviceCallGate.NoteOnce),
    // not at every reopen nor at every open a refresh or a stand-in's rebuild makes, and the open
    // goes on: WinUSB's own default then applies, and every call is bounded regardless. An open given
    // up on during that call goes no further: nothing will take the handles, so the open releases them
    // rather than leaving them for Windows to reclaim. Worker-thread only after the open, like the
    // reopens that call it.
    private sealed class ControlPipeTimeout {
        private readonly string _devicePath;
        private readonly ILog _log;
        private readonly DeviceCallGate _calls;

        public ControlPipeTimeout(string devicePath, ILog log, DeviceCallGate calls) {
            _devicePath = devicePath;
            _log = log;
            _calls = calls;
        }

        public void Set(IWinUsbApi api, SafeHandle usbInterface, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            if (!api.SetPipeTransferTimeout(usbInterface, ControlPipe, ControlTransferTimeoutMilliseconds, out int error)
                && _calls.NoteOnce("control pipe timeout refused " + _devicePath)) {
                _log.Write(string.Format(
                    CultureInfo.InvariantCulture,
                    "  WinUsb_SetPipePolicy(control pipe) refused for {0} (error {1}); WinUSB's default timeout applies (logged once for this device)",
                    _devicePath,
                    error));
            }

            token.ThrowIfCancellationRequested();
        }
    }
}
