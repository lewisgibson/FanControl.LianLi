using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;

namespace FanControl.LianLi.Transport;

/// <summary>
/// The <see cref="IVendorControlTransport"/> over a WinUSB interface: vendor control transfers on the
/// default control pipe, and nothing else - no pipes, no HID reports - which is all the original Uni
/// Hub takes (see <see cref="LegacyUniHubProtocol"/>). Unlike <see cref="WinUsbTransport"/> it sets
/// up no endpoint pipes, since the hub's WinUSB interface carries none the plugin uses. Every call
/// that reaches the device - transfer, reopen, close - is bounded, as in the other transports; a
/// transfer that shows the handle no longer reaches the device (it timed out, or Windows says the
/// device is gone) faults the handle, and the next transfer reopens it on the
/// <see cref="DoublingBackoff"/> schedule. A request the device refuses (a stall) is reported as a
/// plain failure and leaves the handle as it is.
/// </summary>
internal sealed class WinUsbControlTransport : IVendorControlTransport {
    // The control pipe (endpoint 0) and the time one control transfer on it may take. A healthy hub
    // answers within milliseconds; this only runs out on one that is not answering.
    private const byte ControlPipe = 0x00;
    private const uint ControlTransferTimeoutMilliseconds = 1000;

    // The whole call is bounded around the pipe timeout, as WinUsbTransport bounds its transfers.
    private const int CallTimeoutMilliseconds = 1500;

    // See HidTransport: a reopen or close on a device that came back from sleep wedged never returns.
    private const int ReopenTimeoutMilliseconds = 2000;
    private const int CloseTimeoutMilliseconds = 2000;

    // Win32 errors a control transfer returns only when its handle no longer reaches the device: the
    // handle is dead, the device was removed (re-enumerated), the transfer ran out its pipe timeout,
    // or it was aborted under it. Anything else - ERROR_GEN_FAILURE for a stalled request, say - is
    // the device answering "no" to that one request.
    private static readonly HashSet<int> HandleFaults = new HashSet<int> {
        2,    // ERROR_FILE_NOT_FOUND
        6,    // ERROR_INVALID_HANDLE
        121,  // ERROR_SEM_TIMEOUT
        995,  // ERROR_OPERATION_ABORTED
        1167, // ERROR_DEVICE_NOT_CONNECTED
    };

    private readonly string _devicePath;
    private readonly ILog _log;
    private readonly IWinUsbApi _api;
    private readonly DeviceCallGate _calls;

    // Replaced by Reopen() after a fault; worker-thread only, like the other transports' handles.
    private OpenedInterface _opened;

    private volatile bool _faulted;
    private readonly DoublingBackoff _reopenBackoff;
    private readonly Dictionary<string, string> _described = new Dictionary<string, string>(StringComparer.Ordinal);
    private int _faultedTransfers;
    private int _generation;
    private int _disposed;

    private WinUsbControlTransport(OpenedInterface opened, string devicePath, ILog log, IWinUsbApi api, DeviceCallGate calls) {
        _opened = opened;
        _devicePath = devicePath;
        _log = log;
        _api = api;
        _calls = calls;
        _reopenBackoff = new DoublingBackoff(DoublingBackoff.DeviceFirstGapMilliseconds, DoublingBackoff.DeviceMaximumGapMilliseconds, calls.Clock);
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

        return new WinUsbControlTransport(OpenInterface(api, devicePath, log, token), devicePath, log, api, calls);
    }

    public bool CanWrite => true;

    public int Generation => _generation;

    public bool IsFaulted => _faulted;

    public void VendorWrite(ushort index, byte[] data) {
        if (data is null) {
            throw new ArgumentNullException(nameof(data));
        }

        int transferred = Transfer(
            "vendor write 0x" + index.ToString("X4", CultureInfo.InvariantCulture),
            LegacyUniHubProtocol.WriteRequestType,
            LegacyUniHubProtocol.WriteRequest,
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

    public byte[] VendorRead(ushort index, int length) {
        if (length <= 0) {
            throw new ArgumentOutOfRangeException(nameof(length), "A read asks for at least one byte.");
        }

        byte[] buffer = new byte[length];
        int transferred = Transfer(
            "vendor read 0x" + index.ToString("X4", CultureInfo.InvariantCulture),
            LegacyUniHubProtocol.ReadRequestType,
            LegacyUniHubProtocol.ReadRequest,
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
    // transfer that failed, faulting the handle when the failure says it no longer reaches the device.
    private int Transfer(string operation, byte requestType, byte request, ushort index, byte[] buffer) {
        EnsureOpen(operation);

        OpenedInterface opened = _opened;
        bool succeeded = false;
        int transferred = 0;
        int error = 0;
        string cancelOutcome = string.Empty;
        // A call the gate refuses (an earlier one to this device still stuck) cannot reach here: a
        // stuck transfer faults the handle, and the next transfer goes to the reopen first, which the
        // gate refuses in turn, so the refusal surfaces from EnsureOpen.
        bool completed = _calls.TryRun(
            _devicePath,
            Describe(operation),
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
            return transferred;
        }

        if (HandleFaults.Contains(error)) {
            Fault();
            throw new IOException(string.Format(
                CultureInfo.InvariantCulture, "{0} failed (error {1}); device gone, handle faulted.", operation, error));
        }

        throw new IOException(string.Format(
            CultureInfo.InvariantCulture, "{0} failed (error {1}); the device refused it.", operation, error));
    }

    // A transfer that ran out its bound: cancel whatever the process has pending on the device
    // handle, which waits for nothing, and say how it went for the fault line.
    private string CancelPending(OpenedInterface opened) {
        return _api.CancelPendingIo(opened.Device, out int error)
            ? "pending I/O cancelled"
            : string.Format(CultureInfo.InvariantCulture, "cancel of pending I/O failed (error {0})", error);
    }

    private void Fault() {
        _faulted = true;
        _generation++;
    }

    // Gate every transfer as the other transports do: a healthy handle passes, a faulted one is
    // reopened now or refused fast, and the refusal is an IOException the worker isolates.
    private void EnsureOpen(string operation) {
        if (!_faulted) {
            return;
        }

        _faultedTransfers++;
        if (!_reopenBackoff.ShouldAttempt()) {
            throw new IOException(string.Format(
                CultureInfo.InvariantCulture, "{0} skipped: WinUSB handle faulted, reopen pending.", operation));
        }

        OpenedInterface stale = _opened;
        var handoff = new OpenHandoff<OpenedInterface>();
        try {
            _ = _calls.TryRun(
                _devicePath,
                Describe("reopen"),
                token => {
                    stale.Dispose();
                    handoff.Complete(OpenInterface(_api, _devicePath, _log, token));
                },
                ReopenTimeoutMilliseconds,
                () => { });
        } catch (IOException ex) {
            throw new IOException(string.Format(
                CultureInfo.InvariantCulture, "{0} skipped: reopen of {1} failed: {2}", operation, _devicePath, ex.Message), ex);
        }

        OpenedInterface? reopened = handoff.Take();
        if (reopened is null) {
            throw new IOException(string.Format(
                CultureInfo.InvariantCulture,
                "{0} skipped: reopen of {1} timed out after {2} ms; device not answering Windows, handle still faulted.",
                operation,
                _devicePath,
                ReopenTimeoutMilliseconds));
        }

        _opened = reopened;
        _faulted = false;
        _reopenBackoff.Reset();
        _log.Write(string.Format(
            CultureInfo.InvariantCulture, "  reopened {0} after {1} faulted transfer(s)", _devicePath, _faultedTransfers));
        _faultedTransfers = 0;
    }

    // Open the interface and bind WinUSB to it, then give the control pipe its transfer timeout. A
    // refused timeout is logged and the open goes on: WinUSB's own default then applies, and every
    // call is bounded regardless.
    private static OpenedInterface OpenInterface(IWinUsbApi api, string devicePath, ILog log, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        SafeHandle device = api.OpenDevice(devicePath, out int error)
            ?? throw new IOException(string.Format(
                CultureInfo.InvariantCulture, "Failed to open WinUSB device at {0} (error {1}).", devicePath, error));

        SafeHandle? usbInterface;
        try {
            token.ThrowIfCancellationRequested();
            usbInterface = api.Initialize(device, out error);
        } catch {
            device.Dispose();
            throw;
        }

        if (usbInterface is null) {
            device.Dispose();
            throw new IOException(string.Format(
                CultureInfo.InvariantCulture, "WinUsb_Initialize failed for {0} (error {1}).", devicePath, error));
        }

        var opened = new OpenedInterface(device, usbInterface);
        try {
            token.ThrowIfCancellationRequested();
            if (!api.SetPipeTransferTimeout(usbInterface, ControlPipe, ControlTransferTimeoutMilliseconds, out error)) {
                log.Write(string.Format(
                    CultureInfo.InvariantCulture,
                    "  WinUsb_SetPipePolicy(control pipe) refused for {0} (error {1}); WinUSB's default timeout applies",
                    devicePath,
                    error));
            }

            // An open given up on during that last call goes no further: nothing will take the
            // handles, so they are released here rather than left for Windows to reclaim.
            token.ThrowIfCancellationRequested();
        } catch {
            opened.Dispose();
            throw;
        }

        return opened;
    }

    private string Describe(string operation) {
        lock (_described) {
            if (!_described.TryGetValue(operation, out string? described)) {
                described = operation + " on " + _devicePath;
                _described.Add(operation, described);
            }

            return described;
        }
    }

    // Bounded and never throwing, like the other transports' Dispose.
    public void Dispose() {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) {
            return;
        }

        OpenedInterface opened = _opened;
        bool closed;
        try {
            closed = _calls.TryRunCleanup(
                _devicePath, Describe("close"), _ => opened.Dispose(), CloseTimeoutMilliseconds, () => { });
        }
#pragma warning disable CA1031 // host boundary: Dispose runs on plugin-owned threads, where an exception ends the FanControl service; the failure is logged
        catch (Exception ex) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  close of {0} failed: {1}: {2}; handles left for Windows to reclaim",
                _devicePath,
                ex.GetType().Name,
                ex.Message));
            return;
        }
#pragma warning restore CA1031

        if (!closed) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  close of {0} timed out after {1} ms; handles left for Windows to reclaim",
                _devicePath,
                CloseTimeoutMilliseconds));
        }
    }

    // The device handle and the WinUSB interface bound to it, released together, the interface first.
    private sealed class OpenedInterface : IDisposable {
        public OpenedInterface(SafeHandle device, SafeHandle usbInterface) {
            Device = device;
            Interface = usbInterface;
        }

        public SafeHandle Device { get; }

        public SafeHandle Interface { get; }

        public void Dispose() {
            try {
                Interface.Dispose();
            } finally {
                Device.Dispose();
            }
        }
    }
}
