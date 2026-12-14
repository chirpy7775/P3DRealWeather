# P3DRealWeather

Real-world weather for Prepar3D v4 via SimConnect.

## Getting started

1. Start Prepar3D. You can also start the application first; it will connect automatically when the simulator becomes available.
2. Run `P3DRealWeather.exe`. **REAL WEATHER: ON** is enabled by default.

No simulator configuration is required, and no simulator files (including `wxmapping.bin`) are modified.

### Requirements

- Windows 10/11
- .NET Framework 4.7.2 or later (included with Windows 10/11)
- Prepar3D v4.x
- An internet connection

### Application data

The application creates the following files next to the executable:

| File | Purpose |
| --- | --- |
| `P3DRealWeather.ini` | Settings from the **Settings** tab |
| `P3DRealWeather.log` | Status entries every 5 minutes, weather injections, and network/SimConnect errors; limited to 5 MB |
| `P3DRealWeather_cache\` | The most recently downloaded METAR package and GFS forecast, used when starting without a network connection |

If the executable directory is not writable, these files are stored in `%LOCALAPPDATA%\P3DRealWeather` instead.

## Weather sources

- **Worldwide airport METARs:** [aviationweather.gov](https://aviationweather.gov) (NOAA), refreshed every 10 minutes.
- **Upper-air wind and temperature** (up to approximately FL450), plus clouds and precipitation over the ocean: the NOAA GFS global model via [open-meteo.com](https://open-meteo.com), using 10 pressure levels from 1000 to 150 hPa. A grid is downloaded around the aircraft and approximately 1800 nm ahead along its route, with hourly forecasts for 24 hours. If the internet connection is lost, the application can continue supplying real forecast winds.
- **Near an airport** (within 30 nm), clouds, visibility, and precipitation come from that airport's METAR. Surface wind, pressure, and temperature are smoothly blended with model data according to the distance from reporting stations.

## How wind smoothing works

Weather is applied in P3D global mode: it is the same worldwide but is continuously recalculated for the aircraft's current position. Upper-air wind is defined in layers at each model level, and P3D interpolates between those layers, avoiding jumps during climb and descent.

Prepar3D v4 changes weather instantly (the SimConnect smoothing parameter does not work), so the application:

- sends weather only when the wind at the aircraft differs from the real value by at least 3 knots, or temperature, pressure, or cloud conditions change significantly;
- sends updates no more often than once every 60 seconds;
- limits each update to a wind change of 4 knots, a temperature change of 2 °C, and a pressure change of 1 hPa; larger changes are applied in several smaller steps.

Turbulence, gusts, and icing are disabled by default and can be enabled in **Settings**.

Every weather update sent to P3D v4 may redraw the clouds; this is a simulator limitation. Updates are therefore infrequent: in stable cruise flight, usually once every few minutes.

## Automatic recovery

- If P3D is closed or restarted, the application waits and reconnects automatically.
- After another flight is loaded, the aircraft is moved, or the simulator's weather mode is changed, real weather is reapplied immediately.
- If the simulator's weather stops matching the injected weather (for example, because another weather application changed it), it is restored after 30 seconds.
- Network failures are retried after a delay; the application continues using the latest available observations and forecasts.
- When started without internet, the application uses the last downloaded data from disk: METARs up to 3 hours old and the GFS forecast for the area flown last time, for as long as that forecast lasts (up to 24 hours).

**Do not run another weather engine at the same time** (ActiveSky, REX, P3DWX, etc.).

## Controls

| Control | Action |
| --- | --- |
| **REAL WEATHER ON/OFF** | Enable or disable real weather. When disabled, the current simulator weather is left unchanged. |
| **Update now** | Immediately download and apply the complete current weather package. |
| **Status** tab | Show current simulator weather, real weather, the injected METAR, and a table of sent/actual winds by flight level. |
| **Log** tab | Show the application log. |
| **AutoSave** tab | Configure flight autosave (see below). |

## Flight autosave

A separate feature, independent of the **REAL WEATHER ON/OFF** switch and disabled by default, similar to FSUIPC's AutoSave.

- The flight is saved every N minutes (10 by default) as `P3DRW AutoSave <date> <time>` in the simulator's flights folder (`Documents\Prepar3D v4 Files`) and can be loaded like any saved flight.
- Only time actually flying counts: pause, the menus, and ground time (unless **Also save while on the ground** is enabled) do not. After a flight is loaded or the aircraft is moved, the full interval starts again.
- Only the newest N autosaves (10 by default) are kept. Older ones are deleted together with their companion files; files with any other name are never touched.
- Every save briefly pauses the simulator, especially with complex aircraft that save their own panel state, so very short intervals are not recommended.

## Building from source

### Build requirements

- Windows x64 with .NET Framework 4.7.2 or later
- PowerShell 5.1 or later
- Prepar3D v4 SDK, or at least its managed SimConnect assembly
- [Microsoft.Net.Compilers.Toolset 4.8.0](https://www.nuget.org/packages/Microsoft.Net.Compilers.Toolset/4.8.0), the official Microsoft Roslyn compiler package

Visual Studio is not required.

### 1. Open PowerShell in the repository root

### 2. Download and extract Roslyn

```powershell
Invoke-WebRequest -UseBasicParsing `
  -Uri "https://www.nuget.org/api/v2/package/Microsoft.Net.Compilers.Toolset/4.8.0" `
  -OutFile ".\roslyn.zip"
Expand-Archive -LiteralPath ".\roslyn.zip" -DestinationPath ".\roslyn"
```

After extraction, the compiler must be located at `.\roslyn\tasks\net472\csc.exe`.

### 3. Set the path to the managed SimConnect assembly

For the default Prepar3D v4 SDK 4.5.14 installation:

```powershell
$simConnect = "C:\Program Files\Lockheed Martin\Prepar3D v4 SDK 4.5.14.34698\lib\SimConnect\managed\LockheedMartin.Prepar3D.SimConnect.dll"
```

Adjust this path if another SDK version or installation directory is used.

### 4. Build the executable

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File ".\build.ps1" `
  -SimConnect $simConnect
```

The optimized 64-bit Windows executable is written to `.\P3DRealWeather.exe` by default. The managed SimConnect assembly is embedded in the executable and does not need to be shipped as a separate DLL. Prepar3D's native SimConnect components must still be installed with the simulator.

### Optional `build.ps1` parameters

| Parameter | Description | Default |
| --- | --- | --- |
| `-Csc` | Path to Roslyn `csc.exe` | `.\roslyn\tasks\net472\csc.exe` |
| `-SimConnect` | Path to `LockheedMartin.Prepar3D.SimConnect.dll` | `.\LockheedMartin.Prepar3D.SimConnect.dll` |
| `-Target` | Executable type: `winexe` or `console` | `winexe` |
| `-Out` | Output path | `.\P3DRealWeather.exe` |

### Create a release archive

```powershell
Compress-Archive -Path ".\P3DRealWeather.exe", ".\README.md" `
  -DestinationPath ".\P3DRealWeather-win-x64.zip" -Force
```

Do not include user-specific INI files, logs, or the weather cache in a release archive.
