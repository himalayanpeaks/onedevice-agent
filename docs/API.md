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
  `busy` (since 0.15.0, always written, null when free): `{ kind: run|test, runId, by, plan, until }` while a test run holds the port (see "Port locks").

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
| `savePlan` … `cancelRun` | see "Test plans and runs" | agent-level: answered on **any** of the agent's masters |
IO-Link errors: `isduError` (e.g. 0x8030). CANopen errors: `isduError` 0 and SDO `abortCode`.
`writeParameter`, `setDataStorage`, `setPortMode`, `sendNmt` and `runTest` answer **409** `{ error: "port 2 is busy with run … until about 21:14 UTC" }` while a test run holds the port (since 0.15.0); reads never.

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

## Test plans and runs (since 0.15.0)
A test plan says which test cases run on which ports of which masters. The agent stores it, checks it against its
masters, and runs it from its own queue: no chat or Portal needs to stay open. Per master one port after another (a
second run on the same master waits behind the first), several masters in parallel. Each port runs the same
`OneDevice.Master.*.Testing` cases as `runTest`, through `TestRunner`; the restore rules are unchanged.

**Plan (YAML)**
```yaml
name: Comtrol all sensors        # required; the plan's id is its slug: comtrol-all-sensors
label: FW 1.4.2                  # optional (firmware version, batch, ...), copied into every run
targets:                         # at least one
  - master: Comtrol              # the agent's master id (GUID) or name (case-insensitive, unique)
    ports: all                   # all = every port with a sensor when the run starts; or [1, 2, 4]
                                 #   (IO-Link ports from 1 as on the setup page; CANopen node-IDs)
    tests: all                   # all = every case without a userAction that fits the sensor; or [SDCI_TC_0149, ...]
schedule:                        # optional (since 0.17.0): the agent starts the plan on its own
  daily: "22:00"                 # 24 h "HH:mm", or a list ["06:00", "22:00"]
  days: [mon, tue, wed, thu, fri]  # optional: mon … sun; left out = every day
  timeZone: Europe/Berlin        # optional: IANA id (Windows ids work too); left out = the agent PC's time zone
notify: [anna@example.com]       # optional (since 0.17.0): who gets the report e-mail of each run (sent by the Portal); at most 20
```
Checked on `savePlan`, `previewRun` and `startRun`; every problem is reported at once as 400
`{ error, errors: [{ path: "targets[0].ports[1]", message, line? }] }`: YAML syntax (with line), unknown keys (with a
"did you mean"), missing or empty values, unknown or ambiguous masters (lists the known ones), ports out of range or not
set up as sensor ports, the same port twice, unknown test ids or ids of the other protocol, cases with a `userAction`
(`SDCI_TC_0318` needs a person at the sensor and never runs from a plan). `previewRun`/`startRun` also check what is
plugged in now: a port without a sensor, a sensor without a device description, or a sensor that changed; `startRun`
then runs nothing. `schedule` and `notify` are checked too: times, days, the time zone, and every address
(`notify[1]: 'x' is not an e-mail address`).

**Schedules (since 0.17.0).** A plan without `schedule` runs only when started. With one, the agent's scheduler starts
it with `startedBy: { kind: "schedule", name: "Mon–Fri 22:00 Europe/Berlin" }`, also with the Portal and the chat
closed. Queue and port locks work as for any run.
- Times are local to the plan's time zone and follow daylight saving: "22:00 Europe/Berlin" is 22:00 in summer and
  winter. A time that does not exist that night (clocks go forward, 02:30) runs at the end of the gap (03:00); a time
  that happens twice (clocks go back) runs once, at the first occurrence.
- A slot is started when the scheduler sees it within 2 minutes. A slot that passed while the agent was off (or the PC
  slept) is **not** run later; it is logged ("missed the slot at …") and recorded as the plan's `lastSlot`.
- If the plan's previous run is still queued or running, the slot is skipped and logged (`lastSlot.outcome: skipped`).
- If the run cannot be queued (no sensor, no device description), the slot is logged as `failed` with the reason.
- A plan saved after a slot's time does not run that slot. Saving or deleting a plan wakes the scheduler.
- `<data>/schedule.json` keeps the last check and the last slot per plan, so missed slots are found after a restart.
- Scheduled runs send no device descriptions: the agent uses its cache. `savePlan` therefore takes `devices` too and
  caches them (the Portal sends them when it saves a scheduled plan).

**Device descriptions.** As with `runTest`, the caller sends the snapshots (`DeviceModel`) with `previewRun`/`startRun`
in `devices: [{ device, descriptorVersion? }]` (`descriptorVersion` = the IODD/EDS version, recorded per sensor). The
agent keeps the newest per protocol/vendor/device in `<data>/devices/`, so later runs need no Portal.

| Method | Request | Response |
|---|---|---|
| `savePlan` | `{ yaml, devices? }` | `{ plan: { id, name, label, targets, savedAt, schedule?, notify, nextRunAt?, lastSlot? }, yaml }`; the same name replaces the plan; `devices` are cached for scheduled runs (since 0.17.0) |
| `listPlans` | none | `{ plans }`; each with `schedule: { daily: ["22:00"], days: ["mon", …] \| null, timeZone, text }`, `notify`, `nextRunAt` (UTC) and `lastSlot: { slot, outcome: started \| skipped \| missed \| failed, runId?, message? }` (since 0.17.0) |
| `getPlan` | `{ id }` (id or name) | `{ plan, yaml }`, 404 when unknown |
| `deletePlan` | `{ id }` | `{ deleted }` (runs keep their own copy) |
| `previewRun` | `{ planId \| yaml, devices? }` | `{ planId, plan, label, estimatedSeconds, canStart, ports: [{ masterId, master, port, sensor?, tests: [{ id, name, writes }], estimatedSeconds, problem?, busy?, needsDevice? }] }`; runs nothing |
| `startRun` | `{ planId \| yaml, devices?, startedBy?: { kind, name? } }` | `{ runId, status: "queued", estimatedSeconds }`; a `yaml` runs as given without being saved |
| `listRuns` | `{ limit?, plan?, status?, uploaded? }` | `{ runs: [{ runId, plan, label, startedBy, status, queuedAt, startedAt, finishedAt, masters, summary, uploadedAt? }] }`, newest first; `uploaded: false` = only runs that are over and not marked uploaded (since 0.16.0) |
| `getRun` | `{ runId }` | the run (`run.json` below) plus `planYaml` (the plan text it used) and `uploadedAt` once marked; while running also `currentMasterId`, `currentPort`, `currentTestId` |
| `cancelRun` | `{ runId }` | `{ cancelled }`: ports not started are cancelled; the running case writes back what it wrote |
| `markUploaded` | `{ runIds }` | `{ marked, unknown, notOver }`: the caller has stored these runs (since 0.16.0). Only runs that are over are marked; the first mark stays, marking again is harmless |

- `startedBy.kind`: `user`, `cli`, `api`, `schedule` or `ci`; missing = `{ kind: "api" }`. The Portal sends the user.
- Estimates: per case the median of earlier runs on the same vendor/device, otherwise 15 s (read-only case) or 60 s
  (case that writes). Masters run in parallel, so the run's estimate is the longest master's.
- Run status: `queued`, `running`, `finished`, `cancelled`, `aborted`. Port status: `queued`, `running`, `finished`,
  `cancelled`, `aborted`, `error` (master offline, sensor gone or changed, port busy; see `error`).
- After an agent restart a run that was queued or running is marked `aborted` (note says why), never resumed. When the
  agent stops normally, the running cases are cancelled first, so they write back what they wrote.

**Files** (data folder `Agent:DataPath`, default the folder of agent.json = `C:\ProgramData\OneDevice\Agent`):
```
agent.json                       gains "agentId" (created at the first start)
plans\<plan id>.yaml             the plan text as saved
devices\<protocol>-<vendor>-<device>.json   cached device descriptions
results\<run id>\                run id = UTC start + 6 hex digits, e.g. 20261208T210512Z-3f9a1c
  plan.yaml                      the exact plan text the run used
  run.json                       the run (below), rewritten while running, final once over
  junit.xml                      written at the end: one <testsuite> per port in one <testsuites>
  devices\*.json                 the device descriptions the run used
uploads\<run id>.json            { uploadedAt }: the run was stored by the Portal (markUploaded, since 0.16.0)
schedule.json                    the scheduler's last check and each plan's last slot (since 0.17.0)
```
`run.json`: `{ schemaVersion: 1, runId, plan, planId, label, notify? (the plan's list when queued, since 0.17.0), startedBy: { kind, name }, status, queuedAt, startedAt,
finishedAt, note, agent: { id, version, machine }, testPackages: { "OneDevice.Master.IoLink.Testing": "3.7.0", ... },
estimatedSeconds, summary: { ports, passed, failed, skipped, portErrors }, targets: [{ master: { id, name, type,
protocol }, ports: [{ port, status, error, testIds, estimatedSeconds, startedAt, finishedAt, sensor: { vendorId,
vendorName, deviceId, productName, serialNumber, firmwareRevision, hardwareRevision, descriptor: { source, version } },
result: TestRunResult }] }] }`. All times UTC. Per test case: verdict, checks, `startedAt`/`finishedAt` (duration).
Append-only: once a run is over its files are written for the last time and made read-only; the agent refuses to change
them. The upload mark is a separate file in `uploads\`, so marking never touches a run.

**Pick-up by the Portal (local mode, since 0.16.0).** The Portal calls `listRuns { uploaded: false }`, stores each run
(`getRun`) in its database and then calls `markUploaded`. Its database key (agent id + run id) keeps a run from being
stored twice, so a Portal that stops between storing and marking just marks it on its next pass. Upload through IoT
Hub comes later and will use the same marks.

**Port locks.** While a run (plan or `runTest`) tests a port, other test runs and writes on it are refused (409 above);
reads work. A plan run holds a port only while it tests that port; it waits up to 30 s for writes going on.

## Alarms (since 0.18.0)
The agent watches its masters and sensors with alarm rules, in plain code (no AI), every second, also while the
Portal is closed. Rules and alarms live in `<data>/alarms/`: `rules/<id>.json`, `defaults.json`, `log/<alarmId>.json`
(one file per alarm, rewritten while it changes), `revision.json` (a counter raised on every alarm change). Agent-level
methods like the plan methods: on every master and on `/api/local/agent/methods/{method}`.

**Rule format** (`schemaVersion` 1). Conditions joined by `match` (`all` = AND, `any` = OR); every condition names its
sensor, so the format already holds rules over several sensors and several agents:
```json
{ "id": "ub6000-distance", "name": "UB6000 distance", "enabled": true, "severity": "warning", "match": "all",
  "conditions": [ { "kind": "threshold",
      "sensor": { "agentId": "…", "masterId": "<agent master GUID>", "master": "Comtrol 1", "port": 5,
                  "vendorId": 1, "deviceId": 3147528, "serial": "40000123", "product": "UB6000", "location": "Hall 2" },
      "value": { "name": "Distance", "bitOffset": 16, "bitLength": 16, "type": "uint", "unit": "mm", "gradient": 1, "offset": 0 },
      "above": 900, "clearBelow": 880, "display": { "above": 900, "clearBelow": 880 }, "for": "PT1M" } ],
  "notify": ["anna@example.com"], "remindAfter": "PT4H", "createdBy": "Rahul", "savedAt": "…" }
```
- `kind`: `offline` (`for`, default 10 s), `threshold` (`above` or `below`, optional hysteresis `clearBelow`/`clearAbove`,
  optional `for`), `deviceEvent` (`types` error/warning/notification, optional `codes`, optional `texts` {"0x5000": "…"} from
  the IODD), `portProblem` (port events 0x1800–0x1813 and port status "portDiag" for 5 s).
- `port` from 1. `value`: where the value sits in the input process data (IODD `bitOffset` from the last octet's lowest
  bit, big-endian), `type` uint/int/float32/bool, and the IODD's unit symbol and scaling (`ProcessDataRefCollection`:
  shown value = raw · `gradient` + `offset`; `gradient` must not be 0). The agent has no IODD: the Portal fills these in.
- Threshold limits: `above`, `below`, `clearBelow`, `clearAbove` are **raw** values; the agent compares the raw value
  with them. `display` holds the limits as the user entered them in the IODD's unit (texts only; without it the texts
  scale the raw limits, a negative gradient turning above into below). Alarms carry `value` (scaled, in `unit`) and
  `rawValue`. A value without unit and scaling in the IODD is shown as "900 (raw)".
- Durations ISO 8601 (`PT10S`); `for` at most 24 h, `remindAfter` at least 5 min (default 4 h).
- Errors come back as 400 `{ errors: [{ path, message }] }` like plan errors.
- **Only single-condition rules run now.** A rule with several conditions is stored and listed with `runnable: false` and
  `problem` "Combined rules come later: …". When they come: conditions all on sensors of the **same agent** are
  evaluated by that agent (same loop, no network in between); conditions on sensors of **different agents** are
  evaluated by the Portal from the agents' alarms and values (an agent stores such a rule but does not check it,
  `problem` "This rule's sensor is on another agent …").

**Default rule** (`defaults.json`): offline + device error events for every sensor the agent has seen, severity error,
can be switched off (`enabled`), with `notify`, `remindAfter` and `except` (sensors left out). A rule of the user for a
sensor replaces the default for the same kind (a deviceEvent rule only when it watches errors and names no codes).

**Detection.**
- Sensor offline: the port does not communicate (no device, lost) for `for`; not within 30 s after the agent started.
- Master offline (rule `master`, kind `masterOffline`, no port): the master session is not connected for 10 s. The
  agent itself being offline is detected by the Portal.
- Threshold: the inputs of every port a rule watches are read in each status round (`ProcessDataReadInputs`), not only
  the streamed port; a value older than 30 s counts as unknown (no change of state).
- Device events: `appears` starts, `disappears` clears; a single-shot event clears 15 min after it was last seen.
- Port problems: port events and the port status, as above.

**Lifecycle.** One alarm per problem (key `rule|kind|master|port[|code]`): `active` → `cleared`. A repeat while active
raises `count` and `lastSeenAt` on the same alarm. `clearReason`: `resolved` (the problem ended), `ruleOff`, `ruleDeleted`.
Acknowledging, reminders and e-mail are the Portal's (the agent has no mail).

**Alarm record:** `alarmId`, `revision`, `ruleId`, `ruleName`, `severity`, `kind`, `key`, `state`, `clearReason`,
`agentId`, `masterId`, `master`, `port`, `sensor`, `title`, `message`, `cause`, `check` (plain words: what happened, likely
cause, first check), `startedAt`, `lastSeenAt`, `clearedAt`, `count`, `value`, `unit`, `rawValue`, `eventCode`, `eventMode`, `notify`,
`remindAfter`.

| Method | Request | Response |
|---|---|---|
| `saveAlarmRule` | `{ rule }` (no id: from the name) | `{ rule: { rule, runnable, problem, text } }`; 400 with errors (also unknown master/port) |
| `listAlarmRules` | `{}` | `{ defaults, defaultsText, rules: [{ rule, runnable, problem, text }] }` |
| `getAlarmRule` | `{ id }` | `{ rule, runnable, problem, text }`, 404 |
| `deleteAlarmRule` | `{ id }` | `{ deleted }`; 400 for `default`; its alarms clear (`ruleDeleted`) |
| `setAlarmRuleEnabled` | `{ id, enabled }` (`default` = the default rule) | the rule; switched off: its alarms clear (`ruleOff`) |
| `getAlarmDefaults` / `saveAlarmDefaults` | `{}` / `{ defaults }` | like `listAlarmRules` |
| `listAlarms` | `{ afterRevision, limit (≤ 500, default 200), active? }` | `{ agentId, revision, alarms, more }`: changes after the cursor, oldest first |
| `getAlarm` | `{ alarmId }` | the alarm, 404 |

The Portal keeps `revision` as its cursor per agent; a `revision` below its cursor means the agent's data folder is new
(read again from 0).

## Local API (HTTP on the agent's localhost address, no cloud)
Off unless `Agent:LocalApi:Enabled` is true. With `Agent:LocalApi:Key` set, every request needs the header `X-OneDevice-Key`. POST bodies must be `application/json` (blocks cross-site requests from browsers). Master id = the agent's master GUID (`masterId`).
| Endpoint | Answer |
|---|---|
| `GET /api/local/masters` | array of reports (same JSON as the twin's `oneDevice` property) |
| `GET /api/local/masters/{id}` | one report, 404 when unknown |
| `POST /api/local/masters/{id}/methods/{method}` | any direct method above, same request and response; `startProcessData`/`stopProcessData` only answer `streaming: true` |
| `POST /api/local/agent/methods/{method}` | the agent-level methods (`savePlan` … `cancelRun`, `markUploaded`, and since 0.18.0 the alarm methods), same request and response (since 0.15.0) |
| `GET /api/local/masters/{id}/stream` | server-sent events: `data: {processData, portEvent or testProgress message}`, always on; ends when the master restarts (reconnect) |

## Registration with the Portal (HTTP, `Cloud:PortalUrl`, https only except localhost)
- `POST /api/claims` → claim ticket `{ claimId, code, claimUrl, expiresAt, pollIntervalSeconds }`; the user confirms on the website.
- `GET /api/claims/{id}` (polled) → pending, expired/unknown, or DPS credentials `{ globalEndpoint, idScope, registrationId, symmetricKey }`.
- Alternative: paste an IoT Hub device connection string on the setup page.

## Dependencies
- NuGet: OneDevice.Master.IoLink 3.7.0, OneDevice.Master.CanOpen 3.7.0 (bring Module, Framework, DeviceDescriptor transitively).
- NuGet: OneDevice.Master.IoLink.Testing 3.7.0, OneDevice.Master.CanOpen.Testing 3.7.0 (all device test cases; checks are reported in order, before the case's result, so `testProgress` messages keep their order).
- NuGet: YamlDotNet 18.1.1 (test plans).

## Open issues
- Plan runs send no progress telemetry or stream messages yet; callers poll `getRun`.
- Results go to the Portal's database only in local mode (the Portal picks them up over /api/local); upload through IoT
  Hub comes with the Azure deployment.
- Schedules know daily times and weekdays only (no intervals, no dates, no cron). The scheduler's outcomes are in the
  log and in `lastSlot`; there is no telemetry for them yet.
- Master type `JsonIntegration` (any IO-Link JSON Integration REST master) always uses the default profile (`/iolink/v2`, no authentication); there is no profile choice yet, so masters that serve only `/iolink/v1` or need authentication are found but not supported.
- A `JsonIntegration` master gets a UID (and can be registered through the Portal) only when it answers EtherNet/IP ListIdentity or reports a 4-digit hex `productId`; the spec's `productId` is free text, so many masters need a connection string instead.
- The local API has no user accounts: anyone on the PC who knows the key can read and write sensors.
- The local `/stream` sends process data only on change, never a `keepAlive` repeat (only the cloud path has one), although local `startProcessData` answers `keepAliveSeconds`.
- README "Cloud contract" table does not mention `startProcessData` / `stopProcessData`, the lease, or `keepAlive`.
- Alarms: only rules with one condition are checked; combined rules (same agent here, across agents in the Portal) come later.
- Alarms: no telemetry or stream message yet; the Portal polls `listAlarms` (local mode only). Alarms through IoT Hub come with the Azure deployment.
- Alarms: the default rule names device events with the standard names (no IODD here); IODD event texts only in rules that carry `texts`.
- Alarms: reading the inputs of watched ports in every status round costs one read per port and round; with many rules on a slow master this lengthens the round.
