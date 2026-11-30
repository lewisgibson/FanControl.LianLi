# Native TL Wireless RGB

The Lighting build supports local RGB profiles for TL Wireless LED and LCD groups. Install a single Lighting DLL in FanControl. In the desktop application, open the three-dot menu and choose **Lian Li RGB & LCD**. The editor is embedded in that DLL and runs in FanControl's process. With the main window focused, **Ctrl+Shift+F9** also opens the editor.

The button uses a desktop compatibility hook. The public plugin API exposes sensors, controls and a message dialog. The keyboard shortcut uses the WPF main window and is available if the host's menu layout changes. [FanControl plugin API](https://github.com/Rem0o/FanControl.Releases/wiki/Plugins)

## Import and configure

For a first migration, select **Import L-Connect** in the RGB tab. The importer reads the saved wireless device list and the rendered effect for each TL Wireless group from the default L-Connect data directory. It transfers routing and the rendered look into `%ProgramData%\FanControl.LianLi`. Subsequent RGB edits use the plugin's files. The import applies to a single transmitter with TL Wireless groups and needs a previously saved L-Connect inventory. Existing plugin inventories and profiles open directly.

Select a group in the editor and choose the effect, color and brightness. Enter a color as `#RRGGBB`, or choose it with the color picker. The picker saves the selected swatch to the palette. Use **Save swatch** for a color entered as hex. The animated effects have adjustable speed. Wave and chase also have direction. The imported look keeps the original rendered effect for that group. With synchronization enabled, the group you edit determines the settings and timing for every group. The existing RF clock maintains playback timing across the groups.

Enable live preview to apply the draft to the actual LEDs. Closing the editor, turning off preview or letting its 15-minute lease expire restores the active saved profile. Use **Speichern und aktivieren** to store and apply a named profile. Refreshing FanControl reloads the active profile and the saved wireless group routing from the plugin's own files.

## Runtime

The existing wireless controller reads the local profile files, at most once per second, and reloads them on change. It renders native effects into short loops that the fan firmware plays. It uploads a loop through the existing RF effect packet encoder only when the receiver reports a different effect identity. The editor has file access only. A preview skips the controller's flash save while active. The DLL and editor use the system libraries already available on Windows.

The migration currently covers TL Wireless groups. Unmigrated Lighting installations retain the existing L-Connect-based replay for the other supported products. A migrated installation with several Lian Li product families needs a separate migration for non-TL devices.

Protocol references include the TL Wireless frame layout and effect-loading behavior in [lian-li-linux](https://github.com/sgtaziz/lian-li-linux/blob/5eb2ff70f20aa04b203bb6aa98880c32ef534cba/crates/lianli-devices/src/wireless/rgb.rs) and the [TinyUZ wire format](https://github.com/sisong/tinyuz/blob/1d74ffa4d453796df352df470733f45dfa099bb1/decompress/tuz_dec.c). The RGB encoder implements a small subset of the format in managed code.
