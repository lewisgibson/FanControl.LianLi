#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Worker;

/// <summary>Owns the LCD interfaces and renders each one-second sample on a separate loop.</summary>
internal sealed class WirelessLcdWorker : IDisposable {
    private static readonly int[] Vendors = { WirelessLcdProtocol.VendorId };
    private static readonly int[] Products = { WirelessLcdProtocol.ProductId };
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FrameRefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AnimationFrameSpacing = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan AnimationBudget = TimeSpan.FromMilliseconds(400);

    private readonly object _gate = new object();
    private readonly IDeviceEnumerator _enumerator;
    private readonly IClock _clock;
    private readonly IDelay _delay;
    private readonly ILog _log;
    private readonly Func<string, WirelessLcdFeed?> _selectFeed;
    private static readonly HashSet<string> ActiveInterfaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private string[] _panelIds = Array.Empty<string>();
    private readonly Dictionary<string, string> _firmware = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTime? Frame, DateTime? Sample, bool Off)> _status =
        new Dictionary<string, (DateTime?, DateTime?, bool)>(StringComparer.OrdinalIgnoreCase);
    private readonly byte[] _transfer = new byte[WirelessLcdProtocol.FrameLength];
    private readonly Dictionary<string, Panel> _panels = new Dictionary<string, Panel>(StringComparer.OrdinalIgnoreCase);
    private Thread? _thread;
    private bool _stopping;

    private DateTime _lastScan;
    private DateTime _lastTick;
    private string? _lastScanFailure;

    internal WirelessLcdWorker(IDeviceEnumerator enumerator, IClock clock, IDelay delay, ILog log, Func<string, WirelessLcdFeed?> selectFeed) {
        _enumerator = enumerator ?? throw new ArgumentNullException(nameof(enumerator));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _delay = delay ?? throw new ArgumentNullException(nameof(delay));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _selectFeed = selectFeed ?? throw new ArgumentNullException(nameof(selectFeed));
    }

    internal IReadOnlyList<string> PanelIds => Volatile.Read(ref _panelIds);

    internal string? Firmware(string id) {
        lock (_gate) {
            return _firmware.TryGetValue(id, out string? version) ? version : null;
        }
    }

    internal (DateTime? Frame, DateTime? Sample, bool Off) Status(string? id) {
        IReadOnlyList<string> panels = PanelIds;
        string? target = id ?? (panels.Count > 0 ? panels[0] : null);
        lock (_gate) { return target != null && _status.TryGetValue(target, out var status) ? status : default; }
    }

    /// <summary>Start the independent USB loop.</summary>
    public void Start() {
        lock (_gate) {
            if (_thread is null && !_stopping) {
                _thread = new Thread(Run) { IsBackground = true, Name = "LianLiWirelessLcd" };
                _thread.Start();
            }
        }
    }

    private void Run() {
        try {
            while (true) {
                DateTime started = _clock.UtcNow;
                Tick();
                lock (_gate) {
                    TimeSpan remaining = TickInterval - ClockSpan.Since(_clock.UtcNow, started);
                    if (!_stopping && remaining > TimeSpan.Zero) {
                        _ = Monitor.Wait(_gate, remaining);
                    }

                    if (_stopping) {
                        break;
                    }
                }
            }
        }
#pragma warning disable CA1031 // An exception escaping this optional worker would terminate FanControl.
        catch (Exception ex) {
            _log.Write("TL Wireless LCD worker stopped: " + ex.ToString());
        }
#pragma warning restore CA1031
        finally {
            DisconnectAll();
        }
    }

    /// <summary>Attempt one refresh. Connection failures stay on this loop and are retried.</summary>
    internal void Tick() {
        DateTime now = _clock.UtcNow;
        if (ClockSpan.Since(now, _lastTick) > RetryInterval) {
            // The MCU may have reset during standby even if Windows still exposes the old handle.
            DisconnectAll();
            _lastScan = default;
        }

        _lastTick = now;
        TimeSpan scanInterval = _panels.Count == 0 ? RetryInterval : FrameRefreshInterval;
        if (ClockSpan.Since(now, _lastScan) >= scanInterval) {
            _lastScan = now;
            Scan();
        }

        foreach (Panel panel in _panels.Values) {
            if (StopRequested()) {
                return;
            }
            if (panel.Feed is WirelessLcdFeed feed) {
                UpdatePanel(panel, feed, _clock.UtcNow);
                bool off = feed.Backlight == 0;
                lock (_gate) { _status[panel.Id] = (off && panel.MissingReply ? null : panel.LastFrame, feed.LastValidSample, off); }
            }
        }
    }

    private void Scan() {
        try {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (LocatedDevice device in _enumerator.Locate(Vendors, Products)) {
                _ = found.Add(device.DevicePath);
                if (!_panels.ContainsKey(device.DevicePath)) {
                    string id = WirelessLcdPanelId.FromPath(device.DevicePath);
                    _panels.Add(device.DevicePath, new Panel(device, id, _selectFeed(id)));
                }
            }

            var missing = new List<string>();
            foreach (KeyValuePair<string, Panel> entry in _panels) {
                if (!found.Contains(entry.Key)) {
                    Disconnect(entry.Value);
                    missing.Add(entry.Key);
                }
            }
            foreach (string path in missing) {
                _ = _panels.Remove(path);
            }
            var ids = new List<string>();
            foreach (Panel panel in _panels.Values) {
                ids.Add(panel.Id);
            }
            ids.Sort(StringComparer.Ordinal);
            Volatile.Write(ref _panelIds, ids.ToArray());
            if (found.Count == 0) {
                LogFailure(ref _lastScanFailure, "no USB panel found");
            } else {
                _lastScanFailure = null;
            }
        }
#pragma warning disable CA1031 // A failed optional LCD scan leaves the panel sessions to their existing transport.
        catch (Exception ex) {
            LogFailure(ref _lastScanFailure, ex.Message);
        }
#pragma warning restore CA1031
    }

    private void UpdatePanel(Panel panel, WirelessLcdFeed feed, DateTime now) {
        try {
            if (panel.Transport is null && ClockSpan.Since(now, panel.LastOpen) >= RetryInterval) {
                panel.LastOpen = now;
                Connect(panel, feed, now);
            }

            if (panel.Transport is IDeviceTransport transport) {
                // Also check the connection when the displayed value has stayed the same.
                DateTime? previous = panel.LastFrame;
                if (feed.Backlight == 0) {
                    if (previous is DateTime lastOff && ClockSpan.Since(now, lastOff) >= FrameRefreshInterval) {
                        Exchange(panel, transport, WirelessLcdProtocol.Backlight(0, NextTimestamp(panel)));
                        panel.LastFrame = now;
                    }
                    return;
                }
                feed.Read(now, out int? temperature, out int? second);
                bool newMinute = feed.ClockLayout && now.Ticks / TimeSpan.TicksPerMinute != previous?.Ticks / TimeSpan.TicksPerMinute;
                if (previous is not DateTime last || newMinute || temperature != panel.Displayed || second != panel.DisplayedSecond || ClockSpan.Since(now, last) >= FrameRefreshInterval) {
                    UpdateFrame(panel, transport, feed, temperature, second, now, newMinute);
                }
            }
        }
#pragma warning disable CA1031 // Per-device worker resilience: keep USB and renderer failures away from fan control.
        catch (Exception ex) {
            LogFailure(ref panel.LastFailure, panel.Device.DevicePath + ": " + ex.Message);
            Disconnect(panel);
            panel.LastOpen = now;
        }
#pragma warning restore CA1031
    }

    private void UpdateFrame(Panel panel, IDeviceTransport transport, WirelessLcdFeed feed, int? temperature, int? second, DateTime now, bool forceRedraw) {
        int? previous = panel.LastFrame.HasValue ? panel.Displayed : null;
        int frameCount = feed.Animate ? WirelessLcdGauge.FrameCount(previous, temperature) : 1;
        for (int frame = 1; frame < frameCount && !panel.MissingReply && ClockSpan.Since(_clock.UtcNow, _lastTick) < AnimationBudget; frame++) {
            if (StopRequested()) {
                return;
            }

            float sweep = WirelessLcdGauge.ArcBetween(previous, temperature, (float)frame / frameCount);
            byte[] intermediate = feed.Render(temperature, second, sweep);
            if (StopRequested()) { return; }
            WriteFrame(panel, transport, intermediate);
            _delay.Wait(AnimationFrameSpacing);
        }

        if (StopRequested()) {
            return;
        }

        // An unchanged gauge only needs the periodic USB refresh, so reuse the encoded JPEG.
        byte[] jpeg = !forceRedraw && temperature == panel.Displayed && second == panel.DisplayedSecond && panel.LastJpeg is byte[] unchanged
            ? unchanged
            : feed.Render(temperature, second, WirelessLcdGauge.Sweep(temperature));
        if (StopRequested()) { return; }
        WriteFrame(panel, transport, jpeg);
        if (!panel.LastFrame.HasValue || temperature.HasValue != panel.Displayed.HasValue) {
            string content = feed.ClockLayout ? "clock" : temperature.HasValue ? "sensor available" : "sensor unavailable";
            _log.Write("TL Wireless LCD frame sent (" + content + ") on " + panel.Device.DevicePath + ".");
        }

        panel.Displayed = temperature;
        panel.DisplayedSecond = second;
        panel.LastJpeg = jpeg;
        panel.LastFrame = now;
    }

    private void WriteFrame(Panel panel, IDeviceTransport transport, byte[] jpeg) {
        WirelessLcdProtocol.EncodeFrame(_transfer, jpeg, NextTimestamp(panel));
        Exchange(panel, transport, _transfer);
    }

    private bool StopRequested() {
        lock (_gate) {
            return _stopping;
        }
    }

    private void Connect(Panel panel, WirelessLcdFeed feed, DateTime now) {
        // A previous host lifecycle may still be draining a bounded USB read when a new one starts.
        lock (ActiveInterfaces) {
            if (!ActiveInterfaces.Add(panel.Device.DevicePath)) {
                return;
            }
            panel.OwnsInterface = true;
        }
        IDeviceTransport transport = _enumerator.Open(panel.Device);
        panel.Transport = transport;
        panel.SessionStart = now;
        panel.Timestamp = 0;
        if (StopRequested()) { return; }
        Exchange(panel, transport, WirelessLcdProtocol.FrameRate(NextTimestamp(panel)));
        if (StopRequested()) { return; }
        string? firmware = WirelessLcdProtocol.ReadFirmwareVersion(Exchange(panel, transport, WirelessLcdProtocol.FirmwareVersion(NextTimestamp(panel))));
        if (firmware != null) {
            lock (_gate) { _firmware[panel.Id] = firmware; }
        }
        if (feed.Backlight is int backlight && !StopRequested()) {
            Exchange(panel, transport, WirelessLcdProtocol.Backlight(backlight, NextTimestamp(panel)));
            if (backlight == 0) {
                panel.LastFrame = now;
            }
        }
        panel.LastFailure = null;
        _log.Write("TL Wireless LCD connected on " + panel.Device.DevicePath);
    }

    private byte[]? Exchange(Panel panel, IDeviceTransport transport, byte[] command) {
        transport.Write(command);
        try {
            byte[] reply = transport.Read(512);
            panel.MissingReply = false;
            return reply;
        } catch (DeviceReplyMissingException ex) {
            // The vendor consumes replies when present and continues when the display sends none.
            if (!panel.MissingReply) {
                _log.Write("TL Wireless LCD optional reply missing on " + panel.Device.DevicePath + ": " + ex.Message);
                panel.MissingReply = true;
            }
            return null;
        }
    }

    private uint NextTimestamp(Panel panel) {
        long elapsed = (_clock.UtcNow - panel.SessionStart).Ticks / TimeSpan.TicksPerMillisecond;
        panel.Timestamp = WirelessLcdProtocol.NextTimestamp(elapsed, panel.Timestamp);
        return panel.Timestamp;
    }

    private void LogFailure(ref string? previous, string message) {
        if (!string.Equals(previous, message, StringComparison.Ordinal)) {
            previous = message;
            _log.Write("TL Wireless LCD will retry: " + message);
        }
    }

    private void DisconnectAll() {
        foreach (Panel panel in _panels.Values) {
            Disconnect(panel);
        }
        _panels.Clear();
        Volatile.Write(ref _panelIds, Array.Empty<string>());
    }

    private void Disconnect(Panel panel) {
        IDeviceTransport? transport = panel.Transport;
        lock (_gate) {
            _ = _firmware.Remove(panel.Id);
            _ = _status.Remove(panel.Id);
        }
        panel.Transport = null;
        panel.LastFrame = null;
        panel.LastJpeg = null;
        panel.MissingReply = false;
        try {
            transport?.Dispose();
        }
#pragma warning disable CA1031 // A failed device close must not escape the optional LCD worker.
        catch (Exception ex) {
            _log.Write("TL Wireless LCD close failed: " + ex.Message);
        }
#pragma warning restore CA1031
        finally {
            if (panel.OwnsInterface) {
                lock (ActiveInterfaces) {
                    _ = ActiveInterfaces.Remove(panel.Device.DevicePath);
                    panel.OwnsInterface = false;
                }
            }
        }
    }

    public void Dispose() {
        Thread? thread;
        lock (_gate) {
            _stopping = true;
            thread = _thread;
            Monitor.Pulse(_gate);
        }

        if (thread is null) {
            // Tests may drive Tick without a thread.
            DisconnectAll();
        } else if (!thread.Join(250)) {
            _log.Write("TL Wireless LCD is still releasing its USB interface.");
        }
    }

    // Only the LCD worker thread owns this state. Each panel maintains its own USB session.
    private sealed class Panel {
        public Panel(LocatedDevice device, string id, WirelessLcdFeed? feed) { Device = device; Id = id; Feed = feed; }

        public bool OwnsInterface { get; set; }
        public string Id { get; }
        public WirelessLcdFeed? Feed { get; }
        public int? DisplayedSecond { get; set; }

        public LocatedDevice Device { get; }
        public IDeviceTransport? Transport { get; set; }
        public DateTime LastOpen { get; set; }
        public DateTime SessionStart { get; set; }
        public uint Timestamp { get; set; }
        public int? Displayed { get; set; }
        public DateTime? LastFrame { get; set; }
        public byte[]? LastJpeg { get; set; }
        public bool MissingReply { get; set; }
        public string? LastFailure;
    }
}
#endif
