# OneDevice.Agent: cloud contract summary

For the Portal (website) and anything else that talks to the agent. Source of truth: `OneDevice.Agent.Core/Cloud/CloudContracts.cs`, `MasterCommandHandler.cs`, `RegistrationClient.cs`. JSON is camelCase.

## Identity
- One IoT Hub device per master. CANopen master id: `can-<usb vid>-<usb pid>-<adapter serial>`.
- Ports: 0-based. CANopen: port = node-ID (1..127).

## Telemetry (IoT Hub device-to-cloud, property `messageType`)
- `processData`: `{ masterId, masterName, port, vendorId, deviceId, timestamp, pdIn (hex), pdValid, keepAlive?, schemaVersion: 1 }`. Sent on change, at most once per interval; `keepAlive: true` repeats an unchanged value. Only while streaming is on (see `startProcessData`).
  CANopen: `pdIn` = all valid TPDOs concatenated; the layout is in the twin (`tpdoMapping`).
- `testProgress`: `{ masterId, runId, port, testId?, check?, caseResult?, done, status?, result?, schemaVersion: 1 }`. How a test run started with `runTest` is going: one message per finished check, one per finished test case (`caseResult`), and a last one with `done: true`, `status` and the whole `result`. Sent whatever the process-data lease says. Messages can be lost: `getTestRun` always gives the full picture.
- `portEvent`: `{ masterId, port, sequence, timestamp, kind, code, mode, type, instance, localGenerated, sensorStatus, schemaVersion: 1 }`. `sequence` restarts with the agent; use it with the timestamp to drop duplicates from `getEvents`.

## Device twin (reported property `oneDevice`, schemaVersion 1)
- Master name/type/port count, `connected`, agent version.
- `ports.portN`: probe state, sensor identity (vendorId, deviceId, names, serial, revisions, tag), `mode`, `status`.
  `mode`: operate, preoperate, digitalInput, digitalOutput, deactivated. `status`: operate, preoperate, noDevice, portDiag, deactivated, digitalInput, digitalOutput, null.
  CANopen adds `canOpen`: nmtState, vendorId, productCode, revisionNumber, serialNumber, deviceType, `tpdoMapping` [{ tpdo, index, subindex, bitLength, bitOffset }].

## Direct methods (cloud-to-device)
| Method | Request | Response |
|---|---|---|
| `readParameter` | `{ port, index, subindex }` | `{ success, data (hex), isduError, error, abortCode? }` |
| `writeParameter` | `{ port, index, subindex, data (hex) }` | `{ success, isduError, error, abortCode? }` |
| `rescan` | none | reported state after probing again |
| `getState` | none | reported state |
| `getEvents` | `{ port, after }` | `{ lastSequence, communicating, sensorStatus, dataStorageEnabled, events }` |
| `setDataStorage` | `{ port, enabled }` | `{ success, isduError, error }` (IO-Link only) |
| `setPortMode` | `{ port, mode }` | `{ success, isduError, error }`; CANopen maps to NMT |
| `sendNmt` | `{ port, command }` (start, stop, enterPreOperational, resetNode, resetCommunication) | `{ success, error }` (CANopen only) |
| `startProcessData` | `{ leaseSeconds? }` (10..600, default 60; renew before expiry) | `{ streaming, expiresAt, intervalSeconds, keepAliveSeconds }` |
| `stopProcessData` | none | same as above |
| `listTests` | none | `{ protocol, tests: [{ id, name, purpose, reference, protocol, writes, userAction? }] }` |
| `runTest` | `{ port, testIds?, device }` | `{ runId, testIds }` at once; runs in the background, one run per port |
| `getTestRun` | `{ runId }` | `{ runId, masterId, port, testIds, status, startedAt, finishedAt?, currentTestId?, result }`, kept for 1 h |
| `cancelTest` | `{ runId }` | `{ cancelled }`; the run stops, written parameters are still restored |
IO-Link errors: `isduError` (e.g. 0x8030). CANopen errors: `isduError` 0 and SDO `abortCode`.

### Device tests (`listTests`, `runTest`, `getTestRun`, `cancelTest`)
The test cases of the IO-Link Test Specification 10.032 V1.1.4 and of CiA 301, run by the agent on the PC the master is
plugged into. The implementation is the shared `OneDevice.Master.*.Testing` packages, so the Portal, the agent and a CI
runner all run the same cases.
- `device` of `runTest` is the **device snapshot**: `{ protocol, vendorId, deviceId, identity, parameters, source,
  communication?, features?, systemCommands? }`, as `OneDevice.Master.Testing.DeviceModel` defines it (the last three,
  and the per-parameter `arrayCount`, `encoding`, `excludedFromDataStorage`, `dynamic`, `pdoMappable`, since 0.14.0 /
  Master 3.7.0; without them the cases that need them are skipped) (the caller builds it from the IODD or EDS it already has, so
  the agent needs no IODD file and no IODD-Finder key). `protocol` must match the master's.
- `testIds` empty or missing runs every case that fits the device and runs unattended: a case with a `userAction`
  (`SDCI_TC_0318` back-to-box, which needs a power cycle) runs only when asked for by id, after the caller has
  confirmed the action with the user. An unknown id is a 400, a second run on the same port a 409.
- Cases (0.14.0, all moved from the Portal): IO-Link `SDCI_TC_0149`, `0152`, `0123`, `0150`, `0151`, `0155`, `0156`,
  `0157`, `0316`, `0317`, `0318`, `OD_TC_NEG_LIMITS`; CANopen `CANOPEN_TC_IDENT`, `_MANDATORY`, `_EDS_READ`,
  `_DEFAULTS`, `_RO`, `_WRITEONLY`, `_UNKNOWN`, `_RANGE`, `_LENGTH`, `_PDO`. The target gives the cases the port's
  events and the master's Data Storage (SystemCommand cases) and a CANopen node's NMT state, TPDO mapping and process
  data (`CANOPEN_TC_PDO`; data from the streaming node, recent within the wait of 15 s).
- `status`: `running`, `finished` or `cancelled`. `result` is a `TestRunResult`: `{ startedAt, finishedAt, protocol,
  port, vendorId, deviceId, tests: [{ id, name, startedAt, finishedAt, checks: [{ check, sentToSensor,
  receivedFromSensor, expected, verdict, detail? }], error?, verdict }], cancelled }`. `verdict` is `passed`,
  `failed`, `skipped` or `info`.
- A case that writes parameters stores each one first and writes it back at the end, also when the run was cancelled;
  index 0 is never written.

## Local API (HTTP on the agent's localhost address, no cloud)
Off unless `Agent:LocalApi:Enabled` is true. With `Agent:LocalApi:Key` set, every request needs the header `X-OneDevice-Key`. POST bodies must be `application/json` (blocks cross-site requests from browsers). Master id = the agent's master GUID (`masterId`).
| Endpoint | Answer |
|---|---|
| `GET /api/local/masters` | array of reports (same JSON as the twin's `oneDevice` property) |
| `GET /api/local/masters/{id}` | one report, 404 when unknown |
| `POST /api/local/masters/{id}/methods/{method}` | any direct method above, same request and response; `startProcessData`/`stopProcessData` only answer `streaming: true` |
| `GET /api/local/masters/{id}/stream` | server-sent events: `data: {processData, portEvent or testProgress message}`, always on; ends when the master restarts (reconnect) |

## Registration with the Portal (HTTP, `Cloud:PortalUrl`, https only except localhost)
- `POST /api/claims` → claim ticket `{ claimId, code, claimUrl, expiresAt, pollIntervalSeconds }`; the user confirms on the website.
- `GET /api/claims/{id}` (polled) → pending, expired/unknown, or DPS credentials `{ globalEndpoint, idScope, registrationId, symmetricKey }`.
- Alternative: paste an IoT Hub device connection string on the setup page.

## Dependencies
- NuGet: OneDevice.Master.IoLink 3.7.0, OneDevice.Master.CanOpen 3.7.0 (bring Module, Framework, DeviceDescriptor transitively).
- NuGet: OneDevice.Master.IoLink.Testing 3.7.0, OneDevice.Master.CanOpen.Testing 3.7.0 (all device test cases; checks are reported in order, before the case's result, so `testProgress` messages keep their order).

## Open issues
- Master type `JsonIntegration` (any IO-Link JSON Integration REST master) always uses the default profile (`/iolink/v2`, no authentication); there is no profile choice yet, so masters that serve only `/iolink/v1` or need authentication are found but not supported.
- A `JsonIntegration` master gets a UID (and can be registered through the Portal) only when it answers EtherNet/IP ListIdentity or reports a 4-digit hex `productId`; the spec's `productId` is free text, so many masters need a connection string instead.
- The local API has no user accounts: anyone on the PC who knows the key can read and write sensors.
- The local `/stream` sends process data only on change, never a `keepAlive` repeat (only the cloud path has one), although local `startProcessData` answers `keepAliveSeconds`.
- README "Cloud contract" table does not mention `startProcessData` / `stopProcessData`, the lease, or `keepAlive`.
