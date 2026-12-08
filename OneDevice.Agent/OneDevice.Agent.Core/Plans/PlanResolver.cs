using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Testing;
using OneDevice.Master.Testing;

namespace OneDevice.Agent.Core.Plans;

/// <summary>A plan target matched to one of the agent's masters.</summary>
/// <param name="Ports">Protocol ports (IO-Link 0-based, CANopen node-IDs); null = every port with a sensor.</param>
/// <param name="Tests">The cases asked for; null = every unattended case.</param>
public sealed record ResolvedTarget(
    PlanTarget Target,
    Guid MasterId,
    RunMaster Master,
    MasterProtocol Protocol,
    IReadOnlyList<int>? Ports,
    IReadOnlyList<IDeviceTest>? Tests);

/// <summary>One port of a plan as it would run now: the sensor, its description, the cases, or why it cannot run.</summary>
/// <param name="Port">Protocol port (IO-Link 0-based, CANopen node-ID).</param>
/// <param name="DisplayPort">The port as in plans: IO-Link from 1, CANopen node-ID.</param>
/// <param name="Problem">Why the port cannot run (no sensor, no device description, ...); null when it can.</param>
public sealed record PlannedPort(
    ResolvedTarget Target,
    int Port,
    int DisplayPort,
    SensorIdentity? Sensor,
    DeviceSnapshot? Device,
    IReadOnlyList<IDeviceTest> Tests,
    int EstimatedSeconds,
    string? Problem)
{
    public string Path => $"{Target.Target.Path}.ports";
}

/// <summary>
///     Checks a plan against the agent: masters (id or name), ports (in range and set up as sensor ports), test cases
///     (known, of the master's protocol, unattended). Then, for preview and start, expands it to the ports as they are
///     now: which sensor, which description, which cases, how long.
/// </summary>
public static class PlanResolver
{
    /// <summary>The plan's targets matched to masters, or the errors (all of them).</summary>
    /// <param name="available">The test cases per protocol; default the shared packages' (<see cref="TestRunRegistry.Available" />).</param>
    public static IReadOnlyList<ResolvedTarget>? Resolve(TestPlan plan, IEnumerable<IMasterSession> sessions,
        out IReadOnlyList<PlanError> errors, Func<MasterProtocol, IReadOnlyList<IDeviceTest>>? available = null)
    {
        available ??= TestRunRegistry.Available;
        var all = sessions.ToList();
        var found = new List<PlanError>();
        errors = found;
        var resolved = new List<ResolvedTarget>();
        var used = new Dictionary<(Guid, int?), string>(); // master + port (null = all) → path

        foreach (var target in plan.Targets)
        {
            var before = found.Count;
            var session = FindMaster(target, all, found);
            if (session == null) continue;

            var protocol = session.Type.Protocol;
            var configured = session.Ports.Select(p => p.Port).OrderBy(p => p).ToList();
            List<int>? ports = null;
            if (target.Ports != null)
            {
                ports = [];
                for (var i = 0; i < target.Ports.Count; i++)
                {
                    var display = target.Ports[i];
                    var port = protocol == MasterProtocol.CanOpen ? display : display - 1;
                    var path = $"{target.Path}.ports[{i}]";
                    var range = protocol == MasterProtocol.CanOpen ? "node-IDs 1..127" : $"ports 1..{session.Type.PortCount}";
                    if (protocol == MasterProtocol.CanOpen ? display is < 1 or > 127 : display < 1 || display > session.Type.PortCount)
                        found.Add(new PlanError(path, $"{session.Configuration.Name} has no port {display} ({range}).",
                            target.Line));
                    else if (!configured.Contains(port))
                        found.Add(new PlanError(path,
                            $"port {display} is not set up as a sensor port of {session.Configuration.Name} " +
                            $"(sensor ports: {string.Join(", ", configured.Select(p => PortLocks.DisplayPort(protocol, p)))}).",
                            target.Line));
                    else ports.Add(port);
                }
            }

            // a port is tested once per run
            foreach (var port in ports?.Cast<int?>() ?? [null])
            {
                var clash = used.FirstOrDefault(u => u.Key.Item1 == session.Configuration.Id &&
                                                     (u.Key.Item2 == null || port == null || u.Key.Item2 == port));
                if (clash.Value != null)
                    found.Add(new PlanError($"{target.Path}.ports",
                        $"{session.Configuration.Name} " +
                        (port is { } p ? $"port {PortLocks.DisplayPort(protocol, p)}" : "(all ports)") +
                        $" is already in {clash.Value}; a port is tested once per run.", target.Line));
                else used[(session.Configuration.Id, port)] = target.Path;
            }

            var tests = Tests(target, protocol, found, available);
            if (found.Count == before)
                resolved.Add(new ResolvedTarget(target, session.Configuration.Id, MasterOf(session), protocol, ports, tests));
        }

        return found.Count == 0 ? resolved : null;
    }

    /// <summary>
    ///     The ports the plan covers right now, in plan order. A port with a <see cref="PlannedPort.Problem" /> cannot
    ///     run: no sensor, no device description, or one for another device.
    /// </summary>
    /// <param name="devices">Descriptions sent with the request; used before the cache.</param>
    public static IReadOnlyList<PlannedPort> Expand(IReadOnlyList<ResolvedTarget> targets,
        IEnumerable<IMasterSession> sessions, IReadOnlyList<DeviceSnapshot> devices, DeviceSnapshotCache cache,
        RunEstimates estimates, Func<MasterProtocol, IReadOnlyList<IDeviceTest>>? available = null)
    {
        available ??= TestRunRegistry.Available;
        var all = sessions.ToList();
        var planned = new List<PlannedPort>();
        foreach (var target in targets)
        {
            var session = all.FirstOrDefault(s => s.Configuration.Id == target.MasterId);
            if (session == null)
            {
                planned.Add(new PlannedPort(target, -1, 0, null, null, [], 0, $"{target.Master.Name} is not running."));
                continue;
            }

            var ports = target.Ports ?? session.Ports.Where(p => p.State == PortState.SensorFound).Select(p => p.Port)
                .OrderBy(p => p).ToList();
            if (ports.Count == 0)
                planned.Add(new PlannedPort(target, -1, 0, null, null, [], 0,
                    session.IsConnected
                        ? $"No port of {target.Master.Name} has a sensor right now."
                        : $"{target.Master.Name} is not connected."));
            foreach (var port in ports) planned.Add(Plan(target, session, port, devices, cache, estimates, available));
        }

        return planned;
    }

    private static PlannedPort Plan(ResolvedTarget target, IMasterSession session, int port,
        IReadOnlyList<DeviceSnapshot> devices, DeviceSnapshotCache cache, RunEstimates estimates,
        Func<MasterProtocol, IReadOnlyList<IDeviceTest>> available)
    {
        var display = PortLocks.DisplayPort(target.Protocol, port);
        var status = session.Ports.FirstOrDefault(p => p.Port == port);
        if (!session.IsConnected)
            return new PlannedPort(target, port, display, null, null, [], 0, ($"{target.Master.Name} is not connected."));
        if (status?.Sensor is not { } sensor)
            return new PlannedPort(target, port, display, null, null, [], 0,
                ($"No sensor on {target.Master.Name} port {display}" +
                        (status?.Error is { Length: > 0 } e ? $" ({e})." : ".")));

        var protocol = target.Protocol == MasterProtocol.CanOpen ? TestProtocols.CanOpen : TestProtocols.IoLink;
        var device = devices.FirstOrDefault(d => d.Device.Protocol == protocol && d.Device.VendorId == sensor.VendorId &&
                                                  d.Device.DeviceId == sensor.DeviceId)
                     ?? cache.Get(protocol, sensor.VendorId, sensor.DeviceId);
        if (device == null)
            return new PlannedPort(target, port, display, sensor, null, [], 0,
                ($"No device description for {Name(sensor)} (vendor {sensor.VendorId}, device {sensor.DeviceId}) " +
                        $"on {target.Master.Name} port {display}: start the run from the Portal once, it sends the " +
                        "description with the IODD/EDS."));

        var wanted = target.Tests ?? available(target.Protocol).Where(t => t.UserAction == null).ToList();
        var tests = wanted.Where(t => t.AppliesTo(device.Device)).ToList();
        if (tests.Count == 0)
            return new PlannedPort(target, port, display, sensor, device, [], 0,
                ($"None of the test cases fits {Name(sensor)} on {target.Master.Name} port {display}."));

        return new PlannedPort(target, port, display, sensor, device, tests,
            tests.Sum(t => estimates.Seconds(sensor.VendorId, sensor.DeviceId, t)), null);
    }

    private static string Name(SensorIdentity sensor) => sensor.ProductName ?? "the sensor";

    public static RunMaster MasterOf(IMasterSession session) => new(session.Configuration.Id.ToString(),
        session.Configuration.Name, session.Type.Key,
        session.Type.Protocol == MasterProtocol.CanOpen ? TestProtocols.CanOpen : TestProtocols.IoLink);

    private static IMasterSession? FindMaster(PlanTarget target, List<IMasterSession> sessions, List<PlanError> errors)
    {
        var path = $"{target.Path}.master";
        if (Guid.TryParse(target.Master, out var id) && sessions.FirstOrDefault(s => s.Configuration.Id == id) is { } byId)
            return byId;
        var byName = sessions.Where(s => string.Equals(s.Configuration.Name.Trim(), target.Master,
            StringComparison.OrdinalIgnoreCase)).ToList();
        switch (byName.Count)
        {
            case 1:
                return byName[0];
            case > 1:
                errors.Add(new PlanError(path,
                    $"{byName.Count} masters are called '{target.Master}'; use the master's id " +
                    $"({string.Join(", ", byName.Select(s => s.Configuration.Id))}).", target.Line));
                return null;
            default:
                var known = sessions.Select(s => s.Configuration.Name).OrderBy(n => n).ToList();
                errors.Add(new PlanError(path,
                    $"no master '{target.Master}' on this agent" +
                    (known.Count > 0 ? $" (known: {string.Join(", ", known)})." : " (no master is set up)."), target.Line));
                return null;
        }
    }

    private static IReadOnlyList<IDeviceTest>? Tests(PlanTarget target, MasterProtocol protocol, List<PlanError> errors,
        Func<MasterProtocol, IReadOnlyList<IDeviceTest>> catalog)
    {
        if (target.Tests == null) return null;
        var available = catalog(protocol);
        var tests = new List<IDeviceTest>();
        for (var i = 0; i < target.Tests.Count; i++)
        {
            var id = target.Tests[i];
            var path = $"{target.Path}.tests[{i}]";
            var test = available.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
            if (test == null)
            {
                var other = catalog(protocol == MasterProtocol.CanOpen
                        ? MasterProtocol.IoLink
                        : MasterProtocol.CanOpen)
                    .Any(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
                errors.Add(new PlanError(path,
                    (other
                        ? $"{id} is a {(protocol == MasterProtocol.CanOpen ? "IO-Link" : "CANopen")} test case; "
                        : $"unknown test case '{id}'; ") +
                    $"this master runs: {string.Join(", ", available.Where(t => t.UserAction == null).Select(t => t.Id))}.",
                    target.Line));
            }
            else if (test.UserAction != null)
                errors.Add(new PlanError(path,
                    $"{test.Id} needs a person at the sensor ({test.UserAction}) and cannot run from a plan.",
                    target.Line));
            else tests.Add(test);
        }

        return tests;
    }
}

/// <summary>
///     How long a test case takes: the median of earlier runs of the case on the same kind of device (from the results
///     folder), otherwise a rough default (longer for cases that write and restore).
/// </summary>
public sealed class RunEstimates
{
    public const int DefaultReadSeconds = 15;
    public const int DefaultWriteSeconds = 60;
    private readonly Lock _gate = new();
    private readonly Dictionary<(int, int, string), List<double>> _seen = new();

    public int Seconds(int vendorId, int deviceId, IDeviceTest test)
    {
        lock (_gate)
        {
            if (_seen.GetValueOrDefault((vendorId, deviceId, test.Id)) is { Count: > 0 } seen)
            {
                var sorted = seen.Order().ToList();
                return Math.Max(1, (int)Math.Ceiling(sorted[sorted.Count / 2]));
            }
        }

        return test.Writes ? DefaultWriteSeconds : DefaultReadSeconds;
    }

    /// <summary>Learns the durations of a finished port (only complete test cases).</summary>
    public void Add(int vendorId, int deviceId, TestRunResult result)
    {
        lock (_gate)
            foreach (var test in result.Tests.Where(t => t.Error == null))
            {
                var list = _seen.TryGetValue((vendorId, deviceId, test.Id), out var l) ? l : _seen[(vendorId, deviceId, test.Id)] = [];
                list.Add((test.FinishedAt - test.StartedAt).TotalSeconds);
                if (list.Count > 20) list.RemoveAt(0);
            }
    }

    /// <summary>Learns from every finished port of the stored runs.</summary>
    public void Learn(IEnumerable<RunRecord> runs)
    {
        foreach (var port in runs.SelectMany(r => r.AllPorts).Reverse())
            if (port is { Status: PortRunStatus.Finished, Sensor: { } s, Result: { } r }) Add(s.VendorId, s.DeviceId, r);
    }
}
