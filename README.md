# Monitor Brightness

A lightweight, zero-dependency Windows desktop utility (~47 KB) for adjusting the brightness of external monitors via **DDC/CI** (and built-in laptop displays via WMI).

## Features

- **Direct hardware control**: Uses Windows DDC/CI (`dxva2.dll`) with VCP `0x10` fallback for external monitors, plus automatic WMI fallback (`WmiMonitorBrightnessMethods`) for built-in laptop panels.
- **Smooth & responsive**: Rapid slider drags coalesce onto a dedicated background worker thread so the UI stays responsive without flooding the monitor's DDC/CI bus.
- **System tray & flyout**:
  - Left-click the tray icon to toggle the brightness panel above the taskbar.
  - Scroll the mouse wheel over any slider for ±5% steps, or use arrow keys (±2%, or ±5% with `Shift`).
  - **Pin / Auto** toggle to either keep the window open or auto-hide when clicking outside.
  - **Start with Windows** option in the tray right-click menu (launches silently in the tray with `--tray`).
  - Automatically syncs with Windows internal display brightness changes (`WmiMonitorBrightnessEvent`) and refreshes display handles on display changes or wake from sleep.
- **Single-instance**: Launching the app while it's already running brings the existing window forward instead of opening duplicates.

## Usage

Run `MonitorBrightness.exe` directly — no installation or runtime downloads required.

- Pass `--tray` to start silently in the system tray.
- Press `F5` or click `↻` to re-scan monitors.
- Press `Esc` or `—` to hide to the system tray; click `×` (or right-click the tray icon → **Exit**) to quit.

> **Note:** If an external monitor does not appear, open the monitor's physical on-screen menu (OSD) and make sure **DDC/CI** is enabled.

## Rebuilding from Source

Requires only built-in Windows .NET Framework 4.x (`csc.exe`):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```
