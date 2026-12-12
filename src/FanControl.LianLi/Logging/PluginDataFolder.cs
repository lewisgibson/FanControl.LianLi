using System;
using System.IO;

namespace FanControl.LianLi.Logging;

/// <summary>
/// The folder the plugin keeps its own files in - <c>plugin.log</c> and the remembered controllers -
/// under the local application data of the account that runs FanControl.
/// </summary>
internal static class PluginDataFolder {
    /// <summary>This account's folder: <c>%LOCALAPPDATA%\FanControl.LianLi</c>.</summary>
    public static string Machine { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanControl.LianLi");

    /// <summary>
    /// The folder in use: <see cref="Machine"/>, unless the test assembly moved it to a folder of its
    /// own before anything ran, so that a test composing the plugin as FanControl does never writes to
    /// the real plugin's files on the machine running it.
    /// </summary>
    internal static string Current { get; set; } = Machine;
}
