# Native lighting and wireless control

This contribution integrates the native control features with upstream `148248f`, including the Galahad II Vision and HydroShift LCD coolant sensors. Standard, ARGB and Lighting continue to build from the same netstandard2.0 project. Only the Lighting build includes the editor, display and device-management features. Device ownership and sensor identifiers are part of the compatibility contract.

## Reliability changes

The same change includes the following corrections to existing controller behavior and tests.

| Change | Failure and verification |
| --- | --- |
| Bound reads of wireless settings | Optional lock and effect files had no size bound before parsing. Invalid input now degrades only that feature. |
| Bound worker shutdown | A joiner could live indefinitely after the host had already given up waiting for a stuck loop. All joins share the shutdown budget. |
| Stabilize disconnected RPM test | Its fake failed a scan but still allowed a background open to succeed. The fixture now controls both operations and awaits the failure before reading RPM. |
| Protect worker handover and polling | A refresh could start an already retired controller worker after a concurrent Close. A separate reset-readings fault could escape the polling thread. Regressions exercise both paths. |
| Read the controller cache through one handle | The previous path-length check and subsequent open could observe different files. Length and contents now refer to the same opened file during an atomic replacement. |
| Route saved lighting by complete USB instance | A short token could match another controller's longer instance or its interface-class GUID. Two saved devices could also share a token. The reader preserves their separate full identities, and matching skips conflicting looks. |
| Serialize Strimer lighting on refresh | Three overlapping refreshes could open the same lighting-only HID interface three times. A per-device queue runs the current look, then only the newest pending look. The regression holds the first open while issuing the next two refreshes. |

## Feature review

| Review area | Normal entry point and evidence |
| --- | --- |
| Wireless devices | **Devices** uses snapshots from the existing controller. Changes use the worker's command path, fresh route checks and readback. The [wireless matrix](wireless-management.md) distinguishes hardware evidence and simulated kits. |
| LCD | **LCD** selects a panel or shared default. Timed fake interfaces exercise stale readings, independent panels and bounded recovery. Native Windows image rendering is tested offscreen. The [LCD guide](tl-wireless-lcd.md) covers input limits, backlight and service behavior. |
| RGB | **RGB** applies uploaded loops, side and individual LED editing, transferable settings, palettes and per-group profiles. Decoded byte tests cover the TL renderer. Wired devices can retain imported looks. See the [effect inventory](lighting-feature-inventory.md). |
| Host UI | One in-process WPF editor, menu binding and keyboard shortcut. Windows dispatcher tests cover the editor and failed or replaced menu hosts. The editor stores settings locally. It does not own controller handles. |
| Publication | Keep the MIT notice and [provenance report](license-and-provenance.md) with the single-DLL install payload. Run every upstream gate before submitting. |

The V285/V286 desktop builds provide their plugin contract. For additional service sensor sources, a compatibility adapter follows the active host registration. This private interface has been checked against four official host binaries and simulated service lifecycle changes. A missing source clears the displayed value. Separate physical checks are needed for additional dongles, receiver firmware variants and suspend/resume. The public [Edge Hub Adv issue](https://github.com/lewisgibson/FanControl.LianLi/issues/37) requests support for its temperature header and is separate from this extension.

## Rollback

Keep a copy of the active plugin DLL, the FanControl profile, the plugin's ProgramData directory and its per-account controller cache before deploying. Use a single active plugin copy. At a safe maintenance point restore the prior DLL and the corresponding saved files, then use FanControl's plugin refresh. Verify all group controls, fan tachometers, pump speed and a fresh LCD reading. If physical backlight was explicitly changed, set the desired brightness before switching to a version that only controls pixel intensity. A firmware update or re-pairing is unnecessary.
