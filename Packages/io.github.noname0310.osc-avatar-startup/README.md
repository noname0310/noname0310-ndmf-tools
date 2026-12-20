# OSC Avatar Startup

Choose which objects are active while a VRChat avatar waits for an OSC signal.
A single true input switches the avatar to **Ready** until it reloads. A missing
signal can show a reminder, and a late signal can dismiss it.

## Setup

1. Install NDMF and the VRChat Avatars SDK in a Unity 2022.3 project.
2. Add **Noname > OSC Avatar Startup** anywhere under an avatar descriptor.
3. Select **Add Object** and assign an object under that avatar. Check the
   states in which it should be active. New rows show the object on timeout.
4. [Enable OSC in VRChat](https://docs.vrchat.com/docs/osc-overview).
   Select **Copy PowerShell Command** in the inspector, paste it into PowerShell
   and run it. The script sends a signal every 200 ms until you press Ctrl+C.

| Example object | Waiting | Ready | Timed Out |
| --- | :---: | :---: | :---: |
| Loading indicator | On | Off | Off |
| Connected indicator | Off | On | Off |
| Reminder to start the app | Off | Off | On |

## Startup behavior

- **Waiting** starts when the local FX controller begins evaluating. The default
  delay is five seconds. The waiting pose is also the initial pose on the build copy.
- **Ready** starts on the first true input, including a signal arriving on the
  timeout frame or later. Sending false or closing the app does not reset Ready.
- **Timed Out** starts when the delay expires without a signal. The avatar
  continues listening in this state.
- With **Sync Startup State** off, other players see Ready. With it on, they
  follow the wearer's state through a two-bit unsigned Int named
  `<parameter>/StartupState`. Only the wearer runs the check.

Use a dedicated Bool name such as `OSC/Ready` for each component. NDMF creates
the unsaved local input and an FX layer at build time. Each target can have one
rule. If another animation already toggles the object, use a separate parent
for the startup rule. A disabled parent still hides its children.

If you use an optimizer that freezes external inputs, preserve the signal and
any synced result. For ALTO, add the component under **Animator Parameter
Policy > Preserve Parameters > Sources**.

## Sender

[Send-OscReady.ps1](Tools/Send-OscReady.ps1) uses Windows PowerShell or
PowerShell 7 and sends to the local computer. The following commands assume
the current directory contains the script.

```powershell
.\Send-OscReady.ps1
.\Send-OscReady.ps1 -Parameter 'MyApp/Ready' -Port 9000
.\Send-OscReady.ps1 -Once
```

Any OSC sender can send the Bool `true` to
`/avatar/parameters/OSC/Ready` on UDP port 9000 with default settings.
Repeated sends help when the avatar is still loading. A timeout means the
avatar has yet to observe a true input. It cannot determine whether the
sender is running. If the signal never arrives, check the port, OSC settings
and [avatar parameter mapping](https://docs.vrchat.com/docs/osc-avatar-parameters).
