using OneDevice.Agent.Core.Configuration;

namespace OneDevice.Agent.Core.Masters;

/// <summary>
///     One master as the runtime, the cloud commands and the local page see it, whatever its protocol: an IO-Link master
///     (<see cref="MasterSession" />, ports) or a CANopen master (<see cref="CanOpenSession" />, node-IDs as ports).
/// </summary>
public interface IMasterSession : IAsyncDisposable
{
    MasterConfiguration Configuration { get; }
    MasterTypeInfo Type { get; }
    bool IsConnected { get; }
    string? LastError { get; }

    /// <summary>A connected master that answers nothing for this long is taken as gone.</summary>
    TimeSpan MasterLostAfter { get; }

    /// <summary>Latest process data (not throttled), for the local page.</summary>
    ProcessDataSample? LatestProcessData { get; }

    IReadOnlyList<PortStatus> Ports { get; }

    /// <summary>Events and communication changes of the ports (latest 500).</summary>
    PortEventLog Events { get; }

    uint? SensorStatus(int port);
    bool? IsCommunicating(int port);
    PortStatusInfo? GetPortStatusInfo(int port);
    PortMode GetPortMode(int port);
    bool IsDataStorageEnabled(int port);

    /// <summary>CANopen details of a node (NMT state, identity, TPDO mapping); null for IO-Link masters.</summary>
    CanOpenNodeInfo? GetCanOpenInfo(int port) => null;

    /// <summary>
    ///     Latest input process data of a port, whatever port is streamed (for alarm rules); null when none was seen.
    ///     Only IO-Link masters keep it.
    /// </summary>
    ProcessDataSample? LatestInputs(int port) => null;

    /// <summary>
    ///     Ports whose input process data is read in every status round (alarm rules on their values), also when no
    ///     process data is streamed. Replaces the previous set.
    /// </summary>
    void WatchInputs(IReadOnlyCollection<int> ports)
    {
    }

    /// <summary>Process data changed (at most once per telemetry interval).</summary>
    event EventHandler<ProcessDataSample>? ProcessDataChanged;

    /// <summary>Connection, ports or identities changed.</summary>
    event EventHandler? StateChanged;

    /// <summary>The master cannot be connected right now (e.g. not plugged in); shown on the local page.</summary>
    void ReportUnavailable(string error);

    Task<bool> ConnectAsync(CancellationToken ct = default);
    Task<IReadOnlyList<PortStatus>> ProbePortsAsync(CancellationToken ct = default);
    Task<IsduResult> ReadAsync(int port, ushort index, byte subindex, CancellationToken ct = default);
    Task<IsduResult> WriteAsync(int port, ushort index, byte subindex, byte[] data, CancellationToken ct = default);
    Task<IsduResult> SetDataStorageAsync(int port, bool enabled, CancellationToken ct = default);
    Task<IsduResult> SetPortModeAsync(int port, PortMode mode, CancellationToken ct = default);
    Task DisconnectAsync();
    Task MarkLostAsync(string reason);
}

/// <summary>One object a node maps into a TPDO (index, subindex, size and position in the process data).</summary>
public sealed record TpdoObject(int Tpdo, int Index, int Subindex, int BitLength, int BitOffset);

/// <summary>CANopen details of one node, reported next to the port report.</summary>
/// <param name="NmtState">operational, preOperational, stopped, initializing or unknown (no heartbeat).</param>
/// <param name="VendorId">Object 0x1018 sub 1.</param>
/// <param name="ProductCode">Object 0x1018 sub 2.</param>
/// <param name="TpdoMapping">The node's current TPDO mapping (read, never written): how process data is laid out.</param>
/// <param name="HeartbeatTimeMs">
///     Producer heartbeat time (0x1017) read from the node; 0 = the node sends no heartbeat, so its NMT state cannot be
///     seen. Null when it could not be read.
/// </param>
public sealed record CanOpenNodeInfo(
    string NmtState,
    uint? VendorId,
    uint? ProductCode,
    uint? RevisionNumber,
    uint? SerialNumber,
    uint? DeviceType,
    IReadOnlyList<TpdoObject> TpdoMapping,
    int? HeartbeatTimeMs = null);
