# Wireless device management

The Lighting edition is an unofficial FanControl community plugin. Open **Devices** to see the results of the cooling worker's regular radio scan, including the RF address, channel, receiver slot, family, fan count and observed ownership. The TX and RX firmware numbers appear in hexadecimal when the dongles report them. A dash means the number is unavailable. The receiver alternates its firmware response with a motherboard PWM measurement.

Set a local name, group or display position and select **Save name and group**. The local name appears in RGB group selection, synchronization source selection and the plugin's FanControl control and RPM sensor names after refresh. FanControl still uses the same RF-based IDs for saved bindings. A group heard through several controllers shows the reporting controller address in the device selection list.

For a configured TL group with a restorable look, **Identify group** temporarily shows a steady accent color for five seconds. The normal RGB worker restores the active scene, including group synchronization. An existing preview must finish first. Groups whose current look has never been recorded can be named and ordered using their reported address.

## Pair a fan group

1. Connect a matched wireless TX/RX kit and power the new fan group. In FanControl open **Lian Li RGB & LCD → Devices → Refresh**.
2. Select the unpaired fan group and verify its address and local controller. If a native inventory is locked, unlock its list first. For a foreign, unreachable or ambiguous device, the ownership controls stay hidden.
3. Enter the twelve hexadecimal digits of the target address under the pairing control and select **Pair device**. The existing worker reads a fresh complete radio table before sending the addressed change. Its next reads check the reported master, receiver slot and channel. The worker preserves the reported PWM bytes and stops after six seconds, including time spent queued.
4. Refresh to see the outcome. Once the group reports the local master, FanControl's existing topology notification registers its supported sensors. For planned removal, select the group, type the address and choose **Unpair device**. FanControl loses speed control of that group when ownership is released. A subsequent pairing with the same group preserves its address-based FanControl IDs.

The worker issues the save command only after confirmed readback. An interrupted transmission or failed save can leave an uncertain device state. Refresh and inspect ownership before another attempt. Only one manually requested ownership change can run across the process. Discovery never queues one.

## Radio configuration

For the controller with a native TL inventory, **Apply controller settings** saves the desired RF channel (1–39) and membership lock. The plugin checks the observed membership and receiver slots before enabling a lock. Changing the channel requires the saved groups to be online together. You can unlock the list on its current channel even when a saved group is offline. The existing controller cycle reconciles reported channels on refresh. A locked list restricts local discovery and ownership controls. It is an application setting, not a radio access-control mechanism.

After physically removing a fan group, open **Devices → Saved offline groups**, unlock the inventory, and select **Remove offline group**. Keep another configured group and a verified connection to this controller. The action removes the offline group from lighting setup and preserves its saved name and looks for a later explicit adoption. FanControl can still retain unavailable cooling sensors to preserve saved curve bindings. If a scene uses the group as its synchronization source, save that scene with a different source before removing the group.

## Getting started with an already paired TL Wireless system

1. Connect the dongle, power the devices and open **Lian Li RGB & LCD** in FanControl.
2. Open **Devices** and select **Refresh**. Check that each group is online and belongs to the local controller.
3. Select **Set up detected TL lighting** if there is no local RGB inventory. All eligible paired groups must be active TL Wireless groups on the same controller and channel. A conflicting receiver slot is rejected. This step creates a local, unlocked inventory. The running firmware lighting is left alone.
4. In **RGB**, choose an effect for a group. Preview temporarily or explicitly save a profile. **Keep device lighting** leaves a group's currently running look alone. The separate **Import L-Connect** command remains available for migrating a supported existing configuration and keeping its rendered look.

When another paired TL group becomes visible, select the configured controller and choose **Apply detected TL groups**. Existing scene files retain their bytes and previously synchronized scenes keep the new group's current look until the group is included in a later save. When an existing group's fan count or type changes, its RGB page shows the detected and saved layout. **Apply detected layout** updates just that group, including while the list is locked as long as its verified slot and channel still match. The receiver's status shows when the saved look has reached the group. An imported effect remains tied to its original fan count.

## Safety and compatibility

| Device or path | Evidence and limits |
| --- | --- |
| `0416:8040` and `0416:8041` wireless pair | Existing WinUSB path. Earlier V285 testing verified a single installed wireless setup. The new management UI and setup use simulated topology in this revision. |
| `1A86:E304` and `1A86:E305` wireless pair | Existing alternate WinUSB IDs also appear in the pinned reference. No new physical tests of this generation were run. Its companion HID interface `1A86:2107` is a separate transport. |
| One controller owning several groups | Native reader shows the existing RF table. Unpaired entries and entries from another master can be shown when the existing table receives them. A locked inventory can restrict which records the worker accepts. |
| Several dongles | Lighting constructs multiple pairs when a generation has exactly one TX and RX, or Windows assigns each kit a unique matching container ID. Radio-state caches and save schedules are per transmitter. An ambiguous interface is left unopened. A remembered pair that conflicts with the current scan cannot reopen either endpoint. Tests register independent fan sensors for two simulated first-generation kits and one second-generation kit in the same scan, with the receiver list reordered. Multiple physical kits still need validation. |
| Multiple USB LCDs | Each interface can use the shared default or its own layout, sensor bindings, image and backlight level. Simulated displays cover independent frames, reconnect, shutdown and stale values. One physical TL Wireless LCD is available in the local test system. |

The C# implementation uses the existing speed/address RF encoder and WinUSB endpoints. Exact payloads, successful bidirectional transitions, missing responses, stale ownership and malformed receiver lists are exercised with simulated radios. First-generation and second-generation ownership changes still require testing on spare physical hardware. The scope is an observed fan group; pairing AIO pumps, lighting-only products or taking over a group owned by an offline third-party master is unsupported. The V2 HID companion provides additional topology correlation in the reference implementation. This plugin uses Windows container information when correlating same-generation kits.

The pinned [lian-li-linux binding reference](https://github.com/sgtaziz/lian-li-linux/blob/5eb2ff70f20aa04b203bb6aa98880c32ef534cba/crates/lianli-devices/src/wireless/bind.rs) documents the addressing fields and post-write readback. The [manufacturer's Wireless Sync manual](https://lian-li.com/l-connect3/l-connect3-manual-l-wireless-sync/) describes the vendor setup flow.
