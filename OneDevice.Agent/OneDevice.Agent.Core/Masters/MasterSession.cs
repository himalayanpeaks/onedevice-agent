using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OneDevice.Framework.Libs.Validator;
using OneDevice.Master.IoLink.Products;
using OneDevice.Agent.Core.Configuration;
using static OneDevice.Master.IoLink.Products.Definition;

namespace OneDevice.Agent.Core.Masters;

public enum PortState
{
    NotProbed,
    Empty,
    SensorFound,
    Error
}

/// <summary>State of one master port.</summary>
public sealed record PortStatus(int Port, PortState State, SensorIdentity? Sensor = null, string? Error = null);

/// <summary>One process-data sample as sent to the cloud.</summary>
public sealed record ProcessDataSample(int Port, byte[] Data, bool? IsValid, DateTimeOffset Timestamp)
{
    public string DataHex => Convert.ToHexString(Data);
}

/// <summary>
///     Drives one IO-Link master on the HAL level, without an IODD: connect, probe ports, read sensor identity,
///     stream process data (on change, throttled), and raw parameter (ISDU) access by index.
/// </summary>
/// <remarks>
///     All master operations are serialized. Process data is polled by the HAL; this class forwards it at most once
///     per <see cref="MasterConfiguration.TelemetryIntervalSeconds" />. Masters with one shared PD channel (TMG USB V2)
///     stream the first port that has a sensor.
/// </remarks>
public sealed class MasterSession : IMasterSession
{
    private readonly IMasterHAL _hal;

    /// <summary>
    ///     The same HAL when it talks over the network (Ethernet masters): its calls are awaited, and cancelling the
    ///     token ends a request to a master that stopped answering. Null for USB masters, whose blocking driver calls
    ///     run on a thread-pool thread (<see cref="RunHal{T}" />).
    /// </summary>
    private readonly IMasterHALAsync? _asyncHal;

    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly LatestValueThrottle<ProcessDataSample> _throttle;
    private readonly object _stateLock = new();
    private Dictionary<int, PortStatus> _ports;
    private int? _streamingPort;
    private ProcessDataSample? _latest;
    private readonly TimeProvider _time;
    private readonly Dictionary<int, bool?> _communicating = new();
    private readonly Dictionary<int, uint> _sensorStatus = new();
    private readonly Dictionary<int, PortStatusInfo> _portStatus = new();
    private DateTimeOffset? _unansweredSince;
    private readonly HashSet<int> _dataStorageDisabled = [];
    private readonly Dictionary<int, PortMode> _portModes = new();
    private readonly Dictionary<int, ProcessDataSample> _inputs = new();
    private HashSet<int> _watched = [];
    private CancellationTokenSource? _monitorCts;
    private Task? _monitor;

    /// <summary>How often the communication state of the ports is read (IOL_GetSensorStatus) on a USB master.</summary>
    public static readonly TimeSpan MonitorInterval = MasterCatalog.TmgUsbV2.StatusPollInterval;

    /// <summary>
    ///     A connected master that answers none of the status reads for this long is taken as gone (unplugged, switched
    ///     off, network down): the session closes it and the runtime connects it again when it is back.
    /// </summary>
    public TimeSpan MasterLostAfter => Type.IsEthernet ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(3);

    public MasterSession(MasterConfiguration configuration, MasterTypeInfo type, IMasterHAL hal,
        ILogger? logger = null, TimeProvider? time = null)
    {
        Configuration = configuration;
        Type = type;
        _hal = hal;
        _asyncHal = hal as IMasterHALAsync;
        _logger = logger ?? NullLogger.Instance;
        _time = time ?? TimeProvider.System;
        _ports = ConfiguredPorts().ToDictionary(p => p, p => new PortStatus(p, PortState.NotProbed));
        _throttle = new LatestValueThrottle<ProcessDataSample>(
            TimeSpan.FromSeconds(Math.Max(1, configuration.TelemetryIntervalSeconds)),
            sample => ProcessDataChanged?.Invoke(this, sample), time);
        _hal.AttachToProcessDataEvent(OnHalProcessData);
    }

    public MasterConfiguration Configuration { get; }
    public MasterTypeInfo Type { get; }
    public bool IsConnected { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>Latest process data (not throttled), for the local page.</summary>
    public ProcessDataSample? LatestProcessData => Volatile.Read(ref _latest);

    public IReadOnlyList<PortStatus> Ports
    {
        get
        {
            lock (_stateLock) return _ports.Values.OrderBy(p => p.Port).ToList();
        }
    }

    /// <summary>IO-Link Events and communication changes of the ports (latest 500).</summary>
    public PortEventLog Events { get; } = new();

    /// <summary>Last sensor status bits read from the master per port (IOL_GetSensorStatus), if any.</summary>
    public uint? SensorStatus(int port)
    {
        lock (_stateLock) return _sensorStatus.TryGetValue(port, out var s) ? s : null;
    }

    /// <summary>Communicating (PREOPERATE / OPERATE) per port, null while unknown.</summary>
    public bool? IsCommunicating(int port)
    {
        lock (_stateLock) return _communicating.GetValueOrDefault(port);
    }

    /// <summary>IO-Link port status (OPERATE, NO_DEVICE, DI, ...) as last read from the master, null while unknown.</summary>
    public PortStatusInfo? GetPortStatusInfo(int port)
    {
        lock (_stateLock) return _portStatus.TryGetValue(port, out var s) ? s : null;
    }

    /// <summary>Mode the port is set to (IO-Link OPERATE unless changed from the cloud or the local page).</summary>
    public PortMode GetPortMode(int port)
    {
        lock (_stateLock) return _portModes.GetValueOrDefault(port, PortMode.Operate);
    }

    /// <summary>Latest input process data of a port (streamed, polled by the HAL, or read for a watched port).</summary>
    public ProcessDataSample? LatestInputs(int port)
    {
        lock (_stateLock) return _inputs.GetValueOrDefault(port);
    }

    /// <summary>Ports whose inputs the status loop reads in every round (alarm rules on their values).</summary>
    public void WatchInputs(IReadOnlyCollection<int> ports)
    {
        lock (_stateLock) _watched = ports.ToHashSet();
    }

    private void RecordInputs(ProcessDataSample sample)
    {
        lock (_stateLock) _inputs[sample.Port] = sample;
    }

    /// <summary>Reads the selected port's input process data (the status loop selected it just before).</summary>
    private void ReadWatchedInputs(int port)
    {
        try
        {
            var buffer = new byte[32];
            var result = _hal.ProcessDataReadInputs(ref buffer, out var length, out _);
            if (result != t_eInternal_Return_Codes.RETURN_OK || buffer == null || length == 0 || length > buffer.Length) return;
            RecordInputs(new ProcessDataSample(port, buffer[..(int)length], null, _time.GetUtcNow()));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Reading the inputs of port {Port} failed", port);
        }
    }

    /// <summary>Data Storage of the master for this port (on by default).</summary>
    public bool IsDataStorageEnabled(int port)
    {
        lock (_stateLock) return !_dataStorageDisabled.Contains(port);
    }

    /// <summary>Process data changed (at most once per telemetry interval).</summary>
    public event EventHandler<ProcessDataSample>? ProcessDataChanged;

    /// <summary>Connection, ports or identities changed.</summary>
    public event EventHandler? StateChanged;

    /// <summary>The master cannot be connected right now (e.g. not plugged in); shown on the local page.</summary>
    public void ReportUnavailable(string error)
    {
        if (LastError == error) return;
        LastError = error;
        _logger.LogWarning("{Error}", error);
        RaiseStateChanged();
    }

    public async Task<bool> ConnectAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsConnected) return true;
            var validator = Type.CreateConnectionValidator();
            var result = _asyncHal != null
                ? await _asyncHal.OpenAsync(Configuration.Connection, validator, ct).ConfigureAwait(false)
                : await Task.Run(() => _hal.Open(Configuration.Connection, validator), ct).ConfigureAwait(false);
            IsConnected = result == OneDevice.Module.Definition.ConnectionError.NoError;
            LastError = IsConnected ? null : $"Cannot open {Type.DisplayName} on {Configuration.Connection}: {result}";
            if (!IsConnected) _logger.LogWarning("{Error}", LastError);
            else
            {
                _logger.LogInformation("Connected to {Type} on {Connection}", Type.DisplayName, Configuration.Connection);
                _unansweredSince = null;
                StartMonitor();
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
    ///     Switches every configured port to IO-Link operate mode and reads the sensor identity. Starts process-data
    ///     streaming for the first port with a sensor.
    /// </summary>
    public async Task<IReadOnlyList<PortStatus>> ProbePortsAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureConnected();
            _hal.StopProcessDataAnnouncer();
            var results = new Dictionary<int, PortStatus>();
            foreach (var port in ConfiguredPorts())
            {
                ct.ThrowIfCancellationRequested();
                results[port] = await RunHal(() => ProbePortAsync(port, ct), ct).ConfigureAwait(false);
            }

            lock (_stateLock) _ports = results;
            StartStreamingPort();
        }
        finally
        {
            _gate.Release();
        }

        RaiseStateChanged();
        return Ports;
    }

    public async Task<IsduResult> ReadAsync(int port, ushort index, byte subindex, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsConnected) return IsduResult.Failed("Master not connected");
            if (!IsConfiguredPort(port)) return IsduResult.Failed($"Port {port} is not configured");
            return await RunHal(async () =>
            {
                SelectPort(port);
                try
                {
                    return await ReadIsduAsync(index, subindex, ct).ConfigureAwait(false);
                }
                finally
                {
                    RestoreStreamingPort();
                }
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IsduResult> WriteAsync(int port, ushort index, byte subindex, byte[] data,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsConnected) return IsduResult.Failed("Master not connected");
            if (!IsConfiguredPort(port)) return IsduResult.Failed($"Port {port} is not configured");
            if (data.Length is 0 or > 232) return IsduResult.Failed("Write data must be 1..232 bytes");
            return await RunHal(async () =>
            {
                SelectPort(port);
                t_eInternal_Return_Codes status;
                byte errorCode, additionalCode;
                try
                {
                    if (_asyncHal != null)
                    {
                        var r = await _asyncHal.WriteRecordAsync(index, subindex, data, ct).ConfigureAwait(false);
                        (status, errorCode, additionalCode) = (r.Status, r.ErrorCode, r.AdditionalCode);
                    }
                    else status = _hal.WriteRecord(index, subindex, data, out errorCode, out additionalCode);
                }
                finally
                {
                    RestoreStreamingPort();
                }
                var ok = status == t_eInternal_Return_Codes.RETURN_OK && errorCode == 0;
                _logger.LogInformation("Write port {Port} index {Index}.{Subindex} ({Length} bytes): {Status}",
                    port, index, subindex, data.Length, ok ? "OK" : $"{status} 0x{errorCode:X2}{additionalCode:X2}");
                return new IsduResult(ok, [], errorCode, additionalCode, status.ToString());
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     Switches the master's Data Storage for a port on or off (port configuration; the port restarts communication).
    ///     The IO-Link Test Specification requires Data Storage off for reset tests.
    /// </summary>
    public async Task<IsduResult> SetDataStorageAsync(int port, bool enabled, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsConnected) return IsduResult.Failed("Master not connected");
            if (!IsConfiguredPort(port)) return IsduResult.Failed($"Port {port} is not configured");
            lock (_stateLock)
            {
                if (enabled) _dataStorageDisabled.Remove(port);
                else _dataStorageDisabled.Add(port);
            }

            var status = await RunHal(async () =>
            {
                // A port in SIO mode or switched off has no Data Storage: the setting applies when it is IO-Link again.
                if (!GetPortMode(port).IsIoLink()) return t_eInternal_Return_Codes.RETURN_OK;
                SelectPort(port);
                try
                {
                    return await ApplyPortModeAsync(port, ct).ConfigureAwait(false);
                }
                finally
                {
                    RestoreStreamingPort();
                }
            }, ct).ConfigureAwait(false);
            var ok = status == t_eInternal_Return_Codes.RETURN_OK;
            _logger.LogInformation("Port {Port}: master Data Storage {State}: {Status}", port,
                enabled ? "enabled" : "disabled", status);
            return ok
                ? new IsduResult(true, [], 0, 0, status.ToString())
                : IsduResult.Failed($"Port configuration failed: {status}");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     Switches a port to IO-Link OPERATE / PREOPERATE, digital input or output (SIO) or off. A port switched to
    ///     IO-Link is probed again (identity), and process data is streamed from the first port in OPERATE. The mode is
    ///     kept for reconnects of the master; the agent starts every port in OPERATE.
    /// </summary>
    public async Task<IsduResult> SetPortModeAsync(int port, PortMode mode, CancellationToken ct = default)
    {
        IsduResult result;
        PortMode before;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsConnected) return IsduResult.Failed("Master not connected");
            if (!IsConfiguredPort(port)) return IsduResult.Failed($"Port {port} is not configured");
            lock (_stateLock)
            {
                before = _portModes.GetValueOrDefault(port, PortMode.Operate);
                _portModes[port] = mode;
            }

            t_eInternal_Return_Codes status;
            try
            {
                status = await RunHal(async () =>
                {
                    _hal.StopProcessDataAnnouncer();
                    SelectPort(port);
                    try
                    {
                        return await ApplyPortModeAsync(port, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Back to the previous mode before streaming restarts: it streams ports in OPERATE.
                        lock (_stateLock) _portModes[port] = before;
                        throw;
                    }
                    finally
                    {
                        StartStreamingPort();
                    }
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Also when cancelled before the HAL call started.
                lock (_stateLock) _portModes[port] = before;
                throw;
            }
            var ok = status == t_eInternal_Return_Codes.RETURN_OK;
            if (!ok)
                lock (_stateLock) _portModes[port] = before;
            _logger.LogInformation("Port {Port}: mode {Mode}: {Status}", port, mode, status);
            result = ok
                ? new IsduResult(true, [], 0, 0, status.ToString())
                : IsduResult.Failed($"The master did not accept mode {mode}: {status}");
        }
        finally
        {
            _gate.Release();
        }

        RaiseStateChanged();
        // Back to IO-Link: read the identity (the Device may have been exchanged meanwhile).
        if (result.Success && mode.IsIoLink() && !before.IsIoLink())
            await ProbePortsAsync(ct).ConfigureAwait(false);
        return result;
    }

    public async Task DisconnectAsync()
    {
        await StopMonitorAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsConnected) return;
            await Task.Run(() =>
            {
                _hal.StopProcessDataAnnouncer();
                try
                {
                    // An Ethernet master keeps its port configuration and may be shared with a PLC: leave its ports
                    // in IO-Link mode instead of switching them to digital input.
                    if (!Type.IsEthernet) _hal.DisconnectSensorFromMaster();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Switching port back failed");
                }

                _hal.Close();
            }).ConfigureAwait(false);
            IsConnected = false;
            ResetPortState();
        }
        finally
        {
            _gate.Release();
        }

        RaiseStateChanged();
    }

    /// <summary>
    ///     The master is gone (e.g. its USB device disappeared): closes it without talking to it, so the runtime connects
    ///     it again when it is back. Reported to the cloud as not connected.
    /// </summary>
    public async Task MarkLostAsync(string reason)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsConnected) return;
            LoseConnection(reason);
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
    }

    // ---- internals (called with _gate held) ----

    private void ResetPortState()
    {
        lock (_stateLock)
        {
            _ports = ConfiguredPorts().ToDictionary(p => p, p => new PortStatus(p, PortState.NotProbed));
            _communicating.Clear();
            _sensorStatus.Clear();
            _portStatus.Clear();
        }
    }

    /// <summary>Closes a master that no longer answers. Also called from the communication monitor itself.</summary>
    private void LoseConnection(string reason)
    {
        _logger.LogWarning("{Type} on {Connection}: {Reason}", Type.DisplayName, Configuration.Connection, reason);
        _monitorCts?.Cancel(); // the monitor stops by itself; a new one starts with the next connection
        _monitorCts = null;
        _monitor = null;
        _streamingPort = null;
        try
        {
            _hal.StopProcessDataAnnouncer();
            _hal.Close();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Closing the lost master");
        }

        IsConnected = false;
        LastError = reason;
        _unansweredSince = null;
        ResetPortState();
    }

    /// <summary>
    ///     Runs a HAL operation written with the async helpers below. With an async HAL it is awaited directly (the
    ///     network calls are awaited and cancellable). With a sync HAL the helpers block, so the operation runs on a
    ///     thread-pool thread, as one unit.
    /// </summary>
    private Task<T> RunHal<T>(Func<Task<T>> operation, CancellationToken ct) =>
        _asyncHal != null ? operation() : Task.Run(operation, ct);

    /// <summary>A cancellation the caller asked for (not a timeout or error inside the HAL).</summary>
    private static bool IsCancellation(Exception ex, CancellationToken ct) =>
        ex is OperationCanceledException && ct.IsCancellationRequested;

    private async Task<PortStatus> ProbePortAsync(int port, CancellationToken ct)
    {
        try
        {
            _hal.SensorPortNumber = port;
            var portMode = GetPortMode(port);
            var mode = await ApplyPortModeAsync(port, ct).ConfigureAwait(false);
            if (mode != t_eInternal_Return_Codes.RETURN_OK)
                return new PortStatus(port, PortState.Error, Error: $"Port could not be switched to {portMode}: {mode}");
            // Digital I/O or switched off: no IO-Link communication, so no identity to read.
            if (!portMode.IsIoLink()) return new PortStatus(port, PortState.Empty);

            var page = await ReadIsduAsync(StandardIndex.DirectParameterPage1, 0, ct).ConfigureAwait(false);
            if (!page.Success)
                return new PortStatus(port, PortState.Empty, Error: page.ErrorText);

            var identity = SensorIdentity.FromDirectParameterPage(page.Data);
            if (identity == null)
                return new PortStatus(port, PortState.Error, Error: "Invalid direct parameter page");

            identity = identity with
            {
                VendorName = await ReadTextAsync(StandardIndex.VendorName, ct).ConfigureAwait(false),
                VendorText = await ReadTextAsync(StandardIndex.VendorText, ct).ConfigureAwait(false),
                ProductName = await ReadTextAsync(StandardIndex.ProductName, ct).ConfigureAwait(false),
                ProductId = await ReadTextAsync(StandardIndex.ProductId, ct).ConfigureAwait(false),
                ProductText = await ReadTextAsync(StandardIndex.ProductText, ct).ConfigureAwait(false),
                SerialNumber = await ReadTextAsync(StandardIndex.SerialNumber, ct).ConfigureAwait(false),
                HardwareRevision = await ReadTextAsync(StandardIndex.HardwareRevision, ct).ConfigureAwait(false),
                FirmwareRevision = await ReadTextAsync(StandardIndex.FirmwareRevision, ct).ConfigureAwait(false),
                ApplicationSpecificTag = await ReadTextAsync(StandardIndex.ApplicationSpecificTag, ct).ConfigureAwait(false)
            };
            _logger.LogInformation("Port {Port}: {Vendor} {Product} (vendor {VendorId}, device {DeviceId})",
                port, identity.VendorName, identity.ProductName, identity.VendorId, identity.DeviceId);
            return new PortStatus(port, PortState.SensorFound, identity);
        }
        catch (Exception ex) when (!IsCancellation(ex, ct))
        {
            _logger.LogWarning(ex, "Probing port {Port} failed", port);
            return new PortStatus(port, PortState.Error, Error: ex.Message);
        }
    }

    /// <summary>
    ///     Sets the selected port to its mode (<see cref="GetPortMode" />), with the master's Data Storage as configured
    ///     for the port.
    /// </summary>
    private async Task<t_eInternal_Return_Codes> ApplyPortModeAsync(int port, CancellationToken ct)
    {
        var mode = GetPortMode(port);
        var dataStorage = IsDataStorageEnabled(port);
        if (mode == PortMode.Operate && dataStorage)
            return _asyncHal != null
                ? await _asyncHal.ConnectSensorWithMasterAsync(ct: ct).ConfigureAwait(false)
                : _hal.ConnectSensorWithMaster();
        var target = mode.ToTargetMode();
        var ds = dataStorage ? t_eDsConfigureCommands.DS_CFG_ENABLED : t_eDsConfigureCommands.DS_CFG_DISABLED;
        return _asyncHal != null
            ? await _asyncHal.SetModeAsync(target, t_ePortModeDetails.SM_MODE_FREE_RUNNING, ds,
                t_eIoLinkVersion.VERSION_1_1, ct).ConfigureAwait(false)
            : _hal.SetMode(target, t_ePortModeDetails.SM_MODE_FREE_RUNNING, ds, t_eIoLinkVersion.VERSION_1_1);
    }

    /// <summary>
    ///     Streams the process data of the first port with a sensor in OPERATE (the only mode with cyclic process data);
    ///     nothing when there is none.
    /// </summary>
    private void StartStreamingPort()
    {
        _hal.StopProcessDataAnnouncer();
        List<PortStatus> ports;
        lock (_stateLock) ports = _ports.Values.OrderBy(p => p.Port).ToList();
        _streamingPort = ports.Where(p => p.State == PortState.SensorFound && GetPortMode(p.Port) == PortMode.Operate)
            .Select(p => (int?)p.Port).FirstOrDefault();
        if (_streamingPort is not { } streamPort) return;
        _hal.SensorPortNumber = streamPort;
        _hal.StartProcessDataAnnouncer();
    }

    private async Task<IsduResult> ReadIsduAsync(ushort index, byte subindex, CancellationToken ct)
    {
        t_eInternal_Return_Codes status;
        byte[]? data;
        byte errorCode, additionalCode;
        if (_asyncHal != null)
        {
            var r = await _asyncHal.ReadRecordAsync(index, subindex, ct).ConfigureAwait(false);
            (status, data, errorCode, additionalCode) = (r.Status, r.Data, r.ErrorCode, r.AdditionalCode);
        }
        else status = _hal.ReadRecord(index, subindex, out data, out _, out errorCode, out additionalCode);
        data ??= [];
        var ok = status == t_eInternal_Return_Codes.RETURN_OK && errorCode == 0 && data.Length > 0;
        return new IsduResult(ok, ok ? data : [], errorCode, additionalCode, status.ToString());
    }

    private async Task<string?> ReadTextAsync(ushort index, CancellationToken ct)
    {
        var result = await ReadIsduAsync(index, 0, ct).ConfigureAwait(false);
        return result.Success ? Encoding.UTF8.GetString(result.Data).TrimEnd('\0', ' ') : null;
    }

    private void SelectPort(int port)
    {
        if (_hal.SensorPortNumber != port) _hal.SensorPortNumber = port;
    }

    /// <summary>
    ///     Back to the streamed port after reading another one: the HAL polls the process data of the selected port.
    /// </summary>
    private void RestoreStreamingPort()
    {
        if (_streamingPort is { } port) SelectPort(port);
    }

    private void EnsureConnected()
    {
        if (!IsConnected) throw new InvalidOperationException("Master not connected");
    }

    private IEnumerable<int> ConfiguredPorts() =>
        Configuration.SensorPorts.Where(p => p >= 0 && p < Type.PortCount).Distinct().OrderBy(p => p);

    private bool IsConfiguredPort(int port) => ConfiguredPorts().Contains(port);

    private void OnHalProcessData(object sender, InternalDataHAL e)
    {
        if (e.HasEvent)
        {
            var ev = Events.Add(e.ChannelNumber, _time.GetUtcNow(), PortEventKind.Event, e.EventCode,
                EventQualifier.Mode(e.Mode), EventQualifier.Type(e.Type), e.Instance, e.LocalGenerated != 0, e.SensorStatus);
            _logger.LogInformation(
                "Port {Port}: IO-Link Event 0x{Code:X4} mode {Mode} type {Type} instance {Instance} master {Local} (#{Sequence})",
                ev.Port, ev.Code, ev.Mode, ev.Type, ev.Instance, ev.LocalGenerated, ev.Sequence);
        }

        // every port's latest inputs, for alarm rules (the HAL reports other ports while the status loop selects them)
        if (e.ProcessData is { Length: > 0 } && IsConfiguredPort(e.ChannelNumber))
            RecordInputs(new ProcessDataSample(e.ChannelNumber, (byte[])e.ProcessData.Clone(), e.IsProcessDataValid,
                _time.GetUtcNow()));
        if (!e.ProcessDataChanged || e.ProcessData is not { Length: > 0 } || _streamingPort is not { } port) return;
        // Multi-port masters: the communication monitor selects the other ports in turn, and the HAL then polls (and
        // reports) their process data. Only the streamed port's data is process data of the stream.
        if (Type.PortCount > 1 && e.ChannelNumber != port) return;
        // After such a port switch the HAL reports the streamed port's unchanged data again: not a change.
        if (Volatile.Read(ref _latest) is { } previous && previous.Port == port && previous.IsValid == e.IsProcessDataValid &&
            previous.Data.AsSpan().SequenceEqual(e.ProcessData))
            return;
        var sample = new ProcessDataSample(port, (byte[])e.ProcessData.Clone(), e.IsProcessDataValid,
            new DateTimeOffset(e.TimeStamp.ToUniversalTime(), TimeSpan.Zero));
        Volatile.Write(ref _latest, sample);
        _throttle.Post(sample);
    }

    // ---- communication monitor ----

    private void StartMonitor()
    {
        if (_monitor != null) return;
        _monitorCts = new CancellationTokenSource();
        var ct = _monitorCts.Token;
        _monitor = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(Type.StatusPollInterval, _time, ct).ConfigureAwait(false);
                    await PollCommunicationAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Communication monitor");
                }
            }
        }, ct);
    }

    private async Task StopMonitorAsync()
    {
        if (_monitorCts == null) return;
        await _monitorCts.CancelAsync().ConfigureAwait(false);
        try
        {
            if (_monitor != null) await _monitor.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _monitorCts.Dispose();
        _monitorCts = null;
        _monitor = null;
    }

    /// <summary>What a status read of one port returned.</summary>
    /// <param name="Answered">The master answered (also "busy"); false when it is not reachable.</param>
    /// <param name="Communicating">PREOPERATE / OPERATE; null when not known.</param>
    private readonly record struct PortReading(bool Answered, bool? Communicating, PortStatusInfo? Status, uint SensorStatus);

    /// <summary>Return codes that mean the master itself is not reachable (not: the port or the Device has a problem).</summary>
    private static bool IsMasterUnreachable(t_eInternal_Return_Codes code) => code is
        t_eInternal_Return_Codes.RETURN_CONNECTION_LOST or t_eInternal_Return_Codes.RETURN_DEVICE_NOT_AVAILABLE or
        t_eInternal_Return_Codes.RETURN_UART_TIMEOUT or t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE or
        t_eInternal_Return_Codes.RETURN_INTERNAL_ERROR;

    /// <summary>
    ///     Communication state of a port: IOL_GetMode sensor state (0xFF OPERATE, 0x80 PREOPERATE, 0x40 wrong sensor,
    ///     0x00 disconnected) and port mode – reliable on the TMG USB V2, whose IOL_GetSensorStatus stays 0 until the
    ///     port is reconfigured. Falls back to the sensor status bits for HALs without GetMode.
    /// </summary>
    private async Task<PortReading> ReadPortAsync(int port, CancellationToken ct)
    {
        try
        {
            SelectPort(port);
            try
            {
                t_eInternal_Return_Codes result;
                byte mode, state;
                if (_asyncHal != null)
                {
                    var r = await _asyncHal.GetModeAsync(ct).ConfigureAwait(false);
                    (result, mode, state) = (r.Status, r.ActualMode, r.SensorState);
                }
                else result = _hal.GetMode(out _, out _, out _, out _, out mode, out state, out _, out _);
                // RESULT_SERVICE_PENDING and port errors: the master answered, the state is not known right now
                return result == t_eInternal_Return_Codes.RETURN_OK
                    ? new PortReading(true, state is 0xFF or 0x80, PortStatusInfoMapping.FromMode(mode, state), state)
                    : new PortReading(!IsMasterUnreachable(result), null, null, state);
            }
            catch (NotImplementedException)
            {
                t_eInternal_Return_Codes result;
                uint status;
                if (_asyncHal != null)
                {
                    var r = await _asyncHal.GetSensorStatusAsync(ct).ConfigureAwait(false);
                    (result, status) = (r.Status, r.SensorStatus);
                }
                else result = _hal.GetSensorStatus(out status);
                return result == t_eInternal_Return_Codes.RETURN_OK
                    ? new PortReading(true, SensorStatusBits.IsCommunicating(status),
                        PortStatusInfoMapping.FromSensorStatus(status), status)
                    : new PortReading(!IsMasterUnreachable(result), null, null, status);
            }
        }
        catch (Exception ex) when (!IsCancellation(ex, ct))
        {
            _logger.LogDebug(ex, "Reading the state of port {Port} failed", port);
            return new PortReading(false, null, null, 0);
        }
    }

    /// <summary>
    ///     Reads the state of every port, records communication lost / started and notices a master that no longer
    ///     answers (<see cref="MasterLostAfter" />).
    /// </summary>
    internal async Task PollCommunicationAsync(CancellationToken ct = default)
    {
        var started = new List<int>();
        var changed = false;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsConnected) return;
            var answered = false;
            foreach (var port in ConfiguredPorts())
            {
                // Sync HAL: runs inline on the monitor's thread, as before. Async HAL: awaited, cancelled with the monitor.
                var reading = await ReadPortAsync(port, ct).ConfigureAwait(false);
                answered |= reading.Answered;
                if (reading.Status is { } info)
                    lock (_stateLock)
                    {
                        if (!_portStatus.TryGetValue(port, out var before) || before != info)
                        {
                            _portStatus[port] = info;
                            changed = true;
                            _logger.LogInformation("Port {Port}: {Status}", port, info);
                        }
                    }

                if (reading.Communicating is not { } now) continue;
                bool watched;
                lock (_stateLock) watched = _watched.Contains(port);
                if (now && watched) ReadWatchedInputs(port); // the port is still selected
                var status = reading.SensorStatus;
                bool? was;
                uint? previousStatus;
                lock (_stateLock)
                {
                    previousStatus = _sensorStatus.TryGetValue(port, out var p) ? p : null;
                    _sensorStatus[port] = status;
                    was = _communicating.GetValueOrDefault(port);
                    _communicating[port] = now;
                }

                if (previousStatus != status)
                    _logger.LogDebug("Port {Port}: sensor status 0x{Status:X2}", port, status);
                if (was == null || now == was) continue;
                var kind = now ? PortEventKind.CommunicationStarted : PortEventKind.CommunicationLost;
                var ev = Events.Add(port, _time.GetUtcNow(), kind, sensorStatus: status);
                _logger.LogInformation("Port {Port}: {Kind} (sensor status 0x{Status:X2}, #{Sequence})", port, kind,
                    status, ev.Sequence);
                if (now) started.Add(port);
            }

            var time = _time.GetUtcNow();
            if (answered || !ConfiguredPorts().Any()) _unansweredSince = null;
            else if ((_unansweredSince ??= time) + MasterLostAfter <= time)
            {
                LoseConnection($"{Type.DisplayName} does not answer any more (unplugged, switched off or not reachable).");
                changed = true;
            }
        }
        finally
        {
            if (IsConnected) RestoreStreamingPort();
            _gate.Release();
        }

        if (changed) RaiseStateChanged();
        if (!IsConnected) return;
        // A sensor that starts communicating on a port without identity (plugged in, or too slow at startup)
        // is probed again.
        if (started.Any(p => Ports.FirstOrDefault(s => s.Port == p)?.State != PortState.SensorFound))
            await ProbePortsAsync(ct).ConfigureAwait(false);
    }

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
