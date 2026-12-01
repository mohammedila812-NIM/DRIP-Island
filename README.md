# DynamicIsland

A WPF Dynamic Island overlay for Windows 10/11 (`.NET 8`, `net8.0-windows10.0.19041.0`).

## Features

- **Liquid drip & floating pill** at the top center of the primary screen that reacts to cursor proximity and expands on click
- **Clock, Alarms & Reminders, Stopwatch & Timer**
- **Music controls & synced lyrics** via Windows Global System Media Transport Controls (`Windows.Media.Control`) and LRCLIB
- **System monitor** (CPU, RAM, GPU via `LibreHardwareMonitorLib`, battery, and network throughput)
- **Customization** (accent/island colors, scale, opacity, mouse reaction distance, top gap, clock format, autostart) saved to `%AppData%\DynamicIsland\settings.json`

## Project Structure

- `DynamicIsland.sln` / `DynamicIsland.csproj` — .NET 8 WPF project (`LibreHardwareMonitorLib` `0.9.*`)
- `Directory.Build.targets` — Enables implicit `System.IO` using for WPF compilation
- `App.xaml` / `App.xaml.cs` — Application styles and single-instance startup (`DynamicIsland.SingleInstance`)
- `MainWindow.xaml` / `MainWindow.xaml.cs` — Window chrome, liquid/pill/panel state machine, UI tabs, and event handlers
- `MediaService.cs` — Windows media session integration and LRC lyrics parser
- `Services.cs` — Win32 interop (`Native`), `Spring` animation helper, and `SysMon`
- `Settings.cs` — `AlertItem` and JSON `Settings` persistence
- `.github/workflows/build.yml` — GitHub Actions CI workflow

## Local Build & Publish

Requires the .NET 8 SDK on Windows:

```powershell
dotnet build DynamicIsland.csproj -c Release
```

Framework-dependent single-file executable (requires .NET 8 Desktop Runtime):

```powershell
dotnet publish DynamicIsland.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/framework-dependent
```

Self-contained single-file executable:

```powershell
dotnet publish DynamicIsland.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/self-contained
```

## GitHub Builds

Pushes and pull requests to `main`/`master` (or manual `workflow_dispatch`) trigger `.github/workflows/build.yml` on `windows-latest`, producing two downloadable workflow artifacts:

- `DynamicIsland-win-x64-framework-dependent`
- `DynamicIsland-win-x64-self-contained`
