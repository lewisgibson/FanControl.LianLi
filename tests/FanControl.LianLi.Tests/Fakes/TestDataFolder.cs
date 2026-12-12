using System;
using System.IO;
using System.Runtime.CompilerServices;
using FanControl.LianLi.Logging;

namespace FanControl.LianLi.Tests.Fakes;

/// <summary>
/// Moves the plugin's own folder (<see cref="PluginDataFolder.Current"/>) to a folder of the test
/// run's own before any test runs, so a test that composes the plugin as FanControl does - the real
/// file logger, the process's runtime and its remembered controllers - writes there and never to the
/// real <c>%LOCALAPPDATA%\FanControl.LianLi</c> of the machine running the tests, where a FanControl
/// may be running the real plugin. The folder is deleted when the run ends.
/// </summary>
internal static class TestDataFolder {
    /// <summary>The test run's folder.</summary>
    public static string Path { get; } =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "FanControl.LianLi.Tests-" + Guid.NewGuid().ToString("N"));

#pragma warning disable CA2255 // a test assembly, not a library: the folder must move before any test touches the plugin's statics
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void MoveThePluginsFolder() {
        PluginDataFolder.Current = Path;
        AppDomain.CurrentDomain.ProcessExit += (sender, args) => {
            // The run is over, so a folder that cannot be deleted is reported, not thrown.
            try {
                TempDirectory.Delete(Path);
            } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                Console.Error.WriteLine("the test run's plugin folder " + Path + " was not deleted: " + ex.Message);
            }
        };
    }
}
