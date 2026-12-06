# OneDevice.Agent

Windows service on the customer's PC that connects IO-Link and CANopen masters to the OneDevice cloud (Azure IoT Hub), like a LoRaWAN gateway. Setup page on http://localhost:5080.
Uses OneDevice.Master (NuGet). The Portal (website) talks to it through IoT Hub and the claim/registration API.
The cloud contract, which the Portal relies on, is summarized in docs/API.md (README.md has the long explanations). Read it before changing messages, direct methods or the twin.

## Layout (OneDevice.Agent/OneDevice.Agent.slnx, net10.0-windows)
- `OneDevice.Agent.Core`:
  - `Cloud/`: `CloudContracts` (all JSON messages, schemaVersion 1), `IotHubCloudConnector`, `MasterCommandHandler` (direct methods), `RegistrationClient` (claim flow with the Portal).
  - `Masters/`: `IMasterSession`, `MasterSession` (IO-Link), `CanOpenSession`, port modes/status/events, `MasterCatalog` (known masters, USB ids), `LatestValueThrottle`.
  - `Discovery/`: serial ports, network masters, Ixxat CAN adapters, master UIDs.
  - `Runtime/`: `AgentRuntime`, `MasterRuntime` (reconnect loop), `MasterRegistrar`, `TelemetryGate`.
  - `Configuration/`: `AgentConfiguration`, `ConfigurationStore` (`%ProgramData%\OneDevice\Agent\agent.json`, keys DPAPI-encrypted).
- `OneDevice.Agent.Service`: ASP.NET host + Windows service, Blazor setup pages (`Components/Pages`).
- `OneDevice.Agent.Core.UnitTest`: xUnit.
- `scripts/`: `Install-Agent.ps1` / `Uninstall-Agent.ps1` (shipped in the release zip).

## Build, run, release
- `dotnet test OneDevice.Agent/OneDevice.Agent.slnx`; `dotnet run --project OneDevice.Agent/OneDevice.Agent.Service` (console mode). Windows only.
- CI: `.github/workflows/agent.yml` builds and tests; a version tag (`0.11.1`) publishes a self-contained win-x64 zip as a GitHub release.
- Config: `Cloud:PortalUrl` in appsettings.json; `Agent__ConfigPath` overrides the config file.

## Conventions
- Any change to telemetry, twin or direct methods is a contract change with the Portal: keep it backward compatible or bump `schemaVersion`, and update docs/API.md and the Portal.
- Ports are 0-based in the protocol, 1-based on the setup page. CANopen ports are node-IDs.
- The agent never changes a CANopen node's NMT state by itself.

## Keeping docs current
- After changing the cloud contract, a public type, or a package dependency/version, update docs/API.md (and README.md if users see it) in the same change.
- Before finishing a task, update "Current status" below.

## Current status
- IO-Link (TMG USB, Comtrol, Lift Ethernet) and CANopen (Ixxat) masters; registration via the Portal claim flow + DPS.
- Uses OneDevice.Master 3.4.1. Known gaps: see "Open issues" in docs/API.md.
