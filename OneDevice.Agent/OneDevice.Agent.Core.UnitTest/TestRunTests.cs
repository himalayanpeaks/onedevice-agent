using System.Text.Json;
using Moq;
using OneDevice.Agent.Core.Cloud;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Agent.Core.Local;
using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Testing;
using OneDevice.Master.CanOpen.Testing;
using OneDevice.Master.IoLink.Testing;
using OneDevice.Master.Testing;
using static DeviceDescriptor.Abstract.Definition;

namespace OneDevice.Agent.Core.UnitTest;

/// <summary>
///     The device test cases run by the agent: the target over a master session, the run registry and the four direct
///     methods (listTests, runTest, getTestRun, cancelTest), locally and from the cloud.
/// </summary>
public class TestRunTests
{
    private static readonly Guid MasterId = Guid.Parse("7d0c8b0e-2f5e-4a4b-9d6f-1a2b3c4d5e6f");

    /// <summary>Direct Parameter Page 1 of a UB6000: VendorID at bytes 7–8, DeviceID at 9–11.</summary>
    private static readonly byte[] Dpp1 =
        [0x00, 0x28, 0x00, 0x11, 0x11, 0x90, 0x00, 0x00, 0x01, 0x30, 0x07, 0x08, 0x00, 0x00, 0x00, 0x00];

    private static readonly byte[] ProductId = "70165295-100021"u8.ToArray();

    /// <summary>The snapshot the Portal sends with runTest: enough of a UB6000 for the identification test.</summary>
    private static DeviceModel Ub6000() => new(TestProtocols.IoLink, 1, 3147528,
        new DeviceIdentity(1, 3147528, [], [new DeviceVariant("70165295-100021", "UB6000-F42-2EP-IO-V15")],
            "Pepperl+Fuchs", "UB6000-F42-2EP-IO-V15"),
        [new DeviceParameter("STD_TN_V_ProductName", 18, 0, AccessType.R, DataType.CHAR, 512)]);

    private static DeviceModel Node() => new(TestProtocols.CanOpen, 0x1AB, 0x10203, null, []);

    private static Mock<IMasterSession> Session(MasterTypeInfo? type = null)
    {
        var session = new Mock<IMasterSession>();
        session.SetupGet(s => s.Configuration).Returns(new MasterConfiguration { Id = MasterId, Name = "Bench TMG" });
        session.SetupGet(s => s.Type).Returns(type ?? MasterCatalog.TmgUsbV2);
        session.SetupGet(s => s.IsConnected).Returns(true);
        session.SetupGet(s => s.Ports).Returns(new List<PortStatus>());
        session.SetupGet(s => s.Events).Returns(new PortEventLog());
        session.Setup(s => s.ReadAsync(0, 0x0000, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IsduResult(true, Dpp1, 0, 0, "OK"));
        session.Setup(s => s.ReadAsync(0, 0x0013, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IsduResult(true, ProductId, 0, 0, "OK"));
        return session;
    }

    private static TestRunRegistry Registry(TimeProvider? time = null) => new(time);

    private static LocalAgentApi Api(Mock<IMasterSession> session, TestRunRegistry tests) =>
        new(() => [session.Object], "1.2.3", tests);

    /// <summary>Waits for the run to be over (the run itself is a background task).</summary>
    private static async Task<TestRunState> FinishedAsync(TestRunRegistry tests, string runId)
    {
        for (var i = 0; i < 200; i++)
        {
            if (tests.Get(runId) is { Status: not TestRunStatus.Running } done) return done;
            await Task.Delay(10);
        }

        throw new TimeoutException($"Test run {runId} did not finish");
    }

    // ---- the target over a master session ----

    [Fact]
    public async Task The_target_reads_the_port_through_the_session()
    {
        var session = Session();

        var result = await new SessionTestTarget(session.Object, 0).ReadAsync(0x0000, 0);

        Assert.True(result.Success);
        Assert.Equal(Dpp1, result.Data);
        Assert.Equal(TestProtocols.IoLink, new SessionTestTarget(session.Object, 0).Protocol);
        Assert.Equal(3, new SessionTestTarget(session.Object, 3).Port);
    }

    [Fact]
    public async Task An_isdu_error_keeps_its_code_and_becomes_an_outcome()
    {
        var session = Session();
        session.Setup(s => s.WriteAsync(0, 60, 1, It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IsduResult(false, [], 0x80, 0x30, "out of range"));

        var result = await new SessionTestTarget(session.Object, 0).WriteAsync(60, 1, [0x01]);

        Assert.False(result.Success);
        Assert.Equal(AccessOutcome.OutOfRange, result.Outcome);
        Assert.Equal((uint)0x8030, result.ProtocolCode);
        Assert.Equal(0x8030, result.IsduError);
    }

    [Fact]
    public async Task A_canopen_abort_code_keeps_its_full_width()
    {
        var session = Session(MasterCatalog.IxxatCanOpen);
        session.Setup(s => s.WriteAsync(5, 0x1018, 1, It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IsduResult(false, [], 0, 0, "read only") { AbortCode = CanOpenErrors.ReadOnly });

        var target = new SessionTestTarget(session.Object, 5);
        var result = await target.WriteAsync(0x1018, 1, [0x01]);

        Assert.Equal(TestProtocols.CanOpen, target.Protocol);
        Assert.Equal(AccessOutcome.ReadOnly, result.Outcome);
        Assert.Equal(CanOpenErrors.ReadOnly, result.ProtocolCode);
    }

    [Fact]
    public async Task The_target_gives_the_events_of_its_port_only()
    {
        var session = Session();
        var log = new PortEventLog();
        session.SetupGet(s => s.Events).Returns(log);
        var now = DateTimeOffset.UtcNow;
        var first = log.Add(0, now, PortEventKind.Event, 0xFF91, 1, 1);
        log.Add(1, now, PortEventKind.CommunicationLost);
        log.Add(0, now, PortEventKind.CommunicationLost);
        log.Add(0, now, PortEventKind.CommunicationStarted, localGenerated: true);
        var target = new SessionTestTarget(session.Object, 0);

        var all = await target.EventsAfterAsync(0);
        var later = await target.EventsAfterAsync(first.Sequence);
        var cursor = await target.EventsAfterAsync(long.MaxValue);

        Assert.True(all.Success);
        Assert.Equal(log.LastSequence, all.LastSequence);
        Assert.Equal([DeviceEventKind.Event, DeviceEventKind.CommunicationLost, DeviceEventKind.CommunicationStarted],
            all.Events.Select(e => e.Kind));
        Assert.Equal(DeviceEvent.DsUploadRequest, all.Events[0].Code);
        Assert.Equal(DeviceEvent.ModeSingleShot, all.Events[0].Mode);
        Assert.True(all.Events[2].LocalGenerated);
        Assert.Equal(2, later.Events.Count);
        Assert.Empty(cursor.Events);
        Assert.Equal(log.LastSequence, cursor.LastSequence);
    }

    [Fact]
    public async Task The_target_switches_the_masters_data_storage_of_its_port()
    {
        var session = Session();
        session.Setup(s => s.IsDataStorageEnabled(2)).Returns(true);
        session.Setup(s => s.SetDataStorageAsync(2, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IsduResult(true, [], 0, 0, "OK"));
        session.Setup(s => s.SetDataStorageAsync(2, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IsduResult(false, [], 0, 0, "not supported"));
        var target = new SessionTestTarget(session.Object, 2);

        Assert.True(await target.IsDataStorageEnabledAsync());
        Assert.True((await target.SetDataStorageAsync(false)).Success);
        var failed = await target.SetDataStorageAsync(true);
        Assert.False(failed.Success);
        Assert.Equal("not supported", failed.Error);
    }

    [Fact]
    public async Task The_target_reports_the_canopen_node_state_and_mapping()
    {
        var session = Session(MasterCatalog.IxxatCanOpen);
        session.Setup(s => s.GetCanOpenInfo(5)).Returns(new CanOpenNodeInfo("operational", 0x1AB, 0x10203, null, null,
            null, [new Masters.TpdoObject(1, 0x6010, 0, 16, 0)], 1000));
        var target = new SessionTestTarget(session.Object, 5);

        var state = await target.GetNodeStateAsync();
        var none = await new SessionTestTarget(session.Object, 6).GetNodeStateAsync();

        Assert.NotNull(state);
        Assert.Equal("operational", state.NmtState);
        Assert.Equal(1000, state.HeartbeatTimeMs);
        Assert.Equal(new Master.Testing.TpdoObject(1, 0x6010, 0, 16, 0), Assert.Single(state.TpdoMapping));
        Assert.Null(none);
    }

    [Fact]
    public async Task The_target_gives_recent_process_data_of_its_node_only()
    {
        var session = Session(MasterCatalog.IxxatCanOpen);
        session.SetupGet(s => s.LatestProcessData)
            .Returns(new ProcessDataSample(5, [0xFE, 0xFF, 0x03], null, DateTimeOffset.UtcNow));

        var mine = await new SessionTestTarget(session.Object, 5).WaitForProcessDataAsync(TimeSpan.FromSeconds(5));
        var other = await new SessionTestTarget(session.Object, 6).WaitForProcessDataAsync(TimeSpan.FromMilliseconds(250));

        Assert.Equal([0xFE, 0xFF, 0x03], mine.Data);
        Assert.Null(other.Data);
        Assert.Null(other.Error);
    }

    [Fact]
    public async Task RunTest_runs_back_to_box_only_when_asked_for_by_id()
    {
        var tests = Registry();
        var payload = JsonSerializer.Serialize(new RunTestRequest(0, ["SDCI_TC_0318"], Ub6000()), CloudJson.Options);

        var response = await Api(Session(), tests).InvokeAsync(MasterId.ToString(), "runTest", payload, default);

        Assert.Equal(200, response.Status);
        var started = JsonSerializer.Deserialize<RunTestResponse>(response.Json, CloudJson.Options)!;
        Assert.Equal(["SDCI_TC_0318"], started.TestIds);
        // the snapshot lists no SystemCommands, so the case is not applicable and sends nothing
        var run = await FinishedAsync(tests, started.RunId);
        Assert.Equal(TestVerdict.Skipped, Assert.Single(run.Result.Tests).Verdict);
    }

    [Fact]
    public void Every_case_of_the_master_packages_is_offered()
    {
        Assert.Equal(12, TestRunRegistry.Catalog(MasterProtocol.IoLink).Count);
        Assert.Equal(10, TestRunRegistry.Catalog(MasterProtocol.CanOpen).Count);
        Assert.Equal("SDCI_TC_0318", Assert.Single(TestRunRegistry.Catalog(MasterProtocol.IoLink), t => t.UserAction != null).Id);
    }

    // ---- the registry ----

    [Fact]
    public async Task A_run_reports_its_checks_and_keeps_the_result()
    {
        var tests = Registry();
        var progress = new List<TestProgressMessage>();
        tests.Progress += (_, m) => { lock (progress) progress.Add(m); };

        Assert.True(tests.TryStart(Session().Object, 0, [new IoddIdentificationTest()], Ub6000(), out var started,
            out var error));
        Assert.Null(error);
        var run = await FinishedAsync(tests, started!.RunId);

        Assert.Equal(TestRunStatus.Finished, run.Status);
        Assert.Equal(["SDCI_TC_0149"], run.TestIds);
        Assert.Equal(MasterId.ToString(), run.MasterId);
        Assert.Equal(TestVerdict.Passed, Assert.Single(run.Result.Tests).Verdict);
        Assert.Equal(1, run.Result.Passed);
        Assert.NotNull(run.FinishedAt);
        Assert.Null(run.CurrentTestId);

        lock (progress)
        {
            Assert.Equal(4, progress.Count(m => m.Check != null)); // one message per check
            Assert.Single(progress, m => m.CaseResult != null);
            var last = Assert.Single(progress, m => m.Done);
            Assert.Equal(TestRunStatus.Finished, last.Status);
            Assert.NotNull(last.Result);
            Assert.All(progress, m => Assert.Equal(started.RunId, m.RunId));
            Assert.All(progress, m => Assert.Equal("testProgress", m.MessageType));
        }
    }

    [Fact]
    public async Task Only_one_run_per_port()
    {
        var tests = Registry();
        var session = Session();
        // A test case that waits, so the first run is still going when the second one is asked for.
        var slow = new WaitingTest();
        Assert.True(tests.TryStart(session.Object, 0, [slow], Ub6000(), out var first, out _));

        Assert.False(tests.TryStart(session.Object, 0, [new IoddIdentificationTest()], Ub6000(), out var second,
            out var error));
        Assert.Null(second);
        Assert.Contains(first!.RunId, error);
        Assert.NotNull(tests.ActiveOn(MasterId.ToString(), 0));
        Assert.Null(tests.ActiveOn(MasterId.ToString(), 1));

        // Another port is free.
        Assert.True(tests.TryStart(session.Object, 1, [new IoddIdentificationTest()], Ub6000(), out _, out _));

        slow.Release();
        await FinishedAsync(tests, first.RunId);
        Assert.True(tests.TryStart(session.Object, 0, [new IoddIdentificationTest()], Ub6000(), out _, out _));
    }

    [Fact]
    public async Task A_cancelled_run_says_so()
    {
        var tests = Registry();
        var slow = new WaitingTest();
        Assert.True(tests.TryStart(Session().Object, 0, [slow], Ub6000(), out var started, out _));

        Assert.True(tests.Cancel(started!.RunId));
        var run = await FinishedAsync(tests, started.RunId);

        Assert.Equal(TestRunStatus.Cancelled, run.Status);
        Assert.True(run.Result.Cancelled);
        Assert.Contains("restored", Assert.Single(run.Result.Tests).Error);
        Assert.False(tests.Cancel(started.RunId)); // already over
        Assert.False(tests.Cancel("no-such-run"));
    }

    [Fact]
    public void A_test_case_that_does_not_fit_the_device_is_refused()
    {
        var tests = Registry();

        Assert.False(tests.TryStart(Session().Object, 0, [new CanOpenIdentityTest()], Ub6000(), out _, out var error));

        Assert.Contains("fits", error);
    }

    [Fact]
    public async Task A_finished_run_is_forgotten_after_an_hour()
    {
        var time = new FakeTime(DateTimeOffset.UtcNow);
        var tests = Registry(time);
        Assert.True(tests.TryStart(Session().Object, 0, [new IoddIdentificationTest()], Ub6000(), out var started, out _));
        await FinishedAsync(tests, started!.RunId);

        time.Now += TestRunRegistry.KeepFinishedFor - TimeSpan.FromMinutes(1);
        Assert.NotNull(tests.Get(started.RunId));

        time.Now += TimeSpan.FromMinutes(2);
        Assert.Null(tests.Get(started.RunId));
    }

    // ---- the direct methods ----

    [Fact]
    public async Task ListTests_describes_the_cases_of_the_protocol()
    {
        var response = await Api(Session(), Registry())
            .InvokeAsync(MasterId.ToString(), "listTests", "", default);

        Assert.Equal(200, response.Status);
        using var json = JsonDocument.Parse(response.Json);
        Assert.Equal("ioLink", json.RootElement.GetProperty("protocol").GetString());
        var cases = json.RootElement.GetProperty("tests").EnumerateArray().ToList();
        Assert.Contains(cases, t => t.GetProperty("id").GetString() == "SDCI_TC_0149" && !t.GetProperty("writes").GetBoolean());
        Assert.Contains(cases, t => t.GetProperty("id").GetString() == "SDCI_TC_0152" && t.GetProperty("writes").GetBoolean());
        Assert.All(cases, t => Assert.False(string.IsNullOrWhiteSpace(t.GetProperty("purpose").GetString())));
    }

    [Fact]
    public async Task ListTests_of_a_canopen_master_gives_the_canopen_cases()
    {
        var response = await Api(Session(MasterCatalog.IxxatCanOpen), Registry())
            .InvokeAsync(MasterId.ToString(), "listTests", "", default);

        using var json = JsonDocument.Parse(response.Json);
        Assert.Equal("canOpen", json.RootElement.GetProperty("protocol").GetString());
        Assert.Contains(json.RootElement.GetProperty("tests").EnumerateArray(),
            t => t.GetProperty("id").GetString() == "CANOPEN_TC_IDENT");
    }

    [Fact]
    public async Task RunTest_starts_a_run_and_getTestRun_reports_it()
    {
        var tests = Registry();
        var api = Api(Session(), tests);
        var payload = JsonSerializer.Serialize(new RunTestRequest(0, ["SDCI_TC_0149"], Ub6000()), CloudJson.Options);

        var response = await api.InvokeAsync(MasterId.ToString(), "runTest", payload, default);

        Assert.Equal(200, response.Status);
        var started = JsonSerializer.Deserialize<RunTestResponse>(response.Json, CloudJson.Options)!;
        Assert.Equal(["SDCI_TC_0149"], started.TestIds);
        await FinishedAsync(tests, started.RunId);

        var status = await api.InvokeAsync(MasterId.ToString(), "getTestRun",
            JsonSerializer.Serialize(new TestRunRequest(started.RunId), CloudJson.Options), default);
        Assert.Equal(200, status.Status);
        var state = JsonSerializer.Deserialize<TestRunState>(status.Json, CloudJson.Options)!;
        Assert.Equal(TestRunStatus.Finished, state.Status);
        Assert.Equal(TestVerdict.Passed, Assert.Single(state.Result.Tests).Verdict);
        Assert.Equal(4, state.Result.Tests[0].Checks.Count);
    }

    /// <summary>The snapshot the Portal sends must survive the cloud's JSON, or the agent tests the wrong device.</summary>
    [Fact]
    public async Task RunTest_takes_the_device_description_from_the_request()
    {
        var tests = Registry();
        var device = Ub6000() with
        {
            Identity = new DeviceIdentity(1, 9999, [], [new DeviceVariant("other")], "Someone else")
        };
        var payload = JsonSerializer.Serialize(new RunTestRequest(0, null, device), CloudJson.Options);

        var response = await Api(Session(), tests).InvokeAsync(MasterId.ToString(), "runTest", payload, default);

        var started = JsonSerializer.Deserialize<RunTestResponse>(response.Json, CloudJson.Options)!;
        // no testIds: every case that fits and runs unattended (not back-to-box, which needs a power cycle)
        Assert.Equal(IoLinkTests.All().Where(t => t.UserAction == null).Select(t => t.Id), started.TestIds);
        Assert.DoesNotContain("SDCI_TC_0318", started.TestIds);
        var run = await FinishedAsync(tests, started.RunId);
        var identification = run.Result.Tests.Single(t => t.Id == "SDCI_TC_0149");
        Assert.Equal(TestVerdict.Failed, identification.Verdict); // the sensor is not the one in the description
        Assert.Contains("9999", identification.Checks[1].Expected);
    }

    [Fact]
    public async Task RunTest_refuses_a_request_it_cannot_run()
    {
        var api = Api(Session(), Registry());

        Assert.Equal(400, (await api.InvokeAsync(MasterId.ToString(), "runTest", """{"port":0}""", default)).Status);
        Assert.Equal(400, (await api.InvokeAsync(MasterId.ToString(), "runTest",
            JsonSerializer.Serialize(new RunTestRequest(0, ["SDCI_TC_9999"], Ub6000()), CloudJson.Options),
            default)).Status);
        Assert.Equal(400, (await api.InvokeAsync(MasterId.ToString(), "runTest",
            JsonSerializer.Serialize(new RunTestRequest(0, null, Node()), CloudJson.Options), default)).Status);
        Assert.Equal(404, (await api.InvokeAsync(MasterId.ToString(), "getTestRun", """{"runId":"nope"}""", default)).Status);
    }

    [Fact]
    public async Task RunTest_refuses_a_second_run_on_the_port()
    {
        var tests = Registry();
        var api = Api(Session(), tests);
        var slow = new WaitingTest();
        Assert.True(tests.TryStart(Session().Object, 0, [slow], Ub6000(), out var first, out _));

        var response = await api.InvokeAsync(MasterId.ToString(), "runTest",
            JsonSerializer.Serialize(new RunTestRequest(0, null, Ub6000()), CloudJson.Options), default);

        Assert.Equal(409, response.Status);
        slow.Release();
        await FinishedAsync(tests, first!.RunId);
    }

    [Fact]
    public async Task CancelTest_stops_the_run()
    {
        var tests = Registry();
        var api = Api(Session(), tests);
        var slow = new WaitingTest();
        Assert.True(tests.TryStart(Session().Object, 0, [slow], Ub6000(), out var started, out _));

        var response = await api.InvokeAsync(MasterId.ToString(), "cancelTest",
            JsonSerializer.Serialize(new TestRunRequest(started!.RunId), CloudJson.Options), default);

        Assert.Equal(200, response.Status);
        Assert.True(JsonSerializer.Deserialize<CancelTestResponse>(response.Json, CloudJson.Options)!.Cancelled);
        Assert.Equal(TestRunStatus.Cancelled, (await FinishedAsync(tests, started.RunId)).Status);
    }

    [Fact]
    public async Task Without_a_registry_the_test_methods_are_not_available()
    {
        var api = new LocalAgentApi(() => [Session().Object], "1.2.3");

        Assert.Equal(501, (await api.InvokeAsync(MasterId.ToString(), "runTest", """{"port":0}""", default)).Status);
        Assert.Equal(501, (await api.InvokeAsync(MasterId.ToString(), "getTestRun", """{"runId":"x"}""", default)).Status);
        Assert.Equal(501, (await api.InvokeAsync(MasterId.ToString(), "cancelTest", """{"runId":"x"}""", default)).Status);
        // The catalogue needs no registry: it only says what the agent could run.
        Assert.Equal(200, (await api.InvokeAsync(MasterId.ToString(), "listTests", "", default)).Status);
    }

    /// <summary>A test case that blocks until the test lets it go, so a run can be observed while it runs.</summary>
    private sealed class WaitingTest : IDeviceTest
    {
        private readonly TaskCompletionSource _go = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Id => "WAIT";
        public string Name => "WAITING_TEST";
        public string Purpose => "Waits";
        public string Reference => "–";
        public bool AppliesTo(DeviceModel device) => true;

        public void Release() => _go.TrySetResult();

        public async Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
            CancellationToken ct = default)
        {
            var started = DateTimeOffset.UtcNow;
            await _go.Task.WaitAsync(ct);
            return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow,
                [new TestCheck("Waited", "–", "–", "–", TestVerdict.Passed)]);
        }
    }

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
