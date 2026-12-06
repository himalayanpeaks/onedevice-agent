# OneDevice.Agent: cloud contract summary

For the Portal (website) and anything else that talks to the agent. Source of truth: `OneDevice.Agent.Core/Cloud/CloudContracts.cs`, `MasterCommandHandler.cs`, `RegistrationClient.cs`. JSON is camelCase.

## Identity
- One IoT Hub device per master. CANopen master id: `can-<usb vid>-<usb pid>-<adapter serial>`.
- Ports: 0-based. CANopen: port = node-ID (1..127).

## Telemetry (IoT Hub device-to-cloud, property `messageType`)
- `processData`: `{ masterId, masterName, port, vendorId, deviceId, timestamp, pdIn (hex), pdValid, keepAlive?, schemaVersion: 1 }`. Sent on change, at most once per interval; `keepAlive: true` repeats an unchanged value. Only while streaming is on (see `startProcessData`).
  CANopen: `pdIn` = all valid TPDOs concatenated; the layout is in the twin (`tpdoMapping`).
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
IO-Link errors: `isduError` (e.g. 0x8030). CANopen errors: `isduError` 0 and SDO `abortCode`.

## Registration with the Portal (HTTP, `Cloud:PortalUrl`, https only except localhost)
- `POST /api/claims` → claim ticket `{ claimId, code, claimUrl, expiresAt, pollIntervalSeconds }`; the user confirms on the website.
- `GET /api/claims/{id}` (polled) → pending, expired/unknown, or DPS credentials `{ globalEndpoint, idScope, registrationId, symmetricKey }`.
- Alternative: paste an IoT Hub device connection string on the setup page.

## Dependencies
- NuGet: OneDevice.Master.IoLink 3.4.1, OneDevice.Master.CanOpen 3.4.1 (bring Module, Framework, DeviceDescriptor transitively).

## Open issues
- README "Cloud contract" table does not mention `startProcessData` / `stopProcessData`, the lease, or `keepAlive`.
