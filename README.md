# MX-Ergo-Remap
MX-Ergo-Remap is a Windows companion for the Logitech MX Ergo trackball. It replaces the standard button assignments with configurable actions, including multi-tap gestures and app-specific layers.

## Screenshots

![Button mapping screen](assets/main-page.png)

![Custom action and action library screen](assets/create-action.png)

## What it does

- **Remap buttons:** Assign built-in actions or custom keyboard shortcuts to mouse buttons, wheel tilt, and other controls. Single, double-, and triple-tap actions are supported.
- **Add a Shift layer:** Hold a button to access a second set of bindings, similar to HyperShift.
- **Use app profiles:** Create bindings for a focused app or while an app is open. Conflicting open-app overrides fall back to the global binding.
- **Tune pointing and scrolling:** Adjust the mouse's device-side pointer speed, invert scrolling, or enable smooth scrolling when supported by the receiver.
- **Run custom actions:** Create reusable PowerShell actions or shortcuts that send, hold, or toggle key combinations.
- **Monitor the device:** View reported battery and charging state. The app detects disconnects and reapplies settings when the mouse reconnects.

## Build

Requires Windows and the .NET 8 SDK. Connect an MX Ergo through a compatible Logitech receiver, then build with:

```powershell
dotnet build src\ErgoControl\ErgoControl.csproj -c Release
```

Or run `build.bat` from the repository root. Build output and intermediate files are kept under `build/`; the executable is written to `build\bin\Release\net8.0-windows`.

## Repository layout

- `src/ErgoControl/` - application source and project file
- `assets/` - mouse illustrations and button-region geometry
- `docs/diagnostics/` - useful device and HID++ diagnostic records
