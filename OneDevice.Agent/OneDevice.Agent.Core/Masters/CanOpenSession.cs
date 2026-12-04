using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Master.CanOpen.Products;
using ConnectionError = OneDevice.Module.Definition.ConnectionError;

namespace OneDevice.Agent.Core.Masters;

/// <summary>
///     Drives a CANopen master (CAN adapter) on the HAL level, without an EDS: the configured "ports" are node-IDs.
///     Connects the adapter, reads each node's identity (0x1018 ...) and TPDO mapping, streams the TPDO data of the
///     first node found, tracks NMT states (heartbeat) and EMCY messages, and gives raw SDO access by index.
/// </summary>
/// <remarks>
///     Nothing is written to a node unless a caller asks for it (<see cref="WriteAsync" />, <see cref="SetPortModeAsync" />):
///     the TPDO mapping is only read, and the NMT state is never changed by the agent itself. PDOs flow while a node is
///     NMT operational.
/// </remarks>
public sealed class CanOpenSession : IMasterSession
{
    /// <summary>Largest value written in one SDO transfer.</summary>
    public const int MaxWriteBytes = 4096;

    private readonly ICanOpenMasterHAL _hal;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly LatestValueThrottle<ProcessDataSample> _throttle;
    private readonly object _stateLock = new();
    private Dictionary<int, PortStatus> _ports;
    private readonly Dictionary<int, (CanOpenIdentity? Identity, TpdoMapping Mapping, int? HeartbeatMs)> _nodes = new();
    private readonly Dictionary<int, PortMode> _commandedModes = new();
    private int? _streamingNode;
    private ProcessDataSample? _latest;
    private int _reprobeRunning;

    public CanOpenSession(MasterConfiguration configuration, MasterTypeInfo type, ICanOpenMasterHAL hal,
        ILogger? logger = null, TimeProvider? time = null)
    {
        Configuration = configuration;
        Type = type;
        _hal = hal;
        _logger = logger ?? NullLogger.Instance;
        _time = time ?? TimeProvider.System;
        _ports = ConfiguredNodes().ToDictionary(p => p, p => new PortStatus(p, PortState.NotProbed));
        _throttle = new LatestValueThrottle<ProcessDataSample>(
            TimeSpan.FromSeconds(Math.Max(1, configuration.TelemetryIntervalSeconds)),
            sample => ProcessDataChanged?.Invoke(this, sample), time);
        _hal.AttachToProcessDataEvent(OnHalData);
    }

    public MasterConfiguration Configuration { get; }
    public MasterTypeInfo Type { get; }
    public bool IsConnected { get; private set; }
    public string? LastError { get; private set; }
    public TimeSpan MasterLostAfter => TimeSpan.FromSeconds(10);
    public ProcessDataSample? LatestProcessData => Volatile.Read(ref _latest);
    public PortEventLog Events { get; } = new();

    public IReadOnlyList<PortStatus> Ports
    {
        get
        {
            lock (_stateLock) return _ports.Values.OrderBy(p => p.Port).ToList();
        }
    }

    public event EventHandler<ProcessDataSample>? ProcessDataChanged;
    public event EventHandler? StateChanged;

    /// <summary>No IO-Link sensor status on CANopen.</summary>
    public uint? SensorStatus(int port) => null;

    /// <summary>True while the node sends heartbeats, false after it stopped; null when it never sent one.</summary>
    public bool? IsCommunicating(int port) =>
        _hal.LastHeartbeat(port) == null ? null : _hal.GetNmtState(port) != NmtState.Unknown;

    /// <summary>IO-Link port status: none on CANopen (the NMT state is in <see cref="GetCanOpenInfo" />).</summary>
    public PortStatusInfo? GetPortStatusInfo(int port) => null;

    /// <summary>
    ///     The node's NMT state as a port mode: operational = <see cref="PortMode.Operate" />, pre-operational =
    ///     <see cref="PortMode.Preoperate" />, stopped = <see cref="PortMode.Deactivated" />. Without heartbeat the mode
    ///     last set by the agent, otherwise pre-operational (where CANopen nodes start).
    /// </summary>
    public PortMode GetPortMode(int port) => _hal.GetNmtState(port) switch
    {
        NmtState.Operational => PortMode.Operate,
        NmtState.PreOperational or NmtState.Initializing => PortMode.Preoperate,
        NmtState.Stopped => PortMode.Deactivated,
        _ => CommandedMode(port) ?? PortMode.Preoperate
    };

    private PortMode? CommandedMode(int port)
    {
        lock (_stateLock) return _commandedModes.TryGetValue(port, out var mode) ? mode : null;
    }

    /// <summary>Data Storage is an IO-Link function.</summary>
    public bool IsDataStorageEnabled(int port) => false;

    public CanOpenNodeInfo? GetCanOpenInfo(int port)
    {
        (CanOpenIdentity? Identity, TpdoMapping Mapping, int? HeartbeatMs) node;
        lock (_stateLock)
            if (!_nodes.TryGetValue(port, out node))
                node = (null, TpdoMapping.None, null);
        var id = node.Identity;
        return new CanOpenNodeInfo(NmtStateName(_hal.GetNmtState(port)), id?.VendorId, id?.ProductCode,
            id?.RevisionNumber, id?.SerialNumber, id?.DeviceType,
            node.Mapping.Entries.Select(e => new TpdoObject(e.Pdo, e.Index, e.Subindex, e.BitLength, e.BitOffset)).ToList(),
            node.HeartbeatMs);
    }

    internal static string NmtStateName(NmtState state) => state switch
    {
        NmtState.Operational => "operational",
        NmtState.PreOperational => "preOperational",
        NmtState.Stopped => "stopped",
        NmtState.Initializing => "initializing",
        _ => "unknown"
    };

    public void ReportUnavailable(string error)
    {
        if (LastError == error) return;
        LastError = error;
        _logger.LogWarning("{Error}", error);
        RaiseStateChanged();
    }

    // ---------------------------------------------------------------- connection

    public async Task<bool> ConnectAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsConnected) return true;
            var result = await Task.Run(() => _hal.Open(Configuration.Connection, Type.CreateConnectionValidator()), ct)
                .ConfigureAwait(false);
            IsConnected = result == ConnectionError.NoError;
            LastError = IsConnected ? null : $"Cannot open {Type.DisplayName} on {Configuration.Connection}: {result}";
            if (!IsConnected) _logger.LogWarning("{Error}", LastError);
            else
            {
                _logger.LogInformation("Connected to {Type} on {Connection}", Type.DisplayName, Configuration.Connection);
                // Always running: heartbeats and EMCY of every node are events, TPDOs of the streamed node process data.
                _hal.StartProcessDataAnnouncer();
            }
        }
        finally
        {
            _gate.Release();
        }

        RaiseStateChanged();
        return IsConnected;
    }

    /// <summary>
    ///     Reads every configured node's identity and TPDO mapping (SDO reads only) and streams the process data of the
    ///     first node that answers.
    /// </summary>
    public async Task<IReadOnlyList<PortStatus>> ProbePortsAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsConnected) throw new InvalidOperationException("Master not connected");
            var results = new Dictionary<int, PortStatus>();
            foreach (var node in ConfiguredNodes())
            {
                ct.ThrowIfCancellationRequested();
                results[node] = await Task.Run(() => ProbeNode(node), ct).ConfigureAwait(false);
            }

            lock (_stateLock) _ports = results;
            _streamingNode = results.Values.Where(p => p.State == PortState.SensorFound).Select(p => (int?)p.Port)
                .FirstOrDefault();
            if (_streamingNode is { } streamed) _hal.SensorPortNumber = streamed;
        }
        finally
        {
            _gate.Release();
        }

        RaiseStateChanged();
        return Ports;
    }

    private PortStatus ProbeNode(int node)
    {
        try
        {
            _hal.SensorPortNumber = node;
            var identity = _hal.ReadIdentity(out var error);
            if (identity == null)
            {
                lock (_stateLock) _nodes.Remove(node);
                return new PortStatus(node, PortState.Empty, Error: $"Node {node}: {error.Describe()}");
            }

            var mapping = _hal.ReadTpdoMapping();
            // 0 = the node sends no heartbeat: its NMT state is then unknown (read only, never changed by the agent).
            var heartbeat = _hal.SdoUpload(0x1017, 0);
            int? heartbeatMs = heartbeat is { Success: true, Data.Length: >= 2 } ? heartbeat.Data[0] | heartbeat.Data[1] << 8 : null;
            if (heartbeatMs == 0)
                _logger.LogInformation("Node {Node}: producer heartbeat time (0x1017) is 0: the node sends no heartbeat", node);
            lock (_stateLock) _nodes[node] = (identity, mapping, heartbeatMs);
            _logger.LogInformation(
                "Node {Node}: vendor 0x{Vendor:X8}, product 0x{Product:X8}, {Name}, {Tpdos} TPDO(s) with {Bytes} bytes",
                node, identity.VendorId, identity.ProductCode, identity.DeviceName, mapping.Valid.Count(), mapping.ByteLength);
            return new PortStatus(node, PortState.SensorFound, ToSensorIdentity(identity, mapping));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Probing node {Node} failed", node);
            return new PortStatus(node, PortState.Error, Error: ex.Message);
        }
    }

    /// <summary>
    ///     Identity in the shape the cloud contract uses for every protocol: vendor-ID and product code as
    ///     <see cref="SensorIdentity.VendorId" /> / <see cref="SensorIdentity.DeviceId" /> (32-bit values, reinterpreted).
    /// </summary>
    internal static SensorIdentity ToSensorIdentity(CanOpenIdentity identity, TpdoMapping mapping) => new()
    {
        VendorId = unchecked((int)identity.VendorId),
        DeviceId = unchecked((int)identity.ProductCode),
        IoLinkRevision = "",
        ProcessDataInBits = mapping.Entries.Sum(e => e.BitLength),
        ProductName = identity.DeviceName,
        SerialNumber = identity.SerialNumber?.ToString(),
        HardwareRevision = identity.HardwareVersion,
        FirmwareRevision = identity.SoftwareVersion
    };

    // ---------------------------------------------------------------- parameters (SDO)

    public Task<IsduResult> ReadAsync(int port, ushort index, byte subindex, CancellationToken ct = default) =>
        OnNodeAsync(port, () => FromSdo(_hal.SdoUpload(index, subindex)), ct);

    public Task<IsduResult> WriteAsync(int port, ushort index, byte subindex, byte[] data, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length is 0 or > MaxWriteBytes)
            return Task.FromResult(IsduResult.Failed($"Write data must be 1..{MaxWriteBytes} bytes"));
        return OnNodeAsync(port, () =>
        {
            var result = _hal.SdoDownload(index, subindex, data);
            _logger.LogInformation("Write node {Node} 0x{Index:X4}.{Subindex} ({Length} bytes): {Status}", port, index,
                subindex, data.Length, result.Describe());
            return FromSdo(result);
        }, ct);
    }

    private static IsduResult FromSdo(SdoResult result) =>
        new(result.Success, result.Success ? result.Data : [], 0, 0, result.Describe())
        {
            AbortCode = result.Success ? null : result.AbortCode
        };

    /// <summary>Runs <paramref name="action" /> with <paramref name="node" /> selected, then selects the streamed node again.</summary>
    private async Task<IsduResult> OnNodeAsync(int node, Func<IsduResult> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsConnected) return IsduResult.Failed("Master not connected");
            if (!IsConfiguredNode(node)) return IsduResult.Failed($"Node {node} is not configured");
            return await Task.Run(() =>
            {
                _hal.SensorPortNumber = node;
                try
                {
                    return action();
                }
                finally
                {
                    if (_streamingNode is { } streamed) _hal.SensorPortNumber = streamed;
                }
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     Node-IDs answering on this master's bus (read-only scan, ~7 s). Uses this connection, so it does not compete
    ///     with a second client on the same adapter.
    /// </summary>
    public async Task<IReadOnlyList<int>> ScanNodesAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsConnected) throw new InvalidOperationException("The CAN adapter is not connected.");
            return await Task.Run(() =>
            {
                try
                {
                    return _hal.ScanNodes(TimeSpan.FromMilliseconds(50), cancellationToken: ct);
                }
                finally
                {
                    if (_streamingNode is { } streamed) _hal.SensorPortNumber = streamed;
                }
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<IsduResult> SetDataStorageAsync(int port, bool enabled, CancellationToken ct = default) =>
        Task.FromResult(IsduResult.Failed("Data Storage is an IO-Link function; CANopen nodes have none."));

    /// <summary>
    ///     NMT command for the node: <see cref="PortMode.Operate" /> = start (operational, PDOs flow),
    ///     <see cref="PortMode.Preoperate" /> = enter pre-operational, <see cref="PortMode.Deactivated" /> = stop. Digital
    ///     input / output do not exist on CANopen.
    /// </summary>
    public async Task<IsduResult> SetPortModeAsync(int port, PortMode mode, CancellationToken ct = default)
    {
        NmtCommand command;
        switch (mode)
        {
            case PortMode.Operate:
                command = NmtCommand.Start;
                break;
            case PortMode.Preoperate:
                command = NmtCommand.EnterPreOperational;
                break;
            case PortMode.Deactivated:
                command = NmtCommand.Stop;
                break;
            default:
                return IsduResult.Failed($"{mode} does not exist on CANopen (operate, preoperate or deactivated = stopped)");
        }

        var result = await SendNmtAsync(port, command, ct).ConfigureAwait(false);
        if (result.Success)
            lock (_stateLock) _commandedModes[port] = mode;
        return result;
    }

    /// <summary>Sends an NMT command to a configured node (also reset node / reset communication).</summary>
    public async Task<IsduResult> SendNmtAsync(int port, NmtCommand command, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        bool sent;
        try
        {
            if (!IsConnected) return IsduResult.Failed("Master not connected");
            if (!IsConfiguredNode(port)) return IsduResult.Failed($"Node {port} is not configured");
            sent = await Task.Run(() => _hal.SendNmt(command, port), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        _logger.LogInformation("Node {Node}: NMT {Command}: {Result}", port, command, sent ? "sent" : "not sent");
        RaiseStateChanged();
        return sent
            ? new IsduResult(true, [], 0, 0, $"NMT {command} sent")
            : IsduResult.Failed($"NMT {command} could not be sent on the CAN bus");
    }

    // ---------------------------------------------------------------- disconnect

    public async Task DisconnectAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsConnected) return;
            await Task.Run(() =>
            {
                _hal.StopProcessDataAnnouncer();
                _hal.Close(); // nodes keep their NMT state: the agent does not stop them
            }).ConfigureAwait(false);
            IsConnected = false;
            ResetNodeState();
        }
        finally
        {
            _gate.Release();
        }

        RaiseStateChanged();
    }

    /// <summary>The adapter is gone (unplugged): closes it, so the runtime opens it again when it is back.</summary>
    public async Task MarkLostAsync(string reason)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsConnected) return;
            _logger.LogWarning("{Type} on {Connection}: {Reason}", Type.DisplayName, Configuration.Connection, reason);
            try
            {
                _hal.StopProcessDataAnnouncer();
                _hal.Close();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Closing the lost adapter");
            }

            IsConnected = false;
            LastError = reason;
            ResetNodeState();
        }
        finally
        {
            _gate.Release();
        }

        RaiseStateChanged();
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _throttle.Dispose();
        _gate.Dispose();
        (_hal as IDisposable)?.Dispose();
    }

    private void ResetNodeState()
    {
        lock (_stateLock)
        {
            _ports = ConfiguredNodes().ToDictionary(p => p, p => new PortStatus(p, PortState.NotProbed));
            _nodes.Clear();
        }

        _streamingNode = null;
    }

    // ---------------------------------------------------------------- HAL samples

    private void OnHalData(object sender, CanOpenDataHAL e)
    {
        switch (e.Kind)
        {
            case CanOpenSampleKind.ProcessData when e.ChannelNumber == _streamingNode && e.ProcessData.Length > 0:
                var sample = new ProcessDataSample(e.ChannelNumber, (byte[])e.ProcessData.Clone(), null,
                    new DateTimeOffset(e.TimeStamp.ToUniversalTime(), TimeSpan.Zero));
                Volatile.Write(ref _latest, sample);
                _throttle.Post(sample);
                break;
            case CanOpenSampleKind.Emergency when IsConfiguredNode(e.ChannelNumber):
                var emcy = Events.Add(e.ChannelNumber, _time.GetUtcNow(), PortEventKind.Emergency, e.EmergencyCode,
                    sensorStatus: e.ErrorRegister);
                _logger.LogInformation("Node {Node}: EMCY 0x{Code:X4}, error register 0x{Register:X2} (#{Sequence})",
                    e.ChannelNumber, e.EmergencyCode, e.ErrorRegister, emcy.Sequence);
                break;
            case CanOpenSampleKind.NmtStateChanged when IsConfiguredNode(e.ChannelNumber):
                OnNmtStateChanged(e);
                break;
        }
    }

    private void OnNmtStateChanged(CanOpenDataHAL e)
    {
        var node = e.ChannelNumber;
        _logger.LogInformation("Node {Node}: NMT {Previous} -> {State}{Detail}", node, e.PreviousNmtState, e.NmtState,
            e.BootUp ? " (boot-up)" : e.HeartbeatLost ? " (heartbeat lost)" : "");
        if (e.HeartbeatLost)
            Events.Add(node, _time.GetUtcNow(), PortEventKind.CommunicationLost);
        else if (e.BootUp || e.PreviousNmtState == NmtState.Unknown)
            Events.Add(node, _time.GetUtcNow(), PortEventKind.CommunicationStarted);
        RaiseStateChanged();

        // A node that (re)booted, or that answers for the first time, is read again: its mapping may have changed.
        PortState? state;
        lock (_stateLock) state = _ports.TryGetValue(node, out var p) ? p.State : null;
        if ((e.BootUp || state != PortState.SensorFound) && !e.HeartbeatLost && IsConnected &&
            Interlocked.Exchange(ref _reprobeRunning, 1) == 0)
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); // let the node start up
                    if (IsConnected) await ProbePortsAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Probing after NMT change");
                }
                finally
                {
                    Volatile.Write(ref _reprobeRunning, 0);
                }
            });
    }

    // ---------------------------------------------------------------- helpers

    private IEnumerable<int> ConfiguredNodes() =>
        Configuration.SensorPorts.Where(p => p is >= 1 and <= CanOpenMaster.MaxNodeId).Distinct().OrderBy(p => p);

    private bool IsConfiguredNode(int node) => ConfiguredNodes().Contains(node);

    private void RaiseStateChanged()
    {
        try
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "StateChanged handler threw");
        }
    }
}
