using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using FanControl.LianLi.Logging;

namespace FanControl.LianLi.Transport;

/// <summary>
/// The open WinUSB interface a WinUSB transport drives, and everything about keeping it open that
/// <see cref="WinUsbTransport"/> and <c>WinUsbControlTransport</c> share: the open itself (the
/// device handle, WinUSB bound to it, then the transport's own pipe setup), the fault latch and its
/// reopen on the <see cref="ReopenSchedule"/>, each operation's name for the bound's log lines, and
/// the bounded close. Each transport keeps only its own transfers. Worker-thread only, like the
/// handles, apart from <see cref="IsFaulted"/> and <see cref="Dispose"/>.
/// </summary>
internal sealed class WinUsbConnection : IDisposable {
    // See HidTransport: a reopen or close on a device that came back from sleep wedged never
    // returns, and either can run on a thread the host waits for.
    private const int ReopenTimeoutMilliseconds = 2000;
    private const int CloseTimeoutMilliseconds = 2000;

    // ERROR_ACCESS_DENIED and ERROR_SHARING_VIOLATION from the open: WinUSB lets one process hold an
    // interface at a time, so another process has it.
    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;

    private readonly IWinUsbApi _api;
    private readonly DeviceCallGate _calls;
    private readonly ILog _log;
    private readonly Setup _setup;
    private readonly string? _heldElsewhereHint;
    private readonly ReopenSchedule _schedule;

    // Each operation's name on this device, built once (see Describe).
    private readonly Dictionary<string, string> _described = new Dictionary<string, string>(StringComparer.Ordinal);

    // Replaced by a reopen after a fault; worker-thread only.
    private Handles _opened;
    private int _disposed;

    private WinUsbConnection(
        Handles opened, string devicePath, IWinUsbApi api, DeviceCallGate calls, ILog log, Setup setup, string? heldElsewhereHint) {
        _opened = opened;
        DevicePath = devicePath;
        _api = api;
        _calls = calls;
        _log = log;
        _setup = setup;
        _heldElsewhereHint = heldElsewhereHint;
        _schedule = new ReopenSchedule(devicePath, calls.Clock, log, calls.ReopenLogOf(devicePath));
    }

    /// <summary>
    /// A transport's own pipe setup, run on the freshly bound interface at every open and reopen. It
    /// checks the token before each native call it makes and throws <see cref="IOException"/> for a
    /// setup the transport cannot run without; the open releases the handles either way.
    /// </summary>
    public delegate void Setup(IWinUsbApi api, SafeHandle usbInterface, CancellationToken token);

    /// <summary>The device path this connection opens.</summary>
    public string DevicePath { get; }

    /// <summary>The handles of the current open; read once per transfer, before the bounded call.</summary>
    public Handles Current => _opened;

    /// <inheritdoc cref="ReopenSchedule.Generation"/>
    public int Generation => _schedule.Generation;

    /// <inheritdoc cref="ReopenSchedule.IsFaulted"/>
    public bool IsFaulted => _schedule.IsFaulted;

    /// <summary>
    /// Open the interface at <paramref name="devicePath"/>, bind WinUSB to it and run
    /// <paramref name="setup"/>. Throws <see cref="IOException"/> when Windows refuses - adding
    /// <paramref name="heldElsewhereHint"/>, when given, to a refusal that says another process holds
    /// the interface - and <see cref="OperationCanceledException"/> once <paramref name="token"/> is
    /// cancelled, before its next native call. The caller bounds the open.
    /// </summary>
    public static WinUsbConnection Open(
        string devicePath,
        IWinUsbApi api,
        DeviceCallGate calls,
        ILog log,
        Setup setup,
        string? heldElsewhereHint,
        CancellationToken token) {
        if (string.IsNullOrEmpty(devicePath)) {
            throw new ArgumentException("Device path is required.", nameof(devicePath));
        }

        if (api is null) {
            throw new ArgumentNullException(nameof(api));
        }

        if (calls is null) {
            throw new ArgumentNullException(nameof(calls));
        }

        if (log is null) {
            throw new ArgumentNullException(nameof(log));
        }

        if (setup is null) {
            throw new ArgumentNullException(nameof(setup));
        }

        Handles opened = OpenHandles(api, devicePath, setup, heldElsewhereHint, token);
        return new WinUsbConnection(opened, devicePath, api, calls, log, setup, heldElsewhereHint);
    }

    /// <summary>The handle no longer reaches the device: latch the fault for the next transfer to reopen.</summary>
    public void Fault() => _schedule.Fault();

    /// <summary>
    /// Gate a transfer: a healthy handle passes, a faulted one is reopened now or refused fast, and
    /// the refusal is an <see cref="IOException"/> the worker isolates.
    /// </summary>
    public void EnsureOpen(string operation) {
        if (!_schedule.IsFaulted) {
            return;
        }

        if (!_schedule.ShouldReopen()) {
            throw new IOException(string.Format(
                CultureInfo.InvariantCulture, "{0} skipped: WinUSB handle faulted, reopen pending.", operation));
        }

        Reopen(operation);
    }

    /// <summary>
    /// The name of a call on this device, for the bound's log lines. Built once per operation, not on
    /// every transfer: a few transfers a second each built the same string for a log line that is
    /// almost never written.
    /// </summary>
    public string Describe(string operation) {
        lock (_described) {
            if (!_described.TryGetValue(operation, out string? described)) {
                described = operation + " on " + DevicePath;
                _described.Add(operation, described);
            }

            return described;
        }
    }

    // Close the stale interface and open a fresh one on the same path, both under the reopen bound
    // and returned through OpenHandoff, for the same reasons HidTransport.Reopen gives.
    private void Reopen(string operation) {
        Handles stale = _opened;
        var handoff = new OpenHandoff<Handles>();
        try {
            // The bound's own verdict is not needed: the handoff holds the reopened interface if and
            // only if the open finished, even in the moment after the deadline.
            _ = _calls.TryRun(
                DevicePath,
                Describe("reopen"),
                token => {
                    stale.Dispose();
                    handoff.Complete(OpenHandles(_api, DevicePath, _setup, _heldElsewhereHint, token));
                },
                ReopenTimeoutMilliseconds,
                () => { });
        } catch (IOException ex) {
            throw new IOException(string.Format(
                CultureInfo.InvariantCulture,
                "{0} skipped: reopen of {1} failed: {2}",
                operation,
                DevicePath,
                ex.Message), ex);
        }

        Handles? reopened = handoff.Take();
        if (reopened is null) {
            throw new IOException(string.Format(
                CultureInfo.InvariantCulture,
                "{0} skipped: reopen of {1} timed out after {2} ms; device not answering Windows, handle still faulted.",
                operation,
                DevicePath,
                ReopenTimeoutMilliseconds));
        }

        _opened = reopened;
        _schedule.Reopened();
    }

    // Open the device through its USB device interface and bind WinUSB to it, then run the
    // transport's setup. Anything opened is released if a later step fails, or if the bounded call
    // running this has been given up on before the next step. A native call that fails once the
    // token is cancelled was cut short by the bound's own cancel, so it unwinds as that cancel, not as
    // a failure of the device that a retried open would log again each time.
    private static Handles OpenHandles(
        IWinUsbApi api, string devicePath, Setup setup, string? heldElsewhereHint, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        SafeHandle? device = api.OpenDevice(devicePath, out int error);
        if (device is null) {
            token.ThrowIfCancellationRequested();
            throw new IOException(OpenFailure(devicePath, error, heldElsewhereHint));
        }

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
            token.ThrowIfCancellationRequested();
            throw new IOException(string.Format(
                CultureInfo.InvariantCulture, "WinUsb_Initialize failed for {0} (error {1}).", devicePath, error));
        }

        var opened = new Handles(device, usbInterface);
        try {
            setup(api, usbInterface, token);
        } catch {
            opened.Dispose();
            throw;
        }

        return opened;
    }

    private static string OpenFailure(string devicePath, int error, string? heldElsewhereHint) {
        string failure = string.Format(
            CultureInfo.InvariantCulture, "Failed to open WinUSB device at {0} (error {1}).", devicePath, error);
        return heldElsewhereHint != null && (error == ErrorAccessDenied || error == ErrorSharingViolation)
            ? failure + " " + heldElsewhereHint
            : failure;
    }

    /// <summary>
    /// Bounded, and never throwing, like HidTransport.Dispose and for the same reasons: it runs on the
    /// host's refresh thread and on the plugin's own threads, a close can block on a wedged device, and
    /// it does not stop for the token, since a handle left for its finalizer would block the host's
    /// finalizer thread instead.
    /// </summary>
    public void Dispose() {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) {
            return;
        }

        Handles opened = _opened;
        bool closed;
        try {
            closed = _calls.TryRunCleanup(
                DevicePath, Describe("close"), _ => opened.Dispose(), CloseTimeoutMilliseconds, () => { });
        }
#pragma warning disable CA1031 // host boundary: Dispose runs on plugin-owned threads, where an exception ends the FanControl service; the failure is logged
        catch (Exception ex) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  close of {0} failed: {1}: {2}; handles left for Windows to reclaim",
                DevicePath,
                ex.GetType().Name,
                ex.Message));
            return;
        }
#pragma warning restore CA1031

        if (!closed) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "  close of {0} timed out after {1} ms; handles left for Windows to reclaim",
                DevicePath,
                CloseTimeoutMilliseconds));
        }
    }

    /// <summary>
    /// The device handle and the WinUSB interface handle bound to it, released together, the
    /// interface first (it holds the device handle open until it is freed). Handed from the bounded
    /// open thread to the worker, or disposed on that thread when the worker gave up waiting. Both are
    /// SafeHandles, so a second dispose is a no-op.
    /// </summary>
    internal sealed class Handles : IDisposable {
        public Handles(SafeHandle device, SafeHandle usbInterface) {
            Device = device;
            Interface = usbInterface;
        }

        public SafeHandle Device { get; }

        public SafeHandle Interface { get; }

        // The device handle is released even when freeing the interface throws, so one failure never
        // leaves the other for its finalizer.
        public void Dispose() {
            try {
                Interface.Dispose();
            } finally {
                Device.Dispose();
            }
        }
    }
}
