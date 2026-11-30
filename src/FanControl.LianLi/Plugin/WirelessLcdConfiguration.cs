#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.IO;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Worker;
using FanControl.Plugins;

namespace FanControl.LianLi.Plugin;

/// <summary>Resolves the legacy default and local overrides into feeds for the single USB worker.</summary>
internal sealed class WirelessLcdConfiguration {
    private readonly Dictionary<string, WirelessLcdFeed?> _feeds = new Dictionary<string, WirelessLcdFeed?>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedSource> _sensors = new Dictionary<string, CachedSource>(StringComparer.OrdinalIgnoreCase);
    private readonly object _sampling = new object();
    private readonly List<Action<DateTime>> _updates = new List<Action<DateTime>>();
    private readonly WirelessLcdFeed? _fallback;

    public WirelessLcdConfiguration(LightingEditorStore store, Func<object?> application, IClock clock, ILog log, Func<Action?>? refreshSubscribers = null) {
        Func<object?>? serviceProvider = refreshSubscribers == null ? null : new FanControlLcdHostProvider(refreshSubscribers).Current;
        var fonts = new Lazy<string[]>(() => store.ReadLcdFonts(log));
        _fallback = Load(null);
        foreach (string id in store.SavedLcdPanels()) {
            _feeds.Add(id, Load(id));
        }

        WirelessLcdFeed? Load(string? id) {
            try {
                WirelessLcdSettings? settings = store.ReadLcd(id);
                if (settings is null) {
                    return null;
                }
                WirelessLcdAppearance appearance = settings.Appearance;
                bool clockLayout = appearance.Design == WirelessLcdDesign.Clock;
                if (appearance.Design == WirelessLcdDesign.Picture && settings.PictureId is string pictureId) {
                    byte[]? jpeg = null;
                    // Only the USB loop renders this feed. An inaccessible image can be retried after it is restored.
                    return new WirelessLcdFeed((_, _, _) => jpeg ??= WindowsLcdGaugeRenderer.RenderPicture(store.ReadPicture(pictureId), appearance),
                        false, false, settings.Backlight);
                }
                var feed = new WirelessLcdFeed((first, second, sweep) => WindowsLcdGaugeRenderer.RenderAppearance(first, settings.Argb,
                    sweep, appearance, clockLayout ? clock.UtcNow.ToLocalTime() : (DateTime?)null, settings.Metric, second,
                    settings.SecondMetric, settings.SecondLabel, fonts.Value), clockLayout, appearance.ShowGauge, settings.Backlight, settings.Metric, settings.SecondMetric);
                if (!clockLayout && settings.Backlight != 0) {
                    CachedSource first = Source(settings.SensorId, settings.Metric);
                    CachedSource? second = null;
                    if (appearance.Design == WirelessLcdDesign.Pair && settings.SecondSensor is string secondId) {
                        second = Source(secondId, settings.SecondMetric);
                    }
                    _updates.Add(now => feed.Publish(now, first.Value, second?.Value));
                }
                return feed;
            } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException || ex is FormatException) {
                log.Write("TL Wireless LCD settings unavailable (" + (id ?? "default") + "): " + ex.Message);
                return null;
            }
        }
        CachedSource Source(string id, WirelessLcdMetric metric) {
            string key = metric + "/" + id;
            if (!_sensors.TryGetValue(key, out CachedSource? source)) {
                source = new CachedSource(new FanControlLcdSensor(id, application, log, metric, serviceProvider));
                _sensors.Add(key, source);
            }
            return source;
        }
    }

    private sealed class CachedSource {
        public CachedSource(FanControlLcdSensor sensor) => Sensor = sensor;
        public FanControlLcdSensor Sensor { get; }
        public float? Value { get; set; }
    }

    internal bool Configured => _fallback != null || _feeds.Count > 0;
    internal WirelessLcdFeed? Select(string id) => _feeds.TryGetValue(id, out WirelessLcdFeed? feed) ? feed : _fallback;

    internal void BindLocal(IEnumerable<IPluginSensor> sensors, string pluginName) {
        foreach (CachedSource source in _sensors.Values) {
            source.Sensor.BindLocal(sensors, pluginName);
        }
    }

    internal void Publish(DateTime now) {
        // Multiple screens or layout fields can point to the same catalog entry.
        lock (_sampling) {
            foreach (CachedSource source in _sensors.Values) {
                source.Value = source.Sensor.Read();
            }
            foreach (Action<DateTime> update in _updates) {
                update(now);
            }
        }
    }
}
#endif
