# Protocol

This document is the byte-level contract for the Lian Li Uni controllers the plugin drives. All controllers share vendor id `0x0CF2`. Every report begins with byte `224` (`0xE0`), which is the HID report id. The pure encoder strategies in the Protocol layer implement exactly what is described here; the unit tests assert these bytes directly. The byte-level facts match Lian Li L-Connect 3, verified against its decompiled device classes (`LConnectCore.Products.Ene6K77Fan`) and per-product controllers.

## Report types

Every fan-control and config write is a **feature report** (`SET_REPORT(Feature)` / `HidD_SetFeature`): set-speed, manual-mode, the RPM primer, and ARGB sync. Only lighting **colour** data is an output report (`Write`). This matches L-Connect, which sends all of the above through `sendFeatureReport` and only colours through `sendOutputReport`. The byte sequences below are the meaningful prefix; the transport pads each feature report up to the device's feature-report length (which `HidD_SetFeature` requires) and waits 20ms after each write (L-Connect's `writeDelayTime`).

## Device matrix

| Family | PID(s) | Set-speed report | Duty->byte | Manual-mode report | RPM offset |
| --- | --- | --- | --- | --- | --- |
| Uni SL 0xA100 (SL) | 0xA100 | {224, 32+ch, 0, B} | raw | {224, 16, 49, 0x10<<ch, 0, 0} | 1 |
| Uni AL 0xA101 (AL) | 0xA101 | {224, 32+ch, 0, B} | raw | {224, 16, 66, 0x10<<ch, 0, 0} | 1 |
| Uni SL Redragon 0xA106 (SL) | 0xA106 | {224, 32+ch, 0, B} | raw | {224, 16, 49, 0x10<<ch, 0, 0} | 1 |
| Uni SL-Infinity 0xA102 (SLI) | 0xA102 | {224, 32+ch, 0, B} | floored | {224, 16, 98, 0x10<<ch, 0, 0} | 1 |
| Uni SL-Infinity N 0x5254 (SLI) | 0x5254 | {224, 32+ch, 0, B} | floored | {224, 16, 98, 0x10<<ch, 0, 0} | 1 |
| Uni SL v2 0xA103/0xA105 (SLV2) | 0xA103, 0xA105 | {224, 32+ch, 0, B} | floored | {224, 16, 98, 0x10<<ch, 0, 0} | 2 |
| Uni AL v2 0xA104 (ALV2) | 0xA104 | {224, 32+ch, 0, B} | floored | {224, 16, 98, 0x10<<ch, 0, 0} | 2 |

Notation: `ch` is the zero-based channel index, `d` is the requested duty (0 to 100), and `B` is the duty byte. `<<` is a left shift. "raw" and "floored" are the two duty mappings defined below.

## Set-speed report

Every family uses the same four-byte set-speed prefix (a feature report; the transport pads it):

```
{ 224, 32 + ch, 0, B }
```

The third byte is always `0`. Only the duty byte `B` differs by family. The duty `d` is clamped to 0..100.

## Duty-to-byte mapping

L-Connect computes the duty byte in its per-product controller and sends it straight to `SetFanSpeed`. There are two mappings, and they differ by family - do not unify them:

- **Raw (v1: SL, AL, Redragon).** `B = clamp(d, 0, 100)`. The percent is sent as-is with no spin floor; `d = 0` sends byte `0`. This matches `SLFanController`/`ALFanController`, which send `CalculateSpeed(...)` (a `Math.Max(speed, 0)` value) directly to `SetFanSpeed`.
- **Floored (v2/SL-Infinity: SLI, SLV2, ALV2).** `B = (d == 0) ? 1 : max(10, d)`. So `0 -> 1`, `1..9 -> 10`, `10..100 -> d`. This matches `SLInfinityController`/`SLV2FanController`/`ALV2FanController`, which compute `num == 0 ? 1 : Math.Max(10, round(rpm / MaxSpeed * 100))`; since FanControl already supplies a duty percent, that reduces to `max(10, d)` with `1` for off.

Whether the fan reaches 0 rpm is up to the controller firmware. On the **SL-Infinity** (`0xA102`) the firmware clamps a sub-floor byte up to its ~210 rpm minimum and does not stop under host duty control (verified on hardware); L-Connect has the same limitation on this family, because host duty control is software-driven, not a firmware start-stop mode.

The **SL-Infinity N** (`0x5254`, new in L-Connect 2.2.1) is an SL-Infinity to everything the plugin sends. L-Connect's `SLInfinityNDevice` derives from `SLInfinityDevice` and overrides only `GetFirmwareVersion` (an output report `{224, 80, 2}` where the `0xA102` takes the feature report `{224, 80, 1}`), which the plugin never sends, and adds firmware upgrade commands; its service controller, `SLInfinityNController`, is `SLInfinityController` with the upgrade handlers added, so the duty floor, the RPM read, the manual-mode report and the lighting are the same bytes. Whether its firmware stops a fan below the floor, as the `0xA102`'s does not, has not been seen.

## Manual-mode report (take a channel off motherboard sync)

To put a channel under host (software) control instead of motherboard PWM sync, write the feature report:

```
{ 224, 16, reg, 0x10 << ch, 0, 0 }
```

This is L-Connect's `SetFanMotherboardSync(ch, isSync: false)`: byte 3 selects the channel in the high nibble (`1 << (ch+4)`, equivalently `0x10 << ch`) and leaves the sync bit clear. The per-family register byte `reg`:

- SL / Redragon: `49`
- AL: `66`
- SLI / SLV2 / ALV2: `98`

## RPM primer

The Uni controllers are request-response: a `HidD_GetInputReport` returns a stale idle buffer until the device is asked to refresh it. Before every RPM read, send the feature report:

```
{ 224, 80, 0 }
```

`0x50` (80) is the device's "prepare an input report" command (`0x00` selects RPM; `0x01` selects firmware version). L-Connect's `GetFanSpeed` sends this before every read for the whole family. Some SL-Infinity revisions return live RPM without it; others return 0/garbage until primed, so it is always sent.

## ARGB-sync report (ARGB build, and a synced controller on the Lighting build)

ARGB sync is compiled in when the plugin is built with the `ENABLE_ARGB` symbol (`-p:EnableArgb=true`), which ships as the separate `FanControl.LianLi-Argb.dll`, where every Uni controller is told once at startup (and again after a reconnect) to take its LED lighting from the motherboard's ARGB header. The Lighting build sends the same report to a Uni controller whose per-controller L-Connect "sync to motherboard" switch is on, in place of that controller's saved look, as L-Connect 2.1.29 does at its start and after a resume (see [lighting.md](lighting.md#motherboard-argb-sync-the-l-connect-switch)). The standard build never emits it. It is asserted with the feature report:

```
{ 224, 16, argbReg, 1, 0, 0, 0 }
```

with the per-family ARGB register byte `argbReg`:

- SL: `48`
- AL: `65`
- SLI / SLV2 / ALV2: `97`

Note: on controllers that do not persist lighting to hardware (e.g. UNI FAN SL-Infinity 120 V1), asserting this at every startup resets their lighting to factory defaults. That is why it is a separate, opt-in build , not always on, and why the Lighting build sends it only for a controller the user has switched to the motherboard in L-Connect.

## Merge-mode and merge-order reports (Lighting build)

The Lighting build sends these when it replays a saved look (see [lighting.md](lighting.md#merge-effects-on-the-other-uni-families)); the standard and ARGB builds never do. They are feature reports like every other Uni write. Each family's merge effects are distinct effect bytes in its own table; these reports are what surrounds them:

- SL / Redragon `StartMerge`, sent before port 0 in merge mode: `{ 224, 16, 51, 0, 1, 2, 3, 8 }` (8 bytes, `SLFanDevice.StartMerge`). Its `StopMerge` is `{ 224, 16, 52, 0, 0, 0 }` and is never sent at a start or a resume.
- AL merge command, sent before port 0 in merge mode: `{ 224, 16, 67, 1, 0, 0 }` (`ALFanDevice.SendMergeCommand(true)`; `0` in byte 3 leaves merge mode).
- SLI / SLV2 / ALV2 merge order, sent after the look and its frame at every start and reconnect: `{ 224, 16, 99, o0, o1, o2, o3, 8 }` (8 bytes, `SetMergeOrder`), the saved `MergeOrder` when its four entries are each 0 to 4, else `0, 1, 2, 3`. L-Connect's `Init` and `ResumeSuspend` write the default `0, 1, 2, 3` after the fan quantity, and the saved order reaches the register only at its startup, written inside `ApplyAll`'s loop over the saved settings (in the settings files' hash order, with the saved look written once more after the loop), and on a user change; the plugin sends the saved order, where it goes, and why it keeps it on a reconnect where L-Connect's resume resets it, are in [lighting.md](lighting.md#merge-effects-on-the-other-uni-families).
- The effect-only blank the SLI (ports 7 to 1, before port 0) and the ALV2 (ports 1 to 7, after port 0) write in merge mode: `{ 224, 16 + port, rainbow, 0, 0, 8 }`, where `rainbow` is the family's own Rainbow byte (`0x32` on the SLI, `43` on the ALV2) and `8` is brightness Off. No colour report accompanies it.

## RPM decode

RPM telemetry arrives in an input report with id `224` and length `65`. Each channel's tachometer is a 16-bit big-endian value:

```
rpm[ch] = (buf[off + ch*2] << 8) | buf[off + ch*2 + 1]
```

The base offset `off` into the buffer is family-dependent:

- SL / AL / SLI: `off = 1`
- SLV2 / ALV2: `off = 2`

## RPM validation

A decoded RPM is trusted only when it is `0..6000`. After a hibernate/power cycle the SL-Infinity returns its idle-state input buffer, which decodes to ~50000 rpm, and a read that races USB re-enumeration can return a partial buffer; the Uni fans top out around 2100 rpm (SL-Infinity) and no family exceeds ~3000, so any larger value is garbage. An implausible read is **ignored**: the previous good value for that channel is kept, and the onset is logged once (and recovery once), so a persistent garbage read is visible without spamming the log. A channel that keeps going in and out of it, as one can on the first read after every reconnect, has its first three runs in an hour logged and the rest summed up once an hour, like any other failure (`RunLog`). The bound lives in the pure `ChannelReadDecision` so it is testable in isolation.

## Channel byte

The manual-mode channel selector byte is `0x10 << ch`, so:

- ch0 -> `0x10`
- ch1 -> `0x20`
- ch2 -> `0x40`
- ch3 -> `0x80`

## The Uni Fan TL hub

The Uni Fan TL hub (vendor `0x0416`, pid `0x7372`) uses the 64-byte command packet that the Galahad II below also uses (report id `0x01`, written as an output report and answered on interrupt-IN). Every fan is addressed by one byte: the port (0-3) in the high nibble and the fan's place in that port's daisy chain (0-15) in the low nibble. The commands the plugin uses, verified against L-Connect 3 (2.1.29) `TLFanDevice`:

- **Handshake `0xA1`**: the reply's payload is a run of 3-byte records, one per fan. Byte 0 has bit 7 set when the fan is detected, bit 6 set while it is being upgraded, the port in bits 4-5 and the fan index in bits 0-3; bytes 1-2 are its RPM, big-endian (`TLFanHandshakeInfo.Parse`). L-Connect reads it once a second, and so does the plugin.
- **Set speed `0xAA [address, pwm]`**: one fan's duty. L-Connect's service sends 1 for a stop and otherwise clamps the duty to 12-100 (`TLFanController.startWriteFanSpeedTimer`). The plugin sends the same bytes: 0% goes out as 1 and 1-11% as 12.
- **Motherboard sync `0xB1 [sync << 7 | address]`**: hands one fan to the motherboard's PWM header or takes it back (`SetMBRPMSync`). The plugin sends it with the flag clear for every fan when it starts, for a fan found later and after the hub reconnects, which is what L-Connect sends with its motherboard sync switched off.

The hub answers every command. L-Connect reads one answer after each write, and when the handshake's answer is not a handshake it discards up to five queued packets and asks once more; a handshake that goes unanswered leaves the speeds as they were. The plugin does not read the answers to its speed and sync writes. Instead the transport empties the handle's input queue with `HidD_FlushQueue` before every write, so a poll sees only what arrives after its handshake. It reads up to 32 reports to the reply that carries report id `0x01` and command `0xA1`, asks a second time if none comes, and stops after 450 ms, L-Connect's own worst case (a 100 ms read, five 50 ms discards and a second 100 ms read), and without a reply keeps every reading and the count of polls a newly heard fan has been reported in, and says so once in the log.

**One control per fan.** The firmware has no command that sets a group of fans: every speed goes to one fan's address. The fan groups are L-Connect's own: its service keeps up to four groups per port of up to four fans each, three to a group by default (`initFanGroupConfig`, `TLFanLightingGroupManager`), and on each one-second tick it writes the group's duty to each fan in the group in turn, only to the fans whose duty has changed. The app shows a group's speed as its first fan's RPM. The plugin exposes every fan the handshake reports as its own control and RPM sensor instead, keyed on the fan's address (`LianLi/<n>/p<port>f<fan>/ctl` and `/fan`), so a fan added to or removed from a chain does not re-key any other. A port runs as one when its controls share a curve. The plugin also re-sends each duty on its 15-second keepalive, where L-Connect sends a duty only when it changes.

## The 0x0416 coolers: Galahad II Trinity

The Galahad II Trinity (vendor `0x0416`, pid `0x7371` Performance / `0x7373` Regular) does not speak the `0xE0` feature-report protocol above. It uses the 64-byte command packet shared with the Uni Fan TL (report id `0x01`, on the interface whose usage page is `0xFF1B`), written as an output report and answered on interrupt-IN. The commands the plugin uses, verified against L-Connect's `Galahad2TrinityDevice` (decompiled) and confirmed on a real `0x7373` over raw hidraw by a community member in [issue #30](https://github.com/lewisgibson/FanControl.LianLi/issues/30):

- **Handshake `0x81`**: the reply's 4-byte payload is the fan RPM (big-endian, bytes 0-1) then the pump RPM (bytes 2-3). On the LCD coolers the payload goes on to the coolant temperature; see [below](#the-lcd-coolers-galahad-ii-vision-and-hydroshift-lcd). L-Connect takes a packet as the answer only when it echoes `0x81`: on the Trinity it reads one packet after the handshake and keeps the old speeds when that packet is something else (`Galahad2TrinityDevice.GetHandshakeInfo`), and on the Vision and HydroShift LCD a separate reader takes every packet off the interface and keeps only those that echo `0x81` (`Galahad2VisionDevice.ReadACommandPacket`). The plugin empties the input queue before the handshake as for the TL, reads up to 32 reports, for at most a second, to the one that carries report id `0x01` and command `0x81`, and without one keeps the last reading and says so once in the log.
- **Set fan `0x8B [sync, duty]`** and **set pump `0x8A [sync, duty]`**: `duty` is the percent 1:1 (L-Connect clamps the top at 100 and nothing else); `sync` is L-Connect's `mbSync` flag. The plugin always sends `sync = 0` and drives the duty itself.

What the hardware confirmation added, and what the plugin does with it:

- The `sync` byte on the **fan** command is inert on the `0x7373`: the fans stay on the commanded duty whatever the motherboard PWM does. On the **pump** it works, handing the pump to the CPU_FAN header's PWM. The plugin never sets it on either channel, so this changes nothing today - it is recorded so a later change does not expose the fan channel as a motherboard-curve mode.
- Lighting (Lighting build only) rides on the same packets: **set fan light `0x85`** with a 20-byte payload (mode, brightness, speed, four R,G,B colours, direction, disabled, ARGB source, sync-to-pump, LED count) and **set pump light `0x83`** with a 19-byte payload (scope, mode, brightness, speed, four colours, direction, disabled, ARGB source), verified against `FanLightingSetting.ToBytes` and `PumpLightingSetting.ToBytes`. The Galahad II Vision (`0x7391`/`0x7395`) and the HydroShift LCD (`0x7398`/`0x7399`/`0x739A`) use the same two commands with the same layout: the HydroShift LCD takes only the fan light, and the Vision's `0x83` drives the ring of LEDs around its screen rather than a pump cap (its scope byte is always 0). What each build writes, and from which saved setting, is in [lighting.md](lighting.md#galahad-ii-vision-and-hydroshift-lcd).
- The pump's real range on the Regular is about 2200-3200 rpm (L-Connect's own `PumpRPMMinRegular`/`PumpRPMMaxRegular`; the Performance is 2200-4200). The firmware accepts duty down to 0 (L-Connect's `PumpPWMMin`) and floors the speed at its minimum, so the plugin's `PumpDutyFloor = 50` (about 2600 rpm) is a conservative margin, not a hardware limit.
- L-Connect's fan slider floors at 10% (`FanPWMMin`), and the plugin does not: a 0% curve point sends duty 0, which spins the radiator fans down to roughly 250-350 rpm , not stopping them.
- Commanded fan and pump duty **persist in the controller across a full power cut**, and there is no autonomous thermal failsafe: with nothing driving it, the cooler holds whatever duty it was last given, however hot the CPU gets. That is why the plugin keeps re-asserting the duty on the keepalive interval instead of writing once.

## The LCD coolers: Galahad II Vision and HydroShift LCD

The Galahad II Vision (`0x7391`/`0x7395`) and the HydroShift LCD (`0x7398`, `0x7399` RGB, `0x739A` TL) speak the Trinity's command packets above, with three differences, all taken from L-Connect 3 (2.1.29).

**One HID interface, no usage-page filter.** L-Connect's device table (`KnownDevices`) gives a usage page only for the TL (`0xFF1B`) and the Trinity (`0xFF1B`, or usage `0x91`), and `ControllerFinder` filters on it for those three ids alone; the five LCD coolers are matched on vendor and product id. Windows shows a real `0x7395` and a real `0x7398` as a single HID collection on usage page `0xFF1A` (usage `0x93`), with 512-byte input reports, 1024-byte output reports and no feature reports, and no `0xFF1B` interface at all. Report id `0x01` on it is the 64-byte command packet; ids `0x02` and `0x03` carry the screen data. So the plugin keeps every interface of these five ids, whatever its page, and lets the de-duplication pick the one taking the largest output report, as L-Connect writes its 64-, 512- and 1024-byte packets to one handle (`CommandInterfaceFilter`). The TL, the Trinity and every other `0x0416` id still keep only `0xFF1B`. The transport pads each 64-byte packet to the interface's output report length and sizes each read by its input report length, so a handshake goes out as 1024 bytes and its answer is the first 64 bytes of a 512-byte read.

**The coolant temperature.** The handshake reply's payload goes on past the RPM pairs (`HandshakeInfo.TryParse`, the same for both families):

| Payload byte | Meaning                                                    |
| ------------ | ---------------------------------------------------------- |
| 0-1          | fan RPM, big-endian                                        |
| 2-3          | pump RPM, big-endian                                       |
| 4            | coolant valid flag: non-zero when the cooler has a reading |
| 5            | coolant, whole degrees C                                   |
| 6            | coolant, tenths of a degree, taken modulo 10               |

The temperature is byte 5 and (byte 6 % 10) / 10, as `HandshakeInfo.Temperature` defines it. L-Connect's own app and service show only the whole degrees (`TemperatureInteger`), and the service ignores the valid flag; the plugin reads the tenths as `HandshakeInfo.Temperature` defines them and honours the flag, and the `0x7395` captures below matched the cooler's screen. The plugin publishes it as `LianLi/<n>/coolant/temp` (`Lian Li Galahad #<n+1> Coolant`) when the declared payload length (byte 5 of the frame) is at least 7 and the valid flag is set; a shorter payload or a clear flag is no reading, and FanControl shows none rather than the last one. A real `0x7395` answered `01 81 00 00 00 07 00 00 0b 5e 01 15 06` and `01 81 00 00 00 07 00 00 0d d4 01 19 01`: fan 0 rpm (its radiator fans were wireless, not on the cooler), pump 2910 and 3540 rpm, valid, 21.6 C and 25.1 C, matching the cooler's own screen. The Trinity gets no temperature sensor, since L-Connect's Trinity code reads none.

**The HydroShift LCD RGB's fan duty.** For `0x7399` only, L-Connect maps every fan speed from 10-100 onto 12-95 before it is written (`HydroShiftLCDController.SendFanConfigRequest`: `Math.Round(NumberHelper.Map(speed, 10, 100, 12, 95))`). Halves round to even. L-Connect's fan profile for this cooler (`HydroShiftLCDProfile`) has a minimum speed of 10 and no start/stop, so the lowest speed its app sends is 12% (the service's built-in curve, used only before the app has saved a fan profile, is not rescaled), and the plugin does not go below it either: it clamps the percent to 10-100 before the map (`Galahad2Protocol.FanDuty`), so 0-10% all send 12, 55% sends 54 and 100% sends 95. The pump and the other four coolers take the percent 1:1.

## The HydroShift II OLED Curve pump: a WinUSB device

The HydroShift II OLED Curve is a composite product: its OLED screen (`0x1CBE:0xA068`) and display-mode interface (`0x1A86:0xAD23`) are left alone, and its pump rides on the cooler's lighting MCU, vendor `0x0416`, pid `0x8051` (`0x8052` is that MCU's bootloader and is never opened). Windows binds the MCU to WinUSB, so it is located and opened the way the wireless dongles are (see `wireless.md`) and driven through the same transport: an OUT pipe `0x01` and an interrupt-IN pipe `0x81`. Every fact below is from L-Connect 2.1.29's `lianli.lcd207.dll` (`WinUsbHS2` and `HS2Controller`, decompiled) and the service's `HydroShiftIIOLEDCurveController`; none of it has been confirmed on the hardware yet.

Every command is one **eight-byte packet** whose first byte is the command, and the MCU answers each with one interrupt packet that echoes the command in its first byte and carries the value in the next. L-Connect writes the packet with a 200 ms timeout, reads one reply into a 512-byte buffer with a 200 ms timeout (one transfer) and flushes the pipe (`WinUsbHS2.SendAndReadLed`, then `WinUsb.Read`); the plugin opens the MCU with the same timings (`Transport/WinUsbPipePolicy.PumpMcu`: 200 ms for the write, 200 ms for the reply, one 64-byte packet and no drain, where the dongles keep their 100 ms and 50 ms and a reply read to its end) and reads a reply after **every** write, the set command included, so a reply is never left in the pipe to be read as the next request's. That holds only while every reply comes inside its read: a reply later than the 200 ms stays in the MCU's IN endpoint, where the write's flush (`WinUsb_FlushPipe`, which drops only what WinUSB has already taken) does not reach it, and without a drain the next request would read it and leave its own behind, every exchange after one reply behind for good. L-Connect's flush after every read (LibUsbDotNet's `ReadFlush`, up to 128 packets of 10 ms each) is what guards it there. The plugin drains only once it has seen a slip, so an ordinary exchange costs nothing more: when a status or tachometer read gets nothing, or a reply echoing another of the four commands, the next command first reads and discards packets until a read finds none (at most eight, `Devices/StaleReplyDrain`), so one late reply costs one poll. A drain that found replies left over is logged, and so is the first reply in turn after it, under the usual rule for a run of failures (three runs an hour in full, then one line an hour). The status and tachometer replies are the data, so the plugin checks that each echoes its command (`0x60`, `0x62`), as L-Connect checks every other reply from this MCU (`WinUsbHS2` compares byte 0 of the motor, version and screen replies to their command) though not these two: a reply echoing another command is a stale one and is ignored, once per run in the log, keeping the last reading rather than take a tachometer's bytes for a temperature. The set-pump and sync replies L-Connect discards (`HS2Controller.SetPumpSpeed` and `SetMBSync` never look at them, and `WinUsb.Read` hands back zeros when none comes), so the plugin reads them to keep the pipe clear but a reply that never comes fails nothing: the command went out, the duty counts as written, and the log says so once until a reply comes.

| Purpose | Packet | Reply | Source |
| --- | --- | --- | --- |
| Liquid temperature and sync state | `{ 0x60, 0, 0, 0, 0, 0, 0, 0 }` | byte 1 the liquid temperature in whole degrees C; byte 2 is `0` while the pump follows the motherboard's PWM header | `WinUsbHS2.GetTemperlate`, `HS2Controller.GetPumpTemperture` and `GetIsSyncMBPwm` |
| Set the pump | `{ 0x61, hi, lo, 0, 0, 0, 0, 0 }` | taken and ignored | `WinUsbHS2.SetPumpSpeed` |
| Pump tachometer | `{ 0x62, 0, 0, 0, 0, 0, 0, 0 }` | `raw = (byte1 << 8) \| byte2` | `WinUsbHS2.GetPumpSpeed` |
| Motherboard sync | `{ 0x64, s, 0, 0, 0, 0, 0, 0 }` | taken and ignored | `WinUsbHS2.SetMBSync`: `s` is `0` to follow the header, `1` for software control |

**The pump is commanded by an output value, not an rpm.** `hi`/`lo` in the set command is the big-endian output value `HS2Controller.GetOutputValue` derives from a target rpm through its 22-point table, listed fastest first as (rpm, output): (2735, 2300) (2703, 2200) (2651, 2100) (2592, 2000) (2537, 1900) (2477, 1800) (2420, 1700) (2365, 1600) (2305, 1500) (2248, 1400) (2188, 1300) (2130, 1200) (2073, 1100) (2013, 1000) (1950, 900) (1895, 800) (1838, 700) (1783, 600) (1725, 500) (1663, 400) (1608, 300) (1577, 250). A target at or above 2735 rpm sends 2300, one at or below 1577 sends 250, and anything between two rows is interpolated linearly and rounded with `Math.Round`, halves to even (2723 rpm, which lands on 2262.5, sends 2262). `HydroShiftCurveProtocol.OutputValueForRpm` is that function, and the tests pin every row and the rounding.

**The reported rpm is corrected.** `HS2Controller.GetPumpSpeed` subtracts 40 from a raw count up to 1800, 50 from one up to 2500 and 30 from anything higher, and never reports below 0; that is the figure L-Connect shows and the one the plugin reports (`DecodePumpSpeed`). A corrected count above the plugin's usual 6000 rpm plausibility bound is ignored and the last good value kept, as for every other family.

**Ranges and the duty mapping.** L-Connect's controller drives the pump between `MinPumpSpeedRPM = 1600` and `MaxPumpSpeedRPM = 2400`: every curve it offers and its fixed-speed mode top out at 2400. Its Turbo mode (`PWMTurbo`, `MaxPumpSpeedTurboRPM = 2800`) is a separate opt-in behind a warning dialog. The plugin spans the ordinary range the way it spans the wireless water blocks' (`wireless.md`): 0% asks for 1600 rpm, 100% for 2400 rpm, linearly between (`PumpRpmFromDuty`), and the Turbo ceiling is never asked for, so a curve at 100% cannot hold the pump in Turbo. There is no way to stop the pump and the plugin does not try.

**Timing and software control.** L-Connect's pump control timer sends the speed every **2 s** (`pumpSpeedControlInterval`), and its pump info timer reads the temperature and tachometer every second. Nothing is known about how long the pump holds an output value with nothing driving it, so the plugin re-sends the speed every 2 s too (rather than the 15 s the other families refresh at) and polls both readings every tick. L-Connect sends the sync command only when its global motherboard-sync setting is on at startup (`Init`, with `0`) or toggled (`setMotherboardRPMSync`, with the new state), and its pump control timer sends a speed only while that setting is off, so the pump is never taken off the header without a speed to follow (`HydroShiftIIOLEDCurveController`, `pumpSpeedControlTimer`). The plugin does the same: it sends `{ 0x64, 1 }`, the write L-Connect makes when the setting is switched off, immediately before the first speed FanControl gives the pump, and again before the first speed after the transport reconnects. A pump FanControl gives no speed (a control on no curve) is never sent it, and so stays on the motherboard header. L-Connect reads the state byte of the `0x60` reply but never acts on it; for a pump FanControl drives, the plugin re-asserts software control at once whenever that byte reports the pump back on the header (once per onset, logged, so a pump that keeps reverting is visible without a line every second), and again with each two-second re-send of the speed for as long as the byte still says so, so one assert the pump missed is not the last. A pump that was already on the header when FanControl first gave it a speed has no onset, so one that still reports the header a tick after an assert went out is logged the same way, once until it reports software control. The status read in the same tick as an assert may not have caught up with it yet, so a header reading then, after one that did not show the header, is left for the next poll to decide: no onset, re-assert or recovery is logged or sent for it.

**Left alone.** The MCU also carries the pump-head lighting (`HS2Controller.SetEffect` streams RGB frames from the PC, three 64-byte `0x11` packets per frame, for as long as the effect runs) and the screen motor (`0x50`/`0x51`); the plugin sends none of those in any build, so the Lighting build does not replay this cooler's look. The AIO's fans are on a motherboard header, not on this device.

Unverified without the hardware: the size of the MCU's reply packet (the plugin reads one 64-byte packet with L-Connect's 200 ms wait; L-Connect reads once into 512 bytes), whether a set or sync command is answered at all (a reply that does not come is logged once per run of them and fails nothing), whether the status and tachometer replies echo their command as the MCU's other replies do (a reply that does not is ignored and logged, so a firmware that does not echo them would show in the log as every status and tachometer reply ignored), and the meaning of the sync byte beyond L-Connect's own `== 0` test.

## The original Uni Hub: vendor control transfers over WinUSB

The original Uni Hub (`0x0CF2:0x7750`, sold with the first UNI FAN SL120s) is not driven like the later Uni hubs, and L-Connect 3 does not know it at all. Lian Li's own software for it was **L-Connect 1** (October 2020 build), which is the source for everything in this section: its Electron app (`backend/protocol/device/deviceFan.js`), the native module it calls (`AURA3.node`) and the hub's own library (`LianLi.dll`, ENE's EC SDK for the `6K7750`). OpenRGB's `LianLiUniHubController` follows the same register map.

The hub is a composite device. Interface 1 is HID, which L-Connect 1 used only to see the hub was present, and which refuses the SL feature reports above (earlier releases of this plugin sent them, and nothing happened). Interface 0 carries a WCID descriptor that binds it to WinUSB, under the device interface GUID `{6987B675-8CBC-4BD3-A557-C627CEA223DC}`, and every command goes there as a **USB vendor control transfer** on the default control pipe: no HID reports and no endpoint pipes.

| Transfer                     | bmRequestType | bRequest | wValue | wIndex       | Data              |
| ---------------------------- | ------------- | -------- | ------ | ------------ | ----------------- |
| Register write (`WriteRegs`) | `0x40`        | `0x80`   | `0`    | the register | the bytes written |
| Register read (`ReadRegs`)   | `0xC0`        | `0x81`   | `0`    | the register | the bytes read    |

| Purpose | Register | Data |
| --- | --- | --- |
| Firmware version | read `0xB500` | five bytes; L-Connect 1 takes the hub only when byte 0 is `0xE0` and the low nibble of byte 3 is 1 or 2 (`E0 50 16 01 03` on the hub of the contributor who first added it) |
| Channel rpm (`Ec_GetFanRPM`) | read `0xE800 + 2*ch` | two bytes, little-endian; `0` on a channel with no fan |
| Channel speed target (`Ec_SetFanRPM`) | write `0xE8A0 + 2*ch` | the target in rpm, two bytes little-endian |
| Channel rpm/duty switch | write `0xE890 + ch` | `{ 0x01 }` after a speed target, so the channel runs to its rpm target; `{ 0x00 }` before a duty, so it runs to its duty |
| Channel duty (`Ec_SetFanDuty`, `Ec_GetFanDuty`) | write `0xE818 + 2*ch`, read `0xE830 + 2*ch` | one duty byte; the plugin writes only `0`, as L-Connect 1 does, to a channel it hands to the motherboard header |
| Fan control mode (`Ec_SwitchFan`) | write `0xE021` | `{ 0x31, 0xF0 \| m }`: the high nibble covers all four channels, bit `ch` of `m` hands that channel to the motherboard's PWM header |
| Lighting source (`Ec_SwitchARGB`) | write `0xE021` | `{ 0x30, 1 }` hands the lighting to the motherboard's ARGB header, `{ 0x30, 0 }` keeps it on the hub |
| Commit the mode or lighting source | write `0xE02F` | `{ 0x01 }` |

**Speeds are rpm targets.** L-Connect 1's speed slider runs from 800 to 1900 rpm in 110 rpm steps, with presets at 800 (quiet), 1570 (high speed) and 1900 (full speed): an SL120's rated range. The plugin spans 0% to 100% across 800 to 1900 rpm (`LegacyUniHubProtocol.RpmFromDuty`) and clamps a target to that range. L-Connect 1 offers no stop, so neither does the plugin. Lian Li rates the SL140 at 500 to 1500 rpm, so an SL140 on this hub cannot reach its bottom 300 rpm through the plugin: the plugin sends nothing L-Connect 1 never sent. The hub can also be driven by duty (the rpm/duty switch set to `0`, then a duty byte), and that might reach lower, but L-Connect 1 only ever wrote a duty of 0, to a channel it handed to the motherboard, so the plugin does not drive by duty until someone has tried it on a hub.

**What the plugin sends, and when.** L-Connect 1's `SetFan` (`deviceFan.js`) sets all four channels in turn, waiting 50 ms after each: a channel it drives gets `SetFanRPM` (the speed target, then the switch set to rpm, back to back), and a channel it leaves to the motherboard gets `SetFanDuty(ch, 0)` (the switch set to duty, then a duty of 0, back to back). After the four channels it writes the mode naming the channels on the header, and its commit, and waits 50 ms again; `SetArgb` waits 50 ms after the lighting source. The plugin sends the same in the same order with the same pauses. It writes nothing until FanControl gives a channel a speed, so a hub nobody drives is left as it was found, and then waits two seconds before it writes anything: FanControl sets every control bound to a curve in the first pass of its update loop after Load, one after another, each waking the plugin's worker, and without the wait a channel whose speed came a moment after the first would be handed to the header and taken back a second later. From then on a channel FanControl drives gets its speed whenever its target changes, and a channel it does not drive (never given a speed, or released) is handed to the header once, as L-Connect 1 hands one over, then the mode follows with that channel's bit set; a released channel thus goes back to the motherboard, the fail-safe side, and is taken back as soon as FanControl drives it again. Every speed and the mode are also re-sent every 15 s, the plugin's own safety re-send that the other Uni families need (L-Connect 1 writes only when a setting is applied, the hub is plugged in or it starts), and everything is sent again after the transport reopens the hub. A channel the hub refuses does not hold up the rest: as L-Connect 1 carries on to the next channel when one fails, the plugin sends the other channels and then the mode, which names what went through, and tries the refused channel again on the next tick; a handle that faults on a channel stops the tick, since nothing more reaches the hub until it is reopened. A tick that fails after a channel write owes the mode to the next one. The firmware version is read once at startup, and a hub that does not answer it, answers with anything but five bytes starting `0xE0`, or is of a kind L-Connect 1 refuses (the low nibble of byte 3 not 1 or 2), is not driven, with a line in the log saying why. In the ARGB build the plugin also hands the lighting to the motherboard (`{ 0x30, 0x01 }` and its commit) at startup and after every reconnect, the counterpart of the ARGB sync every other Uni hub gets; one the hub refuses is tried again every 15 s, logged once. L-Connect 1 itself only ever hands the lighting to the motherboard together with every fan (its single "motherboard" switch, `fanisOnOff`), so the ARGB build's combination, lighting on the motherboard and fans under the hub, is one L-Connect 1 never sends; it has not been tried on a hub yet. No build writes the hub's own lighting effects, and none sends `{ 0x30, 0x00 }` to take the lighting back.

At connect L-Connect 1 also writes `5A A5` to `0xB000` and reads two bytes back, and reads the hub's group and LED counts (`0xE0A1`, `0xE0A2 + 2*g`). The plugin does neither: the first is not needed to drive the fans on the contributor's hub, and the counts are only for lighting effects.

**Transport.** `WinUsbControlTransport` opens interface 0 with WinUSB and sets only the control pipe's transfer timeout (1000 ms); its open, reopen and close are `WinUsbConnection`'s, shared with `WinUsbTransport`. Every transfer is bounded. Which error a stale handle on a re-enumerated hub returns has not been seen yet, so every failed transfer faults the handle for a reopen except a stall (`ERROR_GEN_FAILURE`, 31), the hub refusing that one request, and three stalls in a row fault it too. A hub that reopens but fails again straight away is reopened on the schedule every transport uses, on the next transfer after each fault, and only the first reopen in an hour is logged (`ReopenSchedule`). WinUSB lets only one process hold the interface, so the plugin and OpenRGB (or L-Connect 1) cannot drive the hub at the same time, and FanControl's own app and service hold it in turn while they hand the plugin over to each other; an open refused with `ERROR_ACCESS_DENIED` (5) or `ERROR_SHARING_VIOLATION` (32) says so in the log.

## The FLEX receivers over USB: WinUSB devices

A chain of FLEX fans, or of P28 V2 fans, hangs off a small **receiver** (L-Connect's `UsbRecevierController`, an "LED receiver") that has a radio and a USB port. Paired to the L-Wireless SYNC master it is one more device in the receiver dongle's list and is driven as `wireless.md` describes; plugged into USB it is a WinUSB device of its own, vendor `0x43A8` with one product id per product, and this section is how L-Connect 2.2.1 drives it there (`slv3.WinUsbLed` for every command, the service's `TLFLEXController`, `TLFLEXLCDController`, `SLINFFlexLCDController` and `P28V2Controller` for the rules). Nothing here has been confirmed on the hardware; 2.1.29 is the first L-Connect that supports these products, and 2.2.1 changed their duty rules and the status read, as below.

| Product id | Product                                    | Driven over USB                                      |
| ---------- | ------------------------------------------ | ---------------------------------------------------- |
| `0x0101`   | UNI FAN TL FLEX                            | yes                                                  |
| `0x0102`   | UNI FAN TL FLEX LCD, the receiver half     | yes                                                  |
| `0x0103`   | UNI FAN SL-INF FLEX                        | **no**: L-Connect has no wired fan controller for it |
| `0x0104`   | UNI FAN SL-INF FLEX LCD, the receiver half | yes                                                  |
| `0x0105`   | UNI FAN P28 V2                             | yes                                                  |
| `0x0106`   | UNI FAN SL FLEX                            | **no**, as `0x0103`                                  |
| `0x0107`   | UNI FAN CL FLEX                            | **no**, as `0x0103`                                  |

The receivers L-Connect does not drive speak the same commands (L-Connect opens them for its merged lighting), but no L-Connect controller ever sends them a speed over USB, so the plugin does not either: they are wireless only, and their receivers are left alone. The LCD variants are a small hub with two devices behind it, the receiver above and a **screen** (`0x1CBE:0xA018` for TL FLEX LCD, `0xA019` for SL-INF FLEX LCD) that L-Connect keys its controller on and pairs with the receiver by hub; every fan command goes to the receiver, and the plugin never opens the screen.

**Transport.** The receiver is located and opened like the dongles (`wireless.md`, "Opening the dongles"): an OUT pipe `0x01` and an interrupt-IN pipe `0x81`. Every packet is **64 bytes, no report id, the command in byte 0**, and the receiver answers each command with one 64-byte packet whose byte 0 echoes the command (`WinUsbLed.SendAndRead`: one write with a 2000 ms timeout, then `Led_Read`, one 64-byte read with a 100 ms timeout and a flush). Since 2.2.1 the status request waits **300 ms** for its reply (`GetLedStatus` calls `SendAndReadStrict(array, 300)`, whose `Led_ReadStrict` returns nothing for a read that failed or came back empty) while every other command keeps 100 ms. The plugin opens the receiver with those timings (`Transport/WinUsbPipePolicy.FlexReceiver`: 2000 ms for the write, 300 ms for the reply, one packet and no drain, where the dongles keep their 100 ms and 50 ms and a reply read to its end), since a receiver has to gather the chain's RF state to answer. The IN pipe has one timeout, so every reply, the speed command's included, gets the status read's 300 ms: a speed reply that never comes costs 200 ms more than in L-Connect, and one that does come costs nothing extra; the bounded call around the write allows the whole 2000 ms and a 500 ms margin on top, so a slow receiver is not given up on inside its window (the dongles' and the pump's writes keep their 1000 ms bound). It writes each command and reads its one reply straight after, so nothing is left in the pipe for the next request, as long as every reply comes inside its read. One that comes later stays in the receiver's IN endpoint, which the write's `WinUsb_FlushPipe` does not reach (it drops only what WinUSB has already taken), and would be read as the next command's reply, leaving that one's behind, every exchange one reply behind for good: the speed command would read a status and be refused every second, the status request a speed reply, and the readings would stop. L-Connect reads the pipe empty after every reply (`Led_ReadStrict` and `Led_Read` call LibUsbDotNet's `ReadFlush`, up to 128 packets of 10 ms each), so a late reply costs it one exchange. The plugin drains only once it has seen a slip, so an ordinary exchange costs nothing more: when a read gets nothing, or the other command's echo (`0x12` read for a speed, `0x13` for a status), the next command first reads and discards packets until a read finds none (at most eight, `Devices/StaleReplyDrain`), so one late reply costs one exchange there too. A status already waiting when the receiver is opened is caught the same way, at the first speed. A drain that found replies left over is logged, and so is the first reply in turn after it, under the usual rule for a run of failures (three runs an hour in full, then one line an hour); a drain that found nothing writes nothing, since the failed read is logged already. A status reply is taken only when it holds the whole record and names an address that is not all zeros, which is the rule 2.2.1 added (`UsbRecevierController.StatusFailReason`; 2.1.29 parsed whatever its read returned, so a read that timed out became a receiver at address `00:00:00:00:00:00` with no fans). A status reply whose byte 0 is not the echo `0x12` is taken too: `SetStatus` has never checked the echo (2.1.29 took any reply that was not empty), and 2.2.1 only adds a warning, logged once ("reply head is not an echo"). Nothing in the decompile says which firmware does not echo it. The plugin takes such a reply as 2.2.1 does, the first read included, and says so once in the log with the reply's first bytes. It adds one safety 2.2.1 does not have, against a stray packet: a reply that does not echo the command, at the build (when no address is known yet) or naming another address than the one held, has the plugin ask for the status again at once and take the second reply only when it names the same address (and, after the build, then treat the path as carrying another receiver, as it treats an echoing reply naming another address); otherwise that read is refused, and the status is asked for again at the build or next second. Every refusal fails the read with a fixed message, so a reply whose bytes change from read to read still writes one log line, and the first refused reply's bytes are logged once on their own. A receiver whose status puts it on receiver slot `0xF0` is held by the ARGB sync box (`wireless.md`, "What we haven't supported"). L-Connect's wired controllers send it no speed only while that box is plugged into the PC and the device names it (`RfDevice.GetStatus` calls such a device `BindLink` only when `ArgbSyncController`'s box is connected and its address is the device's master, `InitAttr` sets bit 0 of its `WifilessLedFlag`, and every `canWriteFanCurve` refuses that), and then drive the chain through the box (`ArgbSyncController.SetPWM`). The plugin never opens the box and cannot see whether it is connected, so, departing from 2.2.1, it keeps sending the chain its speed over USB as it did before, rather than risk the chain getting no speed from anything; it logs each change of slot once. The speed reply must still echo `0x13`, as `SetFansRPM` requires.

| Purpose | Packet | Reply | Source |
| --- | --- | --- | --- |
| Status | `{ 0x12, 0 ... }` | the record below, from byte 1; byte 0 the echo, which 2.2.1 does not insist on | `WinUsbLed.GetLedStatus`, `UsbRecevierController.SetStatus` |
| Speed | `{ 0x13, p0, p1, p2, p3, 0 ... }` | taken when `reply[0] == 0x13 && reply[1] == 0` | `WinUsbLed.SetFansRPM` |

The other commands (`0x08` clock, `0x10` firmware version, `0x11` streamed lighting frames, `0x14` to `0x19`, `0x20` to `0x29`, and since 2.2.1 `0x0A` and `0x0B`, which take the receiver out of and into the ARGB sync box's wired sync mode) are lighting, screen, identify, sync and firmware commands the plugin never sends.

**The status record.** Bytes 1-41 of the status reply are the same 42-byte record the wireless list carries for the device (`wireless.md`, "The device table"), so the plugin decodes it with the same code, one byte in: the receiver's **RF address** at 1-6 (its identity in both modes, and the key of its sensor ids), the master it is bound to at 7-12 (zeros when none), the channel at 13, the receiver slot at 14, the fan count at 20 (ten or more marks a right-attached end cap and is ten too many, as on the radio), the per-slot fan type codes at 25-28, the four RPMs at 29-36 and the four PWMs at 37-40. As on the radio since 2.1.29, the high nibble of each RPM's high byte carries flags (slot 0: sync line, motherboard light sync, **PWM cable present**, tach line), the screen theme bits or the P28 V2's gear (slot 1) and the firmware version (slots 2 and 3), so every RPM is `((hi & 0x0F) << 8) | lo`, twelve bits, 0-4095. The only thing `SetStatus` does not do that the list read does is rewrite an all-zero PWM as 100 while the first fan spins, and the plugin's wired decode does not either. The plugin reads the status once a second, as L-Connect's receiver timer does, for the fan count and the readings; it also reads it when it builds the controller, for the address. L-Connect's timer asks a receiver without a valid status again every round until one comes (`SetStatus`: "wait for the next round"), so the build asks up to **three times**, draining the pipe first after a slip, and a receiver whose first reply is late or stray is still built; one that answers none of the three fails the build, which is tried again at FanControl's next refresh, and one that answered at the second or third says so once in the log. The receiver's first status reply is written to the log whole, once for each receiver for as long as FanControl runs, so a first report from an owner carries the bytes the record is decoded from.

**Speed.** One byte per fan on a **0-255** scale, `Math.Max(1, fanNum)` of them: L-Connect only sends a chain one duty (`Enumerable.Repeat(duty, Math.Max(1, fanNum))` in every sender), so the plugin registers one control per receiver, as it does per wireless group. The service maps a duty percent `p` (0-100) to the byte per product, and as of 2.2.1 per slot for the SL-INF FLEX LCD at 0%, then rounds with `Math.Round` (halves to even):

| Product | Rule on `p` (2.2.1) | 2.1.29 | Then |
| --- | --- | --- | --- |
| TL FLEX | `p == 0 ? 5 : max(p, 11)` | the same | `Math.Round(q / 100.0 * 255.0)` |
| TL FLEX LCD | `p == 0 ? 1 : max(p, 10)` | `p == 0 ? 5 : max(p, 11)` | same |
| SL-INF FLEX LCD | `p == 0 ? (BindLcd[slot] ? 1 : 5) : max(p, 10)` | `p == 0 ? 5 : max(p, 10)` | same |
| P28 V2 | `p == 0 ? 1 : max(p, 8)` | the same | same |

So 0% is byte 13 on the TL FLEX and 3 on the TL FLEX LCD and the P28 V2; on an SL-INF FLEX LCD chain 0% is 3 for a slot whose fan has a screen (`BindLcd`, from the fan type codes in the status record: `43`, `44`, `47`, `48`) and 13 for any other, the one case where the slots of one speed packet differ; 1-11% is 28 on a TL FLEX and 1-10% is 26 on the LCD products; 10% is 26, 30% is 76, 50% is 128, 70% is 178, 90% is 230 and 100% is 255 (`FlexReceiverProtocol.FanPwm`, pinned by the tests). 2.2.1's changelog gives the reason for the 1%: "SL-INF LCD FLEX fans continued running at minimum speed after the fan curve was set to stop". **This changed what the plugin sends**: before it followed 2.2.1, a 0% curve point on a TL FLEX LCD chain, and on the screen fans of an SL-INF FLEX LCD chain, was sent as 5% (byte 13), and it is now sent as 1% (byte 3); a TL FLEX LCD chain's lowest running speed also drops from 11% (byte 28) to 10% (byte 26). There is no stop command and no start/stop mode: 0% is sent as the idle duty above, and whether that stops a fan is the firmware's business, though 1% is how L-Connect asks. The byte **6** is reserved: `{ 0x13, 6, 6, 6, 6 }` puts the chain onto the motherboard's PWM header (`SetFansRPMSyncMainBoardByWired`, sent when L-Connect's motherboard sync is switched on), and `SetFansRPM` sends 0 for any slot that would carry 6. The mappings never produce 6, the plugin never sends the sync packet, and there is no separate way out of sync: **the next ordinary speed write takes the chain back**, which is what L-Connect does when its sync is switched off and what the plugin's first write does.

**Timing.** L-Connect has **no speed keepalive** for these receivers: it sends the duty when the user changes something (and on the service's start, and for the plain TL FLEX on resume), and relies on the receiver holding it. The plugin sends it on every change and re-asserts it on its usual 15 s keepalive interval, the same command, so a receiver that reset, reconnected or was put back on the header is driven again within it; a reopened transport re-sends it at once. L-Connect's 3 s clock pulse (`0x08`) keeps lighting frames in step and has nothing to do with fans, so it is not sent.

**One chain, one driver.** The receiver's RF address is the same address the L-Wireless list reports for the chain, so the plugin gives the chain the **same ids either way**: `LianLi/w<address>/ctl` for the control and `LianLi/w<address>/f<n>/fan` per fan, exactly as the wireless controller keys them, and a chain moved between its USB cable and the dongles keeps its curves. L-Connect refuses every speed write to a receiver that its L-Wireless controller has bound to the running master (`TLFLEXController.IsWirelessBound`, `WifilessLedFlag` bit 0), and the plugin does the same, decided again for **every write** from what the wireless controller has recorded at that moment rather than from what the receiver's last poll saw: while the wireless controller has the address among the devices it drives, nothing is sent to the receiver over USB, and it gets no sensors of its own if the radio had the chain when it was built. The duty itself is kept once per address, wherever FanControl's control for the chain happens to be, and the controller driving the chain now sends it, so a change of hands costs no duty. A speed also goes out only to a receiver that has answered the status request **with this address** since the transport last opened it: after a reopen the status is read before anything else, and a receiver that answers with another address (two swapped between ports while the PC slept) is given up on the spot, written to never again, and reported once so a refresh plans the port again. Which side has the chain is re-checked every second, and a change of hands either way, and a fan reported after the build that the host does not have, ask FanControl for a refresh (`architecture.md`, "The wireless fans" and "Keeping a controller's sensors"). With no dongle attached the receiver is always driven over USB, whatever master its record names, as L-Connect drives it without an L-Wireless controller.

**Identity.** Several receivers may share one USB serial, as the Uni hubs do (unknown; L-Connect's own pairing does not rely on it); the plugin keys the transport on the device path as it does for every wired device and the sensors on the address read from the receiver, never on the serial. A receiver that starts answering with another address after a reopen is refused rather than driven as either.

Unverified without the hardware: how long a receiver takes to answer the status request, whether any firmware fails to echo it, and whether a reply that comes late waits in the receiver's endpoint (which the drain assumes) or is dropped; whether 1% stops a fan and it starts again cleanly from a later duty; whether the receiver binds WinUSB on a stock Windows install (no INF for `0x43A8` ships with L-Connect, so it presumably does so through its own descriptors, which also register the interface GUID the plugin looks for); whether it holds its duty with nothing driving it, across sleep and across a power cut; what the true minimum speeds and the 0% behaviour are; and everything about the LCD variants' screens, which are out of scope.

## The L-Wireless SYNC dongles: wireless UNI FAN

The wireless UNI FAN range (SL V3, TL V2, SL-Infinity Wireless, CL, and the FLEX generation with the P28 V2), the wireless water blocks and the Lancool 217 and V150 case fans are not on a USB controller and do not speak either protocol above. They pair over radio with the L-Wireless SYNC controller, whose two dongles are WinUSB devices carrying 64-byte packets, and everything about them - how Windows binds them, the packet and RF payload layers, the device list, the duty and pump maths, and the lighting replay - is documented separately in [`wireless.md`](wireless.md).

## Recorded upstream bugs this plugin avoids

These are real defects observed in upstream and forked implementations. They are listed here so the encoders are never "simplified" back into them.

1. **Channel byte must be `0x10 << ch`.** Some code computes the channel selector as `(2 * ch) * 16`, which for ch3 yields `0x60` instead of the correct `0x80`. That silently addresses the wrong channel. The selector is a shift of a single bit, not an arithmetic scaling: ch3 is `0x80`.
2. **Fan control is a feature report, not an output report.** The earlier plugin sent set-speed and manual-mode as output reports (`Write`). L-Connect sends them as feature reports, and the device interprets the two report types differently (most starkly at the bottom of the range). Send fan-control commands through `SetFeature`, never `Write`.
3. **Do not invent a duty curve.** Earlier code ran the duty through per-family formulas like `(800 + 11*d)/19`. L-Connect sends the duty raw (v1) or floored at 10 (v2/SLI); it does not scale it. Use the two mappings above, not a formula.

## Sources

The byte-level facts above were learned and cross-checked against Lian Li L-Connect 3 (decompiled, for protocol facts only), L-Connect 1 for the original Uni Hub, and prior open-source implementations of the same protocol. Only the protocol facts (report ids, offsets, duty rules) were reused; no source code was copied.

- L-Connect 3 - Lian Li's own application; decompiled device/controller classes used to verify the byte-level protocol.
- uni-sync (https://github.com/EightB1ts/uni-sync) - Rust, MIT.
- FanControl.LianLi (https://github.com/EightB1ts/FanControl.LianLi) - the original FanControl plugin, LGPL-2.1.
- liquidctl (https://github.com/liquidctl/liquidctl) - GPL-3.0-or-later.
- L-Connect 1 - Lian Li's own application for the original Uni Hub (October 2020 build); its JavaScript and native libraries disassembled, for the hub's protocol facts only.
- OpenRGB (https://gitlab.com/CalcProgrammer1/OpenRGB) - GPL-2.0-or-later; the original Uni Hub's register map, which agrees with L-Connect 1.

## Out of scope

These Lian Li products are left out of this plugin's catalog, confirmed against a full decompile of L-Connect 3. They are unreachable or have no fan/pump/RGB control over plain USB HID:

- **The wireless screens and the configuration commands** - an AIO's screen images, themes and carousels, and binding, unbinding or moving a device between RF channels. The wireless fans, pumps, case fans and lighting replay are driven through the dongles (see above); pairing and screen content stay L-Connect's job.
- **LCD screen render** - the screens on the Uni Fan TL LCD (`0x7393`), the Universal 8.8-inch panel (a WinUSB device, not HID), the TL FLEX LCD and SL-INF FLEX LCD fans' screens (`0x1CBE:0xA018` and `0xA019`, separate devices from their receivers), and the HydroShift II / Lancool 207 displays, including the HydroShift II OLED Curve's OLED, its display-mode interface and its screen motor. On the coolers that also have a screen (Galahad II Vision, HydroShift LCD, HydroShift II OLED Curve) the plugin drives the fans and pump it can reach, and the RGB where it is a saved look (the Vision's screen ring included, in its static modes), and leaves the screen alone.
- **The FLEX receivers L-Connect gives no wired fan control** - the plain SL-INF FLEX (`0x43A8:0x0103`), SL FLEX (`0x0106`) and CL FLEX (`0x0107`) receivers. They speak the same commands as the ones above, but no L-Connect controller sends them a speed over USB, so the plugin drives those chains only over the radio.
- **The UX100 / U100R** (`0x1CBE:0xA123`, display mode `0x1A86:0xAD27`, new in L-Connect 2.2.1) - a 720 x 1920 screen. Every request L-Connect has for it is screen, theme, template, media or firmware; it has no fan, pump, temperature or lighting-effect control.
- **The ARGB sync box** (`0x1A86:0xE306`, new in L-Connect 2.2.1's `lianli.slv3`) - a WinUSB device L-Connect calls a "synchroniser", which can hold wireless devices in a sync mode of its own. The plugin's allow-list for vendor `0x1A86` holds only the L-Wireless dongles (`0xE304`, `0xE305`), so it is seen and left alone; see `wireless.md`, "What we haven't supported".

Note: the Strimer Plus (`0xA200`), the 0x0416 fan/pump coolers (Uni Fan TL, Galahad II Trinity/Vision, HydroShift LCD, the HydroShift II OLED Curve's pump) and the TL FLEX, TL FLEX LCD, SL-INF FLEX LCD and P28 V2 receivers over USB **are** supported - see [the supported-devices list](../README.md#supported-devices).
