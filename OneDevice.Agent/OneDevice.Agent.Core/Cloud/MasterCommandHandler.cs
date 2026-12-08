using System.Text.Json;
using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Plans;
using OneDevice.Agent.Core.Testing;
using OneDevice.Master.CanOpen.Products;
using OneDevice.Master.Testing;

namespace OneDevice.Agent.Core.Cloud;

/// <summary>
///     Executes cloud commands on a master:
///     <list type="bullet">
///         <item>readParameter {port, index, subindex} → {success, data (hex), isduError, error}</item>
///         <item>writeParameter {port, index, subindex, data (hex)} → {success, isduError, error}</item>
///         <item>rescan → <see cref="MasterReport" /> (probes the ports again)</item>
///         <item>getState → <see cref="MasterReport" /></item>
///         <item>getEvents {port, after} → <see cref="EventsResponse" /> (IO-Link Events, communication lost / started)</item>
///         <item>setDataStorage {port, enabled} → {success, error} (master Data Storage on / off for the port)</item>
///         <item>
///             setPortMode {port, mode} → {success, error}: mode operate, preoperate (IO-Link), digitalInput,
///             digitalOutput (SIO) or deactivated
///         </item>
///         <item>
///             startProcessData {leaseSeconds} → <see cref="StreamingStatus" /> (stream process data to the cloud
///             until the lease runs out; call again to renew)
///         </item>
///         <item>stopProcessData → <see cref="StreamingStatus" /></item>
///         <item>
///             sendNmt {port, command} → {success, error} (CANopen masters only): command start, stop,
///             enterPreOperational, resetNode or resetCommunication for node "port"
///         </item>
///         <item>listTests → <see cref="TestCatalogResponse" /> (the device test cases this master's protocol has)</item>
///         <item>
///             runTest {port, testIds, device} → <see cref="RunTestResponse" />: starts a run in the background and
///             answers at once; progress arrives as "testProgress" telemetry, the result with getTestRun. Without
///             testIds every case runs except those that need the user (a UserAction such as a power cycle), which
///             run only when asked for by id
///         </item>
///         <item>getTestRun {runId} → <see cref="TestRunState" /> (kept for an hour after the run)</item>
///         <item>cancelTest {runId} → <see cref="CancelTestResponse" /> (written parameters are still restored)</item>
///     </list>
///     CANopen masters: "port" is the node-ID, readParameter / writeParameter are SDO transfers (errors in abortCode),
///     setPortMode operate / preoperate / deactivated sends NMT start / enter pre-operational / stop.
///     While a test run holds a port (<see cref="PortLocks" />), writeParameter, setDataStorage, setPortMode, sendNmt
///     and runTest on that port answer 409 "port N is busy with … until about …"; reads always work.
///     The agent's plan and run methods (savePlan, startRun, getRun, ...) answer on every master:
///     <see cref="PlanCommandHandler" />.
/// </summary>
public sealed class MasterCommandHandler(
    IMasterSession session,
    string agentVersion,
    Func<Task>? afterRescan = null,
    IProcessDataStreaming? streaming = null,
    TestRunRegistry? tests = null,
    PortLocks? locks = null,
    PlanCommandHandler? plans = null)
    : ICloudCommandHandler
{
    public async Task<CommandResponse> HandleAsync(string method, string payloadJson, CancellationToken ct)
    {
        switch (method.ToLowerInvariant())
        {
            case "readparameter":
            {
                if (!TryParse(payloadJson, out var request, out var error)) return error!;
                if (!TryRange(request!, out error)) return error!;
                var result = await session.ReadAsync(request!.Port, (ushort)request.Index, (byte)request.Subindex, ct)
                    .ConfigureAwait(false);
                return CommandResponse.Ok(ParameterResponse.From(result));
            }
            case "writeparameter":
            {
                if (!TryParse(payloadJson, out var request, out var error)) return error!;
                if (!TryRange(request!, out error)) return error!;
                byte[] data;
                try
                {
                    data = Convert.FromHexString(request!.Data ?? "");
                }
                catch (FormatException)
                {
                    return CommandResponse.Error(400, "data must be a hex string, e.g. \"0A1B\"");
                }

                if (data.Length == 0) return CommandResponse.Error(400, "data is required");
                if (Busy(request.Port, out var write) is { } busy) return busy;
                using var _ = write;
                var result = await session.WriteAsync(request.Port, (ushort)request.Index, (byte)request.Subindex, data,
                    ct).ConfigureAwait(false);
                return CommandResponse.Ok(ParameterResponse.From(result));
            }
            case "rescan":
                await session.ProbePortsAsync(ct).ConfigureAwait(false);
                if (afterRescan != null) await afterRescan().ConfigureAwait(false);
                return CommandResponse.Ok(MasterReport.From(session, agentVersion, locks));
            case "getstate":
                return CommandResponse.Ok(MasterReport.From(session, agentVersion, locks));
            case "getevents":
            {
                if (!TryParse<EventsRequest>(payloadJson, out var request, out var error)) return error!;
                return CommandResponse.Ok(new EventsResponse(session.Events.LastSequence,
                    session.IsCommunicating(request!.Port), session.SensorStatus(request.Port),
                    session.IsDataStorageEnabled(request.Port), session.Events.After(request.After, request.Port)));
            }
            case "setdatastorage":
            {
                if (!TryParse<DataStorageRequest>(payloadJson, out var request, out var error)) return error!;
                if (Busy(request!.Port, out var write) is { } busy) return busy;
                using var _ = write;
                var result = await session.SetDataStorageAsync(request!.Port, request.Enabled, ct).ConfigureAwait(false);
                return CommandResponse.Ok(ParameterResponse.From(result));
            }
            case "setportmode":
            {
                if (!TryParse<PortModeRequest>(payloadJson, out var request, out var error)) return error!;
                if (!Enum.IsDefined(request!.Mode)) return CommandResponse.Error(400, "Unknown mode");
                if (Busy(request.Port, out var write) is { } busy) return busy;
                using var _ = write;
                var result = await session.SetPortModeAsync(request.Port, request.Mode, ct).ConfigureAwait(false);
                return CommandResponse.Ok(ParameterResponse.From(result));
            }
            case "sendnmt":
            {
                if (session is not CanOpenSession canOpen)
                    return CommandResponse.Error(400, "sendNmt is only available on CANopen masters");
                if (!TryParse<NmtRequest>(payloadJson, out var request, out var error)) return error!;
                if (!Enum.IsDefined(request!.Command)) return CommandResponse.Error(400, "Unknown command");
                if (Busy(request.Port, out var write) is { } busy) return busy;
                using var _ = write;
                var command = request.Command switch
                {
                    NmtRequestCommand.Start => NmtCommand.Start,
                    NmtRequestCommand.Stop => NmtCommand.Stop,
                    NmtRequestCommand.EnterPreOperational => NmtCommand.EnterPreOperational,
                    NmtRequestCommand.ResetNode => NmtCommand.ResetNode,
                    _ => NmtCommand.ResetCommunication
                };
                var result = await canOpen.SendNmtAsync(request.Port, command, ct).ConfigureAwait(false);
                return CommandResponse.Ok(ParameterResponse.From(result));
            }
            case "startprocessdata":
            {
                if (streaming == null) return CommandResponse.Error(501, "Process data streaming is not available");
                var request = new StartProcessDataRequest(null);
                if (!string.IsNullOrWhiteSpace(payloadJson) && payloadJson.Trim() != "null" &&
                    !TryParse(payloadJson, out request, out var error))
                    return error!;
                if (request!.LeaseSeconds is < 1) return CommandResponse.Error(400, "leaseSeconds must be positive");
                var lease = request.LeaseSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : (TimeSpan?)null;
                return CommandResponse.Ok(streaming.StartStreaming(lease));
            }
            case "stopprocessdata":
                return streaming == null
                    ? CommandResponse.Error(501, "Process data streaming is not available")
                    : CommandResponse.Ok(streaming.StopStreaming());
            case "listtests":
                return CommandResponse.Ok(new TestCatalogResponse(ProtocolName,
                    TestRunRegistry.Catalog(session.Type.Protocol)));
            case "runtest":
            {
                if (tests == null) return CommandResponse.Error(501, "Device testing is not available");
                if (!TryParse<RunTestRequest>(payloadJson, out var request, out var error)) return error!;
                if (request!.Device is not { } device) return CommandResponse.Error(400, "device is required");
                if (device.Protocol != ProtocolName)
                    return CommandResponse.Error(400, $"device must be a {ProtocolName} device");
                var available = TestRunRegistry.Available(session.Type.Protocol);
                var wanted = request.TestIds is { Count: > 0 } ids
                    ? available.Where(t => ids.Contains(t.Id, StringComparer.OrdinalIgnoreCase)).ToList()
                    : available.Where(t => t.UserAction == null).ToList(); // "all" runs unattended: no power cycle
                if (request.TestIds is { Count: > 0 } asked &&
                    asked.FirstOrDefault(id => wanted.All(t => !string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)))
                        is { } unknown)
                    return CommandResponse.Error(400, $"Unknown test case '{unknown}'");
                if (!tests.TryStart(session, request.Port, wanted, device, out var started, out var reason))
                    return CommandResponse.Error(409, reason!);
                return CommandResponse.Ok(new RunTestResponse(started!.RunId, started.TestIds));
            }
            case "gettestrun":
            {
                if (tests == null) return CommandResponse.Error(501, "Device testing is not available");
                if (!TryParse<TestRunRequest>(payloadJson, out var request, out var error)) return error!;
                return tests.Get(request!.RunId) is { } state
                    ? CommandResponse.Ok(state)
                    : CommandResponse.Error(404, $"Unknown test run '{request.RunId}'");
            }
            case "canceltest":
            {
                if (tests == null) return CommandResponse.Error(501, "Device testing is not available");
                if (!TryParse<TestRunRequest>(payloadJson, out var request, out var error)) return error!;
                return CommandResponse.Ok(new CancelTestResponse(tests.Cancel(request!.RunId)));
            }
            default:
                return plans != null && PlanCommandHandler.Handles(method)
                    ? await plans.HandleAsync(method, payloadJson, ct).ConfigureAwait(false)
                    : CommandResponse.Error(404, $"Unknown method '{method}'");
        }
    }

    /// <summary>409 when a test run holds the port; otherwise the write is counted until <paramref name="write" /> is disposed.</summary>
    private CommandResponse? Busy(int port, out IDisposable? write)
    {
        write = null;
        if (locks == null) return null;
        write = locks.TryBeginWrite(session.Configuration.Id.ToString(), port, out var holder);
        return write == null
            ? CommandResponse.Error(409, PortLocks.BusyMessage(PortLocks.DisplayPort(session.Type.Protocol, port), holder!))
            : null;
    }

    /// <summary>The protocol name the test cases use ("ioLink" or "canOpen").</summary>
    private string ProtocolName => session.Type.Protocol == MasterProtocol.CanOpen
        ? TestProtocols.CanOpen
        : TestProtocols.IoLink;

    private static bool TryParse(string json, out ParameterRequest? request, out CommandResponse? error) =>
        TryParse<ParameterRequest>(json, out request, out error);

    private static bool TryParse<T>(string json, out T? request, out CommandResponse? error) where T : class
    {
        try
        {
            request = JsonSerializer.Deserialize<T>(json, CloudJson.Options);
            error = request == null ? CommandResponse.Error(400, "Request body is missing") : null;
            return request != null;
        }
        catch (JsonException ex)
        {
            request = null;
            error = CommandResponse.Error(400, $"Invalid request: {ex.Message}");
            return false;
        }
    }

    private static bool TryRange(ParameterRequest request, out CommandResponse? error)
    {
        error = request switch
        {
            { Index: < 0 or > 65535 } => CommandResponse.Error(400, "index must be 0..65535"),
            { Subindex: < 0 or > 255 } => CommandResponse.Error(400, "subindex must be 0..255"),
            _ => null
        };
        return error == null;
    }
}
