using System.Text.Json;
using System.Text.Json.Serialization;
using OneDevice.Agent.Core.Masters;

namespace OneDevice.Agent.Core.Cloud;

/// <summary>JSON contracts between agent and cloud (camelCase). Independent of the cloud provider.</summary>
public static class CloudJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
}

/// <summary>Telemetry: one process-data sample. Raw bytes; the cloud decodes them with the IODD.</summary>
public sealed record ProcessDataMessage(
    string MasterId,
    string MasterName,
    int Port,
    int? VendorId,
    int? DeviceId,
    DateTimeOffset Timestamp,
    string PdIn,
    bool? PdValid)
{
    /// <summary>
    ///     True when the value did not change and is sent again only to show the stream is alive (timestamp = time of
    ///     sending). Omitted for regular samples.
    /// </summary>
    public bool? KeepAlive { get; init; }

    public string MessageType => "processData";
    public int SchemaVersion => 1;

    /// <summary>Message for a sample of <paramref name="session" />, with the identity of the sensor on its port.</summary>
    public static ProcessDataMessage From(IMasterSession session, ProcessDataSample sample)
    {
        var sensor = session.Ports.FirstOrDefault(p => p.Port == sample.Port)?.Sensor;
        return new ProcessDataMessage(session.Configuration.Id.ToString(), session.Configuration.Name, sample.Port,
            sensor?.VendorId, sensor?.DeviceId, sample.Timestamp, sample.DataHex, sample.IsValid);
    }
}

/// <summary>
///     Telemetry: one port event (IO-Link Event or communication lost / started), pushed as it happens while process
///     data is streamed. <see cref="Sequence" /> restarts with the agent; the cloud uses it with the timestamp to drop
///     duplicates of the same event read through getEvents.
/// </summary>
public sealed record PortEventMessage(
    string MasterId,
    int Port,
    long Sequence,
    DateTimeOffset Timestamp,
    PortEventKind Kind,
    int Code,
    int Mode,
    int Type,
    int Instance,
    bool LocalGenerated,
    uint SensorStatus)
{
    public string MessageType => "portEvent";
    public int SchemaVersion => 1;

    public static PortEventMessage From(string masterId, PortEvent e) => new(masterId, e.Port, e.Sequence, e.Timestamp,
        e.Kind, e.Code, e.Mode, e.Type, e.Instance, e.LocalGenerated, e.SensorStatus);
}

/// <summary>Reported state of a master (device twin "reported" properties).</summary>
public sealed record MasterReport(
    string MasterId,
    string Name,
    string MasterType,
    string MasterTypeName,
    int PortCount,
    bool Connected,
    string AgentVersion,
    IReadOnlyDictionary<string, PortReport> Ports,
    MasterProtocol Protocol = MasterProtocol.IoLink)
{
    public int SchemaVersion => 1;

    /// <summary>
    ///     State of a master. Protocol "ioLink": ports 0.. of the master. Protocol "canOpen": the "ports" are CANopen
    ///     node-IDs ("port5" = node 5), each with <see cref="PortReport.CanOpen" />.
    /// </summary>
    /// <param name="locks">The agent's port locks: a port held by a test run reports <see cref="PortReport.Busy" />.</param>
    public static MasterReport From(IMasterSession session, string agentVersion, PortLocks? locks = null) => new(
        session.Configuration.Id.ToString(),
        session.Configuration.Name,
        session.Type.Key,
        session.Type.DisplayName,
        session.Type.PortCount,
        session.IsConnected,
        agentVersion,
        // Twin property names may not contain '.', '$' or spaces: "port0", "port1", ...
        session.Ports.ToDictionary(p => $"port{p.Port}", p => PortReport.From(p, session.GetPortStatusInfo(p.Port),
            session.GetPortMode(p.Port)) with
        {
            CanOpen = session.GetCanOpenInfo(p.Port),
            Busy = locks?.Holder(session.Configuration.Id.ToString(), p.Port) is { } h ? PortBusy.From(h) : null
        }),
        session.Type.Protocol);
}

/// <param name="State">What the agent found when it probed the port (sensor identity read or not).</param>
/// <param name="Status">
///     IO-Link port status read continuously from the master (OPERATE, PREOPERATE, NO_DEVICE, DI, DO, ...); null
///     while not known. Always written (also null): the twin is patched, so an omitted value would keep the old one.
/// </param>
/// <param name="Mode">Mode the port is set to (setPortMode): operate, preoperate, digitalInput, digitalOutput, deactivated.</param>
public sealed record PortReport(
    int Port,
    PortState State,
    PortMode Mode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    PortStatusInfo? Status,
    string? Error,
    int? VendorId,
    int? DeviceId,
    string? IoLinkRevision,
    int? PdInBits,
    string? VendorName,
    string? ProductName,
    string? ProductId,
    string? ProductText,
    string? SerialNumber,
    string? HardwareRevision,
    string? FirmwareRevision,
    string? ApplicationSpecificTag)
{
    /// <summary>
    ///     CANopen node: NMT state, identity (0x1018) and TPDO mapping; null for IO-Link. For CANopen,
    ///     <see cref="VendorId" /> / <see cref="DeviceId" /> carry vendor-ID and product code as 32-bit values.
    /// </summary>
    public CanOpenNodeInfo? CanOpen { get; init; }

    /// <summary>
    ///     A test run holds the port: writes and other test runs are refused until it is done; reads work. Null when
    ///     the port is free. Always written (also null), so the patched twin drops it when the port is free again.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public PortBusy? Busy { get; init; }

    public static PortReport From(PortStatus p, PortStatusInfo? status = null, PortMode mode = PortMode.Operate) => new(
        p.Port, p.State, mode, status, p.Error,
        p.Sensor?.VendorId, p.Sensor?.DeviceId, p.Sensor?.IoLinkRevision, p.Sensor?.ProcessDataInBits,
        p.Sensor?.VendorName, p.Sensor?.ProductName, p.Sensor?.ProductId, p.Sensor?.ProductText,
        p.Sensor?.SerialNumber, p.Sensor?.HardwareRevision, p.Sensor?.FirmwareRevision,
        p.Sensor?.ApplicationSpecificTag);
}

/// <summary>Who holds a port: a plan run ("run") or a single test run ("test"), and the estimated end.</summary>
public sealed record PortBusy(PortHolderKind Kind, string RunId, string? By, string? Plan, DateTimeOffset Until)
{
    public static PortBusy From(PortHolder h) => new(h.Kind, h.RunId, h.By, h.Plan, h.Until);
}

/// <summary>Request of the direct methods readParameter / writeParameter.</summary>
public sealed record ParameterRequest(int Port, int Index, int Subindex = 0, string? Data = null);

/// <summary>Response of readParameter / writeParameter.</summary>
/// <param name="IsduError">IO-Link ISDU error (e.g. 0x8023); 0 for CANopen.</param>
/// <param name="AbortCode">CANopen SDO abort code (e.g. 0x06010002 "attempt to write a read only object"); null for IO-Link.</param>
public sealed record ParameterResponse(bool Success, string? Data, int IsduError, string? Error, uint? AbortCode = null)
{
    public static ParameterResponse From(IsduResult r) =>
        new(r.Success, r.Success && r.Data.Length > 0 ? r.DataHex : null, r.IsduError, r.ErrorText, r.AbortCode);
}

/// <summary>NMT commands of the direct method sendNmt (CANopen masters).</summary>
public enum NmtRequestCommand
{
    Start,
    Stop,
    EnterPreOperational,
    ResetNode,
    ResetCommunication
}

/// <summary>Request of the direct method sendNmt: an NMT command for one node.</summary>
public sealed record NmtRequest(int Port, NmtRequestCommand Command);

/// <summary>Request of the direct method getEvents: events of a port after a sequence number.</summary>
public sealed record EventsRequest(int Port, long After = 0);

/// <summary>Response of getEvents: events plus the current communication state of the port.</summary>
public sealed record EventsResponse(
    long LastSequence,
    bool? Communicating,
    uint? SensorStatus,
    bool DataStorageEnabled,
    IReadOnlyList<PortEvent> Events);

/// <summary>Request of the direct method setPortMode.</summary>
public sealed record PortModeRequest(int Port, PortMode Mode);

/// <summary>Request of the direct method setDataStorage.</summary>
public sealed record DataStorageRequest(int Port, bool Enabled);

/// <summary>Result of a cloud command: HTTP-like status and a JSON payload.</summary>
public sealed record CommandResponse(int Status, string Json)
{
    public static CommandResponse Ok(object payload) => new(200, JsonSerializer.Serialize(payload, CloudJson.Options));

    public static CommandResponse Error(int status, string message) =>
        new(status, JsonSerializer.Serialize(new { error = message }, CloudJson.Options));
}

/// <summary>startProcessData request: lease in seconds (10..600, default 60). Renew before it runs out.</summary>
public sealed record StartProcessDataRequest(int? LeaseSeconds);

/// <summary>Answer of startProcessData / stopProcessData.</summary>
/// <param name="Streaming">Process data is sent to the cloud.</param>
/// <param name="ExpiresAt">Streaming stops at this time unless renewed.</param>
/// <param name="IntervalSeconds">At most one message per this interval (on change).</param>
/// <param name="KeepAliveSeconds">An unchanged value is sent again after this time.</param>
public sealed record StreamingStatus(bool Streaming, DateTimeOffset? ExpiresAt, int IntervalSeconds, int KeepAliveSeconds);

/// <summary>Switches process-data streaming to the cloud on (with a lease) and off.</summary>
public interface IProcessDataStreaming
{
    StreamingStatus StartStreaming(TimeSpan? lease);
    StreamingStatus StopStreaming();
}
