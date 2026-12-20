# Input Device Lock 1.1.0

A BepInEx 5 plugin for **Nuclear Option 0.35** that makes the "Remove Controller"
button in the Controls screen (Rewired Control Mapper) permanent.

## Problem

Nuclear Option's Rewired Input Manager auto-assigns every connected joystick
(HOTAS stick, throttle, pedals, gamepads, virtual joysticks, etc.) on every
launch. If you remove an unwanted device in **Settings → Controls**, it only
stays removed for that session — after the next restart it is auto-assigned
again, reappears in the Assigned Controllers list and can take over the controls.

## What this mod does

- Remembers every device removed with the **Remove Controller** button and
  stores it in a persistent list:
  `BepInEx\config\local.nuclearoption.inputdevicelock.removed.txt`
- Hooks the single internal Rewired method that *all* joystick assignment paths
  funnel through (startup auto-assignment, the Control Mapper's "Assign
  Controller" button and the saved-assignment loader) and rejects remembered
  devices, so they never get assigned again — not even from saved data.
- Runs a periodic cleanup (every 0.25 s) that unassigns a remembered device if
  something still managed to assign it.
- Un-remembers a device automatically when you assign it again through
  **Assign Controller**, so nothing is ever permanently lost.
- Optional manual filters (blacklist/whitelist) are available on top.

No original game or Rewired files are modified.

## Installation

1. Close the game.
2. Copy `InputDeviceLock.dll` into
   `...\Nuclear Option\BepInEx\plugins\`.
3. Start the game and open **Settings → Controls**.
4. Remove the unwanted devices with the **Remove Controller** button,
   exactly as before.
5. Done. After a restart the removed devices will no longer appear in the
   Assigned Controllers list and will not take over the controls.

## Restoring a device that was removed by accident

In **Settings → Controls** click **Assign Controller** and press a button on
that device. The plugin automatically lifts the lock for it and assigns it.

## Forgetting all remembered removals

Either:

- set `ClearRemovedListOnStart = true` in
  `BepInEx\config\local.nuclearoption.inputdevicelock.cfg` and restart the game
  (the value resets itself), or
- delete `BepInEx\config\local.nuclearoption.inputdevicelock.removed.txt`.

## Verifying it works

Check `BepInEx\LogOutput.log`:

```
Input Device Lock 1.1.0 loaded (N remembered device(s)).
Rewired joystick assignment hook installed ...
Remove Controller button hook installed.
Input Device Lock: remembered removed joystick 'VKBsim Gunfighter Mk.IV' (guid=...). It will not come back after restart.
Input Device Lock: unblocked joystick 'VKBsim Gunfighter Mk.IV' because it was assigned again in the Controls screen.
```

With `LogDevices = true` (default) the log also lists every detected joystick:

```
[Info   :Input Device Lock] device id=0 blocked=False name='...' hardwareName='...' hardwareIdentifier='...' guid=... type=... assigned=True
```

## Configuration

`BepInEx\config\local.nuclearoption.inputdevicelock.cfg` (created on first
start; changes require a game restart):

```ini
[General]
Enabled = true                # master switch
LogDevices = true             # log all detected joysticks at startup
AutoPersistRemovals = true    # remember Remove Controller presses permanently
ClearRemovedListOnStart = false

[Filter]
Mode = Blacklist              # Blacklist or Whitelist (manual extra filter)
BlockedDevices =              # e.g. vJoy, XInput, TrackIR
AllowedDevices =              # used in Whitelist mode, e.g. VKBSim, T-Rudder, S-TECS
```

Manual filter matching rules:

- case-insensitive substrings, matched against a joystick's `name`,
  `hardwareName`, `hardwareIdentifier`, device GUID and tag;
- several values separated by commas or semicolons;
- `guid:<value>` and `id:<value>` tokens match the exact GUID / Rewired joystick
  id only (useful for duplicate devices of the same HOTAS);
- `Whitelist` mode blocks every joystick except those matching `AllowedDevices`
  (an empty `AllowedDevices` blocks all joysticks).

## Troubleshooting

- Removed device still comes back → check the log for
  `Remove Controller button hook installed.` and
  `remembered removed joystick ...`. If the line is missing, send
  `BepInEx\LogOutput.log` from that run.
- Controls behave oddly → set `Enabled = false` in the config (or delete the
  DLL). Game behaviour returns to stock; saved key bindings are untouched.
- The mod only affects *joystick* devices (Rewired controller type Joystick —
  gamepads included). Keyboard and mouse are not touched.

## How it works (technical)

Nuclear Option's Rewired input is set up by the `Resources/Rewired` prefab
(`Rewired.InputManager` + `Rewired.Data.UserDataStore_PlayerPrefs` +
`Rewired.UI.ControlMapper.ControlMapper`) with joystick auto-assignment
enabled. Every joystick assignment path — Rewired auto-assignment, the public
`Player.ControllerHelper.AddController` overloads (Control Mapper, saved
assignment loader) and the internal assignment restore — ends in the internal
method `Rewired.Player.ControllerHelper.qnSsAHYbOMZDuhUMLmYeeehMmfMk(Joystick,
bool)`. The plugin patches that method with a Harmony prefix returning `false`
for locked devices. In addition it patches
`ControlMapper.OnRemoveCurrentController` (to persist the device identity) and
`ControlMapper.AssignController(Player, int)` (to un-lock on explicit
re-assignment), and sweeps assignments every 0.25 s as a safety net.

Built against Nuclear Option 0.35, BepInEx 5.4.23.6, Rewired (game-managed
assemblies). Version 1.1.0, GUID `local.nuclearoption.inputdevicelock`,
DLL sha256 `97ff3474ade2bbdd89269501219105c1ff75dfe7556bdb09d3e6756211d57b0b`.
