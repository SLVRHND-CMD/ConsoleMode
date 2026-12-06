# ConsoleMode Lite — Technical Specification

## 1. Overview
**ConsoleMode Lite** is a lightweight, anti-cheat-safe x64 Windows desktop utility that brings a console-like **60 FPS (Performance)**, **40 FPS (Balanced)**, **30 FPS (Cinematic)**, and **Lossless Scaling 3x (40 → 120 FPS)** experience to PC games with minimal setup. Designed for non-technical users with a clean, Lossless Scaling–inspired dark UI, it orchestrates native Windows display refresh-rate switching and RivaTuner Statistics Server (RTSS) frame pacing while idling quietly in the system tray. *(For the standalone native-hook edition with no RTSS dependency, see [ConsoleMode Pro](https://github.com/SLVRHND-CMD/ConsoleModePro).)*

### Goals
- Zero-jargon UX modeled after Lossless Scaling (two-pane sidebar + settings cards + one-click Activate).
- Flat, micro-stutter-free frame pacing via `RTSSHooks64.dll` (16.67 ms for 60 FPS, 25.00 ms for 40 FPS, 33.33 ms for 30 FPS).
- Built-in **Lossless Scaling 3x Companion** preset that locks a 40 FPS base at 120Hz while automatically excluding `LosslessScaling.exe` from frame caps.
- Automatic monitor capability detection (unlocks 40 FPS / LSFG 3x modes only on 120Hz+ displays).
- Crash-safe display restoration so the user's desktop never gets stuck at 60Hz or 120Hz.
- Minimal resource footprint (~15–25 MB RAM idle in tray, ~0% CPU).

### Explicit Non-Goals (YAGNI)
- No custom DirectX/Vulkan DLL injection or custom FPS limiter (prevents anti-cheat conflicts).
- No game-library scraping (Steam/Epic/Xbox scanners) or in-game `.ini` file editing.
- No custom on-screen display (OSD) rendering or automated launching/controlling of Lossless Scaling itself.
- No vendor GPU SDKs (AMD ADLX / NVIDIA NVAPI) in v1; VRR toggling is abstracted behind a no-op `IVrrProvider` interface for future expansion.

---

## 2. Tech Stack & Project Configuration
- **Framework:** .NET 8 (`net8.0-windows`)
- **UI:** WPF (`<UseWPF>true</UseWPF>`) for crisp high-DPI dark-mode cards and layout.
- **System Tray:** Native `System.Windows.Forms.NotifyIcon` (`<UseWindowsForms>true</UseWindowsForms>`) — zero third-party UI NuGet dependencies required.
- **Architecture:** Strictly **x64** (`<PlatformTarget>x64</PlatformTarget>`, `<Prefer32Bit>false</Prefer32Bit>`) to match `RTSSHooks64.dll`.
- **Testing:** `xUnit` test project (`ConsoleMode.Tests`) testing core state-machine, exclusions, and display math against mocked interfaces.

---

## 3. Project Structure
```text
ConsoleMode.sln
├── ConsoleMode/
│   ├── ConsoleMode.csproj
│   ├── App.xaml / App.xaml.cs          # Single-instance Mutex, crash recovery on startup, tray bootstrap
│   ├── Models/
│   │   ├── AppConfig.cs                # GlobalSettings + List<GameProfile>
│   │   ├── GameProfile.cs              # ExeName, DisplayName, TargetFpsMode (Performance60, Balanced40, Cinematic30, Lsfg3xCompanion, Off), SyncStrategy, AutoApply
│   │   ├── DisplayCapabilities.cs      # Current Hz, supported Hz list, 40 FPS / 30 FPS / LSFG 3x eligibility
│   │   └── RecoveryState.cs            # Pre-game desktop Hz & active RTSS profile snapshot
│   ├── Services/
│   │   ├── Interfaces/
│   │   │   ├── IDisplayService.cs
│   │   │   ├── IRtssService.cs
│   │   │   ├── IProcessWatcher.cs
│   │   │   ├── IVrrProvider.cs         # No-op placeholder for future ADLX/NVAPI support
│   │   │   └── IConfigStore.cs
│   │   ├── DisplayService.cs           # Win32 EnumDisplaySettingsW / ChangeDisplaySettingsExW
│   │   ├── RtssService.cs              # Registry path lookup, ACL check, RTSSHooks64.dll P/Invoke, protected exe blocklist
│   │   ├── ProcessWatcher.cs           # 2s polling loop + 3s exit debounce + running window enumerator
│   │   ├── ConfigStore.cs              # JSON read/write in %AppData%\ConsoleMode\
│   │   └── SessionOrchestrator.cs      # State machine (Idle / ActiveAuto / ActiveManual)
│   └── UI/
│       ├── MainWindow.xaml(.cs)        # Lossless Scaling-style two-pane dark window
│       ├── AddGameDialog.xaml(.cs)     # Lists running app windows first + "Browse .exe..." fallback
│       ├── TrayManager.cs              # NotifyIcon, context menu, status tooltip
│       └── DarkTheme.xaml              # Reusable dark palette, rounded cards, toggle & pill styles
└── ConsoleMode.Tests/
    ├── ConsoleMode.Tests.csproj
    ├── DisplayCapabilitiesTests.cs
    └── SessionOrchestratorTests.cs