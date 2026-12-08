using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OneDevice.Agent.Core.Cloud;
using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Plans;
using OneDevice.Master.CanOpen.Testing;
using OneDevice.Master.IoLink.Testing;
using OneDevice.Master.Testing;

namespace OneDevice.Agent.Core.Testing;

/// <summary>How far a test run got.</summary>
public enum TestRunStatus
{
    /// <summary>The run is going on; progress arrives as telemetry (cloud) or server-sent events (local).</summary>
    Running,

    /// <summary>Every test case ran; <see cref="TestRunState.Result" /> holds the results.</summary>
    Finished,

    /// <summary>Cancelled by cancelTest. The results of the finished cases are there; written parameters were restored.</summary>
    Cancelled
}

/// <summary>A test run of one port, as <c>runTest</c> started it and <c>getTestRun</c> reports it.</summary>
/// <param name="TestIds">The test cases of the run, in the order they run.</param>
/// <param name="CurrentTestId">The case running right now, or null when the run is over.</param>
/// <param name="Result">The result, complete when the run is over and partial while it is going on.</param>
public sealed record TestRunState(
    string RunId,
    string MasterId,
    int Port,
    IReadOnlyList<string> TestIds,
    TestRunStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    string? CurrentTestId,
    TestRunResult Result);

/// <summary>
///     The test runs of this agent: <c>runTest</c> starts one in the background and answers at once with its id,
///     progress is pushed as it happens, and <c>getTestRun</c> reports the state until the run is
///     <see cref="KeepFinishedFor" /> old. One run per port at a time, so two callers cannot write the same sensor.
///     With <paramref name="locks" /> a run also holds the port against plan runs and writes.
/// </summary>
public sealed class TestRunRegistry(TimeProvider? time = null, ILogger? logger = null, PortLocks? locks = null)
{
    /// <summary>A finished run can be read for this long, then it is forgotten.</summary>
    public static readonly TimeSpan KeepFinishedFor = TimeSpan.FromHours(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ILogger _logger = logger ?? NullLogger.Instance;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Run> _runs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One message per finished check, one per finished test case and one when the run is over.</summary>
    public event EventHandler<TestProgressMessage>? Progress;

    /// <summary>The test cases this agent can run on a master of this protocol, in the order a run uses them.</summary>
    public static IReadOnlyList<IDeviceTest> Available(MasterProtocol protocol) =>
        protocol == MasterProtocol.CanOpen ? CanOpenTests.All() : IoLinkTests.All();

    /// <summary>What the test cases are, without running them (direct method <c>listTests</c>).</summary>
    public static IReadOnlyList<TestCaseInfo> Catalog(MasterProtocol protocol) =>
        protocol == MasterProtocol.CanOpen ? CanOpenTests.Catalog() : IoLinkTests.Catalog();

    /// <summary>
    ///     Starts a run in the background and returns its state at once, or an error: another run is still going on
    ///     the port, or none of the test cases fits the device.
    /// </summary>
    /// <param name="session">The master; reads and writes go through it, so they are serialized with the Portal's.</param>
    /// <param name="port">Port (0-based) or CANopen node-ID.</param>
    /// <param name="tests">The cases to run, already picked from <see cref="Available" />.</param>
    /// <param name="device">The device description the Portal sent with the request.</param>
    public bool TryStart(IMasterSession session, int port, IReadOnlyList<IDeviceTest> tests, DeviceModel device,
        out TestRunState? state, out string? error)
    {
        state = null;
        var masterId = session.Configuration.Id.ToString();
        var applicable = tests.Where(t => t.AppliesTo(device)).ToList();
        if (applicable.Count == 0)
        {
            error = "None of the test cases fits this device.";
            return false;
        }

        Run run;
        lock (_gate)
        {
            Forget();
            if (_runs.Values.FirstOrDefault(r =>
                    r.Status == TestRunStatus.Running && r.MasterId == masterId && r.Port == port) is { } active)
            {
                error = $"A test run is already going on this port (runId {active.RunId}).";
                return false;
            }

            run = new Run(Guid.NewGuid().ToString("N"), masterId, port, device,
                applicable.Select(t => t.Id).ToList(), _time.GetUtcNow());
            if (locks != null)
            {
                var now = _time.GetUtcNow();
                var estimate = applicable.Sum(t => t.Writes ? RunEstimates.DefaultWriteSeconds : RunEstimates.DefaultReadSeconds);
                run.PortLock = locks.TryAcquire(masterId, port,
                    new PortHolder(PortHolderKind.Test, run.RunId, "runTest", null, now, now + TimeSpan.FromSeconds(estimate)),
                    out var holder);
                if (run.PortLock == null)
                {
                    var display = PortLocks.DisplayPort(session.Type.Protocol, port);
                    error = holder != null
                        ? PortLocks.BusyMessage(display, holder)
                        : $"port {display} is busy with a write; try again in a moment.";
                    return false;
                }
            }

            _runs[run.RunId] = run;
        }

        var context = new TestContext(new SessionTestTarget(session, port), device);
        run.Task = Task.Run(() => RunAsync(run, applicable, context));
        error = null;
        state = run.ToState(_time.GetUtcNow());
        return true;
    }

    /// <summary>State of a run, or null when the id is unknown or the run has been forgotten.</summary>
    public TestRunState? Get(string runId)
    {
        lock (_gate)
        {
            Forget();
            return _runs.GetValueOrDefault(runId)?.ToState(_time.GetUtcNow());
        }
    }

    /// <summary>The run going on a port right now, or null.</summary>
    public TestRunState? ActiveOn(string masterId, int port)
    {
        lock (_gate)
            return _runs.Values
                .FirstOrDefault(r => r.Status == TestRunStatus.Running && r.MasterId == masterId && r.Port == port)
                ?.ToState(_time.GetUtcNow());
    }

    /// <summary>
    ///     Asks a run to stop. The running test case still writes back what it had written, so the device is left as
    ///     it was. False when the id is unknown or the run is already over.
    /// </summary>
    public bool Cancel(string runId)
    {
        Run? run;
        lock (_gate) run = _runs.GetValueOrDefault(runId);
        if (run == null || run.Status != TestRunStatus.Running) return false;
        run.Stop.Cancel();
        return true;
    }

    private async Task RunAsync(Run run, IReadOnlyList<IDeviceTest> tests, TestContext context)
    {
        // Reported on the running thread, not through Progress<T>: the messages must be in order and all of them
        // out before the final "done" message, so a client that only follows the stream sees the whole run.
        var progress = new InlineProgress(p => Report(run, p));
        try
        {
            run.Result = await TestRunner.RunAsync(tests, context, progress, run.Stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // TestRunner turns a failing test case into a result, so only something outside a case gets here.
            _logger.LogWarning(ex, "Test run {RunId} failed", run.RunId);
            run.Result = run.Result with
            {
                FinishedAt = _time.GetUtcNow(),
                Tests = [.. run.Finished, Failed(tests, run, ex.Message)]
            };
        }

        lock (_gate)
        {
            run.Status = run.Result.Cancelled ? TestRunStatus.Cancelled : TestRunStatus.Finished;
            run.FinishedAt = _time.GetUtcNow();
            run.CurrentTestId = null;
        }

        run.PortLock?.Dispose();

        Send(new TestProgressMessage(run.MasterId, run.RunId, run.Port, null, null, null, true)
            { Status = run.Status, Result = run.Result });
    }

    private static TestCaseResult Failed(IReadOnlyList<IDeviceTest> tests, Run run, string message)
    {
        var test = tests.FirstOrDefault(t => !run.Finished.Any(f => f.Id == t.Id));
        var now = DateTimeOffset.UtcNow;
        return new TestCaseResult(test?.Id ?? "run", test?.Name ?? "Test run", now, now, [], message);
    }

    private void Report(Run run, TestProgress p)
    {
        lock (_gate)
        {
            run.CurrentTestId = p.TestId;
            if (p.Result != null) run.Finished.Add(p.Result);
        }

        Send(new TestProgressMessage(run.MasterId, run.RunId, run.Port, p.TestId, p.Check, p.Result, false));
    }

    private void Send(TestProgressMessage message)
    {
        try
        {
            Progress?.Invoke(this, message);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Test progress handler threw");
        }
    }

    /// <summary>Drops runs that finished more than <see cref="KeepFinishedFor" /> ago. Called while holding the lock.</summary>
    private void Forget()
    {
        var oldest = _time.GetUtcNow() - KeepFinishedFor;
        foreach (var old in _runs.Values.Where(r => r.FinishedAt is { } at && at < oldest).ToList())
        {
            _runs.Remove(old.RunId);
            old.Stop.Dispose();
        }
    }

    /// <summary>Reports on the calling thread, so the progress messages keep their order.</summary>
    private sealed class InlineProgress(Action<TestProgress> report) : IProgress<TestProgress>
    {
        public void Report(TestProgress value) => report(value);
    }

    private sealed class Run(
        string runId,
        string masterId,
        int port,
        DeviceModel device,
        IReadOnlyList<string> testIds,
        DateTimeOffset startedAt)
    {
        public string RunId { get; } = runId;
        public string MasterId { get; } = masterId;
        public int Port { get; } = port;
        public IReadOnlyList<string> TestIds { get; } = testIds;
        public DateTimeOffset StartedAt { get; } = startedAt;
        public CancellationTokenSource Stop { get; } = new();
        public List<TestCaseResult> Finished { get; } = [];
        public Task? Task { get; set; }
        public IDisposable? PortLock { get; set; }
        public TestRunStatus Status { get; set; } = TestRunStatus.Running;
        public DateTimeOffset? FinishedAt { get; set; }
        public string? CurrentTestId { get; set; }

        /// <summary>Complete when the run is over; while it runs, the cases that have finished so far.</summary>
        public TestRunResult Result { get; set; } = new(startedAt, startedAt, device.Protocol, port, device.VendorId,
            device.DeviceId, []);

        public TestRunState ToState(DateTimeOffset now) => new(RunId, MasterId, Port, TestIds, Status, StartedAt,
            FinishedAt, CurrentTestId,
            Status == TestRunStatus.Running
                ? Result with { FinishedAt = now, Tests = Finished.ToList() }
                : Result);
    }
}
