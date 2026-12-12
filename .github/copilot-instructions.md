# Copilot Instructions

## Repository Overview
UA Edge Translator connects brownfield industrial assets to OPC UA. Southbound protocol drivers talk to assets, and W3C Web of Things (WoT) Thing Descriptions define how asset data maps onto an OPC UA information model. The same OPC UA server is used for both the control plane (uploading/managing WoT files) and the data plane.

- `UAServer/` – the OPC UA server and host (ASP.NET Core, Blazor diagnostics dashboard in `Components/` + `wwwroot/`). Driver contracts live in `UAServer/Interfaces/` (`IProtocolDriver` for onboarding/discovery, `IAsset` for runtime reads/writes).
- `ProtocolDrivers/<Name>/` – one csproj per driver (Modbus, S7, CIP, ADS, OPC UA/DA/AE/HDA, BACNet, KNX, Matter, LoRaWAN, OCPP, …). Drivers are loaded as plug-ins from `UAServer/drivers/<name>`. `Mock` is a test driver.
- `UA-WoTGenerator/`, `UA-WoTMapper/` – tools that generate/map WoT Thing Models from nodesets, AutomationML, PLC exports, etc.
- `Tests/UAEdgeTranslator.Tests/` – xUnit (+ bUnit for Blazor components) tests for the server and drivers.
- `deploy/`, `Workshop/`, `docs/`, `Samples/` – deployment assets, training material, documentation and sample WoT files.

## Build and Test
- The SDK is pinned by `global.json` (.NET 11, `net11.0`). Some projects also target `net11.0-windows` / `net11.0-windows10.0.26100.0` (OPC DA/AE/HDA, Matter) and only build fully on Windows.
- Build: `dotnet build UAEdgeTranslator.sln -c Release`
- Test: `dotnet test UAEdgeTranslator.sln -c Release`
- `Directory.Build.props` sets `TreatWarningsAsErrors` and `EnforceCodeStyleInBuild`, so every warning or `.editorconfig` violation fails the build. Fix the warning; do not suppress it unless there is a documented reason.
- CI (`.github/workflows/ci.yml`) builds and tests on Ubuntu and Windows and fails on any CRLF in tracked text files (except `*.bat`/`*.cmd`).

## Coding Conventions
- Follow `.editorconfig`; run `dotnet format` if in doubt.
- Central package management: all NuGet versions live in `Directory.Packages.props`. Reference packages with `<PackageReference Include="..." />` and no inline `Version=`. Only use package versions that are available on the configured NuGet feeds.
- Log with Serilog message templates (`Log.Logger.Information("... {Field}", value)`), not interpolated strings.
- New protocol drivers implement `IAsset` and `IProtocolDriver`, ship as a separate csproj under `ProtocolDrivers/`, get a `Properties/PublishProfiles/FolderProfile.pubxml`, and are added to `UAEdgeTranslator.sln` and the test project.
- Document user-visible behavior, environment variables and configuration options in `README.md`.
- Never commit secrets, certificates/private keys, or credentials (in particular in `UAServer/Properties/launchSettings.json` or `UAServer/pki/`).

## Project Guidelines
- Always write files using the repo's Git line-ending convention (.gitattributes eol=lf, LF only) and preserve each file's original UTF-8 BOM state; verify all touched files for consistent line endings after edits.
- Always publish protocol drivers as Debug builds, using each driver's FolderProfile.pubxml (Configuration=Debug) into UAServer\drivers\<name>; always pass `-c Debug` explicitly on the `dotnet publish` command line, as the FolderProfile.pubxml Configuration is not honored by `dotnet publish`. Verify the deployed DLL in UAServer\drivers\<name> matches the bin\Debug output.
- Always republish a protocol driver after modifying it (source, project file, or bundled native libraries), without being asked, before reporting the task as done.
- When publishing the Matter driver, which multi-targets net11.0 and net11.0-windows10.0.26100.0, also pass `-f net11.0` as the FolderProfile.pubxml TargetFramework is not honored by `dotnet publish`.

## General Guidelines
- Never use a wait/timeout longer than 30 seconds when polling or reading terminal output (e.g. waitMs ≤ 30000); poll repeatedly in short intervals instead of long waits.