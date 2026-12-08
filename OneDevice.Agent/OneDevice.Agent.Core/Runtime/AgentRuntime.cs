using System.Reflection;
using Microsoft.Extensions.Logging;
using OneDevice.Master.CanOpen.Products;
using OneDevice.Master.IoLink.Products;
using OneDevice.Agent.Core.Alarms;
using OneDevice.Agent.Core.Cloud;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Agent.Core.Discovery;
using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Plans;
using OneDevice.Agent.Core.Testing;

namespace OneDevice.Agent.Core.Runtime;

/// <summary>
///     Runs all configured masters and applies changes made on the local setup page, and the test plan run queue.
/// </summary>
/// <param name="dataPath">
///     Data folder for plans, device descriptions and results (Agent:DataPath); default the folder of agent.json.
/// </param>
public sealed class AgentRuntime(
    ConfigurationStore store,
    ILoggerFactory loggerFactory,
    Func<MasterTypeInfo, IMasterHAL>? halFactory = null,
    Func<CloudConfiguration, ICloudConnector>? cloudFactory = null,
    ISerialPortScanner? scanner = null,
    INetworkMasterScanner? networkScanner = null,
    Func<MasterTypeInfo, ICanOpenMasterHAL>? canOpenHalFactory = null,
    ICanAdapterScanner? canScanner = null,
    string? dataPath = null,
    TimeProvider? time = null) : IAsyncDisposable
{
    private readonly Func<MasterTypeInfo, ICanOpenMasterHAL> _canOpenHalFactory =
        canOpenHalFactory ?? MasterCatalog.CreateCanOpenHal;

    private readonly Func<CloudConfiguration, ICloudConnector> _cloudFactory = cloudFactory ?? (c =>
        c.Mode == CloudMode.Offline
            ? new OfflineCloudConnector()
            : new IotHubCloudConnector(c, loggerFactory.CreateLogger<IotHubCloudConnector>()));

    private readonly Func<MasterTypeInfo, IMasterHAL> _halFactory = halFactory ?? MasterCatalog.CreateHal;
    private readonly ILogger _logger = loggerFactory.CreateLogger<AgentRuntime>();
    private readonly Dictionary<Guid, MasterRuntime> _runtimes = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AgentConfiguration _config = new();

    /// <summary>Version of the agent executable (falls back to this library when hosted elsewhere, e.g. tests).</summary>
    public static string AgentVersion { get; } =
        (Assembly.GetEntryAssembly() ?? typeof(AgentRuntime).Assembly)
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    /// <summary>Copy of the current configuration (secrets included: only for the local page).</summary>
    public AgentConfiguration Configuration => _config;

    /// <summary>Ports held by test runs: writes and other runs on them are refused, reads work.</summary>
    public PortLocks Locks => _testing.Locks;

    /// <summary>The device test runs of all masters (direct methods listTests, runTest, getTestRun, cancelTest).</summary>
    public TestRunRegistry Tests => _testing.Tests;

    // created together: a single test run (runTest) holds its port in the same locks as plan runs
    private readonly (PortLocks Locks, TestRunRegistry Tests) _testing = CreateTesting(time, loggerFactory);

    private static (PortLocks, TestRunRegistry) CreateTesting(TimeProvider? time, ILoggerFactory loggerFactory)
    {
        var locks = new PortLocks(time);
        return (locks, new TestRunRegistry(time, loggerFactory.CreateLogger<TestRunRegistry>(), locks));
    }

    /// <summary>Folder of plans, devices and results (default: the folder of agent.json).</summary>
    public string DataPath { get; } = dataPath ?? System.IO.Path.GetDirectoryName(store.Path)!;

    /// <summary>Plan and run commands (savePlan, startRun, ...); null until <see cref="StartAsync" />.</summary>
    public PlanCommandHandler? Plans { get; private set; }

    /// <summary>The run queue; null until <see cref="StartAsync" />.</summary>
    public RunQueue? Runs => Plans?.Runs;

    public IReadOnlyList<MasterRuntime> Masters
    {
        get
        {
            lock (_runtimes) return _runtimes.Values.ToList();
        }
    }

    /// <summary>Something changed (master state, ports, cloud, configuration): the local page refreshes.</summary>
    public event EventHandler? Changed;

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _config = store.Load();
            if (_config.AgentId == null)
            {
                _config.AgentId = Guid.NewGuid();
                store.Save(_config);
            }

            var queue = new RunQueue(() => Masters.Select(m => m.Session),
                new RunStore(System.IO.Path.Combine(DataPath, "results"), time),
                new DeviceSnapshotCache(System.IO.Path.Combine(DataPath, "devices")), Locks,
                new RunAgent(_config.AgentId.Value.ToString(), AgentVersion, Environment.MachineName), time,
                loggerFactory.CreateLogger<RunQueue>());
            queue.Start();
            var planStore = new PlanStore(System.IO.Path.Combine(DataPath, "plans"));
            var scheduler = new PlanScheduler(planStore, queue, System.IO.Path.Combine(DataPath, "schedule.json"), time,
                loggerFactory.CreateLogger<PlanScheduler>());
            var alarms = new AlarmMonitor(new AlarmStore(System.IO.Path.Combine(DataPath, "alarms"), time),
                () => Masters.Select(m => m.Session), _config.AgentId.Value.ToString(), time,
                loggerFactory.CreateLogger<AlarmMonitor>());
            Plans = new PlanCommandHandler(planStore, queue, scheduler)
            {
                Alarms = new AlarmCommandHandler(alarms, () => Masters.Select(m => m.Session))
            };
            scheduler.Start();
            alarms.Start();
            // Registered before the USB identity was stored: take it from the DPS registration id.
            var filled = _config.Masters.Where(MasterPortResolver.BackfillFromRegistration).ToList();
            foreach (var master in filled)
                _logger.LogInformation("Master {Name}: USB identity {Serial} taken from its registration", master.Name,
                    master.UsbSerialNumber);
            if (filled.Count > 0) store.Save(_config);
            foreach (var master in _config.Masters.Where(m => m.Enabled)) StartMaster(master);
        }
        finally
        {
            _gate.Release();
        }

        RaiseChanged();
    }

    /// <summary>Adds or replaces a master, saves the configuration and (re)starts it.</summary>
    public async Task SaveMasterAsync(MasterConfiguration master, CancellationToken ct = default)
    {
        var error = Validate(master);
        if (error != null) throw new ArgumentException(error);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopMasterAsync(master.Id).ConfigureAwait(false);
            _config.Masters.RemoveAll(m => m.Id == master.Id);
            _config.Masters.Add(master);
            store.Save(_config);
            if (master.Enabled) StartMaster(master);
        }
        finally
        {
            _gate.Release();
        }

        RaiseChanged();
    }

    public async Task RemoveMasterAsync(Guid id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopMasterAsync(id).ConfigureAwait(false);
            _config.Masters.RemoveAll(m => m.Id == id);
            store.Save(_config);
        }
        finally
        {
            _gate.Release();
        }

        RaiseChanged();
    }

    public MasterRuntime? Find(Guid id)
    {
        lock (_runtimes) return _runtimes.GetValueOrDefault(id);
    }

    /// <summary>Returns an error message, or null when the master configuration is valid.</summary>
    public string? Validate(MasterConfiguration master)
    {
        if (string.IsNullOrWhiteSpace(master.Name)) return "Please give the master a name.";
        var type = MasterCatalog.Find(master.MasterType);
        if (type == null) return "Please select the master type.";
        if (string.IsNullOrWhiteSpace(master.Connection))
            return type.ConnectionKind switch
            {
                MasterConnectionKind.Ethernet => "Please enter the master's IP address.",
                MasterConnectionKind.Can => "Please select the CAN adapter.",
                _ => "Please select the COM port."
            };
        if (type.IsEthernet && !type.CreateConnectionValidator().Validate(master.Connection.Trim()))
            return $"“{master.Connection}” is not an IP address (e.g. 192.168.1.10 or 192.168.1.10:4840).";
        if (type.IsCan && !type.CreateConnectionValidator().Validate(master.Connection.Trim()))
            return $"“{master.Connection}” is not a CAN adapter with bit rate (e.g. HW733508@250k).";
        if (type.IsCan)
        {
            if (master.SensorPorts.Count == 0) return "Please enter at least one CANopen node-ID.";
            if (master.SensorPorts.Any(p => p is < 1 or > CanOpenMaster.MaxNodeId)) return "Node-IDs are 1..127.";
        }
        else
        {
            if (master.SensorPorts.Count == 0) return "Please select at least one sensor port.";
            if (master.SensorPorts.Any(p => p < 0 || p >= type.PortCount))
                return $"{type.DisplayName} has port(s) 1..{type.PortCount}.";
        }

        if (master.TelemetryIntervalSeconds is < 1 or > 3600) return "Telemetry interval must be 1..3600 s.";
        if (MasterPortResolver.CheckRegistrationMatches(master) is { } mismatch) return mismatch;
        foreach (var other in _config.Masters.Where(m => m.Id != master.Id))
        {
            // Masters with a USB identity are told apart by serial number (their COM ports may change);
            // the others by COM port.
            if (!string.IsNullOrEmpty(master.NetworkSerialNumber) &&
                string.Equals(other.NetworkSerialNumber, master.NetworkSerialNumber, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(other.MasterType, master.MasterType, StringComparison.OrdinalIgnoreCase))
                return $"Master {master.NetworkSerialNumber} is already configured as “{other.Name}”.";
            // One CAN adapter carries one bus: all its nodes belong to one master.
            if (type.IsCan && MasterCatalog.Find(other.MasterType)?.IsCan == true)
            {
                if (string.Equals(AdapterOf(other.Connection), AdapterOf(master.Connection), StringComparison.OrdinalIgnoreCase))
                    return $"The CAN adapter {AdapterOf(master.Connection)} is already used by “{other.Name}”. " +
                           "Add the node-IDs there.";
                continue;
            }

            if (MasterPortResolver.HasUsbIdentity(master) && MasterPortResolver.HasUsbIdentity(other))
            {
                if (string.Equals(other.UsbSerialNumber, master.UsbSerialNumber, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(other.UsbVendorId, master.UsbVendorId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(other.UsbProductId, master.UsbProductId, StringComparison.OrdinalIgnoreCase))
                    return $"Master {master.UsbSerialNumber} is already configured as “{other.Name}”.";
            }
            else if (string.Equals(other.Connection, master.Connection, StringComparison.OrdinalIgnoreCase))
                return $"{master.Connection} is already used by another master.";
        }
        return master.Cloud.Mode switch
        {
            CloudMode.ConnectionString when string.IsNullOrWhiteSpace(master.Cloud.DeviceConnectionString) =>
                "Please enter the IoT Hub device connection string.",
            CloudMode.Dps when string.IsNullOrWhiteSpace(master.Cloud.DpsIdScope) ||
                               string.IsNullOrWhiteSpace(master.Cloud.DpsRegistrationId) ||
                               string.IsNullOrWhiteSpace(master.Cloud.DpsSymmetricKey) =>
                "Please enter DPS id scope, registration id and key.",
            _ => null
        };
    }

    private static string AdapterOf(string connection) => connection.Split('@')[0].Trim();

    public async ValueTask DisposeAsync()
    {
        // The scheduler first (no new runs), then the runs: their running cases restore what they wrote while the
        // masters are still there.
        if (Plans?.Alarms != null) await Plans.Alarms.Monitor.DisposeAsync().ConfigureAwait(false);
        if (Plans?.Scheduler != null) await Plans.Scheduler.DisposeAsync().ConfigureAwait(false);
        if (Runs != null) await Runs.DisposeAsync().ConfigureAwait(false);
        List<MasterRuntime> all;
        lock (_runtimes)
        {
            all = _runtimes.Values.ToList();
            _runtimes.Clear();
        }

        foreach (var runtime in all) await runtime.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    private void StartMaster(MasterConfiguration master)
    {
        var type = MasterCatalog.Find(master.MasterType);
        if (type == null)
        {
            _logger.LogWarning("Master {Name}: unknown type {Type}", master.Name, master.MasterType);
            return;
        }

        IMasterSession session;
        try
        {
            session = type.IsCan
                ? new CanOpenSession(master, type, _canOpenHalFactory(type), loggerFactory.CreateLogger<CanOpenSession>())
                : new MasterSession(master, type, _halFactory(type), loggerFactory.CreateLogger<MasterSession>());
        }
        catch (Exception ex)
        {
            // One broken master (e.g. missing driver DLL) must not stop the others.
            _logger.LogError(ex, "Master {Name}: cannot create driver for {Type}", master.Name, type.DisplayName);
            return;
        }

        var runtime = new MasterRuntime(session, _cloudFactory(master.Cloud), AgentVersion,
            loggerFactory.CreateLogger<MasterRuntime>(), scanner: scanner, networkScanner: networkScanner,
            canScanner: canScanner, tests: Tests, locks: Locks, plans: Plans);
        runtime.Changed += (_, _) => RaiseChanged();
        lock (_runtimes) _runtimes[master.Id] = runtime;
        runtime.Start();
        _logger.LogInformation("Started master {Name} ({Type} on {Connection})", master.Name, type.DisplayName,
            master.Connection);
    }

    private async Task StopMasterAsync(Guid id)
    {
        MasterRuntime? runtime;
        lock (_runtimes)
        {
            if (_runtimes.Remove(id, out runtime) == false) return;
        }

        await runtime!.DisposeAsync().ConfigureAwait(false);
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Changed handler threw");
        }
    }
}
