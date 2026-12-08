# OneDevice Agent

The agent that runs on the customer's PC and connects IO-Link masters to the OneDevice cloud
(Azure IoT Hub) – comparable to a LoRaWAN gateway.

```
IO-Link sensor ─ IO-Link master ─USB─ OneDevice Agent ─MQTT/TLS─▶ Azure IoT Hub ─▶ OneDevice website
                                      (Windows service,
                                       setup page on localhost)
```

## What it does

1. **Setup page** on `http://localhost:5080` (only reachable from this PC):
   detected COM ports (known masters are recognised by their USB id), master type, ports in use, master name,
   cloud credentials.
2. **Identifies the sensors** on the configured ports without an IODD: direct parameter page (Vendor ID, Device ID,
   IO-Link revision, process-data length) and the standard parameters (vendor/product name, product id, serial
   number, hardware/firmware revision, application-specific tag).
3. **Sends process data** to the cloud: raw bytes, only on change, at most once per second (configurable).
   The cloud decodes them with the IODD (DeviceDescriptor).
4. **Answers cloud commands** (IoT Hub direct methods) – see below.
5. Reconnects automatically after the master is unplugged or the network is down.

Each master is one IoT Hub device. Supported masters: TMG IO-Link USB Master V2, Comtrol IO-Link Master
(Ethernet), Lift Ethernet IO-Link Master, any Ethernet master with the IO-Link JSON Integration REST API
(`/iolink/v2`, found by the network scan), and CANopen devices on an Ixxat USB-to-CAN adapter (one master per adapter; its "ports" are the
CANopen node-IDs, cloud id `can-<usb vid>-<usb pid>-<adapter serial>`).

## Cloud contract (Azure IoT Hub)

| | Name | Payload |
|---|---|---|
| Telemetry | property `messageType=processData` | `{ masterId, masterName, port, vendorId, deviceId, timestamp, pdIn (hex), pdValid, schemaVersion }` |
| Device twin (reported) | `oneDevice` | master name/type/port count, `connected` (master reachable: false within seconds after it is unplugged or stops answering), agent version, `ports.portN` = probe state + sensor identity + `mode` (set with the direct method `setPortMode {port, mode}`: `operate`, `preoperate`, `digitalInput`, `digitalOutput`, `deactivated`) + `status` (IO-Link port status: `operate`, `preoperate`, `noDevice`, `portDiag`, `deactivated`, `digitalInput`, `digitalOutput`, or null) |
| Direct method | `readParameter` | `{ port, index, subindex }` → `{ success, data (hex), isduError, error }` |
| Direct method | `writeParameter` | `{ port, index, subindex, data (hex) }` → `{ success, isduError, error }` |
| Direct method | `rescan` | – → reported state after probing the ports again |
| Direct method | `getState` | – → reported state |
| Direct method | `getEvents` | `{ port, after }` → `{ lastSequence, communicating, sensorStatus, dataStorageEnabled, events }`: IO-Link Events (mode / type normalized to 1–3) and communication lost / started of the port, numbered |
| Direct method | `setDataStorage` | `{ port, enabled }` → `{ success, isduError, error }`: master Data Storage on / off for the port (reset tests need it off) |
| Direct method | `setPortMode` | `{ port, mode }` → `{ success, isduError, error }`: port to IO-Link `operate` / `preoperate`, SIO `digitalInput` / `digitalOutput`, or `deactivated` (kept until the agent restarts) |

| Direct method | `sendNmt` | CANopen only: `{ port, command }` → `{ success, error }`: NMT `start`, `stop`, `enterPreOperational`, `resetNode` or `resetCommunication` for node `port` |
| Direct method | `listTests` | – → `{ protocol, tests: [{ id, name, purpose, reference, writes, userAction }] }`: the device test cases this agent can run (IO-Link Test Specification 10.032, CiA 301) |
| Direct method | `runTest` | `{ port, testIds, device }` → `{ runId, testIds }`: runs the cases on the port in the background (without `testIds`: every case except those with a `userAction`, such as back-to-box). `device` is the device description (from the IODD or EDS) that the caller sends with the request, so the agent needs no IODD file. Progress arrives as telemetry `testProgress`; one run per port |
| Direct method | `getTestRun` | `{ runId }` → the run with its results (kept for an hour) |
| Direct method | `cancelTest` | `{ runId }` → `{ cancelled }`: the run stops; a test case that had written parameters still writes them back |
| Telemetry | property `messageType=testProgress` | `{ masterId, runId, port, testId, check, caseResult, done, status, result, schemaVersion }`: one message per finished check, one per finished test case, and a last one with the whole result |

| Direct methods | `savePlan`, `listPlans`, `getPlan`, `deletePlan`, `previewRun`, `startRun`, `listRuns`, `getRun`, `cancelRun`, `markUploaded` | test plans and runs (below); answered on any of the agent's masters and on `/api/local/agent/methods/{method}` |

Ports are 0-based in the protocol and shown 1-based on the setup page. ISDU errors are reported as e.g.
`0x8030` "Parameter value out of range".

### CANopen masters (`protocol: "canOpen"`)

- **Ports are node-IDs** (1..127): `ports.port5` is node 5. Only configured nodes are reported.
- **Identity**: `vendorId` / `deviceId` carry vendor-ID and product code (object 0x1018 sub 1 / 2, 32 bits) and
  `ports.portN.canOpen` adds `nmtState` (`operational`, `preOperational`, `stopped`, `initializing`, `unknown` =
  no heartbeat), `vendorId`, `productCode`, `revisionNumber`, `serialNumber`, `deviceType` and `tpdoMapping`.
- **Parameters**: `readParameter` / `writeParameter` are SDO transfers (expedited or segmented). A failed transfer
  has `isduError` 0 and the SDO abort code in `abortCode`, e.g. `0x06010002` "attempt to write a read only object".
- **Process data**: TPDOs are configurable per device, so the agent never assumes a layout. It reads the node's
  current TPDO mapping (0x1800.. / 0x1A00..) without changing it, reports it as `tpdoMapping`
  (`{ tpdo, index, subindex, bitLength, bitOffset }`) and sends `pdIn` = all valid TPDOs concatenated. The website
  decodes the mapped objects with the EDS data types. PDOs only flow while the node is NMT operational; the agent
  never changes a node's NMT state by itself.
- **Port mode** = NMT state: `operate` = operational (NMT start), `preoperate` = pre-operational, `deactivated` =
  stopped (NMT stop). Data Storage and digital I/O do not exist on CANopen.
- **Events** (`getEvents`, `portEvent`): EMCY messages as kind `emergency` (code = EMCY error code, sensorStatus =
  error register 0x1001); heartbeat lost / boot-up as `communicationLost` / `communicationStarted`.

### Test plans and runs

A test plan (YAML) names masters, ports and test cases:

```yaml
name: Comtrol all sensors
label: FW 1.4.2          # optional
targets:
  - master: Comtrol      # master name or id
    ports: all           # or [1, 2]: ports from 1 as on the setup page; CANopen node-IDs
    tests: all           # or [SDCI_TC_0149, SDCI_TC_0152]
schedule:                # optional: the agent starts the plan on its own
  daily: "22:00"         # or ["06:00", "22:00"]
  days: [mon, tue, wed, thu, fri]   # optional, default every day
  timeZone: Europe/Berlin           # optional, default the PC's time zone
notify: [anna@example.com]          # optional: the Portal e-mails the report of each run
```

A scheduled plan runs at its local time, also across daylight-saving changes, with the Portal and chat closed. A time
missed while the agent was off is not run later (it is logged), and a time is skipped while the plan's previous run
still goes. The e-mail is sent by the Portal from its own account (see the Portal's README, "E-mail").

The agent checks the plan (unknown masters, ports or test ids are reported before anything runs), and runs it from its
own queue: the website or chat that started it may be closed. One port after another per master, masters in
parallel. While a port is tested, writes and other tests on it are refused ("port 2 is busy with run … until about
21:14 UTC"); reads work. Results are kept in `%ProgramData%\OneDevice\Agent\results\<run id>\` (`plan.yaml`,
`run.json`, `junit.xml`); plans in `...\plans`. A run that was going on when the agent restarted is marked aborted, not
resumed. The Portal (local mode) picks up every finished run, also runs that finished while it was closed, stores it in
its database and then marks it uploaded (`...\uploads\<run id>.json`; the run's own files stay unchanged). Details:
[docs/API.md](docs/API.md).

### Alarms (Monitor)

The agent watches its masters and sensors all the time, also with the Portal closed, and raises an alarm when a rule
fires: a sensor or master is offline, a measured value is above or below a limit for a while (with a clear value as
hysteresis), the sensor reports an error or warning event, or the port has a problem (short circuit, wrong sensor).
A default rule watches every sensor for offline and device errors; it can be switched off. Rules are made in the
Portal (Alarm rules page, or by asking Ondi) and kept in `%ProgramData%\OneDevice\Agent\alarms\`, with the alarm log.
One problem is one alarm, however often it repeats; it ends by itself when the problem is gone. The Portal shows the
alarms, sends the e-mails and lets people acknowledge them. Details: [docs/API.md](docs/API.md), "Alarms".

## Cloud authentication

* **Device connection string** (Phase 1): register the master as a device in IoT Hub and paste its connection string.
* **Device Provisioning Service** (Phase 2): ID scope, registration ID and symmetric key; DPS assigns the hub.

Keys are stored encrypted with Windows DPAPI (machine scope) in `%ProgramData%\OneDevice\Agent\agent.json`.

## Install

1. Download `OneDevice.Agent-<version>-win-x64.zip` from the GitHub release and extract it
   (self-contained: no .NET installation needed).
2. In an administrator PowerShell: `.\Install-Agent.ps1` – installs the Windows service `OneDeviceAgent`
   and opens the setup page.

**Upgrading from OneDevice Master Client** (the agent's previous name): run the new `Install-Agent.ps1` as usual.
It removes the old `OneDeviceMasterClient` service and `%ProgramFiles%\OneDevice\MasterClient`, and moves
configuration and logs from `%ProgramData%\OneDevice\MasterClient` to `%ProgramData%\OneDevice\Agent` (the agent
does the same on start in console mode). Stored keys stay valid; masters do not have to be registered again.

Logs: `%ProgramData%\OneDevice\Agent\logs`. Remove with `.\Uninstall-Agent.ps1 [-RemoveData]`.

## Develop

```
dotnet test OneDevice.Agent/OneDevice.Agent.slnx
dotnet run --project OneDevice.Agent/OneDevice.Agent.Service   # console mode, page on localhost:5080
```

Set `Agent__ConfigPath` to use a different configuration file, `Agent__DataPath` for another folder for plans and
results. Built on the NuGet packages
`OneDevice.Master.IoLink` (TMG HAL) and `DeviceDescriptor.*`.
