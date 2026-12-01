# ConsoleMode Workspace Rules

## Safety & Hardware Guardrails
- Never execute elevated commands (`icacls`, `runas`, Admin shells) or change the live monitor refresh rate (`ChangeDisplaySettingsExW`) during development, builds, or tests without explicit user approval.
- Automated tests in `ConsoleMode.Tests` must mock `IDisplayService`, `IRtssService`, `IProcessWatcher`, `IVrrProvider`, and `IConfigStore`—never touch live display settings or RTSS files.
- Always enforce the protected executable blocklist (`""`, `Global`, `LosslessScaling.exe`, `ConsoleMode.exe`, case-insensitive and path-normalized) across RTSS profile writes, `ProcessWatcher`, and UI dialogs.

## Architecture & Scope
- Target `.NET 8` (`net8.0-windows`) with `<PlatformTarget>x64</PlatformTarget>` and `<Prefer32Bit>false</Prefer32Bit>` (to match `RTSSHooks64.dll`). Do not restrict `<Platforms>x64</Platforms>` in `.csproj` files if using default `Any CPU` solution mappings in `ConsoleMode.sln`.
- Do not add third-party NuGet packages to `ConsoleMode/ConsoleMode.csproj` or features outside [spec.md](./spec.md) (no DLL injection, no game-library scrapers, no custom OSD, no vendor GPU SDKs in v1).
- Keep WinForms (`System.Windows.Forms` / `System.Drawing`) isolated to `ConsoleMode/UI/TrayManager.cs` via namespace aliases (`Forms`, `Drawing`).
- In WPF `.xaml.cs` files, explicitly alias `Application`, `MessageBox`, `Brush`, and `OpenFileDialog` (e.g., `using Application = System.Windows.Application;`) to prevent `CS0104` collisions caused by `UseWindowsForms=true` + `ImplicitUsings=enable`.
