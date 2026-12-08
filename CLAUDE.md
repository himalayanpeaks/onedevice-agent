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
  - `Plans/`: test plans and the run queue: `TestPlanParser` (YAML → `TestPlan`, shape errors with path/line/hint), `PlanResolver` (plan against the agent's masters, ports, cases; expands to port jobs; `RunEstimates`), `RunQueue` (per master one port after another, masters in parallel, cancel, abort on stop/restart), `PlanStores.cs` (`PlanStore` plans/, `DeviceSnapshotCache` devices/, `RunStore` results/ append-only, `RunReport` JUnit), `RunRecord` (run.json), `PlanCommandHandler` (savePlan … cancelRun, markUploaded). Upload marks in `<data>/uploads/` (`RunStore.MarkUploaded`), never in results/.
  - `Alarms/`: alarm rules and alarms (Monitor): `AlarmRule` (format, validation, value decoding), `AlarmStore` (`<data>/alarms/`), `AlarmMonitor` (checks every second: master/sensor offline, threshold, device events, port problems; one alarm per problem), `AlarmText` (plain words), `AlarmCommandHandler` (saveAlarmRule … listAlarms, routed through `PlanCommandHandler`).
  - `Masters/PortLocks`: a port held by a test run refuses writes and other runs (409 "port N is busy with …"); reads always work.
  - `Discovery/`: serial ports, network masters, Ixxat CAN adapters, master UIDs.
  - `Runtime/`: `AgentRuntime`, `MasterRuntime` (reconnect loop), `MasterRegistrar`, `TelemetryGate`.
  - `Configuration/`: `AgentConfiguration`, `ConfigurationStore` (`%ProgramData%\OneDevice\Agent\agent.json`, keys DPAPI-encrypted).
- `OneDevice.Agent.Service`: ASP.NET host + Windows service, Blazor setup pages (`Components/Pages`), `LocalApiEndpoints` (/api/local).
- `OneDevice.Agent.Core.UnitTest`: xUnit.
- `scripts/`: `Install-Agent.ps1` / `Uninstall-Agent.ps1` (shipped in the release zip).

## Build, run, release
- `dotnet test OneDevice.Agent/OneDevice.Agent.slnx`; `dotnet run --project OneDevice.Agent/OneDevice.Agent.Service` (console mode). Windows only.
- CI: `.github/workflows/agent.yml` builds and tests; a version tag (`0.11.1`) publishes a self-contained win-x64 zip as a GitHub release.
- Config: `Cloud:PortalUrl` in appsettings.json; `Agent__ConfigPath` overrides the config file; `Agent__DataPath` the folder of plans, devices and results (default: the config file's folder).

## Conventions
- Any change to telemetry, twin or direct methods is a contract change with the Portal: keep it backward compatible or bump `schemaVersion`, and update docs/API.md and the Portal.
- Ports are 0-based in the protocol, 1-based on the setup page. CANopen ports are node-IDs.
- The agent never changes a CANopen node's NMT state by itself.
- Device test cases live in onedevice-master (`OneDevice.Master.*.Testing`), never here: the agent only adapts the master to `ITestTarget` and runs them. A test run reaches the device through `IMasterSession`, so it is serialized with the Portal's own reads.
- Plan runs are append-only: never change a run in results/ once it is over (`RunStore` refuses it). An unfinished run is marked aborted at start-up, never resumed.
- Plan and run methods are agent-level: they answer on every master and on /api/local/agent/methods; a new one goes into `PlanCommandHandler`.

## Keeping docs current
- After changing the cloud contract, a public type, or a package dependency/version, update docs/API.md (and README.md if users see it) in the same change.
- Before finishing a task, update "Current status" below.

## Current status
- IO-Link (TMG USB, Comtrol, Lift Ethernet, generic JSON Integration REST via the default profile) and CANopen (Ixxat) masters; registration via the Portal claim flow + DPS.
- Local API /api/local (released in 0.12.0, Dec 2026): direct methods + SSE stream on localhost, off by default (Agent:LocalApi:Enabled). Tested 2026-12-07 with a TMG USB master + UB6000 sensor through the Portal's local mode (masters, parameters, process data). Not yet tested with a key set. The local stream has no keep-alive yet (docs/API.md "Open issues").
- Device tests (0.13.1, Dec 2026, onedevice-portal issue #5): direct methods `listTests`, `runTest`, `getTestRun`, `cancelTest`, also on /api/local, with `testProgress` telemetry and on the local SSE stream. The caller sends the device description (snapshot) with `runTest`, so no IODD file or IODD-Finder key is needed here. Unit-tested (16 facts). Tested 2026-12-07 with a TMG USB master + UB6000 on port 1, through /api/local directly and through the Portal (TEST button and Ondi in Claude Desktop): `SDCI_TC_0149` and `SDCI_TC_0152` pass with the verdicts the Portal gave before the move, every written parameter restored. Not yet through IoT Hub direct methods.
- All device test cases (released in 0.14.0): the remaining Portal cases moved to OneDevice.Master 3.7.0 and run here; `runTest` without ids leaves out `SDCI_TC_0318` (back-to-box, needs a power cycle). Hardware check (TMG + UB6000, full suite) still to do.
- Test plans and runs, step 1 (released in 0.15.0, Dec 2026): YAML plans, run queue, port locks, results in `<data>/results/<run id>/` (plan.yaml, run.json, junit.xml), direct methods `savePlan`, `listPlans`, `getPlan`, `deletePlan`, `previewRun`, `startRun`, `listRuns`, `getRun`, `cancelRun` (any master and /api/local/agent/methods), port `busy` in the report, `agentId` in agent.json. 268 unit tests green (20 new); smoke-tested over /api/local without masters. Tested 2026-12-08 on a Comtrol through the Portal/Ondi (Claude Desktop): plan, preview, run, results all went well. Not yet through IoT Hub. Requirements: "Ondi: requirements (IO-Link MVP)", section "Test plans and runs".
- Test plans and runs, step 2 simplified (released in 0.16.0, Dec 2026): `markUploaded { runIds }` and `listRuns { uploaded }`; marks in `<data>/uploads/<run id>.json`, the run's files stay untouched. The Portal (0.17.0, local mode) picks up finished runs into its database. 269 unit tests green (1 new). Tested 2026-12-08 on a Comtrol: a run that finished while the Portal was closed showed up on the Runs page after the Portal started. Cloud upload through IoT Hub comes with the Azure deployment.
- Test plans and runs, step 3 (released in 0.17.1, Dec 2026; tag 0.17.0 has no release, its build failed on a racy test fixed in 0.17.1): optional `schedule` (daily times, weekdays, IANA time zone) and `notify` in plans; `PlanScheduler` starts plans on its own (`startedBy.kind: schedule`), follows daylight saving, logs and skips missed slots (agent off) and slots whose previous run still goes; `<data>/schedule.json`; `listPlans` gives `schedule`, `notify`, `nextRunAt`, `lastSlot`; `run.json` gains `notify`; `savePlan` caches `devices`. The Portal (0.18.0) mails the report. 305 unit tests green (36 new). Tested 2026-12-08 by the user with the Portal (0.18.0): scheduled plan ran on its own with the Portal closed.
- Monitor step 1, alarms (branch `feature/monitor-alarms`, PR open, not released; meant as 0.18.0): `Alarms/` with rules (single condition runs; combined rules stored, not checked), default rule (offline + device errors), master offline, threshold with duration and hysteresis on any watched port (inputs read in the status round), device events (single shot clears after 15 min), port problems; alarm methods on every master and /api/local; alarm log in `<data>/alarms/`. Thresholds compare raw values; the rule carries the IODD's unit and scaling and the limits as entered (`display`), alarms the scaled `value` and `rawValue`. 334 unit tests green (29 new). Hardware check (Comtrol + UB6000: unplug → offline alarm, distance threshold) still to do by the user.
- Uses OneDevice.Master 3.7.0 (incl. OneDevice.Master.*.Testing 3.7.0). Known gaps: see "Open issues" in docs/API.md.
