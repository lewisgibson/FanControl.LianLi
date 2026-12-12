using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Tests.Fakes;

/// <summary>
/// The plugin composed from fakes, as the plugin tests build it, so a new constructor dependency is
/// added here once. Whatever a test does not give is a fresh fake: a clock and a log of its own, no
/// L-Connect, an empty memory and a copy loaded alone.
/// </summary>
internal static class PluginFixture {
    public static LianLiPlugin NewPlugin(
        IDeviceEnumerator enumerator,
        PluginRuntime? runtime = null,
        ILog? logger = null,
        IClock? clock = null,
        LConnectLocations? lConnect = null,
        PluginCopyGuard? guard = null)
        => new LianLiPlugin(
            enumerator,
            new DeviceCatalog(),
            clock ?? new FakeClock(),
            new FakeDelay(),
            logger ?? new FakeLogger(),
            lConnect ?? LConnectDirectory.Absent,
            runtime ?? new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()),
            guard ?? CopyGuardFixture.Alone());

    // Initialize, then load into a container of the test's own, as FanControl does.
    public static FakeSensorsContainer Load(LianLiPlugin plugin) {
        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);
        return container;
    }
}
