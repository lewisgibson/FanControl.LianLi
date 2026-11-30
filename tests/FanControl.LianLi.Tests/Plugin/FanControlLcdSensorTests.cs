#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin {
    public sealed class FanControlLcdSensorTests {
        [Fact]
        public void SelectsOnlyTheRequestedTemperatureAndNeverReusesItsLastValue() {
            var log = new FakeLogger();
            var provider = new FakeHostSensors();
            var cpu = new FakeHostSensor("/cpu", SensorType.Temperature, 52.125f);
            provider.Sensors.Add(new FakeHostSensor("/gpu", SensorType.Temperature, 70f));
            provider.Sensors.Add(new FakeHostSensor("/cpu", SensorType.Rpm, 600f));
            provider.Sensors.Add(cpu);
            var application = new global::FanControl.App(provider);
            var source = new FanControlLcdSensor("/CPU", () => application, log);
            Assert.Equal(52.125f, source.Read());
            cpu.Value = null;
            Assert.Null(source.Read());
            provider.Sensors.Remove(cpu);
            Assert.Null(source.Read());
            Assert.Null(source.Read());
            Assert.Single(log.Messages);
            provider.Sensors.Add(new FakeHostSensor("/CPU", SensorType.Temperature, 51f));
            Assert.Equal(51f, source.Read());
        }

        [Fact]
        public void UnsupportedOrFailingHostReportsUnavailableOnce() {
            var log = new FakeLogger();
            var unsupported = new FanControlLcdSensor("/cpu", () => new object(), log);
            Assert.Null(unsupported.Read());
            Assert.Null(unsupported.Read());
            var failing = new FanControlLcdSensor("/cpu", () => throw new InvalidOperationException("unavailable catalog"), log);
            Assert.Null(failing.Read());
            Assert.Equal(2, log.Messages.Count);
        }

        [Fact]
        public void ALocalTemperatureRemainsLiveWithoutADesktopAndClearsWhenItsDeviceStopsReporting() {
            var log = new FakeLogger();
            using var device = new FakeFanDevice(Array.Empty<string>(), new[] { "ambient", "coolant" });
            var first = new TemperatureSensor(device, 0);
            var second = new TemperatureSensor(device, 1);
            var source = new FanControlLcdSensor("LianLi/coolant", () => null, log);

            source.BindLocal(new[] { first, second }, "LianLi");
            device.SetTemperature(1, 35.5f);
            Assert.Equal(35.5f, source.Read());
            device.SetTemperature(1, null);
            Assert.Null(source.Read());
            Assert.Empty(log.Messages);

            source.BindLocal(new[] { first }, "LianLi");
            Assert.Null(source.Read());
            Assert.Contains(log.Messages, line => line.Contains("no matching local temperature", StringComparison.Ordinal));
        }

        [Fact]
        public void SharedIdentifiersRemainSelectableAcrossSensorTypes() {
            var log = new FakeLogger();
            var provider = new FakeHostSensors();
            provider.Sensors.Add(new FakeHostSensor("shared", SensorType.Temperature, 52f) { Name = "Rear" });
            provider.Sensors.Add(new FakeHostSensor("shared", SensorType.Rpm, 600f) { Name = "Rear" });
            provider.Sensors.Add(new FakeHostSensor("irrelevant", (SensorType)42, null));
            provider.Sensors.Add(new FakeHostSensor(null!, SensorType.Rpm, 88));
            var app = new global::FanControl.App(provider);
            var choices = FanControlLcdSensor.DesktopTemperatures(app, log);
            Assert.Collection(choices, first => Assert.Equal("Rear · shared · RPM", first.Label),
                second => Assert.Equal("Rear · shared · Temperature", second.Label));
            foreach (var choice in choices) {
                var source = new FanControlLcdSensor(choice.Id, () => app, log, choice.Metric);
                Assert.Equal(choice.Metric == FanControl.LianLi.Devices.WirelessLcdMetric.RPM ? 600 : 52, source.Read());
            }
            Assert.Empty(log.Messages);
        }

        [Fact]
        public void MissingOrChangingDesktopContractsFailClosedAndDiagnosticsDoNotRepeatPerTick() {
            var log = new FakeLogger();
            var unknown = new global::FanControl.App(42);
            var source = new FanControlLcdSensor("case", () => unknown, log);
            Assert.Empty(FanControlLcdSensor.DesktopTemperatures(unknown, log));
            Assert.Null(source.Read());
            Assert.Null(source.Read());
            Assert.Single(log.Messages);
            var failed = new global::FanControl.App(new ChangingSensorCatalog());
            Assert.Empty(FanControlLcdSensor.DesktopTemperatures(failed, log));
            Assert.Equal(2, log.Messages.Count);
            Assert.Throws<ArgumentException>(() => new FanControlLcdSensor(" ", () => null, log));
            Assert.Throws<ArgumentNullException>(() => new FanControlLcdSensor("x", null!, log));
            Assert.Throws<ArgumentNullException>(() => new FanControlLcdSensor("x", () => null, null!));
        }

        private sealed class ChangingSensorCatalog : global::FanControl.Domain.ISensorProvider {
            public IEnumerable<global::FanControl.Serializable.Interfaces.ISensorSource> AllSensors => throw new InvalidOperationException("catalog refreshing");
        }

        [Fact]
        public void DesktopChoicesIncludeTypedReadingsAndMakeDuplicateNamesSelectable() {
            var log = new FakeLogger();
            var provider = new FakeHostSensors();
            provider.Sensors.Add(new FakeHostSensor("b", SensorType.Temperature, 80f) { Name = "Core", Origin = "CPU" });
            provider.Sensors.Add(new FakeHostSensor("a", SensorType.Temperature, 66f) { Name = "Core", Origin = "CPU" });
            provider.Sensors.Add(new FakeHostSensor("no-name", SensorType.Temperature, null));
            provider.Sensors.Add(new FakeHostSensor("fan", SensorType.Rpm, 600f));

            Assert.Collection(FanControlLcdSensor.DesktopTemperatures(new global::FanControl.App(provider), log),
                first => Assert.Equal("Core · CPU · a", first.ToString()),
                second => Assert.Equal("Core · CPU · b", second.Label),
                third => Assert.Equal(FanControl.LianLi.Devices.WirelessLcdMetric.RPM, third.Metric),
                fourth => Assert.Equal("no-name", fourth.Id));
            Assert.Empty(FanControlLcdSensor.DesktopTemperatures(null, log));
            Assert.Empty(log.Messages);
        }
    }

    internal sealed class FakeHostSensors : global::FanControl.Domain.ISensorProvider {
        public List<global::FanControl.Serializable.Interfaces.ISensorSource> Sensors { get; } = new();
        public IEnumerable<global::FanControl.Serializable.Interfaces.ISensorSource> AllSensors => Sensors;
    }

    internal sealed class FakeHostSensor(string identifier, SensorType type, float? value) : global::FanControl.Serializable.Interfaces.ISensorSource {
        public string Identifier { get; } = identifier;
        public string? Name { get; init; }
        public string? Origin { get; init; }
        public SensorType Type { get; } = type;
        public float? Value { get; set; } = value;
    }

    internal enum SensorType { Temperature, Rpm }
}

// These fixture types reproduce the members the desktop compatibility adapter reads.
namespace FanControl {
    internal sealed partial class App {
        private readonly Bootstrap _bootstrap;
        public App(object provider, object? windowService = null) => _bootstrap = new Bootstrap(provider, windowService);
        internal object CurrentProvider => _bootstrap.CurrentProvider;

        private sealed class Bootstrap(object provider, object? windowService) {
            private readonly object _computerAccessLayer = provider;
            private readonly object? _mainWindowService = windowService;
            internal object CurrentProvider => _computerAccessLayer;
            internal object? WindowService => _mainWindowService;
        }
    }
}

namespace FanControl.Domain {
    internal interface ISensorProvider {
        IEnumerable<Serializable.Interfaces.ISensorSource> AllSensors { get; }
    }
}

namespace FanControl.Serializable.Interfaces {
    internal interface ISensorId {
        string Identifier { get; }
    }

    internal interface ISensorSource : ISensorId {
        string? Name { get; }
        string? Origin { get; }
        LianLi.Tests.Plugin.SensorType Type { get; }
        float? Value { get; }
    }
}
#endif
