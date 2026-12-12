# Operational Awareness Rules

Plugin code changes do not exist in isolation. Every change must consider the host it runs inside, the contract it implements, and how it reaches a running FanControl install.

## Deployment Model

There is no deployment pipeline, no server, no container. This plugin is a single `netstandard2.0` DLL. "Deploying" means building `FanControl.LianLi.dll` in Release (or `FanControl.LianLi-Argb.dll` for the ARGB variant, `FanControl.LianLi-Lighting.dll` for the Lighting variant) and loading that ONE file with FanControl's in-app **Install plugin** button, which loads it immediately - no restart of FanControl is needed. The plugin has no library dependency to ship: it reaches the devices through Windows' own `hid.dll`, `winusb.dll`, `cfgmgr32.dll` and `kernel32.dll`, and does not use the `HidSharp.dll` FanControl carries, whose process-wide device list a wedged controller could lock up for the host's own HID sources. Do NOT ship `FanControl.Plugins.dll` either (host-provided). FanControl runs plugins either in its app under the user's account or in its background service (`FanControl.Service`, as LocalSystem), and switches between the two, so the plugin's files (`plugin.log`, `remembered-controllers.json`) land in `%LOCALAPPDATA%\FanControl.LianLi` of whichever account runs it: the user's own, or the SYSTEM profile (`C:\Windows\System32\config\systemprofile\AppData\Local\FanControl.LianLi`). When asking a user for the log, give `%LOCALAPPDATA%\FanControl.LianLi` first and the SYSTEM path as the fallback. See `docs/deployment.md`. This is a manual, by-hand step - never automated, never done by CI.

To verify a change works, build it and load the DLL into a real FanControl instance on Windows - running the artifact is the verification, not just reading the source.

## Host Contract Awareness

The plugin's entire outward surface is the FanControl plugin contract:

- The only public type is the `IPlugin3` implementation. FanControl reflects over the DLL, finds that type, and calls `Initialize`, `Load`, `Update`, and `Close` on its own schedule and thread. Everything else in the assembly is `internal`.
- `FanControl.Plugins.dll` is the host-provided contract assembly. It is a **reference** - the host supplies it at runtime; do not ship your own copy and do not take a version dependency that the installed FanControl cannot satisfy.
- The plugin targets `netstandard2.0` specifically so it loads into whatever .NET Framework / .NET runtime the host process uses. Do not raise the target framework, and do not use an API that is unavailable on `netstandard2.0`, even if the local SDK offers it.

A change that compiles here but throws `MissingMethodException` or `TypeLoadException` inside the host is broken. When you touch anything on the host boundary, reason about what the host loads.

## Co-Changes

When a change alters how the plugin presents itself to the host - sensor names, control identifiers, the set of exposed fan channels - treat the user-visible naming and the documentation as part of the same changeset. A control whose identifier changes will orphan the user's existing FanControl curve bindings, so:

- Keep externally-visible identifiers stable unless there is a deliberate, documented reason to change them.
- When an identifier must change, say so explicitly in the change description, because the user will have to re-bind curves.

## Breaking Change Discipline

A "breaking change" here is anything that changes the contract the host or the user depends on:

- A change to the public `IPlugin3` surface or its behavior contract.
- A rename or removal of an exposed sensor/control identifier.
- A change to the keepalive interval or device protocol that alters observable device behavior.
- Raising the target framework or a host-facing dependency version.

Make these knowingly and document them. There is no expand-contract migration dance here because there is no live fleet - this is a plugin people install by hand - but a user's existing FanControl configuration IS live state. Do not silently break the bindings they already have.

## Observability

This plugin runs headless inside the host, so the only observability you control is its file logger. When you add or change a failure mode:

- Make sure it is logged through the file logger with enough context to diagnose the fault after the fact (which device, which operation, the exact exception).
- The file logger is one of the permitted swallow points (see `dotnet-architecture.md` for all of them): it must never throw back into the host, but it must record the failure, never discard it silently.
- The per-controller worker resilience catch is another: a fault on one controller must be logged and isolated so the other controllers keep running.

A failure mode that produces no log line is a failure mode you cannot operate. If you add a code path that can fail, make sure it leaves a trace.

## Log Volume

The plugin runs for weeks at a time, once a second, on users' SSDs. A line written on every tick, every keepalive re-send or every failed poll once wrote about 35,000 identical lines a day into both the plugin's log and FanControl's own `service_log.txt` (Rem0o/FanControl.Releases#4279). The rules that fixed it are binding:

- **A steady state writes nothing.** A controller whose duties are not changing, whose readings are normal and whose device is answering logs no line at all, however long it runs. A keepalive or refresh re-send of an unchanged value is never logged.
- **Speeds are logged once, not as they move.** A fan's first speed after start and after a reconnect is logged; later changes are not (a curve moving with load once wrote about 950 lines a day), and a re-send never is. A change of state that is rare and diagnostic (a channel released, a device lost or found, a setting refused) is logged when it happens.
- **A failure is logged when it starts and when it ends.** A device that stops answering, a write that keeps failing or a reconnect that keeps retrying logs its first failure (and again only if the failure changes) and then its recovery, with how many ticks or attempts it took. Never one line per tick or per retry.
- **A device failing on and off is summed up, from its fourth run in an hour.** One outage is one run, however its failed writes and failed reads interleave. A device's first three runs of failures in any hour are always logged in full: the first failure, the reopen and the reconnect, the speeds and the look it is sent again, and the recovery. The fourth run inside an hour is not logged when it starts or when it ends: it goes into the summary, and so does every run after it for as long as they keep coming that often. The summary is one line an hour, the first an hour after that fourth run began, with the count and the last error, and an hour with nothing to sum up ends it. Whatever is still to be summed up is written when the controller's loop stops. So a device that fails for good straight after three blips in an hour writes nothing more until that summary. This holds for every device kind and for every line a reconnect writes, including the Lighting build's "lighting applied" line, the lines of a look left alone and the look's and the ARGB handover's refused attempts, the wireless devices' looks and screens, a channel's implausible readings and their recovery, and failures a controller isolates itself (a wireless device's work, a handshake, a pump's header state), each kept to three runs an hour of its own. The one exception is a line saying a look was given up on, which is the only trace of a device left as it is: it is written whatever the device's runs say, but at most once an hour for each device, since a wireless device on a weak link gives its look up again at every return, which can be once a minute.
- **The hourly budgets outlive a refresh.** FanControl calls `Initialize` again on every refresh and builds every controller again, so a count kept with the controller would start afresh each time and a device failing on and off would get three runs in full after every refresh. The counts are the process's (`LogBudgets`, held by `PluginRuntime`, and each device's reopen log in the `DeviceCallGate`'s state), keyed by what they are about, and every controller, loop and stand-in a scan builds is handed them. The same goes for a line said once per device or per process: it is not said again because a refresh built the device again. A controller's first speeds are logged only for its first three builds in an hour.
- **An unchanged scan is not written again.** A scan that finds what the last written one did, in any order, writes one line saying so instead of its lines, for its first three such scans in an hour, then nothing. A scan with anything new is written whole, as it happens.
- **Logging never changes timing.** A log line is gated on its own state. A retry, a reopen or a backoff is never delayed, skipped or reshaped to save a line.
- **One sink.** Lines go to `plugin.log` only. FanControl's own log gets one line per plugin object naming that path, never a copy of every line.
- **The file is capped.** `FileLogger` rotates at 4 MiB into `plugin.log.1`, so the plugin holds at most 8 MiB of log. If the rotation is refused (another program holding the file open), the log is emptied in place at 8 MiB instead of growing, so the worst case is 12 MiB. The cap stops a full disk, but not SSD wear or a log too noisy to read, so it is not a reason to log more.

Every controller kind has a test that runs it through a long steady state, through a long outage, and through a day of failing again soon after each reconnect, and asserts exactly which lines each writes. A new controller kind, or a new log line on a worker path, comes with those tests.
