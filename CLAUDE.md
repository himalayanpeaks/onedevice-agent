# OneDevice.Agent

Windows service on the customer's PC that connects IO-Link and CANopen masters to the OneDevice cloud (Azure IoT Hub), like a LoRaWAN gateway. Setup page on http://localhost:5080.
Uses OneDevice.Master (NuGet). The Portal (website) talks to it through IoT Hub and the claim/registration API.
The cloud contract, which the Portal relies on, is summarized in docs/API.md (README.md has the long explanations). Read it before changing messages, direct methods or the twin.

## Layout (OneDevice.Agent/OneDevice.Agent.slnx, net10.0-windows)
- `OneDevice.Agent.Core`:
  - `Local/`: `LocalAgentApi` (direct methods over HTTP on localhost for a Portal without the cloud), `LocalApiGuard`.
  - `Cloud/`: `CloudContracts` (all JSON messages, schemaVersion 1), `IotHubCloudConnector`, `MasterCommandHandler` (direct methods), `RegistrationClient` (claim flow with the Portal).
  - `Masters/`: `IMasterSession`, `MasterSession` (IO-Link), `CanOpenSession`, port modes/status/events, `MasterCatalog` (known masters, USB ids), `LatestValueThrottle`.
  - `Testing/`: `SessionTestTarget` (an `ITestTarget` over `IMasterSession`, plus port events, Data Storage, CANopen node state and process data for the cases that need them), `TestRunRegistry` (runs in the background, one per port, kept 1 h, progress events). The test cases themselves come from the OneDevice.Master.*.Testing packages.
  - `Discovery/`: serial ports, network masters, Ixxat CAN adapters, master UIDs.
  - `Runtime/`: `AgentRuntime`, `MasterRuntime` (reconnect loop), `MasterRegistrar`, `TelemetryGate`.
  - `Configuration/`: `AgentConfiguration`, `ConfigurationStore` (`%ProgramData%\OneDevice\Agent\agent.json`, keys DPAPI-encrypted).
- `OneDevice.Agent.Service`: ASP.NET host + Windows service, Blazor setup pages (`Components/Pages`), `LocalApiEndpoints` (/api/local).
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
- Device test cases live in onedevice-master (`OneDevice.Master.*.Testing`), never here: the agent only adapts the master to `ITestTarget` and runs them. A test run reaches the device through `IMasterSession`, so it is serialized with the Portal's own reads.

## Keeping docs current
- After changing the cloud contract, a public type, or a package dependency/version, update docs/API.md (and README.md if users see it) in the same change.
- Before finishing a task, update "Current status" below.

## Current status
- IO-Link (TMG USB, Comtrol, Lift Ethernet, generic JSON Integration REST via the default profile) and CANopen (Ixxat) masters; registration via the Portal claim flow + DPS.
- Local API /api/local (released in 0.12.0, Dec 2026): direct methods + SSE stream on localhost, off by default (Agent:LocalApi:Enabled). Tested 2026-12-07 with a TMG USB master + UB6000 sensor through the Portal's local mode (masters, parameters, process data). Not yet tested with a key set. The local stream has no keep-alive yet (docs/API.md "Open issues").
- Device tests (0.13.1, Dec 2026, onedevice-portal issue #5): direct methods `listTests`, `runTest`, `getTestRun`, `cancelTest`, also on /api/local, with `testProgress` telemetry and on the local SSE stream. The caller sends the device description (snapshot) with `runTest`, so no IODD file or IODD-Finder key is needed here. Unit-tested (16 facts). Tested 2026-12-07 with a TMG USB master + UB6000 on port 1, through /api/local directly and through the Portal (TEST button and Ondi in Claude Desktop): `SDCI_TC_0149` and `SDCI_TC_0152` pass with the verdicts the Portal gave before the move, every written parameter restored. Not yet through IoT Hub direct methods.
- All device test cases (0.14.0, branch `feature/port-remaining-tests`, PR open, not released): the remaining Portal cases moved to OneDevice.Master 3.7.0 and run here; `runTest` without ids leaves out `SDCI_TC_0318` (back-to-box, needs a power cycle). Built and tested against the local pre-release 3.7.0-testing.1; the csproj must point at 3.7.0 once that is published. Hardware check (TMG + UB6000, full suite) still to do.
- Uses OneDevice.Master 3.7.0 (incl. OneDevice.Master.*.Testing 3.7.0). Known gaps: see "Open issues" in docs/API.md.
