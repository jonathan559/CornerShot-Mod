# CornerShot Mod for OPERATOR

A MelonLoader mod that adds a selectable CornerShot-style weapon to OPERATOR and provides a local phone page for its camera feed and controls.

## Features

- Registers a selectable CornerShot Pistol based on the game's Glock 45 weapon.
- Adds a swiveling muzzle/camera with a 180-degree total left-to-right arc (±90° from center).
- Keyboard swing controls: `[` and `]`; `\` recenters.
- Local iPhone page with live MJPEG feed, swing controls, fire request, NVG display filter, and a toggleable center reticle.
- HTTP endpoints: `/api/status`, `/api/swing`, `/api/fire`, `/feed.jpg`, and `/stream.mjpg`.

## Build

Requires .NET 6 SDK and a local OPERATOR installation with MelonLoader. Build from this folder:

```powershell
dotnet build -c Release -p:OperatorDir="C:\Program Files (x86)\Steam\steamapps\common\OPERATOR"
```

Railway is not a build target. Without `OperatorDir`, the game-dependent references and sources are skipped and only an empty placeholder assembly is produced.

Copy `bin/Release/net6.0/CornerShot.Mod.dll` to OPERATOR's `Mods` folder. Close the game before replacing a loaded DLL.

## Phone page

Start OPERATOR, equip the CornerShot, and open the `http://<PC-IP>:47821/` URL logged to `Mods/CornerShot.log` on an iPhone on the same Wi-Fi. Windows Firewall may need a private-network inbound rule for TCP port 47821. The NVG option is a CSS display filter; it does not alter game visibility.

This project depends on game/MelonLoader assemblies from the local install and does not include them.
