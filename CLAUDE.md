# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Overview

Firmware for a pulse-oximeter device built on GHI Electronics **TinyCLR OS 3.0** (board firmware 3.0.4.3000) (a .NET Micro Framework–style runtime for microcontrollers), targeting the **SC20100** SoM. It is not a desktop .NET app: it runs on the board, uses only the TinyCLR subset of the BCL, and has no test project.

## Build and deploy

Build, flash and debug output from the command line go through **TinyFlash** (`tools/TinyFlash`), a small net48 tool that reuses the libraries of the locally installed TinyCLR Config (`%LOCALAPPDATA%\GHI Electronics\TinyCLR Config`): the wire-protocol `GHIElectronics.TinyCLR.Debugger.dll`, the dependency resolver in `GHIElectronics.TinyCLR.Config.exe`, and `GHIElectronics.TinyCLR.MetadataProcessor.exe`. No Visual Studio is needed; it falls back to the .NET SDK's MSBuild.

```
dotnet build tools/TinyFlash/TinyFlash.csproj -c Release      # once
set TF=tools\TinyFlash\bin\Release\net48\TinyFlash.exe
%TF% build                     # restore packages.config, MSBuild, generate .pe into bin/Debug/pe
%TF% run                       # build + deploy + reboot + stream Debug.WriteLine (Ctrl+C stops)
%TF% deploy --no-build         # flash the existing .pe files
%TF% monitor --for:30          # debug output for 30 s; also reports when the device stops answering
%TF% info | reboot | pause | resume | erase --yes
```

- `--wait[:s]` keeps retrying the connection: if the running app blocks the debug interface, start the command, then press RESET on the board.
- Don't kill TinyFlash while it is connected (use Ctrl+C or `--for`). A hard kill once left the board unresponsive until RESET.
- The app logs `[boot] ...` milestones and a `[status]` line every 5 s (LCD/matrix fps, state, signal, SpO2, BPM). Use `monitor` to check it on hardware.
- Solution: `src/BMC.Oximeter.sln` (single project, old-style non-SDK `.csproj`, `packages.config` NuGet, targets net48; `GHIElectronics.TinyCLR.Core.props` sets C# 12 and `NoStdLib`).
- Plain `dotnet build` of the firmware fails with MSB3644 (no .NET Framework 4.8 Developer Pack). TinyFlash works around this by passing `TargetFrameworkRootPath` from the `Microsoft.NETFramework.ReferenceAssemblies.net48` package. It also does the `packages.config` restore that `dotnet` lacks. The build fails explicitly if any imported package `.props` under `src/packages/` is missing.
- Visual Studio with the GHI TinyCLR extension also works (F5 deploys and debugs over USB; `Debug.WriteLine` shows in the Output window).
- All `GHIElectronics.TinyCLR.*` packages are pinned to 3.0.4.1000, the library version for firmware 3.0.4.3000 (per GHI's release notes, only `Devices.UsbHost` moved to 3.0.4.3000). Libraries and firmware must stay on the same v3 release. When bumping, update `packages.config` plus every `<Import>`, `<HintPath>` and `<Error>` path in the `.csproj` (each package ships a `build/net48/*.props`).
- GHI's v3 migration guide recommends a fresh v3 "TinyCLR Application" project with the `.cs` files copied in. This project was instead upgraded in place, keeping the v2 `ProjectTypeGuids`; if the v3 VS extension refuses to load it, use the official route.

## Architecture

All code is in namespace `BMC.Oximeter`. Data flows in one direction: driver → monitor → two UI renderers.

- **`PulseOximeter.cs`**: driver for the BCI-protocol module (a port of the .NET Gadgeteer driver) on UART at 4800 baud, 8E1. A worker thread polls `BytesToRead` and parses 5-byte frames. Only byte 0 has bit 7 set, which is how it resyncs after lost bytes. It raises `ProbeAttached`/`ProbeDetached` (detach is debounced), `PlethSample` (every frame, ~60 Hz) and `Heartbeat` (only on beat frames with valid values). `IsSensorConnected` is based on a frame timeout, so it assumes the module streams continuously even with no finger inserted. Events fire on the worker thread.
- **`VitalSignsMonitor.cs`**: subscribes to the driver and owns all measurement logic. It rejects weak or implausible readings, takes the median of a 7-reading window, and runs the state machine `Idle → Measuring → Ready` (Ready only once the window is stable or enough samples have arrived). It also does SpO2 classification (≥95 / 91–94 / 86–90 / ≤85) and keeps a decimated pleth ring buffer. All state is behind one lock; UI threads read it through `GetSnapshot(VitalSnapshot)` into a preallocated snapshot and through `CopyPleth`. The tuning constants are at the top of the class.
- **`LcdUi.cs`**: renders the 160×128 ST7735 screens (splash, no-sensor, idle, measuring/result) into the off-screen `Graphics` bitmap each frame. The big numbers are custom seven-segment digits drawn with `FillRectangle`, because the only font is the small NinaB. The waveform is a sweep-style trace with eased auto-scale. Brushes and pens are preallocated to avoid GC churn.
- **`LedMatrix.cs` / `MatrixUi.cs`**: `LedMatrix` is a `BasicGraphics` subclass for the 32×8 WS2812 serpentine strip (odd columns reversed) with a global `Brightness` scale. `MatrixUi` draws one frame per call based on monitor state.
- **`Program.cs`**: wires up the hardware and threads. The main thread runs the LCD loop at ~10 fps and drives the status LED (PE11, flashes on each beat). A second thread runs the matrix loop at ~20 fps. `Main` never returns. On each LCD flush, `Graphics.OnFlushEvent` calls `st7735.DrawBuffer`.
- Pin assignments use the `SC20100.*` constants: the oximeter is on `Uart3`, the LCD on SPI3 (CS PD10, RS PC4, RESET PE15, backlight PE5), the matrix data pin is PA8, and PA1/PA2 are driven high at startup.
- Fonts are embedded resources: `Resources/NinaB.tinyfnt` through `Properties/Resources.resx`, loaded with `Resources.GetFont(Resources.FontResources.NinaB)`. Add new fonts or images through the resx so `Resources.Designer.cs` is regenerated.
- New `.cs` files must be added to the `<Compile>` items in `BMC.Oximeter.csproj` by hand (old-style project).

## Conventions

- The code sticks to arrays and no generics (written for v2). v3 supports generics, LINQ and async, but avoid per-frame allocations in render loops either way.
- LCD text is in Indonesian; keep new UI text consistent. The LCD text width is only approximated (`CharWidth = 7`) for centering.
