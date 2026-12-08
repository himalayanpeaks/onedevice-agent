using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Testing;
using OneDevice.Master.CanOpen.Testing;
using OneDevice.Master.IoLink.Testing;
using OneDevice.Master.Testing;

namespace OneDevice.Agent.Core.Plans;

/// <summary>What startRun gets: the plan, the device descriptions the caller has, and who starts it.</summary>
public sealed record RunRequest(TestPlan Plan, IReadOnlyList<DeviceSnapshot> Devices, RunStarter StartedBy);

/// <summary>What a plan would do now, without running anything (previewRun).</summary>
/// <param name="EstimatedSeconds">Masters run in parallel: the longest master's sum of its ports.</param>
/// <param name="CanStart">No port has a problem.</param>
public sealed record RunPreview(
    string PlanId,
    string Plan,
    string? Label,
    int EstimatedSeconds,
    bool CanStart,
    IReadOnlyList<PreviewPort> Ports);

/// <summary>One port of a preview.</summary>
/// <param name="Port">As in plans: IO-Link from 1, CANopen node-ID; 0 when the problem is the whole master.</param>
/// <param name="Busy">The port is held by another run right now ("port 2 is busy with …"); the run would wait for its turn only if it is this agent's queue.</param>
/// <param name="NeedsDevice">The device description that is missing: protocol, vendor and device id.</param>
public sealed record PreviewPort(
    string MasterId,
    string Master,
    int Port,
    PreviewSensor? Sensor,
    IReadOnlyList<PreviewCase> Tests,
    int EstimatedSeconds,
    string? Problem,
    string? Busy = null,
    PreviewDevice? NeedsDevice = null);

public sealed record PreviewSensor(int VendorId, int DeviceId, string? VendorName, string? ProductName,
    string? SerialNumber, string? FirmwareRevision, string? DescriptorSource, string? DescriptorVersion);

/// <summary>A test case of a preview; <see cref="Writes" />: it writes parameters and writes them back afterwards.</summary>
public sealed record PreviewCase(string Id, string Name, bool Writes);

public sealed record PreviewDevice(string Protocol, int VendorId, int DeviceId);

/// <summary>
///     The agent's run queue: runs plans without a chat or the Portal. Per master one port after another (a second run
///     on the same master waits behind the first), several masters in parallel. Each port runs the shared test cases
///     through <see cref="TestRunner" />, holding the port (<see cref="PortLocks" />) while it does. Results go to
///     <see cref="RunStore" />. A run can be cancelled; the running case still restores what it wrote. When the agent
///     stops, runs that are not done are marked aborted (now, or at the next start), never resumed.
/// </summary>
public sealed class RunQueue : IAsyncDisposable
{
    private readonly Func<IEnumerable<IMasterSession>> _sessions;
    private readonly DeviceSnapshotCache _cache;
    private readonly PortLocks _locks;
    private readonly RunAgent _agent;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ActiveRun> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, Worker> _workers = new();
    private volatile bool _stopping;

    public RunQueue(Func<IEnumerable<IMasterSession>> sessions, RunStore store, DeviceSnapshotCache cache,
        PortLocks locks, RunAgent agent, TimeProvider? time = null, ILogger? logger = null,
        Func<MasterProtocol, IReadOnlyList<IDeviceTest>>? available = null)
    {
        Available = available ?? TestRunRegistry.Available;
        _sessions = sessions;
        Store = store;
        _cache = cache;
        _locks = locks;
        _agent = agent;
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
    }

    public RunStore Store { get; }

    /// <summary>The test cases per protocol (the shared packages'; tests give their own).</summary>
    public Func<MasterProtocol, IReadOnlyList<IDeviceTest>> Available { get; }

    /// <summary>The agent's masters as they are now.</summary>
    public IEnumerable<IMasterSession> Sessions => _sessions();
    public RunEstimates Estimates { get; } = new();
    public DeviceSnapshotCache Devices => _cache;

    /// <summary>How long a port job waits for writes going on (from a chat) before it takes the port.</summary>
    public TimeSpan WaitForWrites { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The test case packages and their versions, recorded in every run.</summary>
    public static IReadOnlyDictionary<string, string> TestPackages { get; } = new Dictionary<string, string>
    {
        [typeof(IoLinkTests).Assembly.GetName().Name!] = VersionOf(typeof(IoLinkTests).Assembly),
        [typeof(CanOpenTests).Assembly.GetName().Name!] = VersionOf(typeof(CanOpenTests).Assembly)
    };

    /// <summary>Marks runs left unfinished by the last agent process as aborted and learns durations from the old runs.</summary>
    public IReadOnlyList<string> Start()
    {
        var aborted = Store.MarkUnfinishedAborted();
        foreach (var id in aborted) _logger.LogWarning("Run {RunId} was not finished when the agent stopped: marked aborted", id);
        Estimates.Learn(Store.All());
        return aborted;
    }

    /// <summary>What the plan would do now; null and errors when the plan does not fit this agent.</summary>
    public RunPreview? Preview(TestPlan plan, IReadOnlyList<DeviceSnapshot> devices, out IReadOnlyList<PlanError> errors)
    {
        var sessions = _sessions().ToList();
        if (PlanResolver.Resolve(plan, sessions, out errors, Available) is not { } targets) return null;
        var planned = PlanResolver.Expand(targets, sessions, devices, _cache, Estimates, Available);
        var ports = planned.Select(p => new PreviewPort(p.Target.Master.Id, p.Target.Master.Name, p.Port < 0 ? 0 : p.DisplayPort,
            p.Sensor is { } s
                ? new PreviewSensor(s.VendorId, s.DeviceId, s.VendorName, s.ProductName, s.SerialNumber,
                    s.FirmwareRevision, p.Device?.Device.Source, p.Device?.DescriptorVersion)
                : null,
            p.Tests.Select(t => new PreviewCase(t.Id, t.Name, t.Writes)).ToList(), p.EstimatedSeconds, p.Problem,
            p.Port >= 0 && _locks.Holder(p.Target.Master.Id, p.Port) is { } h ? PortLocks.BusyMessage(p.DisplayPort, h) : null,
            p.Sensor != null && p.Device == null
                ? new PreviewDevice(p.Target.Protocol == MasterProtocol.CanOpen ? TestProtocols.CanOpen : TestProtocols.IoLink,
                    p.Sensor.VendorId, p.Sensor.DeviceId)
                : null)).ToList();
        return new RunPreview(plan.Id, plan.Name, plan.Label, Total(planned), ports.All(p => p.Problem == null), ports);
    }

    /// <summary>
    ///     Queues a run and answers at once. Null and the errors when the plan does not fit this agent or a port cannot
    ///     run (no sensor, no device description): nothing runs then.
    /// </summary>
    public RunRecord? Enqueue(RunRequest request, out IReadOnlyList<PlanError> errors)
    {
        if (_stopping)
        {
            errors = [new PlanError("run", "The agent is stopping.")];
            return null;
        }

        var sessions = _sessions().ToList();
        if (PlanResolver.Resolve(request.Plan, sessions, out errors, Available) is not { } targets) return null;
        var planned = PlanResolver.Expand(targets, sessions, request.Devices, _cache, Estimates, Available);
        var problems = planned.Where(p => p.Problem != null).Select(p => new PlanError(p.Path, p.Problem!)).ToList();
        if (problems.Count > 0)
        {
            errors = problems;
            return null;
        }

        foreach (var device in request.Devices) _cache.Put(device);

        var record = new RunRecord
        {
            RunId = Store.NewRunId(),
            Plan = request.Plan.Name,
            PlanId = request.Plan.Id,
            Label = request.Plan.Label,
            Notify = request.Plan.Notify.Count > 0 ? request.Plan.Notify.ToList() : null,
            StartedBy = request.StartedBy,
            Status = RunStatus.Queued,
            QueuedAt = _time.GetUtcNow(),
            Agent = _agent,
            TestPackages = TestPackages.ToDictionary(),
            EstimatedSeconds = Total(planned)
        };
        var run = new ActiveRun(record);
        var jobs = new List<PortJob>();
        foreach (var target in targets)
        {
            var targetRecord = new RunTargetRecord { Master = target.Master };
            foreach (var port in planned.Where(p => p.Target == target))
            {
                var portRecord = new RunPortRecord
                {
                    Port = port.DisplayPort,
                    Status = PortRunStatus.Queued,
                    TestIds = port.Tests.Select(t => t.Id).ToList(),
                    EstimatedSeconds = port.EstimatedSeconds,
                    Sensor = Sensor(port.Sensor!, port.Device!)
                };
                targetRecord.Ports.Add(portRecord);
                jobs.Add(new PortJob(run, targetRecord, portRecord, port));
            }

            record.Targets.Add(targetRecord);
        }

        run.Pending = jobs.Count;
        Store.Create(record, request.Plan.Yaml, planned.Select(p => p.Device!));
        lock (_gate)
        {
            _active[record.RunId] = run;
            foreach (var job in jobs) WorkerOf(job.Planned.Target.MasterId).Jobs.Writer.TryWrite(job);
        }

        _logger.LogInformation("Run {RunId} of plan {Plan} queued by {By}: {Ports} port(s)", record.RunId,
            record.Plan, record.StartedBy, jobs.Count);
        return Clone(run);
    }

    /// <summary>The id of a queued or running run of the plan (id or name), or null when none is going.</summary>
    public string? ActiveRunOf(string plan)
    {
        var id = TestPlan.Slug(plan);
        lock (_gate)
            return _active.Values.FirstOrDefault(r => string.Equals(r.Record.PlanId, id, StringComparison.Ordinal))
                ?.Record.RunId;
    }

    /// <summary>A run as it is now (while running: with the current port and case), or null.</summary>
    public RunRecord? Get(string runId)
    {
        ActiveRun? run;
        lock (_gate) run = _active.GetValueOrDefault(runId);
        return run != null ? Clone(run) : Store.Get(runId);
    }

    /// <summary>
    ///     Runs newest first, optionally of one plan (id or name) or one status. <paramref name="uploaded" />: false =
    ///     only runs that are over and not marked uploaded yet (what the Portal still has to pick up), true = only
    ///     uploaded runs.
    /// </summary>
    public IReadOnlyList<RunListItem> List(int limit = 50, string? plan = null, RunStatus? status = null,
        bool? uploaded = null)
    {
        var planId = plan != null ? TestPlan.Slug(plan) : null;
        return Store.All()
            .Select(r => Get(r.RunId) ?? r)
            .Where(r => planId == null || r.PlanId == planId)
            .Where(r => status == null || r.Status == status)
            .Select(r => (Run: r, UploadedAt: Store.UploadedAt(r.RunId)))
            .Where(x => uploaded == null ||
                        (uploaded.Value ? x.UploadedAt != null : x.UploadedAt == null && RunRecord.IsFinal(x.Run.Status)))
            .Take(Math.Clamp(limit, 1, 500))
            .Select(x => RunListItem.From(x.Run, x.UploadedAt))
            .ToList();
    }

    /// <summary>
    ///     Stops a run: ports not started yet are cancelled, the running case stops and writes back what it had
    ///     written. False when the run is unknown or over.
    /// </summary>
    public bool Cancel(string runId)
    {
        ActiveRun? run;
        lock (_gate) run = _active.GetValueOrDefault(runId);
        if (run == null) return false;
        run.CancelRequested = true;
        run.Stop.Cancel();
        _logger.LogInformation("Run {RunId} cancelled", runId);
        return true;
    }

    /// <summary>Waits until no run is queued or running (tests).</summary>
    public async Task WhenIdleAsync(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            lock (_gate)
                if (_active.Count == 0)
                    return;
            await Task.Delay(10).ConfigureAwait(false);
        }

        throw new TimeoutException("The run queue did not become idle.");
    }

    /// <summary>
    ///     Agent stopping: every run that is not done is cancelled (the running cases restore what they wrote) and
    ///     marked aborted. Whatever is not over within the wait is marked aborted at the next start.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        _stopping = true;
        List<Worker> workers;
        lock (_gate)
        {
            foreach (var run in _active.Values) run.Stop.Cancel();
            workers = _workers.Values.ToList();
            foreach (var worker in workers) worker.Jobs.Writer.TryComplete();
        }

        try
        {
            await Task.WhenAll(workers.Select(w => w.Task)).WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Runs did not stop within 60 s; they are marked aborted at the next start");
        }
    }

    private Worker WorkerOf(Guid masterId)
    {
        if (_workers.TryGetValue(masterId, out var worker)) return worker;
        worker = new Worker(Channel.CreateUnbounded<PortJob>(new UnboundedChannelOptions { SingleReader = true }));
        worker.Task = Task.Run(() => WorkAsync(worker));
        _workers[masterId] = worker;
        return worker;
    }

    private async Task WorkAsync(Worker worker)
    {
        await foreach (var job in worker.Jobs.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                await RunPortAsync(job).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Run {RunId}: port job failed", job.Run.Record.RunId);
            }
            finally
            {
                PortDone(job.Run);
            }
        }
    }

    private async Task RunPortAsync(PortJob job)
    {
        var run = job.Run;
        var ct = run.Stop.Token;
        var port = job.Port;
        var planned = job.Planned;
        if (ct.IsCancellationRequested)
        {
            Mutate(run, () => port.Status = _stopping ? PortRunStatus.Aborted : PortRunStatus.Cancelled);
            return;
        }

        var started = _time.GetUtcNow();
        Mutate(run, () =>
        {
            port.Status = PortRunStatus.Running;
            port.StartedAt = started;
            run.Record.Status = RunStatus.Running;
            run.Record.StartedAt ??= started;
            run.Record.CurrentMasterId = job.Target.Master.Id;
            run.Record.CurrentPort = port.Port;
            run.Record.CurrentTestId = null;
        });

        var name = $"{job.Target.Master.Name} port {port.Port}";
        var session = _sessions().FirstOrDefault(s => s.Configuration.Id == planned.Target.MasterId);
        var sensor = session?.Ports.FirstOrDefault(p => p.Port == planned.Port)?.Sensor;
        var device = planned.Device!;
        string? error = session switch
        {
            null => $"{job.Target.Master.Name} is not running any more.",
            { IsConnected: false } => $"{job.Target.Master.Name} is not connected.",
            _ when sensor == null => $"No sensor on {name} any more.",
            _ when sensor.VendorId != device.Device.VendorId || sensor.DeviceId != device.Device.DeviceId =>
                $"The sensor on {name} changed (vendor {sensor.VendorId}, device {sensor.DeviceId}; the plan run expected " +
                $"vendor {device.Device.VendorId}, device {device.Device.DeviceId}).",
            _ => null
        };
        if (error != null)
        {
            Fail(run, port, error);
            return;
        }

        Mutate(run, () => port.Sensor = Sensor(sensor!, device));
        var holder = new PortHolder(PortHolderKind.Run, run.Record.RunId, run.Record.StartedBy.ToString(), run.Record.Plan,
            started, started + TimeSpan.FromSeconds(Math.Max(1, port.EstimatedSeconds)));
        var masterId = planned.Target.Master.Id;
        IDisposable? portLock;
        PortHolder? current;
        try
        {
            (portLock, current) = await _locks.AcquireAsync(masterId, planned.Port, holder, WaitForWrites, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Mutate(run, () => Close(port, _stopping ? PortRunStatus.Aborted : PortRunStatus.Cancelled));
            return;
        }

        if (portLock == null)
        {
            Fail(run, port, current != null
                ? PortLocks.BusyMessage(port.Port, current)
                : $"port {port.Port} is busy with writes; tried for {WaitForWrites.TotalSeconds:0} s.");
            return;
        }

        using (portLock)
        {
            var finished = new List<TestCaseResult>();
            var remaining = planned.Tests.ToList();
            var progress = new InlineProgress(p =>
            {
                if (p.Result == null)
                {
                    run.Record.CurrentTestId = p.TestId; // a field write; persisted with the next case
                    return;
                }

                finished.Add(p.Result);
                remaining.RemoveAll(t => t.Id == p.Result.Id);
                var now = _time.GetUtcNow();
                _locks.Extend(masterId, planned.Port, run.Record.RunId,
                    now + TimeSpan.FromSeconds(remaining.Sum(t => Estimates.Seconds(sensor!.VendorId, sensor.DeviceId, t))));
                Mutate(run, () => port.Result = new TestRunResult(started, now, device.Device.Protocol, planned.Port,
                    device.Device.VendorId, device.Device.DeviceId, finished.ToList()));
            });

            TestRunResult result;
            try
            {
                result = await TestRunner.RunAsync(planned.Tests,
                    new TestContext(new SessionTestTarget(session!, planned.Port), device.Device), progress, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Fail(run, port, $"The test run stopped: {ex.Message}");
                return;
            }

            Estimates.Add(device.Device.VendorId, device.Device.DeviceId, result);
            Mutate(run, () =>
            {
                port.Result = result;
                Close(port, !result.Cancelled ? PortRunStatus.Finished
                    : _stopping ? PortRunStatus.Aborted : PortRunStatus.Cancelled);
            });
        }
    }

    private void Fail(ActiveRun run, RunPortRecord port, string error)
    {
        _logger.LogWarning("Run {RunId}, port {Port}: {Error}", run.Record.RunId, port.Port, error);
        Mutate(run, () =>
        {
            port.Error = error;
            Close(port, PortRunStatus.Error);
        });
    }

    private void Close(RunPortRecord port, PortRunStatus status)
    {
        port.Status = status;
        port.FinishedAt = _time.GetUtcNow();
    }

    /// <summary>A port job is over: when it was the run's last, the run is finished and written for good.</summary>
    private void PortDone(ActiveRun run)
    {
        lock (run.Gate)
        {
            if (--run.Pending > 0) return;
            var record = run.Record;
            record.Status = _stopping ? RunStatus.Aborted
                : run.CancelRequested ? RunStatus.Cancelled
                : RunStatus.Finished;
            if (record.Status == RunStatus.Aborted)
                record.Note = "The agent stopped during the run. The running test case wrote back what it had written; " +
                              "the run is not resumed.";
            else if (record.Status == RunStatus.Cancelled)
                record.Note = "Cancelled. The running test case wrote back what it had written.";
            record.StartedAt ??= _time.GetUtcNow();
            record.FinishedAt = _time.GetUtcNow();
            foreach (var p in record.AllPorts.Where(p => p.Status is PortRunStatus.Queued or PortRunStatus.Running))
                Close(p, record.Status == RunStatus.Aborted ? PortRunStatus.Aborted : PortRunStatus.Cancelled);
            try
            {
                Store.Finish(record);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Run {RunId}: cannot write the results", record.RunId);
            }
        }

        // The CancellationTokenSource is not disposed: cancelRun may still hold the run (it has no timer to release).
        lock (_gate) _active.Remove(run.Record.RunId);
        _logger.LogInformation("Run {RunId} {Status}", run.Record.RunId, run.Record.Status);
    }

    /// <summary>Changes the run under its lock and writes run.json (a failed write is logged, the run goes on).</summary>
    private void Mutate(ActiveRun run, Action change)
    {
        lock (run.Gate)
        {
            change();
            try
            {
                Store.Update(run.Record);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Run {RunId}: cannot write run.json", run.Record.RunId);
            }
        }
    }

    private static RunRecord Clone(ActiveRun run)
    {
        string json;
        lock (run.Gate) json = JsonSerializer.Serialize(run.Record, PlanJson.Options);
        return JsonSerializer.Deserialize<RunRecord>(json, PlanJson.Options)!;
    }

    private static RunSensor Sensor(SensorIdentity s, DeviceSnapshot device) => new(s.VendorId, s.VendorName, s.DeviceId,
        s.ProductName, s.SerialNumber, s.FirmwareRevision, s.HardwareRevision,
        new RunDescriptor(device.Device.Source, device.DescriptorVersion));

    /// <summary>Masters run in parallel: the longest master decides.</summary>
    private static int Total(IReadOnlyList<PlannedPort> planned) => planned
        .GroupBy(p => p.Target.MasterId)
        .Select(g => g.Sum(p => p.EstimatedSeconds))
        .DefaultIfEmpty(0)
        .Max();

    private static string VersionOf(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? assembly.GetName().Version?.ToString() ?? "unknown";

    private sealed class ActiveRun(RunRecord record)
    {
        public Lock Gate { get; } = new();
        public RunRecord Record { get; } = record;
        public CancellationTokenSource Stop { get; } = new();
        public int Pending { get; set; }
        public bool CancelRequested { get; set; }
    }

    private sealed record PortJob(ActiveRun Run, RunTargetRecord Target, RunPortRecord Port, PlannedPort Planned);

    private sealed class Worker(Channel<PortJob> jobs)
    {
        public Channel<PortJob> Jobs { get; } = jobs;
        public Task Task { get; set; } = Task.CompletedTask;
    }

    private sealed class InlineProgress(Action<TestProgress> report) : IProgress<TestProgress>
    {
        public void Report(TestProgress value) => report(value);
    }
}
