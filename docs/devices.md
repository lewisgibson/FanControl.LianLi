# Devices

What the plugin does for each Lian Li device it supports, which of them have been confirmed on real hardware, and how the wireless range and the FLEX fans fit in. The README has the [short table](../README.md#supported-devices); this page has the detail. The byte-level protocols are in [protocol.md](protocol.md), [wireless.md](wireless.md) and [lighting.md](lighting.md).

## What has been tested on hardware

- **UNI FAN SL-Infinity**: verified end to end on real hardware, fan control, RPM and lighting replay included. It is the maintainer's own kit.
- **GALAHAD II Trinity**: the fan and pump commands and the RPM readback were confirmed on a real cooler at the wire level by a community member in [#30](https://github.com/lewisgibson/FanControl.LianLi/issues/30).
- **The original Uni Hub** (`0x0CF2:0x7750`, the controller sold with the first UNI FAN SL120s): driven as Lian Li's own L-Connect 1 drives it. Fan control and RPM were confirmed on a real hub (firmware `e0.50.16.1.3`) by the community member who contributed this support, with their own earlier build, not this one. The ARGB build's lighting handover and a reconnect after sleep or an unplug have not been tried on one yet. Its HID interface refuses every report, so it is driven over its WinUSB interface instead (see [protocol.md](protocol.md#the-original-uni-hub-vendor-control-transfers-over-winusb)).
- **UNI FAN SL, AL, SL V2, AL V2, Redragon edition**: fan control is long-standing and well proven in the field; the lighting replay for these families is reproduced from L-Connect and not yet confirmed on that exact hardware.
- **GALAHAD II Vision and HydroShift LCD**: earlier releases never found either cooler, because they looked for the separate command interface the Trinity has and these coolers have none. Two community members have since tried their own patched builds of the plugin, not this one. On a GALAHAD II Vision `0x7395` the contributor's build found the cooler's single HID interface, the pump RPM and the coolant temperature matched the cooler's own screen, and a pump command with the motherboard-sync flag set handed the pump to the motherboard header. The two commands this plugin actually sends, the fan command and a pump duty with the sync flag at 0, have not been tried on it yet. On a HydroShift LCD `0x7398` a locally modified build found the same single interface, and the pump and radiator fan RPM moved with the commanded duty. Everything else about these coolers, the GALAHAD II Vision `0x7391`, the HydroShift LCD `0x7399` and `0x739A`, the lighting replay and the coolant temperature on the HydroShift LCD among it, has not been confirmed on hardware yet.
- **Everything else**: the UNI FAN TL, the HydroShift II OLED Curve pump, the STRIMER Plus lighting, the FLEX receivers over USB and the whole wireless range are built to match what Lian Li's own L-Connect 3 (2.1.29) sends, to the byte, by decompiling it, and are tested against that. None of them has been confirmed on that hardware yet. If you have one, it should just work; please [open an issue](https://github.com/lewisgibson/FanControl.LianLi/issues) with your plugin log if anything looks off.

## Paired RPM

This needs FanControl V245 or newer, for all of what follows. Every control comes paired with its RPM in FanControl, with no setup, so the card shows the fan's speed and calibration, RPM curves and fan identification work. A hub channel, a TL fan and a pump are paired with their own RPM. A wireless group, a FLEX chain and a cooler's fans are paired with the group's first fan, the one L-Connect shows for the group, and the other fans keep RPM sensors of their own. A pairing you made yourself is kept. FanControl doesn't let a control with the plugin's pairing stay unpaired, so to have something different, pair it with another sensor: another fan of the group, say, if the first one is not fitted or has stopped. Unpairing a control also clears its calibration.

A fan the plugin can't measure at the moment (a cooler or hub that hasn't answered yet, a wireless fan that isn't being heard, or a controller still reconnecting after sleep) shows no RPM (`-`) rather than 0, so FanControl doesn't treat it as a fan that failed to start and speed it up. See [troubleshooting](troubleshooting.md#a-fan-shows---instead-of-its-rpm) for what else that does in FanControl.

## UNI FAN hubs

The UNI FAN SL, AL, SL-Infinity, SL V2, AL V2, SL Redragon edition and the original Uni Hub are four-channel USB controllers. Each channel is a control you can put on a curve, and each reports its RPM.

- **Only the channels with a fan plugged in are shown.** The plugin probes each channel at startup and hides the empty ones, so you get one control per real fan , not four slots with three dead ones. A fan that is present but stopped at that moment may be hidden until it next spins. If detection is inconclusive the plugin shows all four rather than hide anything.
- **Start/stop (zero RPM).** If you turned on L-Connect's start/stop switch for a fan group, the plugin honours it and the fans that support it stop at 0%. Without it, a 0% curve point sends the controller's own minimum: the SL-Infinity floors at about 210 rpm, while the SL V2 does stop.
- **Identity.** Every UNI FAN unit reports the same USB serial, so the plugin tells controllers apart by the Windows device they are plugged into, never by serial. Each controller keeps its index across reboots, sleep and hibernate, so your bindings stay with the same physical port.

**The original Uni Hub** differs from the later hubs in a few ways:

- **It is driven over WinUSB, not HID.** Windows binds its interface 0 to WinUSB by itself (the hub's own descriptor asks for it), so there is nothing to install. Its HID interface is passed over.
- **Its speeds are targets in rpm.** 0% asks for 800 rpm and 100% for 1900 rpm, the range of L-Connect 1's slider and an SL120's rated range. L-Connect 1 offers no stop, so neither does the plugin, and an SL140 on this hub cannot go below 800 rpm.
- **A channel without a curve follows the motherboard.** In the standard and Lighting builds nothing is written to the hub until you give one of its channels a curve. From then on, a channel with no curve, or one you take off its curve, is handed back to the motherboard's fan header, as L-Connect 1 does for a channel it does not drive, and is taken back when you put it on a curve again. That only works with the hub's PWM lead plugged into a motherboard fan header. What a channel handed to the header does with the lead unplugged has not been tried on hardware: if its fans stop, the plugin finds no fan on it at the next start and hides it, so either plug the lead in or keep every populated channel on a curve.
- **Lighting.** The Lighting build replays no look on it, since L-Connect 3 does not know the hub and so never saved one. The ARGB build hands its lighting to the motherboard's ARGB header, as L-Connect 1's ARGB switch does; L-Connect 1 only ever did that with every fan on the motherboard too, so lighting on the motherboard with the fans under FanControl is a combination it never sent, and it has not been tried on a hub. No build gives the lighting back to the hub: L-Connect 3 does not know the hub and L-Connect 1 is no longer offered, so to undo the ARGB build's handover, close FanControl and switch the hub's lighting back in OpenRGB. The standard build leaves the lighting as it is.
- **One program at a time.** Only one program can hold the hub's WinUSB interface, so OpenRGB (the other tool that still drives this hub) and the plugin cannot both have it open; earlier releases, which never drove the hub, let them run side by side. See [the troubleshooting entry](troubleshooting.md#the-original-uni-hub-is-not-showing-or-openrgb-cannot-reach-it).
- **Earlier releases never drove it.** They took its HID interface for an SL hub, which it never answered. The first release that drives it keeps every other controller's number and drops the hub's old entry from the remembered controllers; the hub usually takes its old number back, but if its controls come up unbound, bind them again once. A hub whose WinUSB interface Windows has not set up yet still keeps its number, so no other controller moves.
- **Firmware.** A hub whose firmware is of a kind L-Connect 1 refuses is not driven either, and the log says so.

## UNI FAN TL

The TL hub speaks a different command protocol from the other UNI FAN hubs (it shares it with the GALAHAD II). The plugin drives its fans and reports their RPM. The Lighting build leaves its lighting as found for now: L-Connect places each fan's look by the hub's real fan count in every group, which its saved look does not carry (see [Lighting](lighting.md#status)). A TL fan that answers after the others is added once the hub has reported it three polls in a row, as L-Connect waits for. The TL LCD's screen is left alone.

- **One control per fan.** The TL hub talks to every fan in a daisy chain on its own, so each fan gets its own control and its own RPM reading (`Port 1 Fan 1`, `Port 1 Fan 2` and so on). The other UNI FAN hubs can't do that: their chained fans share one signal wire, so a channel is one control however many fans are on it.
- **L-Connect groups them in software.** L-Connect puts a port's fans into groups (three to a group unless you change it, at most four groups of four) and sends every fan in a group the same speed. The hub itself has no group speed. To run a port, or any set of fans, as one, pick the same curve on each fan's control, or give the others a Sync curve that copies one of them.
- **One program at a time.** The plugin, L-Connect and any other plugin that talks to the TL hub all send it commands, so only one of them can drive it. A second program no longer makes the plugin's RPM readings fall behind, but both still send speeds, the fans follow whichever wrote last, and commands can still be lost between them.

## AIO coolers

- **GALAHAD II Trinity**: the fan and the pump are each a control, both report RPM, and the Lighting build replays the fan and pump lighting. The pump control's bottom end is about 2600 rpm, a margin above the pump's real minimum, not a hardware limit. A 0% curve point on the fan sends duty 0, which spins the radiator fans down to roughly 250 to 350 rpm rather than stopping them. Commanded speeds persist in the controller across a full power cut, and the cooler has no thermal failsafe of its own, which is why the plugin keeps re-asserting the speed every 15 seconds.
- **GALAHAD II Vision**: fans and pump as the Trinity, and the coolant temperature (`Lian Li Galahad #n Coolant`), which you can use as a curve source. The Lighting build replays the fan lighting and the ring of lights around the screen in its fixed-colour modes; a ring effect that follows a CPU, GPU, pump or coolant reading in L-Connect is left as it is, because the plugin does not recolour the ring live. The screen itself is left alone.
- **HydroShift LCD**: fans and pump as the Trinity, and the coolant temperature as on the Vision. On the RGB model (`0x7399`) the fan speed is rescaled the way L-Connect rescales it, so 100% sends 95%. The lowest speed L-Connect's app sends it is 12%, so the plugin does not go below that either: anything from 0% to 10% sends 12%. The fans are its only lights and they are replayed. The screen is left alone.
- **The coolant temperature** comes in the same answer as the RPM. Until the cooler answers, or while it says it has no reading, FanControl shows no value for it rather than an old one. The Trinity gets no temperature sensor, since L-Connect reads no temperature from it.
- **HydroShift II OLED Curve**: its fans plug into a motherboard header, not the cooler, so the plugin drives the pump only. 0% is 1600 rpm and 100% is 2400 rpm, the range L-Connect's own pump curves use. It reports the pump speed and the coolant temperature, which you can use as a curve source. Its screen, screen motor and lighting are left alone: L-Connect streams that lighting from the PC frame by frame, so there is no saved look to replay. The pump rides on the cooler's lighting device, which Windows binds to WinUSB like the wireless dongles.

## STRIMER Plus and Plus V2

Lighting only. The Lighting build replays the saved look; the other builds leave the cables alone.

## The wireless range

The wireless fans are not on a USB controller at all. They pair over radio with the **L-Wireless SYNC** controller, whose two dongles (a transmitter and a receiver) Windows sees as plain USB devices. The plugin talks to them the same way L-Connect 3 (2.1.29) does, so everything you paired in L-Connect shows up:

- **Fan groups** (UNI FAN SL V3, TL V2, SL-Infinity Wireless, CL, and the FLEX range with the P28 V2): one control per group, since L-Connect drives a group at one speed too, with an RPM reading for every fan in it.
- **HydroShift II**: a control for its fans and one for its pump, RPM for each fan and the pump, and the coolant temperature.
- **Lancool 217 Infinity case fans**: the front pair and the rear fan as two controls, each appearing once a fan is fitted, with RPM per fan.
- **V150 case fans**: the front pair as the control it always had, so an existing curve keeps driving it, and the rear fan as a second control once one is fitted.
- **STRIMER**: lighting only, replayed by the Lighting build.

Things to know:

- **Pair in L-Connect first, then switch L-Connect off.** The plugin never pairs or unpairs anything and only drives what is already paired to your dongle. It keeps the radio channel L-Connect chose and moves off it only the way L-Connect does, when another L-Wireless controller nearby is on the same one. L-Connect and the plugin can't both have the dongles open at once, so stop FanControl before you pair anything, pair with L-Connect's service running, then switch it off again and start FanControl (see [Using it with L-Connect](../README.md#using-it-with-l-connect)).
- **Fans that pair up late appear by themselves.** A wireless fan that checks in a few seconds after a boot or a wake is added a few seconds later; the plugin asks FanControl to refresh. The very first time you run the plugin with a new wireless controller, before anything has checked in, you may see a temperature called "Lian Li: waiting for devices" with no reading. It goes away as soon as the fans appear. The same happens on a first run if a wired controller is slow to open or a TL hub has not heard from its fans yet.
- **A fan group that goes quiet** shows no RPM (FanControl shows `-`) and is not sent anything until it is heard again, as in L-Connect; its controls and bindings stay. Sensors nothing has reported for 30 days are let go.
- **The screens.** On a wireless cooler the screen keeps your colours, brightness, rotation and theme, but stops showing the CPU and GPU figures. Those numbers have to be sent to the cooler along with the pump speed, and the plugin has none to send, so it hides them rather than leave wrong ones frozen on the screen. The screens on the TL FLEX LCD and SL-INF FLEX LCD fans are the same: they keep the theme, brightness and rotation you saved in L-Connect and get the date and time, but no CPU or GPU figures.
- **Lighting.** The Lighting build replays the look you saved for each wireless device (L-Connect renders the effect on the PC and saves the result, and the plugin streams that back as L-Connect would). A device you switched to your motherboard's ARGB header in L-Connect is handed over to it instead, and the TL FLEX LCD and SL-INF FLEX LCD screens are switched back onto the theme you saved if one was left showing streamed content.
- **Only one pair of dongles** is driven, as L-Connect drives one. Any further dongle is logged and left alone.

Everything in [wireless.md](wireless.md) was read out of L-Connect's own binaries and the tests check every byte against them, but it has not been confirmed on real wireless hardware yet. If you have some, an issue with your plugin log is very welcome.

## The FLEX fans: USB, L-Wireless or the motherboard

A FLEX chain hangs off a small receiver that has both a radio and a USB port, so it can be driven three ways, and the plugin follows L-Connect 3 (2.1.29) in each.

- **Plugged into USB**, the TL FLEX, TL FLEX LCD, SL-INF FLEX LCD and P28 V2 receivers are driven directly: one control for the chain (L-Connect sets a chain to one speed too) with an RPM reading for every fan on it. The receiver's own minimums apply: a TL FLEX never goes below 11%, an SL-INF FLEX LCD below 10%, a P28 V2 below 8%, and 0% is sent as 5% (1% on the P28 V2), exactly as L-Connect sends them. There is no stop. The Lighting build does not replay a FLEX look over USB, because L-Connect renders those on the PC and saves only the settings.
- **Paired to an L-Wireless SYNC dongle**, the same chain is driven over the radio like any other wireless fan, with its lighting replayed as above.
- **Either way it has the same control and fan ids**, because both are keyed on the receiver's radio address, so a chain you move between its USB cable and the dongles keeps its curves. If a receiver is on USB and paired to your dongle at the same time, the plugin does what L-Connect does: the dongle drives it and nothing is sent over USB (the log says `left to the radio`). Unpair it in L-Connect to drive it over USB. A chain that changes hands while FanControl is running keeps its curve either way, and FanControl is asked to refresh so the control shows which path drives it now.
- **Set to follow the motherboard's fan header** in L-Connect, a receiver is taken off it by the plugin's first speed write, as L-Connect's next write would.
- The plain **SL-INF FLEX, SL FLEX and CL FLEX** receivers are not driven over USB, because L-Connect 2.1.29 gives them no fan control there either; they are wireless only, and their receivers are left alone.
- The screens on the LCD variants are separate devices and are never touched.

## What is left alone

- Every LCD and OLED screen: the TL LCD, the GALAHAD II Vision, the HydroShift LCD, the HydroShift II OLED Curve (its screen, screen motor and streamed lighting), the Lancool 207 display, the TL FLEX LCD and SL-INF FLEX LCD screens, and the Universal 8.8-inch panel. On the coolers the plugin drives the fans, pump and saved lighting it can reach and leaves the screen as it is.
- Pairing, unpairing and moving a wireless device between radio channels. That stays L-Connect's job.
- Anything the plugin does not recognise. An unknown device gets no writes at all, and the Lighting build never sends a guessed look.
