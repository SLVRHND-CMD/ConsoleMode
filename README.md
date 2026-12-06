<div align="center">

# ConsoleMode Lite

**Lightweight, anti-cheat-safe 60 / 40 / 30 FPS frame pacing and automatic refresh-rate switching for Windows PC gaming — zero DLL injection, quiet in your tray.**

[![Platform](https://img.shields.io/badge/Windows-x64-0078D4?style=flat-square&logo=windows)](https://dotnet.microsoft.com/)
[![Runtime](https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)
[![License](https://img.shields.io/badge/License-MIT-10B981?style=flat-square)](./LICENSE)
[![Status](https://img.shields.io/badge/Project-Personal%20Hobby%20App-F59E0B?style=flat-square)](#personal-project-note)

</div>

---

### Looking for the All-in-One Standalone Edition?

> **ConsoleMode Lite** (this repo) is the lightweight, zero-injection orchestrator built around RTSS so multiplayer and anti-cheat games stay safe.
> Looking for a **standalone, no-RTSS-required** native engine with built-in DirectX hooking, sub-millisecond frame pacing, and future built-in Frame Gen & OSD? Check out **[ConsoleMode Pro](https://github.com/SLVRHND-CMD/ConsoleModePro)**.

---

### Personal Project Note

> **ConsoleMode Lite** is a personal hobby project I'm building for my own PC gaming setup and sharing openly to save progress. Feel free to explore, fork, or adapt it for your own rig — it is provided as-is without formal support or automated installers yet.

---

## Why ConsoleMode Lite?

Modern consoles feel smooth at **40 FPS** and **30 FPS** even on heavy AAA games because the display refresh rate divides evenly into the frame rate (120Hz ÷ 3 = 40 FPS, 60Hz ÷ 2 = 30 FPS) and every frame arrives on an exact beat. On PC, manually switching Windows refresh rates before launching a game, opening RivaTuner Statistics Server (RTSS) to type per-game FPS caps, and remembering to switch everything back afterward gets tedious fast.

**ConsoleMode Lite** automates the entire ritual in one lightweight dark-mode window that lives quietly in your system tray:
- **Zero-jargon presets** modeled after *Lossless Scaling*'s clean two-pane layout.
- **Flat, micro-stutter-free frame pacing** orchestrated through RTSS's official `RTSSHooks64.dll` (no custom DLL injection, so anti-cheat stays happy).
- **Automatic launch & exit restoration** so your desktop never gets stuck at 60Hz or 120Hz.

---

## Frame Pacing Presets

| Preset | Target FPS | Frame Time | Display Refresh Behavior | Notes |
| :--- | :---: | :---: | :--- | :--- |
| **Performance 60 FPS** | `60` | `16.67 ms` | Keeps current 60-multiple Hz or switches to `120Hz` / `60Hz` (or keeps **VRR**) | Automatically applies `59.94 FPS` (`5994/100`) on `59.94Hz` / `119.88Hz` NTSC displays. |
| **Balanced 40 FPS** | `40` | `25.00 ms` | Switches to `120Hz` (or `119Hz` / `240Hz`), or keeps **VRR** on `119Hz+` displays | Smooth halfway point between 30 and 60 FPS; unlocks only on 120Hz+ capable displays. |
| **Lossless Scaling 3x** | `40 → 120` | `25.00 ms` base | Always locks `120Hz` / `119Hz` base even if VRR is selected | Caps only the game at 40 FPS while **always excluding `LosslessScaling.exe`** so 3× generated frames stay uncapped. |
| **Cinematic 30 FPS** | `30` | `33.33 ms` | Keeps current 30-multiple Hz (`120Hz` / `60Hz`) to avoid HDMI/HDR flicker, or switches to `60Hz` | Automatically applies `29.97 FPS` (`2997/100`) on `59.94Hz` displays. |
| **Off** | Uncapped | — | No display or RTSS changes | Keeps the profile saved without touching the game. |

---

## How It Works

ConsoleMode is a thin, crash-safe orchestrator between **Windows Display Configuration** (`user32.dll`) and **RivaTuner Statistics Server** (`RTSSHooks64.dll`).

```mermaid
flowchart LR
    A["Game Launches<br/>(or 5s Quick Activate)"] --> B["Save recovery.json<br/>(Original Hz + Previous RTSS Cap)"]
    B --> C["Write Per-Game Cap<br/>via RTSSHooks64.dll + Readback Verify"]
    C --> D["Switch Refresh Rate<br/>(Fixed Integer Hz or Keep VRR)"]
    D --> E["Live Verify & Tray Status<br/>(Detects Game Overrides / LSFG Caps)"]
    E --> F["Game Exits (3s Debounce)<br/>or Manual Deactivate"]
    F --> G["Restore Exact Previous RTSS Cap<br/>& Original Desktop Hz"]
```

1. **Snapshot Before Mutating:** Before changing anything, ConsoleMode atomically writes `%AppData%\ConsoleMode\recovery.json` with your desktop's original refresh rate, the applied target refresh rate, and the game's previous RTSS `FramerateLimit` + `FramerateLimitDenom`.
2. **Exact Rational Display Detection:** Using both `EnumDisplaySettingsW` (filtering out interlaced modes) and `QueryDisplayConfig` (`DISPLAYCONFIG_RATIONAL`), ConsoleMode detects whether your panel is true `120.00Hz` or NTSC `119.88Hz` / `59.94Hz` and writes fractional RTSS limits (`3996/100`, `2997/100`, `5994/100`) when needed so frames don't drift every ~25 seconds.
3. **RTSS Profile Orchestration (Session-Scoped):** ConsoleMode calls `LoadProfile`, `SetProfileProperty`, `SaveProfile`, and `UpdateProfiles` in `RTSSHooks64.dll`, then immediately re-loads and verifies the readback. When the game closes (after a 3-second debounce to handle launchers/restarts), ConsoleMode restores your exact prior RTSS limit (or `0` / uncapped) and returns your monitor to its original refresh rate.
4. **Crash & Reboot Recovery:** If the PC loses power or the app terminates unexpectedly mid-game, ConsoleMode checks `recovery.json` on the next launch, restores only what still needs restoring (skipping display overwrites if Windows already reverted after a reboot), and preserves partial recovery state if any restore step fails.

---

## Key Features & Safety Guardrails

- **Protected Executable Blocklist:** `Global`, `LosslessScaling.exe`, and `ConsoleMode.exe` are blocked across RTSS writes, process watching, and UI dialogs so you can never accidentally cap your desktop, OSD, or frame generator.
- **Least-Privilege RTSS Permissions:** RTSS installs its `Profiles` folder under `Program Files (x86)`. ConsoleMode probes real write access with a temporary file and offers a one-click UAC prompt (`icacls`) scoped strictly to **your current Windows user SID**.
- **Automatic Capability Detection & Live Refresh:** Subscribes to `SystemEvents.DisplaySettingsChanged` and enables `40 FPS` / `LSFG 3x` modes only when your active display supports them.
- **Clean Tray Companion:** Color-coded tray icon states (**Blue** = Idle, **Green** = Active, **Amber** = Warning), `--tray` Windows boot startup support, and 7-day rotating diagnostic logs in `%AppData%\ConsoleMode\logs\`.

---

## Requirements & Quick Start

### Requirements
- **Windows 10 / Windows 11 (x64)**
- **[RivaTuner Statistics Server (RTSS)](https://www.guru3d.com/download/rtss-rivatuner-statistics-server-download/)** installed and running in the background
- *(Optional)* **[Lossless Scaling](https://store.steampowered.com/app/993090/Lossless_Scaling/)** for **LSFG 3x (40 → 120 FPS)** mode
- *(If running the framework-dependent build instead of the self-contained `.exe`)* **.NET 8 Desktop Runtime (x64)**

### Using ConsoleMode
1. Launch **ConsoleMode** (`releases\ConsoleMode.exe` if published locally, or build from source below).
2. Check the bottom-left **RTSS Status** card:
   - Click **Launch RTSS** if RTSS isn't running.
   - Click **Fix RTSS Permissions** once if RTSS's `Profiles` folder isn't writable by your user account.
3. Click **+ Add Game**, pick a currently running game window (or browse for its `.exe`), and choose **60 FPS**, **40 FPS**, **LSFG 3x**, or **30 FPS**.
4. Either launch your game normally (**Auto-apply** activates automatically) or click **Quick Activate** for a 5-second countdown to tab into your game.

---

## Building & Publishing from Source

ConsoleMode targets **`.NET 8`** (`net8.0-windows`, `x64`) with **zero third-party NuGet dependencies** in the main app.

```powershell
# Build Release (framework-dependent)
dotnet build ConsoleMode.sln -c Release

# Run the unit test suite (72 mocked xUnit tests — never modifies live display or RTSS)
dotnet test ConsoleMode.sln

# Publish a self-contained single-file executable to releases\ConsoleMode.exe
# (automatically rotates any existing releases\ConsoleMode.exe to releases\previous\ConsoleMode.exe)
.\publish-release.ps1
```

---

## Explicit Scope (Non-Goals)

To stay small, predictable, and safe with anti-cheat systems, ConsoleMode intentionally avoids:
- Custom DirectX/Vulkan DLL injection or custom FPS limiters
- Steam/Epic/Xbox library scraping or editing game `.ini` files
- Custom OSD rendering or automating Lossless Scaling's UI
- Vendor GPU SDK dependencies (AMD ADLX / NVIDIA NVAPI; VRR toggling is stubbed behind `IVrrProvider`)

See [spec.md](./spec.md) for the technical specification.

---

## License

Licensed under the [MIT License](./LICENSE).
