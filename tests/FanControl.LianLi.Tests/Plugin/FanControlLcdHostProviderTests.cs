#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.IO;
using FanControl.Domain;
using FanControl.Domain.BackendProviders.Plugin;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Tests.Fakes;
using FanControl.Serializable.Interfaces;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin {
    public sealed class FanControlLcdHostProviderTests {
        [Fact]
        public void ServiceFeedTracksLateRegistrationNullValuesAndRemovalWithoutInvokingHostEvents() {
            string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            try {
                var store = new LightingEditorStore(directory);
                var clock = new FakeClock();
                var log = new FakeLogger();
                Assert.True(store.SaveLcd(WirelessLcdSettings.Parse("cpu")));
                Action? listeners = null;
                var config = new WirelessLcdConfiguration(store, () => null, clock, log, () => listeners);
                var feed = config.Select("panel")!;
                void Expect(int? temperature) {
                    clock.Advance(TimeSpan.FromSeconds(1));
                    config.Publish(clock.UtcNow);
                    feed.Read(clock.UtcNow, out int? current, out _);
                    Assert.Equal(temperature, current);
                }
                Expect(null);
                var wrapper = new PluginBackendProvider();
                listeners += wrapper.Plugin3_RefreshRequested;
                Expect(null);
                var cpu = new FakeHostSensor("CPU", SensorType.Temperature, 63);
                var engine = new ComputerAccessLayer(cpu);
                wrapper.RefreshRequested += engine.BackendProvider_RefreshRequested;
                Expect(63);
                cpu.Value = 68;
                Expect(68);
                cpu.Value = null;
                Expect(null);
                cpu.Value = 71;
                wrapper.RefreshRequested -= engine.BackendProvider_RefreshRequested;
                Expect(null);
                wrapper.RefreshRequested += engine.BackendProvider_RefreshRequested;
                Expect(71);
                listeners -= wrapper.Plugin3_RefreshRequested;
                Expect(null);
            } finally {
                if (Directory.Exists(directory)) { Directory.Delete(directory, true); }
            }
        }

        [Fact]
        public void UnknownOrAmbiguousRegistrationsFailClosedUntilThereIsASingleMatchingEngine() {
            var one = new PluginBackendProvider();
            var two = new PluginBackendProvider();
            var first = new ComputerAccessLayer();
            var second = new ComputerAccessLayer();
            Action? listeners = StaticHandler;
            listeners += one.Unrelated;
            var host = new FanControlLcdHostProvider(() => listeners);
            Assert.Null(host.Current());
            listeners += one.Plugin3_RefreshRequested;
            listeners += one.Plugin3_RefreshRequested;
            one.RefreshRequested += first.Unrelated;
            one.RefreshRequested += first.BackendProvider_RefreshRequested;
            one.RefreshRequested += first.BackendProvider_RefreshRequested;
            Assert.Same(first, host.Current());
            Assert.Same(first, host.Current());
            one.RefreshRequested += second.BackendProvider_RefreshRequested;
            Assert.Null(host.Current());
            one.RefreshRequested -= first.BackendProvider_RefreshRequested;
            one.RefreshRequested -= first.BackendProvider_RefreshRequested;
            Assert.Same(second, host.Current());
            listeners += two.Plugin3_RefreshRequested;
            Assert.Null(host.Current());
            listeners -= one.Plugin3_RefreshRequested;
            listeners -= one.Plugin3_RefreshRequested;
            two.RefreshRequested += first.BackendProvider_RefreshRequested;
            Assert.Same(first, host.Current());
        }

        [Fact]
        public void ComputedFanControlReadingsTrackTheirActiveConfigurationAndOnlyAppearWhenUnambiguous() {
            var log = new FakeLogger();
            var backend = new ComputerAccessLayer(new FakeHostSensor("shared", SensorType.Temperature, 40));
            var engine = new global::FanControl.Domain.Engine.FanControlEngine();
            var mixed = new FakeHostSensor("Mix/Maximum", SensorType.Temperature, 75) { Name = "Maximum", Origin = "Mix" };
            var shared = new FakeHostSensor("shared", SensorType.Temperature, 90);
            engine.CustomSensors = new ISensorSource[] { mixed, shared, new global::FanControl.Domain.CustomSensors.FileSensor() };
            var app = new global::FanControl.App(backend);
            backend.InternalRefresh += engine.ComputerAccessLayer_InternalRefresh;
            Assert.Equal("Maximum · Mix", Assert.Single(FanControlLcdSensor.DesktopTemperatures(app, log)).Label);
            var active = new FanControlLcdSensor("mix/maximum", () => app, log);
            Assert.Equal(75, active.Read());
            var conflicting = new FanControlLcdSensor("shared", () => null, log, serviceProvider: () => backend);
            Assert.Null(conflicting.Read());
            Assert.Contains("ambiguous", Assert.Single(log.Messages), StringComparison.Ordinal);
            mixed.Value = null;
            Assert.Null(active.Read());
            mixed.Value = 88;
            backend.InternalRefresh -= engine.ComputerAccessLayer_InternalRefresh;
            Assert.Null(active.Read());
            Assert.Equal(40, conflicting.Read());
            backend.InternalRefresh += engine.ComputerAccessLayer_InternalRefresh;
            Assert.Equal(88, active.Read());
            engine.CustomSensors = null;
            Assert.Null(active.Read());
            Assert.Single(FanControlLcdSensor.DesktopTemperatures(app, log));
        }

        private static void StaticHandler() => throw new InvalidOperationException();
    }
}

// Minimal signature fixtures for the host registrations. Invoking a subscriber would fail the test.
namespace FanControl.Domain.BackendProviders.Plugin {
    internal sealed class PluginBackendProvider {
        public event EventHandler? RefreshRequested;
        internal void Plugin3_RefreshRequested() => RefreshRequested?.Invoke(this, EventArgs.Empty);
        internal void Unrelated() => throw new InvalidOperationException();
    }
}

namespace FanControl.Domain {
    internal sealed class ComputerAccessLayer(params ISensorSource[] sensors) : ISensorProvider {
        public event Action<(string, System.Threading.Tasks.Task, Action)>? InternalRefresh;
        public IEnumerable<ISensorSource> AllSensors => sensors;
        internal Delegate? CurrentRefresh => InternalRefresh;
        internal void BackendProvider_RefreshRequested(object? sender, EventArgs args) => throw new InvalidOperationException();
        internal void Unrelated(object? sender, EventArgs args) => throw new InvalidOperationException();
    }
}

namespace FanControl.Domain.Engine {
    internal interface IFanControlEngine {
        IEnumerable<ISensorSource>? CustomSensors { get; }
    }

    internal sealed class FanControlEngine : IFanControlEngine {
        public IEnumerable<ISensorSource>? CustomSensors { get; set; }
        internal void ComputerAccessLayer_InternalRefresh((string, System.Threading.Tasks.Task, Action) args) => throw new InvalidOperationException();
    }
}

namespace FanControl.Domain.CustomSensors {
    internal sealed class FileSensor : ISensorSource {
        public string Identifier => "File/Probe";
        public string Name => "File";
        public string Origin => "File";
        public LianLi.Tests.Plugin.SensorType Type => LianLi.Tests.Plugin.SensorType.Temperature;
        public float? Value => 100;
    }
}
#endif
