#if ENABLE_LIGHTING
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;
using FanControl.Plugins;

namespace FanControl.LianLi.Plugin;

/// <summary>Reads a registered Lian Li sensor or a temperature from FanControl's desktop catalog.</summary>
internal sealed class FanControlLcdSensor {
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _identifier;
    private readonly Func<object?> _application;
    private readonly ILog _log;
    private readonly Func<object?>? _serviceProvider;
    private static readonly ConditionalWeakTable<Assembly, HostCatalog> Catalogs = new ConditionalWeakTable<Assembly, HostCatalog>();
    private Func<float?>? _localRead;
    private readonly string _typeName;
    private bool _sourceMissing;

    internal FanControlLcdSensor(string identifier, Func<object?> application, ILog log, WirelessLcdMetric metric = WirelessLcdMetric.Temperature, Func<object?>? serviceProvider = null) {
        if (string.IsNullOrWhiteSpace(identifier)) {
            throw new ArgumentException("A FanControl temperature sensor ID is required.", nameof(identifier));
        }

        _identifier = identifier;
        _typeName = metric.ToString();
        _serviceProvider = serviceProvider;
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>Read the current app without loading a second monitoring backend.</summary>
    public static object? DesktopApplication() => CurrentApplication(WpfLightingView.FindDesktopType("System.Windows.Application, PresentationFramework"));

    internal static object? CurrentApplication(Type? applicationType) => applicationType?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);

    /// <summary>Read the host's current temperature sources without taking a sensor or hardware handle.</summary>
    public static IReadOnlyList<TemperatureChoice> DesktopTemperatures(object? application, ILog log) {
        var choices = new Dictionary<string, TemperatureChoice?>(StringComparer.OrdinalIgnoreCase);
        try {
            object? provider = Provider(application);
            if (provider != null) {
                HostCatalog catalog = Catalog(provider);
                foreach (object item in catalog.Entries(provider)) {
                    if (WirelessLcdReading.TryMetric(catalog.SensorType(item), out WirelessLcdMetric metric) && catalog.Id(item) is string id) {
                        string label = catalog.Name?.GetValue(item) as string ?? id;
                        string? source = catalog.Origin?.GetValue(item) as string;
                        string key = metric + "/" + id;
                        choices[key] = choices.ContainsKey(key) ? null : new TemperatureChoice(id, string.IsNullOrWhiteSpace(source) ? label : label + " · " + source, metric);
                    }
                }
            }
        }
#pragma warning disable CA1031 // The editor accepts a sensor ID even when the optional desktop catalog is changing.
        catch (Exception ex) {
            log.Write("Lighting editor sensor list unavailable: " + ex.Message);
        }
#pragma warning restore CA1031
        var selectable = choices.Values.OfType<TemperatureChoice>().ToArray();
        var duplicateLabels = new HashSet<string>(selectable.GroupBy(choice => choice.Label, StringComparer.CurrentCultureIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key), StringComparer.CurrentCultureIgnoreCase);
        var sharedIds = new HashSet<string>(selectable.GroupBy(choice => choice.Id, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key), StringComparer.OrdinalIgnoreCase);
        return selectable.Select(choice => duplicateLabels.Contains(choice.Label)
            ? new TemperatureChoice(choice.Id, choice.Label + " · " + choice.Id + (sharedIds.Contains(choice.Id) ? " · " + choice.Metric : string.Empty), choice.Metric) : choice)
            .OrderBy(choice => choice.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    internal sealed class TemperatureChoice {
        public TemperatureChoice(string id, string label, WirelessLcdMetric metric = WirelessLcdMetric.Temperature, Func<object?>? serviceProvider = null) { Id = id; Label = label; Metric = metric; }
        public WirelessLcdMetric Metric { get; }
        public string Id { get; }
        public string Label { get; }
        public override string ToString() => Label;
    }

    /// <summary>Bind a sensor created by this plugin without depending on the FanControl desktop.</summary>
    internal void BindLocal(IEnumerable<IPluginSensor> sensors, string pluginName) {
        Func<float?>? selected = null;
        foreach (IPluginSensor sensor in sensors) {
            if (string.Equals(_identifier, pluginName + "/" + sensor.Id, StringComparison.OrdinalIgnoreCase)) {
                if (_typeName == "Temperature" && sensor is TemperatureSensor temperature) {
                    selected = temperature.Read;
                } else if (_typeName == "RPM" && sensor is FanSensor fan) {
                    selected = fan.Read;
                } else if (_typeName == "RPM" && sensor is FanSpeedSensor speed) {
                    selected = speed.Read;
                }
                if (selected != null) {
                    break;
                }
            }
        }
        Volatile.Write(ref _localRead, selected);
    }

    /// <summary>Sample the value already read by FanControl, on its update thread.</summary>
    public float? Read() {
        try {
            if (Volatile.Read(ref _localRead) is Func<float?> local) {
                _sourceMissing = false;
                return local();
            }

            object? provider = Provider(_application()) ?? _serviceProvider?.Invoke();
            if (provider != null) {
                return ReadProvider(provider);
            }

            ReportMissing("no matching local " + _typeName.ToLowerInvariant() + " sensor and no active FanControl sensor catalog");
        }
#pragma warning disable CA1031 // Optional host compatibility adapter: a changed host must never interrupt fan control.
        catch (Exception ex) {
            ReportMissing(ex.Message);
        }
#pragma warning restore CA1031
        return null;
    }

    private static object? Provider(object? application) {
        if (application?.GetType().FullName != "FanControl.App") {
            return null;
        }
        // The public container only lists sensors registered by this plugin. The desktop IPC
        // retains a previous value when the underlying sensor becomes unavailable.
        object? bootstrap = application.GetType().GetField("_bootstrap", PrivateInstance)?.GetValue(application);
        return bootstrap?.GetType().GetField("_computerAccessLayer", PrivateInstance)?.GetValue(bootstrap);
    }

    internal float? ReadProvider(object provider) {
        HostCatalog catalog = Catalog(provider);
        object? selected = null;
        foreach (object item in catalog.Entries(provider)) {
            if (string.Equals(catalog.Id(item), _identifier, StringComparison.OrdinalIgnoreCase)
                && string.Equals(catalog.SensorType(item), _typeName, StringComparison.OrdinalIgnoreCase)) {
                if (selected != null) {
                    ReportMissing(_typeName + " sensor '" + _identifier + "' is ambiguous");
                    return null;
                }
                selected = item;
            }
        }
        if (selected != null) {
            _sourceMissing = false;
            return catalog.Value?.GetValue(selected) as float?;
        }

        ReportMissing(_typeName + " sensor '" + _identifier + "' absent");
        return null;
    }

    private static HostCatalog Catalog(object provider) => Catalogs.GetValue(provider.GetType().Assembly, assembly => new HostCatalog(assembly));

    // A replacement provider can come from another loaded copy of the host library. Its PropertyInfo objects
    // belong to that assembly; keep the optional contract together and let collectible host assemblies unload.
    private sealed class HostCatalog {
        private readonly PropertyInfo? _all;
        private readonly FieldInfo? _customRegistration;
        private readonly PropertyInfo? _customSensors;
        private readonly PropertyInfo? _id;
        private readonly PropertyInfo? _type;
        public PropertyInfo? Name { get; }
        public PropertyInfo? Origin { get; }
        public PropertyInfo? Value { get; }

        public HostCatalog(Assembly assembly) {
            _all = assembly.GetType("FanControl.Domain.ISensorProvider")?.GetProperty("AllSensors");
            _customRegistration = assembly.GetType("FanControl.Domain.ComputerAccessLayer")?.GetField("InternalRefresh", PrivateInstance);
            _customSensors = assembly.GetType("FanControl.Domain.Engine.IFanControlEngine")?.GetProperty("CustomSensors");
            _id = assembly.GetType("FanControl.Serializable.Interfaces.ISensorId")?.GetProperty("Identifier");
            Type? source = assembly.GetType("FanControl.Serializable.Interfaces.ISensorSource");
            _type = source?.GetProperty("Type");
            Name = source?.GetProperty("Name");
            Origin = source?.GetProperty("Origin");
            Value = source?.GetProperty("Value");
        }

        public IEnumerable<object> Entries(object provider) {
            foreach (object item in _all?.GetValue(provider) as IEnumerable ?? Array.Empty<object>()) { yield return item; }
            if (_customRegistration?.DeclaringType != provider.GetType()) { yield break; }
            object? engine = FanControlLcdHostProvider.Owner(_customRegistration.GetValue(provider) as Delegate,
                "FanControl.Domain.Engine.FanControlEngine", "ComputerAccessLayer_InternalRefresh");
            if (engine != null && _customSensors?.GetValue(engine) is IEnumerable sensors) {
                foreach (object sensor in sensors) {
                    // File sensors in the checked hosts retain their previous value after a failed file read.
                    if (sensor.GetType().FullName != "FanControl.Domain.CustomSensors.FileSensor") { yield return sensor; }
                }
            }
        }
        public string? Id(object item) => _id?.GetValue(item) as string;
        public string? SensorType(object item) => _type?.GetValue(item)?.ToString();
    }

    private void ReportMissing(string detail) {
        if (!_sourceMissing) {
            _sourceMissing = true;
            _log.Write("TL Wireless LCD sensor unavailable: " + detail);
        }
    }
}
#endif
