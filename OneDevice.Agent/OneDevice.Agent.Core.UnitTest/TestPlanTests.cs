using System.Collections.Concurrent;
using System.Text.Json;
using System.Xml.Linq;
using Moq;
using OneDevice.Agent.Core.Cloud;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Agent.Core.Local;
using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Plans;
using OneDevice.Agent.Core.Testing;
using OneDevice.Master.Testing;

namespace OneDevice.Agent.Core.UnitTest;

/// <summary>
///     Test plans and the run queue: plan validation, queue order and parallelism, port locks, restart → aborted,
///     append-only results, JSON and JUnit output, and the agent's plan/run commands.
/// </summary>
public class TestPlanTests
{
    private static readonly Guid BenchId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid LineId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private const string Plan = """
        name: Bench all sensors
        label: FW 1.4.2
        targets:
          - master: Bench
            ports: all
            tests: all
        """;

    private static DeviceSnapshot Ub6000() =>
        new(new DeviceModel(TestProtocols.IoLink, 1, 3147528, null, [], "IODD-Finder"), "1.1 2023-05-04");

    private static SensorIdentity Sensor(int port) => new()
    {
        VendorId = 1, DeviceId = 3147528, IoLinkRevision = "1.1", ProcessDataInBits = 16, VendorName = "Pepperl+Fuchs",
        ProductName = "UB6000-F42-2EP-IO-V15", SerialNumber = $"SN{port}", FirmwareRevision = "1.4.2",
        HardwareRevision = "2"
    };

    /// <summary>An 8-port IO-Link master with a UB6000 on each of the given ports (0-based).</summary>
    private static Mock<IMasterSession> Master(Guid id, string name, params int[] sensorPorts)
    {
        var session = new Mock<IMasterSession>();
        session.SetupGet(s => s.Configuration).Returns(new MasterConfiguration
            { Id = id, Name = name, SensorPorts = [.. sensorPorts] });
        session.SetupGet(s => s.Type).Returns(MasterCatalog.JsonIntegration);
        session.SetupGet(s => s.IsConnected).Returns(true);
        session.SetupGet(s => s.Ports).Returns(sensorPorts
            .Select(p => new PortStatus(p, PortState.SensorFound, Sensor(p))).ToList());
        session.SetupGet(s => s.Events).Returns(new PortEventLog());
        session.Setup(s => s.ReadAsync(It.IsAny<int>(), It.IsAny<ushort>(), It.IsAny<byte>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IsduResult(true, [0x01], 0, 0, "OK"));
        session.Setup(s => s.WriteAsync(It.IsAny<int>(), It.IsAny<ushort>(), It.IsAny<byte>(), It.IsAny<byte[]>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IsduResult(true, [], 0, 0, "OK"));
        session.Setup(s => s.SetPortModeAsync(It.IsAny<int>(), It.IsAny<PortMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IsduResult(true, [], 0, 0, "OK"));
        return session;
    }

    // ---- plan format ----

    [Fact]
    public void The_proposed_plan_format_parses()
    {
        var plan = TestPlanParser.Parse("""
            name: Comtrol all sensors
            label: FW 1.4.2
            targets:
              - master: Comtrol
                ports: all
                tests: all
              - master: TMG bench
                ports: [1, 3]
                tests: [SDCI_TC_0149, SDCI_TC_0152]
            """, out var errors);

        Assert.Empty(errors);
        Assert.NotNull(plan);
        Assert.Equal("comtrol-all-sensors", plan.Id);
        Assert.Equal("FW 1.4.2", plan.Label);
        Assert.Null(plan.Targets[0].Ports);
        Assert.Null(plan.Targets[0].Tests);
        Assert.Equal([1, 3], plan.Targets[1].Ports);
        Assert.Equal(["SDCI_TC_0149", "SDCI_TC_0152"], plan.Targets[1].Tests);
    }

    [Fact]
    public void An_unknown_key_is_reported_with_a_hint_and_its_line()
    {
        TestPlanParser.Parse("""
            name: x
            targets:
              - master: Bench
                ports: all
                test: all
            """, out var errors);

        var error = Assert.Single(errors, e => e.Path == "targets[0].test");
        Assert.Contains("did you mean 'tests'?", error.Message);
        Assert.Equal(5, error.Line);
        Assert.Contains(errors, e => e.Path == "targets[0].tests" && e.Message.Contains("missing"));
        TestPlanParser.Parse("name: x\ntargets:\n  - master: a\n    ports: all\n    tset: all\n", out errors);
        Assert.Contains(errors, e => e.Message.Contains("did you mean 'tests'?"));
    }

    [Fact]
    public void Every_shape_error_is_reported_not_only_the_first()
    {
        TestPlanParser.Parse("""
            label: x
            targets:
              - master: Bench
                ports: [1, 1, two]
                tests: []
            """, out var errors);

        Assert.Contains(errors, e => e.Path == "name" && e.Message.Contains("missing"));
        Assert.Contains(errors, e => e.Path == "targets[0].ports[1]" && e.Message.Contains("twice"));
        Assert.Contains(errors, e => e.Path == "targets[0].ports[2]" && e.Message.Contains("'two'"));
        Assert.Contains(errors, e => e.Path == "targets[0].tests" && e.Message.Contains("empty"));
    }

    [Fact]
    public void A_yaml_syntax_error_carries_its_line()
    {
        Assert.Null(TestPlanParser.Parse("name: x\ntargets: [\n  - master: a\n", out var errors));
        Assert.NotNull(Assert.Single(errors).Line);
    }

    // ---- plan against the agent ----

    [Fact]
    public void Unknown_masters_ports_and_tests_are_reported_before_anything_runs()
    {
        var plan = TestPlanParser.Parse("""
            name: x
            targets:
              - master: Benhc
                ports: all
                tests: all
              - master: Bench
                ports: [9, 3]
                tests: [SDCI_TC_9999, SDCI_TC_0318, CANOPEN_TC_IDENT, SDCI_TC_0149]
            """, out _)!;

        Assert.Null(PlanResolver.Resolve(plan, [Master(BenchId, "Bench", 0, 1).Object], out var errors));

        Assert.Contains(errors, e => e.Path == "targets[0].master" && e.Message.Contains("known: Bench"));
        Assert.Contains(errors, e => e.Path == "targets[1].ports[0]" && e.Message.Contains("ports 1..8"));
        Assert.Contains(errors, e => e.Path == "targets[1].ports[1]" &&
                                     e.Message.Contains("not set up as a sensor port") && e.Message.Contains("1, 2"));
        Assert.Contains(errors, e => e.Path == "targets[1].tests[0]" && e.Message.Contains("unknown test case"));
        Assert.Contains(errors, e => e.Path == "targets[1].tests[1]" && e.Message.Contains("person at the sensor"));
        Assert.Contains(errors, e => e.Path == "targets[1].tests[2]" && e.Message.Contains("CANopen test case"));
        Assert.DoesNotContain(errors, e => e.Path == "targets[1].tests[3]");
    }

    [Fact]
    public void A_port_is_tested_once_per_run_and_masters_are_found_by_id_too()
    {
        var plan = TestPlanParser.Parse($"""
            name: x
            targets:
              - master: {BenchId}
                ports: [2]
                tests: all
              - master: bench
                ports: [1, 2]
                tests: all
            """, out _)!;

        Assert.Null(PlanResolver.Resolve(plan, [Master(BenchId, "Bench", 0, 1).Object], out var errors));
        var error = Assert.Single(errors);
        Assert.Contains("port 2 is already in targets[0]", error.Message);
    }

    // ---- the queue ----

    [Fact]
    public async Task One_master_tests_its_ports_one_after_another_in_plan_order()
    {
        var log = new Log();
        await using var bench = new Bench([Master(BenchId, "Bench", 0, 1, 2)], [new RecordingTest("T1", log)]);

        var run = Start(bench, Plan.Replace("ports: all", "ports: [3, 1, 2]"));
        await bench.Queue.WhenIdleAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["start 2", "end 2", "start 0", "end 0", "start 1", "end 1"], log.Lines);
        var done = bench.Queue.Get(run.RunId)!;
        Assert.Equal(RunStatus.Finished, done.Status);
        Assert.Equal([3, 1, 2], done.Targets[0].Ports.Select(p => p.Port));
        Assert.All(done.Targets[0].Ports, p => Assert.Equal(PortRunStatus.Finished, p.Status));
    }

    [Fact]
    public async Task Several_masters_run_in_parallel()
    {
        var log = new Log();
        var gate = new Gate();
        await using var bench = new Bench([Master(BenchId, "Bench", 0), Master(LineId, "Line", 4)],
            [new RecordingTest("T1", log, gate)]);

        Start(bench, """
            name: both
            targets:
              - master: Bench
                ports: all
                tests: all
              - master: Line
                ports: all
                tests: all
            """);

        // both masters' first port started before either finished
        await log.WaitForAsync(l => l.Count(x => x.StartsWith("start")) == 2);
        Assert.Empty(log.Lines.Where(x => x.StartsWith("end")));
        gate.Open();
        await bench.Queue.WhenIdleAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(4, log.Lines.Count);
    }

    [Fact]
    public async Task A_second_run_on_the_same_master_waits_behind_the_first()
    {
        var log = new Log();
        var gate = new Gate();
        await using var bench = new Bench([Master(BenchId, "Bench", 0, 1)], [new RecordingTest("T1", log, gate)]);

        var first = Start(bench, Plan.Replace("ports: all", "ports: [1]"));
        await log.WaitForAsync(l => l.Count == 1);
        var second = Start(bench, Plan.Replace("ports: all", "ports: [2]").Replace("Bench all", "Second"));
        await Task.Delay(100);

        Assert.Equal(RunStatus.Queued, bench.Queue.Get(second.RunId)!.Status);
        Assert.Equal(["start 0"], log.Lines);
        gate.Open();
        await bench.Queue.WhenIdleAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["start 0", "end 0", "start 1", "end 1"], log.Lines);
        Assert.Equal(RunStatus.Finished, bench.Queue.Get(first.RunId)!.Status);
        Assert.Equal(RunStatus.Finished, bench.Queue.Get(second.RunId)!.Status);
    }

    [Fact]
    public async Task Cancel_stops_one_run_restores_what_it_wrote_and_leaves_the_other_run_alone()
    {
        var log = new Log();
        var gate = new Gate();
        await using var bench = new Bench([Master(BenchId, "Bench", 0, 1), Master(LineId, "Line", 4)],
            [new RecordingTest("W1", log, gate, writes: true)]);

        var cancelled = Start(bench, Plan.Replace("ports: all", "ports: [1, 2]"));
        var other = Start(bench, Plan.Replace("Bench", "Line").Replace("Line all", "Other"));
        await log.WaitForAsync(l => l.Count(x => x.StartsWith("start")) == 2);

        Assert.True(bench.Queue.Cancel(cancelled.RunId));
        await log.WaitForAsync(l => l.Contains("restore 0"));
        gate.Open();
        await bench.Queue.WhenIdleAsync(TimeSpan.FromSeconds(10));

        var run = bench.Queue.Get(cancelled.RunId)!;
        Assert.Equal(RunStatus.Cancelled, run.Status);
        Assert.Equal(PortRunStatus.Cancelled, run.Targets[0].Ports[0].Status);
        Assert.True(run.Targets[0].Ports[0].Result!.Cancelled);
        Assert.Equal(PortRunStatus.Cancelled, run.Targets[0].Ports[1].Status); // never started
        Assert.DoesNotContain("start 1", log.Lines);
        Assert.Equal(RunStatus.Finished, bench.Queue.Get(other.RunId)!.Status);
        Assert.False(bench.Queue.Cancel(cancelled.RunId)); // over
    }

    [Fact]
    public async Task A_sensor_without_a_device_description_is_reported_and_nothing_runs()
    {
        var log = new Log();
        await using var bench = new Bench([Master(BenchId, "Bench", 0)], [new RecordingTest("T1", log)]);
        var plan = TestPlanParser.Parse(Plan, out _)!;

        var preview = bench.Queue.Preview(plan, [], out _)!;
        Assert.False(preview.CanStart);
        Assert.Contains("No device description", preview.Ports[0].Problem);
        Assert.Equal(new PreviewDevice(TestProtocols.IoLink, 1, 3147528), preview.Ports[0].NeedsDevice);

        Assert.Null(bench.Queue.Enqueue(new RunRequest(plan, [], RunStarter.Api), out var errors));
        Assert.Contains("No device description", Assert.Single(errors).Message);
        Assert.Empty(bench.Queue.List());
        Assert.Empty(log.Lines);
    }

    [Fact]
    public async Task A_description_sent_once_is_kept_for_later_runs()
    {
        await using var bench = new Bench([Master(BenchId, "Bench", 0)], [new RecordingTest("T1", new Log())]);
        var plan = TestPlanParser.Parse(Plan, out _)!;

        Start(bench, Plan);
        await bench.Queue.WhenIdleAsync(TimeSpan.FromSeconds(10));
        var again = bench.Queue.Enqueue(new RunRequest(plan, [], new RunStarter("cli")), out var errors);

        Assert.Empty(errors);
        Assert.NotNull(again);
        Assert.Equal("1.1 2023-05-04", again.Targets[0].Ports[0].Sensor!.Descriptor!.Version);
    }

    [Fact]
    public async Task Preview_says_what_runs_where_what_writes_and_how_long()
    {
        await using var bench = new Bench([Master(BenchId, "Bench", 0, 1), Master(LineId, "Line", 4)],
            [new RecordingTest("R1", new Log()), new RecordingTest("W1", new Log(), writes: true)]);
        var plan = TestPlanParser.Parse("""
            name: both
            targets:
              - master: Bench
                ports: all
                tests: all
              - master: Line
                ports: all
                tests: [R1]
            """, out _)!;

        var preview = bench.Queue.Preview(plan, [Ub6000()], out _)!;

        Assert.True(preview.CanStart);
        Assert.Equal(3, preview.Ports.Count);
        Assert.Equal([1, 2, 5], preview.Ports.Select(p => p.Port));
        Assert.Equal("SN0", preview.Ports[0].Sensor!.SerialNumber);
        Assert.Contains(preview.Ports[0].Tests, t => t is { Id: "W1", Writes: true });
        Assert.Equal(RunEstimates.DefaultReadSeconds + RunEstimates.DefaultWriteSeconds, preview.Ports[0].EstimatedSeconds);
        // masters in parallel: the longer master decides
        Assert.Equal(2 * (RunEstimates.DefaultReadSeconds + RunEstimates.DefaultWriteSeconds), preview.EstimatedSeconds);
    }

    // ---- port locks ----

    [Fact]
    public async Task While_a_run_holds_a_port_writes_and_tests_are_refused_but_reads_work()
    {
        var gate = new Gate();
        var log = new Log();
        var master = Master(BenchId, "Bench", 0);
        await using var bench = new Bench([master], [new RecordingTest("T1", log, gate)]);
        var api = new LocalAgentApi(() => [master.Object], "1.2.3", new TestRunRegistry(locks: bench.Locks),
            bench.Locks, () => bench.Commands);
        var id = BenchId.ToString();

        var run = Start(bench, Plan);
        await log.WaitForAsync(l => l.Count == 1);

        var write = await api.InvokeAsync(id, "writeParameter", """{"port":0,"index":60,"subindex":1,"data":"01"}""", default);
        Assert.Equal(409, write.Status);
        Assert.Contains($"port 1 is busy with run {run.RunId} (Bench all sensors) until about", write.Json);
        Assert.Equal(409, (await api.InvokeAsync(id, "setPortMode", """{"port":0,"mode":"preoperate"}""", default)).Status);
        var test = await api.InvokeAsync(id, "runTest",
            JsonSerializer.Serialize(new RunTestRequest(0, null, Ub6000().Device), CloudJson.Options), default);
        Assert.Equal(409, test.Status);
        Assert.Contains("is busy with run", test.Json);
        Assert.Equal(200, (await api.InvokeAsync(id, "readParameter", """{"port":0,"index":16}""", default)).Status);
        var busy = api.GetMaster(id)!.Ports["port0"].Busy;
        Assert.Equal(run.RunId, busy!.RunId);

        gate.Open();
        await bench.Queue.WhenIdleAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(200, (await api.InvokeAsync(id, "writeParameter",
            """{"port":0,"index":60,"subindex":1,"data":"01"}""", default)).Status);
        Assert.Null(api.GetMaster(id)!.Ports["port0"].Busy);
    }

    [Fact]
    public async Task A_run_waits_for_a_write_in_progress_then_takes_the_port()
    {
        var locks = new PortLocks();
        var holder = new PortHolder(PortHolderKind.Run, "r1", "x", "p", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var write = locks.TryBeginWrite("m", 0, out _)!;

        var acquire = locks.AcquireAsync("m", 0, holder, TimeSpan.FromSeconds(5), default);
        await Task.Delay(100);
        Assert.False(acquire.IsCompleted);
        write.Dispose();
        var (taken, _) = await acquire;

        Assert.NotNull(taken);
        Assert.Null(locks.TryBeginWrite("m", 0, out var current));
        Assert.Equal("r1", current!.RunId);
        taken.Dispose();
        Assert.Null(locks.Holder("m", 0));
    }

    [Fact]
    public async Task A_single_test_run_holds_its_port_against_plan_runs()
    {
        var master = Master(BenchId, "Bench", 0);
        var gate = new Gate();
        var log = new Log();
        await using var bench = new Bench([master], [new RecordingTest("T1", log)]);
        var registry = new TestRunRegistry(locks: bench.Locks);
        Assert.True(registry.TryStart(master.Object, 0, [new RecordingTest("X", new Log(), gate)], Ub6000().Device,
            out _, out _));

        var run = Start(bench, Plan);
        await bench.Queue.WhenIdleAsync(TimeSpan.FromSeconds(10));
        gate.Open();

        var port = bench.Queue.Get(run.RunId)!.Targets[0].Ports[0];
        Assert.Equal(PortRunStatus.Error, port.Status);
        Assert.Contains("port 1 is busy with test run", port.Error);
        Assert.Empty(log.Lines);
    }

    // ---- results on disk ----

    [Fact]
    public async Task After_a_restart_an_unfinished_run_is_aborted_and_never_resumed()
    {
        var log = new Log();
        var gate = new Gate();
        var bench = new Bench([Master(BenchId, "Bench", 0, 1)], [new RecordingTest("W1", log, gate, writes: true)]);
        var run = Start(bench, Plan);
        await log.WaitForAsync(l => l.Count == 1);
        // the process dies: nothing finishes the run, run.json still says running
        Assert.Equal(RunStatus.Running, bench.Queue.Store.Get(run.RunId)!.Status);

        var restarted = new RunQueue(() => [Master(BenchId, "Bench", 0, 1).Object], new RunStore(bench.Results),
            new DeviceSnapshotCache(bench.DevicesDir), new PortLocks(), Bench.Agent, available: _ => [new RecordingTest("W1", log)]);
        Assert.Equal([run.RunId], restarted.Start());

        var aborted = restarted.Get(run.RunId)!;
        Assert.Equal(RunStatus.Aborted, aborted.Status);
        Assert.Contains("not resumed", aborted.Note);
        Assert.Equal([PortRunStatus.Aborted, PortRunStatus.Aborted], aborted.Targets[0].Ports.Select(p => p.Status));
        Assert.NotNull(aborted.FinishedAt);
        await Task.Delay(100);
        Assert.Equal(["start 0"], log.Lines); // nothing ran again
        gate.Open();
        await bench.DisposeAsync();
    }

    [Fact]
    public async Task A_finished_run_is_never_changed()
    {
        await using var bench = new Bench([Master(BenchId, "Bench", 0)], [new RecordingTest("T1", new Log())]);
        var run = Start(bench, Plan);
        await bench.Queue.WhenIdleAsync(TimeSpan.FromSeconds(10));
        var done = bench.Queue.Get(run.RunId)!;

        done.Label = "changed";
        Assert.Throws<InvalidOperationException>(() => bench.Queue.Store.Update(done));
        Assert.Throws<InvalidOperationException>(() => bench.Queue.Store.Finish(done));
        var json = Path.Combine(bench.Results, run.RunId, "run.json");
        Assert.True(File.GetAttributes(json).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal("FW 1.4.2", bench.Queue.Get(run.RunId)!.Label);
    }

    [Fact]
    public async Task A_run_keeps_the_exact_plan_json_with_everything_recorded_and_junit_per_port()
    {
        await using var bench = new Bench([Master(BenchId, "Bench", 0, 1)],
            [new RecordingTest("T1", new Log()), new FailingTest("T2")]);
        var run = Start(bench, Plan, new RunStarter("user", "Rahul"));
        await bench.Queue.WhenIdleAsync(TimeSpan.FromSeconds(10));
        var folder = Path.Combine(bench.Results, run.RunId);

        Assert.Equal(Plan, File.ReadAllText(Path.Combine(folder, "plan.yaml")));
        Assert.True(File.Exists(Path.Combine(folder, "devices", "iolink-1-3147528.json")));

        var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "run.json"))).RootElement;
        Assert.Equal(run.RunId, json.GetProperty("runId").GetString());
        Assert.Equal("finished", json.GetProperty("status").GetString());
        Assert.Equal("Rahul", json.GetProperty("startedBy").GetProperty("name").GetString());
        Assert.Equal("user", json.GetProperty("startedBy").GetProperty("kind").GetString());
        Assert.Equal("agent-1", json.GetProperty("agent").GetProperty("id").GetString());
        Assert.Equal("1.2.3", json.GetProperty("agent").GetProperty("version").GetString());
        Assert.True(json.GetProperty("testPackages").TryGetProperty("OneDevice.Master.IoLink.Testing", out _));
        Assert.EndsWith("Z", json.GetProperty("startedAt").GetString()!.Replace("+00:00", "Z"));
        var master = json.GetProperty("targets")[0].GetProperty("master");
        Assert.Equal(BenchId.ToString(), master.GetProperty("id").GetString());
        Assert.Equal("JsonIntegration", master.GetProperty("type").GetString());
        var port = json.GetProperty("targets")[0].GetProperty("ports")[1];
        var sensor = port.GetProperty("sensor");
        Assert.Equal("SN1", sensor.GetProperty("serialNumber").GetString());
        Assert.Equal("1.4.2", sensor.GetProperty("firmwareRevision").GetString());
        Assert.Equal(3147528, sensor.GetProperty("deviceId").GetInt32());
        Assert.Equal("1.1 2023-05-04", sensor.GetProperty("descriptor").GetProperty("version").GetString());
        var tests = port.GetProperty("result").GetProperty("tests");
        Assert.Equal("passed", tests[0].GetProperty("verdict").GetString());
        Assert.Equal("failed", tests[1].GetProperty("verdict").GetString());
        Assert.True(tests[0].TryGetProperty("finishedAt", out _));
        var summary = json.GetProperty("summary");
        Assert.Equal(2, summary.GetProperty("passed").GetInt32());
        Assert.Equal(2, summary.GetProperty("failed").GetInt32());

        var junit = XDocument.Load(Path.Combine(folder, "junit.xml")).Root!;
        Assert.Equal("testsuites", junit.Name.LocalName);
        var suites = junit.Elements("testsuite").ToList();
        Assert.Equal(2, suites.Count);
        Assert.Equal("Bench port 2 – UB6000-F42-2EP-IO-V15 (1/3147528)", suites[1].Attribute("name")!.Value);
        Assert.Equal("4", junit.Attribute("tests")!.Value);
        Assert.Equal("2", junit.Attribute("failures")!.Value);
    }

    [Fact]
    public async Task MarkUploaded_marks_only_runs_that_are_over_and_never_touches_their_files()
    {
        var gate = new Gate();
        await using var bench = new Bench([Master(BenchId, "Bench", 0)], [new RecordingTest("T1", new Log(), gate)]);
        var first = Start(bench, Plan);
        await Task.Delay(50);

        // still running: not offered for pick-up, and not marked
        var pending = await bench.Commands.HandleAsync("listRuns", """{"uploaded":false}""", default);
        Assert.DoesNotContain(first.RunId, pending.Json);
        var early = await bench.Commands.HandleAsync("markUploaded",
            $$"""{"runIds":["{{first.RunId}}","20990101T000000Z-abcdef"]}""", default);
        var answer = JsonDocument.Parse(early.Json).RootElement;
        Assert.Equal(first.RunId, answer.GetProperty("notOver")[0].GetString());
        Assert.Equal("20990101T000000Z-abcdef", answer.GetProperty("unknown")[0].GetString());
        Assert.Equal(0, answer.GetProperty("marked").GetArrayLength());

        gate.Open();
        await bench.Queue.WhenIdleAsync(TimeSpan.FromSeconds(10));
        var folder = Path.Combine(bench.Results, first.RunId);
        var before = Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
            .ToDictionary(f => f, f => (File.ReadAllBytes(f), File.GetLastWriteTimeUtc(f)));
        Assert.Contains(first.RunId, (await bench.Commands.HandleAsync("listRuns", """{"uploaded":false}""", default)).Json);

        var marked = await bench.Commands.HandleAsync("markUploaded", $$"""{"runIds":["{{first.RunId}}"]}""", default);
        Assert.Equal(200, marked.Status);
        Assert.Equal(first.RunId, JsonDocument.Parse(marked.Json).RootElement.GetProperty("marked")[0].GetString());
        var at = bench.Queue.Store.UploadedAt(first.RunId);
        Assert.NotNull(at);
        Assert.Equal(at, bench.Queue.Store.MarkUploaded(first.RunId)); // the first mark stays

        // the run's own files are exactly as before; the mark lives in uploads/
        var after = Directory.GetFiles(folder, "*", SearchOption.AllDirectories);
        Assert.Equal(before.Keys.Order(), after.Order());
        foreach (var file in after)
        {
            Assert.Equal(before[file].Item1, File.ReadAllBytes(file));
            Assert.Equal(before[file].Item2, File.GetLastWriteTimeUtc(file));
        }

        Assert.True(File.Exists(Path.Combine(bench.Uploads, first.RunId + ".json")));

        var second = Start(bench, Plan);
        await bench.Queue.WhenIdleAsync(TimeSpan.FromSeconds(10));
        var notUploaded = JsonDocument.Parse((await bench.Commands.HandleAsync("listRuns", """{"uploaded":false}""", default)).Json)
            .RootElement.GetProperty("runs");
        Assert.Equal([second.RunId], notUploaded.EnumerateArray().Select(r => r.GetProperty("runId").GetString()));
        var uploaded = JsonDocument.Parse((await bench.Commands.HandleAsync("listRuns", """{"uploaded":true}""", default)).Json)
            .RootElement.GetProperty("runs");
        Assert.Equal(first.RunId, uploaded[0].GetProperty("runId").GetString());
        Assert.True(uploaded[0].TryGetProperty("uploadedAt", out _));
        Assert.Contains("\"uploadedAt\"", (await bench.Commands.HandleAsync("getRun", $$"""{"runId":"{{first.RunId}}"}""", default)).Json);
        Assert.DoesNotContain("\"uploadedAt\"", (await bench.Commands.HandleAsync("getRun", $$"""{"runId":"{{second.RunId}}"}""", default)).Json);
        Assert.Equal(400, (await bench.Commands.HandleAsync("markUploaded", "{}", default)).Status);
    }

    // ---- commands ----

    [Fact]
    public async Task Plan_and_run_commands_answer_on_the_agent_route_and_on_every_master()
    {
        var master = Master(BenchId, "Bench", 0);
        await using var bench = new Bench([master], [new RecordingTest("T1", new Log())]);
        var api = new LocalAgentApi(() => [master.Object], "1.2.3", null, bench.Locks, () => bench.Commands);

        var bad = await api.InvokeAgentAsync("savePlan", JsonSerializer.Serialize(new { yaml = "name: x\ntargets: []" }), default);
        Assert.Equal(400, bad.Status);
        Assert.Contains("\"errors\"", bad.Json);

        var saved = await api.InvokeAgentAsync("savePlan", JsonSerializer.Serialize(new { yaml = Plan }), default);
        Assert.Equal(200, saved.Status);
        Assert.Contains("\"id\":\"bench-all-sensors\"", saved.Json);
        var listed = await api.InvokeAsync(BenchId.ToString(), "listPlans", "", default); // through a master
        Assert.Contains("Bench all sensors", listed.Json);
        var got = await api.InvokeAsync(BenchId.ToString(), "getPlan", """{"id":"Bench all sensors"}""", default);
        Assert.Contains("FW 1.4.2", got.Json);

        var started = await api.InvokeAgentAsync("startRun", JsonSerializer.Serialize(new
        {
            planId = "bench-all-sensors", devices = new[] { Ub6000() }, startedBy = new { kind = "user", name = "Rahul" }
        }, CloudJson.Options), default);
        Assert.Equal(200, started.Status);
        var runId = JsonDocument.Parse(started.Json).RootElement.GetProperty("runId").GetString()!;
        await bench.Queue.WhenIdleAsync(TimeSpan.FromSeconds(10));

        var run = await api.InvokeAgentAsync("getRun", $$"""{"runId":"{{runId}}"}""", default);
        Assert.Contains("\"status\":\"finished\"", run.Json);
        Assert.Contains("\"planYaml\":\"name: Bench all sensors", run.Json);
        var runs = await api.InvokeAgentAsync("listRuns", """{"plan":"bench-all-sensors"}""", default);
        Assert.Contains(runId, runs.Json);
        Assert.Equal(404, (await api.InvokeAgentAsync("getRun", """{"runId":"../x"}""", default)).Status);
        Assert.Contains("false", (await api.InvokeAgentAsync("cancelRun", $$"""{"runId":"{{runId}}"}""", default)).Json);
        Assert.Contains("true", (await api.InvokeAgentAsync("deletePlan", """{"id":"bench-all-sensors"}""", default)).Json);
        Assert.Equal(404, (await api.InvokeAgentAsync("getPlan", """{"id":"bench-all-sensors"}""", default)).Status);
        Assert.Equal(404, (await api.InvokeAgentAsync("readParameter", "{}", default)).Status);
    }

    // ---- helpers ----

    private static RunRecord Start(Bench bench, string yaml, RunStarter? by = null)
    {
        var plan = TestPlanParser.Parse(yaml, out var parseErrors) ?? throw new InvalidOperationException(
            string.Join("; ", parseErrors));
        return bench.Queue.Enqueue(new RunRequest(plan, [Ub6000()], by ?? RunStarter.Api), out var errors)
               ?? throw new InvalidOperationException(string.Join("; ", errors));
    }

    /// <summary>A queue over mocked masters and given test cases, in a temporary data folder.</summary>
    private sealed class Bench : IAsyncDisposable
    {
        public static readonly RunAgent Agent = new("agent-1", "1.2.3", "BENCH-PC");
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "odplans-" + Guid.NewGuid().ToString("N")[..8]);

        public Bench(IReadOnlyList<Mock<IMasterSession>> masters, IReadOnlyList<IDeviceTest> tests)
        {
            Queue = new RunQueue(() => masters.Select(m => m.Object), new RunStore(Results), new DeviceSnapshotCache(DevicesDir),
                Locks, Agent, available: _ => tests) { WaitForWrites = TimeSpan.FromMilliseconds(200) };
            Commands = new PlanCommandHandler(new PlanStore(Path.Combine(_dir, "plans")), Queue);
        }

        public PortLocks Locks { get; } = new();
        public RunQueue Queue { get; }
        public PlanCommandHandler Commands { get; }
        public string Results => Path.Combine(_dir, "results");
        public string DevicesDir => Path.Combine(_dir, "devices");
        public string Uploads => Path.Combine(_dir, "uploads");

        public async ValueTask DisposeAsync()
        {
            await Queue.DisposeAsync();
            if (!Directory.Exists(_dir)) return;
            foreach (var file in Directory.GetFiles(_dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_dir, true);
        }
    }

    private sealed class Log
    {
        private readonly ConcurrentQueue<string> _lines = new();
        public List<string> Lines => [.. _lines];
        public void Add(string line) => _lines.Enqueue(line);

        public async Task WaitForAsync(Func<List<string>, bool> condition)
        {
            for (var i = 0; i < 500; i++)
            {
                if (condition(Lines)) return;
                await Task.Delay(10);
            }

            throw new TimeoutException("Log: " + string.Join(", ", Lines));
        }
    }

    private sealed class Gate
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Task => _open.Task;
        public void Open() => _open.TrySetResult();
    }

    /// <summary>Logs start and end per port; waits for the gate; a writing case "restores" in finally like the real ones.</summary>
    private sealed class RecordingTest(string id, Log log, Gate? gate = null, bool writes = false) : IDeviceTest
    {
        public string Id => id;
        public string Name => id + " name";
        public string Purpose => "Records";
        public string Reference => "–";
        public bool Writes => writes;
        public bool AppliesTo(DeviceModel device) => true;

        public async Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
            CancellationToken ct = default)
        {
            var started = DateTimeOffset.UtcNow;
            log.Add($"start {context.Port}");
            try
            {
                if (gate != null) await gate.Task.WaitAsync(ct);
            }
            finally
            {
                if (writes) log.Add($"restore {context.Port}");
            }

            log.Add($"end {context.Port}");
            return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow,
                [new TestCheck("Recorded", "–", "–", "–", TestVerdict.Passed)]);
        }
    }

    private sealed class FailingTest(string id) : IDeviceTest
    {
        public string Id => id;
        public string Name => id + " name";
        public string Purpose => "Fails";
        public string Reference => "–";
        public bool AppliesTo(DeviceModel device) => true;

        public Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
            CancellationToken ct = default) =>
            Task.FromResult(new TestCaseResult(Id, Name, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                [new TestCheck("Value", "–", "1", "2", TestVerdict.Failed, "wrong")]));
    }
}
