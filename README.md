# Win10MediaOSD

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D4?style=flat-square&logo=windows)](https://github.com/puppypowerjeff/Win10MediaOSD)
[![.NET](https://img.shields.io/badge/.NET-9.0-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/download/dotnet/9.0)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg?style=flat-square)](LICENSE)

Restores the classic **Windows 10 top-left Media + Volume OSD** on Windows 11 — built in native C# / .NET 9 with a strict focus on **0.00% idle CPU**, **minimal RAM**, and **zero focus stealing** in games or full-screen apps.

> **Note:** This app was built with **Antigravity (Gemini)**.

## Features
- **Classic Top-Left Flyout**: Appears at the top-left of your primary screen when you change volume or press media keys (`Play/Pause`, `Next`, `Previous`, `Stop`, `Mute`, `Volume Up/Down`).
- **Interactive Without Stealing Focus**: Uses `WS_EX_NOACTIVATE`, `WM_MOUSEACTIVATE (MA_NOACTIVATE)`, and `SetWindowPos(..., SWP_NOACTIVATE)` so clicking transport controls or dragging the volume slider never alt-tabs or unfocuses games.
- **100% Event-Driven (0.00% Idle CPU)**:
  - **Volume**: Windows Core Audio COM callbacks (`IAudioEndpointVolumeCallback` & `IMMNotificationClient`) — automatically re-binds when switching headphones/speakers.
  - **Media Info**: WinRT SMTC (`GlobalSystemMediaTransportControlsSessionManager`) events for title, artist, app name, album art, and playback state.
  - **Media Keys**: Zero-allocation `WH_KEYBOARD_LL` hook posting directly via `PostMessage`.
- **Smart Popup Behavior**: Background track auto-advances update silently without popping up uninvited; the widget only appears on key/volume triggers (or updates live if already visible).
- **Compact Mode**: Automatically collapses to just the volume bar when no media session is active.
- **Tray Menu**: Single-instance system tray icon with **Show Widget**, **Start with Windows**, and **Exit**.

## Performance
Measured on a release build (`Win10MediaOsd.exe`, 5-second idle window):

| Metric | Measured Value |
| --- | --- |
| **Idle CPU** | **0.00% (0.00 ms)** |
| **Private Memory** | **~13.4 MB** |
| **Working Set** | **~59.1 MB** |
| **GDI / USER Objects** | **30 / 28** |

When hidden, all timers are stopped and the offscreen bitmap surface is released.

## Download
Grab the latest build from [Releases](https://github.com/puppypowerjeff/Win10MediaOSD/releases/latest):
- **`Win10MediaOsd-win-x64-standalone.exe`** *(Recommended)* — Single-file executable; works out of the box with no .NET installation required.
- **`Win10MediaOsd-win-x64-framework-dependent.zip`** — Tiny build for systems that already have the .NET 9 Desktop Runtime installed.

Right-click the system tray icon and enable **Start with Windows** if you want it to launch on sign-in.

## Requirements
- Windows 10 or Windows 11
- [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0) (to run the framework-dependent build) or [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) (to build from source)

## Quick Start (Build from Source)
```powershell
git clone https://github.com/puppypowerjeff/Win10MediaOSD.git
cd Win10MediaOSD
dotnet restore
dotnet build -c Release --no-restore
dotnet publish -c Release --no-restore --no-self-contained -o publish
```

Run `publish\Win10MediaOsd.exe`, then right-click its tray icon and enable **Start with Windows** if desired.

## Architecture
- `Program.cs` — Single-instance mutex, system tray icon, startup registry toggle (`HKCU\...\Run`), and event wiring.
- `OsdOverlayForm.cs` — Layered Win32 window (`UpdateLayeredWindow` + `Format32bppPArgb`) with cached GDI+ resources and 110ms/200ms fade animations.
- `AudioVolumeService.cs` — Core Audio COM endpoint volume and default-device-change callbacks.
- `MediaSessionService.cs` — WinRT SMTC session listener with deduplicated updates and 192×192 thumbnail decoding.
- `MediaKeyHook.cs` — Non-blocking `WH_KEYBOARD_LL` hook posting `WM_APP_MEDIAKEY` directly to the overlay window.
- `NativeMethods.cs` — Win32 P/Invoke definitions.

## License
[MIT](LICENSE)
