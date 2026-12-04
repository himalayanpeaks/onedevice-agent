using System.Text.Json;
using OneDevice.Agent.Core.Masters;
using OneDevice.Master.CanOpen.Products;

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
///     </list>
///     CANopen masters: "port" is the node-ID, readParameter / writeParameter are SDO transfers (errors in abortCode),
///     setPortMode operate / preoperate / deactivated sends NMT start / enter pre-operational / stop.
/// </summary>
public sealed class MasterCommandHandler(
    IMasterSession session,
    string agentVersion,
    Func<Task>? afterRescan = null,
    IProcessDataStreaming? streaming = null)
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
                var result = await session.WriteAsync(request.Port, (ushort)request.Index, (byte)request.Subindex, data,
                    ct).ConfigureAwait(false);
                return CommandResponse.Ok(ParameterResponse.From(result));
            }
            case "rescan":
                await session.ProbePortsAsync(ct).ConfigureAwait(false);
                if (afterRescan != null) await afterRescan().ConfigureAwait(false);
                return CommandResponse.Ok(MasterReport.From(session, agentVersion));
            case "getstate":
                return CommandResponse.Ok(MasterReport.From(session, agentVersion));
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
                var result = await session.SetDataStorageAsync(request!.Port, request.Enabled, ct).ConfigureAwait(false);
                return CommandResponse.Ok(ParameterResponse.From(result));
            }
            case "setportmode":
            {
                if (!TryParse<PortModeRequest>(payloadJson, out var request, out var error)) return error!;
                if (!Enum.IsDefined(request!.Mode)) return CommandResponse.Error(400, "Unknown mode");
                var result = await session.SetPortModeAsync(request.Port, request.Mode, ct).ConfigureAwait(false);
                return CommandResponse.Ok(ParameterResponse.From(result));
            }
            case "sendnmt":
            {
                if (session is not CanOpenSession canOpen)
                    return CommandResponse.Error(400, "sendNmt is only available on CANopen masters");
                if (!TryParse<NmtRequest>(payloadJson, out var request, out var error)) return error!;
                if (!Enum.IsDefined(request!.Command)) return CommandResponse.Error(400, "Unknown command");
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
            default:
                return CommandResponse.Error(404, $"Unknown method '{method}'");
        }
    }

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
