# TaskbarInputBattery

Native Windows 11 taskbar battery widget that sits **directly to the left of the system tray hidden-icons arrow (`^`)** and automatically detects your connected wireless & wired keyboards and mice.

## Features

- **Pinned Next to Windows 11 `^` Overflow Button:** Anchors cleanly to the left of `TrayNotifyWnd` / the overflow chevron without stealing window focus (`WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`), tracks DPI scaling (`PerMonitorV2`), syncs Light/Dark taskbar themes, and auto-hides during fullscreen games or videos.
- **Zero-Config Multi-Protocol Auto-Detection:**
  - **Bluetooth Classic & Bluetooth LE:** Reads PnP `DEVPKEY_Bluetooth_Battery` while gating on live `DEVPKEY_Device_IsConnected` so disconnected paired devices never display stale cached percentages. Automatically filters out Bluetooth headsets, earbuds, speakers, and phones.
  - **2.4GHz Wireless Gaming Mice & Keyboards (Razer `VID 0x1532`):** Queries 91-byte HID control feature reports directly for real-time battery percentage and wired/wireless charging status — no background bloatware required.
  - **2.4GHz Wireless Peripherals (Logitech `VID 0x046D`):** Non-blocking overlapped 20-byte HID++ `0x1004` / `0x1000` battery & charging queries.
  - **Standard HID Power / Battery Strength:** Supports HID Generic Device Controls (`0x06 / 0x20`) and HID Power/Battery System (`0x84` / `0x85`).
  - **External USB Wired Detection:** Identifies external USB-powered keyboards/mice while ignoring internal laptop PS/2, I2C, and virtual macro interfaces (with a one-click option to hide wired-only devices).
- **Instant Plug/Unplug Rescan:** Listens to Win32 `WM_DEVICECHANGE` events so switching between USB, 2.4GHz dongle, and Bluetooth updates the taskbar widget within ~1 second.
- **Interactive Flyout & System Tray Companion:** Click the taskbar widget (or companion tray icon) to inspect all detected endpoints, nudge horizontal pixel offset (`◀ / ▶`), toggle **Launch at Windows sign-in**, or receive low-battery (`<= 15%`) alerts.
- **CLI Diagnostics Mode:** Run `TaskbarBattery.exe --check` (or `--check --json`) from PowerShell/CMD for instant terminal output.

## Quick Start

### Option 1: Download Prebuilt Release
Grab `TaskbarBattery-v1.0.0-win-x64-standalone.exe` from [**Releases**](../../releases) and run it — single `.exe`, zero runtime installation required on Windows 11 x64.

### Option 2: Build from Source (.NET 10 SDK)

```powershell
# Standard lightweight build
dotnet build -c Release

# True single-file standalone executable (bundles .NET + native WPF libraries)
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=None -p:DebugSymbols=false `
  -o ./release
```

## CLI Usage

```powershell
# Human-readable hardware & battery report
.\TaskbarBattery.exe --check | Out-Host

# JSON output for scripts/automation
.\TaskbarBattery.exe --check --json | Out-Host
```

## Configuration

User preferences are saved automatically to:
```text
%LOCALAPPDATA%\TaskbarInputBattery\settings.json
```

## License

MIT — see [LICENSE](LICENSE).
