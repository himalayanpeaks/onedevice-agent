using System.Text.Json;
using Microsoft.Extensions.Logging;
using OneDevice.Agent.Core.Cloud;
using OneDevice.Agent.Core.Discovery;
using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Plans;
using OneDevice.Agent.Core.Testing;

namespace OneDevice.Agent.Core.Runtime;

/// <summary>
///     Keeps one master running: connects it, probes its ports, connects it to the cloud, forwards process data while
///     the cloud asks for it (<see cref="Telemetry" />) and retries after failures (master unplugged, network down).
/// </summary>
public sealed class MasterRuntime : IAsyncDisposable, IProcessDataStreaming
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);

    /// <summary>While a USB master with a USB identity is connected, it is looked for among the COM ports this often.</summary>
    internal static readonly TimeSpan PresenceCheckInterval = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _reportGate = new(1, 1);
    private string? _lastReport;

    private readonly string _agentVersion;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    private readonly ISerialPortScanner? _scanner;
    private readonly ICanAdapterScanner? _canScanner;
    private readonly INetworkMasterScanner? _networkScanner;
    private DateTimeOffset _nextNetworkSearch = DateTimeOffset.MinValue;

    /// <summary>A missing Ethernet master is searched on the network at most this often (a search probes ~250 hosts).</summary>
    internal static readonly TimeSpan NetworkSearchInterval = TimeSpan.FromMinutes(5);

    /// <param name="scanner">
    ///     Finds a master with a USB identity on whatever COM port it has now. Without a scanner the configured port
    ///     is used as is.
    /// </param>
    /// <param name="networkScanner">
    ///     Checks that the Ethernet master at the configured address is this master (by serial number) and looks for it
    ///     when it moved to another address. Without one the configured address is used as is.
    /// </param>
    /// <param name="canScanner">Finds the CAN adapter of a CANopen master (presence, hardware ID).</param>
    /// <param name="tests">
    ///     The agent's test runs. The runtime forwards the progress of this master's runs to the cloud; without one the
    ///     direct methods listTests / runTest answer 501.
    /// </param>
    /// <param name="locks">The agent's port locks: writes on a held port are refused, the report shows it.</param>
    /// <param name="plans">The agent's plan and run commands, answered on this master too.</param>
    public MasterRuntime(IMasterSession session, ICloudConnector cloud, string agentVersion, ILogger logger,
        TimeProvider? time = null, ISerialPortScanner? scanner = null, INetworkMasterScanner? networkScanner = null,
        ICanAdapterScanner? canScanner = null, TestRunRegistry? tests = null, PortLocks? locks = null,
        PlanCommandHandler? plans = null)
    {
        _locks = locks;
        _plans = plans;
        _scanner = scanner;
        _canScanner = canScanner;
        _networkScanner = networkScanner;
        Session = session;
        Cloud = cloud;
        _agentVersion = agentVersion;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        Telemetry = new TelemetryGate(OnKeepAlive, _time);
        Telemetry.Changed += OnTelemetryChanged;
        Session.ProcessDataChanged += OnProcessData;
        Session.Events.Added += OnPortEvent;
        Session.StateChanged += OnSessionStateChanged;
        Cloud.StateChanged += OnCloudStateChanged;
        Tests = tests;
        if (Tests != null) Tests.Progress += OnTestProgress;
        if (_locks != null) _locks.Changed += OnPortLockChanged;
    }

    private readonly PortLocks? _locks;
    private readonly PlanCommandHandler? _plans;

    // A port was taken or released: the twin shows "busy".
    private void OnPortLockChanged(object? sender, string masterId)
    {
        if (masterId != Session.Configuration.Id.ToString()) return;
        OnSessionStateChanged(sender, EventArgs.Empty);
    }

    private CloudConnectionState _lastCloudState = CloudConnectionState.Disconnected;

    // On every (re)connect: publish the current state and, while streaming, the latest process data. Process data is
    // only sent on change, so a sample produced while the cloud was not connected would otherwise reach the cloud
    // only with the next keep-alive.
    private void OnCloudStateChanged(object? sender, EventArgs e)
    {
        var state = Cloud.State;
        var becameConnected = state == CloudConnectionState.Connected && _lastCloudState != CloudConnectionState.Connected;
        _lastCloudState = state;
        Changed?.Invoke(this, EventArgs.Empty);
        if (!becameConnected) return;

        _ = Task.Run(async () =>
        {
            await ReportAsync(_stop.Token).ConfigureAwait(false);
            if (Telemetry.IsActive && Session.LatestProcessData is { } latest)
                await SendAsync(ToMessage(latest)).ConfigureAwait(false);
        });
    }

    // Master connected / lost, ports probed, port status changed: the cloud sees it at once.
    private void OnSessionStateChanged(object? sender, EventArgs e)
    {
        Changed?.Invoke(this, EventArgs.Empty);
        if (_stop.IsCancellationRequested) return;
        _ = Task.Run(() => ReportAsync(_stop.Token, onlyIfChanged: true));
    }

    public IMasterSession Session { get; }
    public ICloudConnector Cloud { get; }

    /// <summary>Whether process data is streamed to the cloud right now (started and renewed by the website).</summary>
    public TelemetryGate Telemetry { get; }

    /// <summary>The agent's test runs, or null when device testing is not available.</summary>
    public TestRunRegistry? Tests { get; }

    private readonly TimeProvider _time;
    private bool _wasStreaming;

    public StreamingStatus StartStreaming(TimeSpan? lease)
    {
        if (Telemetry.Start(lease) && Session.LatestProcessData is { } latest)
            _ = SendAsync(ToMessage(latest)); // the viewer sees the current value at once, not with the next change
        return StreamingStatus();
    }

    public StreamingStatus StopStreaming()
    {
        Telemetry.Stop();
        return StreamingStatus();
    }

    private StreamingStatus StreamingStatus()
    {
        var active = Telemetry.IsActive;
        return new StreamingStatus(active, active ? Telemetry.ExpiresAt : null,
            Math.Max(1, Session.Configuration.TelemetryIntervalSeconds), (int)TelemetryGate.KeepAliveInterval.TotalSeconds);
    }

    private void OnTelemetryChanged(object? sender, EventArgs e)
    {
        var streaming = Telemetry.IsActive;
        if (streaming != _wasStreaming)
        {
            _wasStreaming = streaming;
            _logger.LogInformation("Master {Name}: process data streaming to the cloud {State}",
                Session.Configuration.Name, streaming ? "started" : "stopped");
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    // Nothing sent for the keep-alive interval: the value has not changed. Send it again so the viewer sees it is live.
    private void OnKeepAlive()
    {
        if (Session.LatestProcessData is { } latest)
            _ = SendAsync(ToMessage(latest) with { Timestamp = _time.GetUtcNow(), KeepAlive = true });
    }

    /// <summary>Number of process-data messages handed to the cloud connector.</summary>
    public long TelemetrySent => Interlocked.Read(ref _telemetrySent);

    private long _telemetrySent;

    public event EventHandler? Changed;

    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token));

    /// <summary>Probes the ports again (e.g. after the customer plugged in a sensor).</summary>
    public async Task RescanAsync(CancellationToken ct = default)
    {
        await Session.ProbePortsAsync(ct).ConfigureAwait(false);
        await ReportAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop != null)
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

        Session.ProcessDataChanged -= OnProcessData;
        Session.Events.Added -= OnPortEvent;
        Session.StateChanged -= OnSessionStateChanged;
        if (Tests != null) Tests.Progress -= OnTestProgress;
        if (_locks != null) _locks.Changed -= OnPortLockChanged;
        Telemetry.Dispose();
        await Session.DisposeAsync().ConfigureAwait(false);
        await Cloud.DisposeAsync().ConfigureAwait(false);
        _stop.Dispose();
        _reportGate.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var commands = new MasterCommandHandler(Session, _agentVersion, () => ReportAsync(ct), this, Tests, _locks,
            _plans);
        var cloudConnected = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (Session.IsConnected) await CheckPresenceAsync().ConfigureAwait(false);
                if (!Session.IsConnected && await FindMasterAsync(ct).ConfigureAwait(false) &&
                    await Session.ConnectAsync(ct).ConfigureAwait(false))
                {
                    await Session.ProbePortsAsync(ct).ConfigureAwait(false);
                    await ReportAsync(ct).ConfigureAwait(false);
                }

                if (!cloudConnected && Cloud is not OfflineCloudConnector)
                {
                    await Cloud.ConnectAsync(commands, ct).ConfigureAwait(false);
                    cloudConnected = true;
                    await ReportAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Master {Name}: {Message}; retrying in {Delay}", Session.Configuration.Name,
                    ex.Message, RetryDelay);
            }

            try
            {
                // Running: check soon whether a USB master is still plugged in. Otherwise retry what failed.
                var running = Session.IsConnected && (cloudConnected || Cloud is OfflineCloudConnector) && WatchesUsbPresence;
                await Task.Delay(running ? PresenceCheckInterval : RetryDelay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private Task<bool> FindMasterAsync(CancellationToken ct) => Session.Type.ConnectionKind switch
    {
        MasterConnectionKind.Ethernet => FindNetworkMasterAsync(ct),
        MasterConnectionKind.Can => Task.FromResult(FindCanAdapter()),
        _ => Task.FromResult(FindPort())
    };

    /// <summary>
    ///     CAN master: its adapter (by USB serial number = hardware ID, or the adapter named in the connection) must be
    ///     plugged in. The connection is pointed at the adapter's hardware ID, keeping the bit rate.
    /// </summary>
    internal bool FindCanAdapter()
    {
        if (_canScanner == null) return true;
        var master = Session.Configuration;
        IReadOnlyList<CanAdapter> adapters;
        try
        {
            adapters = _canScanner.Scan();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Master {Name}: CAN adapters could not be listed", master.Name);
            Session.ReportUnavailable($"CAN adapters could not be listed: {ex.Message}");
            return false;
        }

        var adapter = FindAdapter(master, adapters);
        if (adapter == null)
        {
            Session.ReportUnavailable(
                $"CAN adapter {master.UsbSerialNumber ?? master.Connection.Split('@')[0]} is not plugged in.");
            return false;
        }

        var rate = master.Connection.Contains('@') ? master.Connection[master.Connection.IndexOf('@')..] : "@250k";
        var connection = adapter.HardwareId + rate;
        if (!string.Equals(connection, master.Connection, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Master {Name}: CAN adapter {Adapter} ({Connection})", master.Name, adapter.HardwareId,
                connection);
            master.Connection = connection;
        }

        return true;
    }

    private static CanAdapter? FindAdapter(Configuration.MasterConfiguration master, IReadOnlyList<CanAdapter> adapters)
    {
        if (!string.IsNullOrEmpty(master.UsbSerialNumber))
            return adapters.FirstOrDefault(a =>
                string.Equals(a.UsbSerialNumber, master.UsbSerialNumber, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.HardwareId, master.UsbSerialNumber, StringComparison.OrdinalIgnoreCase));
        var name = master.Connection.Split('@')[0].Trim();
        return adapters.FirstOrDefault(a => string.Equals(a.HardwareId, name, StringComparison.OrdinalIgnoreCase)) ??
               (int.TryParse(name, out var index) && index >= 0 && index < adapters.Count ? adapters[index] : null);
    }

    /// <summary>
    ///     Ethernet master with a known serial number: checks that the device at the configured address is this master,
    ///     and when nothing answers there, looks for it on the network (DHCP may have given it another address). False
    ///     when another master answers at the address or this one was not found.
    /// </summary>
    internal async Task<bool> FindNetworkMasterAsync(CancellationToken ct)
    {
        var master = Session.Configuration;
        var serial = master.NetworkSerialNumber;
        if (_networkScanner == null || string.IsNullOrEmpty(serial)) return true;

        var here = await _networkScanner.IdentifyAsync(master.Connection, ct).ConfigureAwait(false);
        if (here != null)
        {
            if (string.Equals(here.SerialNumber, serial, StringComparison.OrdinalIgnoreCase)) return true;
            Session.ReportUnavailable($"Another master (serial {here.SerialNumber ?? "unknown"}) answers at " +
                                      $"{master.Connection}, not master {serial}.");
            return false;
        }

        var now = _time.GetUtcNow();
        if (now < _nextNetworkSearch)
        {
            Session.ReportUnavailable($"Master {serial} does not answer at {master.Connection}.");
            return false;
        }

        _nextNetworkSearch = now + NetworkSearchInterval;
        _logger.LogInformation("Master {Name} ({Serial}) does not answer at {Address}; searching the network",
            master.Name, serial, master.Connection);
        IReadOnlyList<NetworkMasterInfo> found;
        try
        {
            found = await _networkScanner.ScanAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Master {Name}: network search failed", master.Name);
            found = [];
        }

        var moved = found.FirstOrDefault(m => string.Equals(m.SerialNumber, serial, StringComparison.OrdinalIgnoreCase));
        if (moved == null)
        {
            Session.ReportUnavailable($"Master {serial} does not answer at {master.Connection} and was not found " +
                                      "on the network.");
            return false;
        }

        _logger.LogInformation("Master {Name} ({Serial}) is at {Address} now (was {Previous})", master.Name, serial,
            moved.Address, master.Connection);
        // Keep an OPC UA port given with the old address.
        var colon = master.Connection.IndexOf(':');
        master.Connection = colon > 0 ? moved.Address + master.Connection[colon..] : moved.Address;
        return true;
    }

    private bool WatchesUsbPresence => Session.Type.IsCan
        ? _canScanner != null
        : !Session.Type.IsEthernet && _scanner != null && MasterPortResolver.HasUsbIdentity(Session.Configuration);

    /// <summary>
    ///     A connected USB master whose USB device is gone (unplugged, USB hub off) is closed at once, so the cloud shows
    ///     it as not connected. The status reads of the session notice a master that stops answering, too, but only
    ///     after <see cref="IMasterSession.MasterLostAfter" /> and only when the driver reports an error.
    /// </summary>
    internal async Task CheckPresenceAsync()
    {
        if (!WatchesUsbPresence) return;
        if (Session.Type.IsCan)
        {
            IReadOnlyList<CanAdapter> adapters;
            try
            {
                adapters = _canScanner!.Scan();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Master {Name}: CAN adapters could not be listed", Session.Configuration.Name);
                return;
            }

            if (FindAdapter(Session.Configuration, adapters) == null)
                await Session.MarkLostAsync("The CAN adapter is not plugged in any more.").ConfigureAwait(false);
            return;
        }

        IReadOnlyList<SerialPortInfo> ports;
        try
        {
            ports = _scanner!.Scan();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Master {Name}: COM ports could not be listed", Session.Configuration.Name);
            return; // not known: keep the master
        }

        var found = MasterPortResolver.Resolve(Session.Configuration, ports);
        if (found.Port == null)
            await Session.MarkLostAsync(found.Error ?? "The master is not plugged in any more.").ConfigureAwait(false);
    }

    /// <summary>
    ///     Points the session at the COM port where this master (by USB serial number) is plugged in now. False when it
    ///     is not plugged in: then nothing is opened, so another master that got this master's old COM port is never
    ///     connected under this master's identity.
    /// </summary>
    private bool FindPort()
    {
        var master = Session.Configuration;
        if (_scanner == null || !MasterPortResolver.HasUsbIdentity(master)) return true;
        IReadOnlyList<SerialPortInfo> ports;
        try
        {
            ports = _scanner.Scan();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Master {Name}: COM ports could not be listed", master.Name);
            Session.ReportUnavailable($"COM ports could not be listed: {ex.Message}");
            return false;
        }

        var found = MasterPortResolver.Resolve(master, ports);
        if (found.Port == null)
        {
            Session.ReportUnavailable(found.Error!);
            return false;
        }

        if (!string.Equals(found.Port, master.Connection, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Master {Name} ({Serial}) is on {Port} now (was {Previous})", master.Name,
                master.UsbSerialNumber, found.Port, master.Connection);
            master.Connection = found.Port;
        }

        return true;
    }

    /// <param name="onlyIfChanged">Skip when the cloud already has this state (state changes of the session).</param>
    private async Task ReportAsync(CancellationToken ct, bool onlyIfChanged = false)
    {
        try
        {
            await _reportGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var report = MasterReport.From(Session, _agentVersion, _locks);
                var json = JsonSerializer.Serialize(report, CloudJson.Options);
                if (onlyIfChanged && json == _lastReport) return;
                if (Cloud.State != CloudConnectionState.Connected)
                {
                    _lastReport = null; // sent with the next connection
                    return;
                }

                await Cloud.ReportStateAsync(report, ct).ConfigureAwait(false);
                _lastReport = json;
            }
            finally
            {
                _reportGate.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _lastReport = null;
            _logger.LogWarning(ex, "Reporting state of {Name} failed", Session.Configuration.Name);
        }
    }

    private void OnProcessData(object? sender, ProcessDataSample sample)
    {
        if (Telemetry.IsActive) _ = SendAsync(ToMessage(sample));
    }

    /// <summary>Number of port events pushed to the cloud.</summary>
    public long EventsSent => Interlocked.Read(ref _eventsSent);

    private long _eventsSent;

    // Pushed only while someone watches (same lease as process data): the website loads the history with getEvents
    // when the sensor page opens, so nothing is lost, and an unwatched master uses no messages for events.
    private void OnPortEvent(object? sender, PortEvent e)
    {
        if (!Telemetry.IsActive) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Cloud.SendPortEventAsync(PortEventMessage.From(Session.Configuration.Id.ToString(), e), _stop.Token)
                    .ConfigureAwait(false);
                if (Cloud.State == CloudConnectionState.Connected) Interlocked.Increment(ref _eventsSent);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Sending port event #{Sequence} of {Name} failed", e.Sequence, Session.Configuration.Name);
            }
        });
    }

    // Test progress is sent whatever the process-data lease says: the website is waiting for it, and a run is short.
    private void OnTestProgress(object? sender, TestProgressMessage message)
    {
        if (message.MasterId != Session.Configuration.Id.ToString() || _stop.IsCancellationRequested) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Cloud.SendTestProgressAsync(message, _stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Sending test progress of run {RunId} failed", message.RunId);
            }
        });
    }

    private ProcessDataMessage ToMessage(ProcessDataSample sample) => ProcessDataMessage.From(Session, sample);

    private async Task SendAsync(ProcessDataMessage message)
    {
        Telemetry.NoteSent();
        try
        {
            await Cloud.SendProcessDataAsync(message, _stop.Token).ConfigureAwait(false);
            if (Cloud.State == CloudConnectionState.Connected) Interlocked.Increment(ref _telemetrySent);
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Sending process data of {Name} failed", Session.Configuration.Name);
        }
    }
}
