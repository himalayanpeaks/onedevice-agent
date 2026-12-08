using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Plans;
using OneDevice.Agent.Core.Testing;
using OneDevice.Master.Testing;

namespace OneDevice.Agent.Core.UnitTest;

/// <summary>
///     Plan schedules: the schedule and notify format, next run over daylight-saving changes, and the scheduler
///     (starts on its own, missed slots not run, overlapping runs skipped), with a fake clock.
/// </summary>
public class ScheduleTests
{
    private static readonly Guid BenchId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private const string Nightly = """
        name: Nightly bench
        label: FW 1.4.2
        schedule:
          daily: "22:00"
          timeZone: Europe/Berlin
        notify: [anna@example.com, qa@example.com]
        targets:
          - master: Bench
            ports: [1]
            tests: all
        """;

    // ---- format ----

    [Fact]
    public void Schedule_and_notify_are_read_from_the_plan()
    {
        var plan = TestPlanParser.Parse("""
            name: Two a day
            schedule:
              daily: ["22:00", "6:30"]
              days: [fri, mon, Tuesday]
              timeZone: Europe/Berlin
            notify: anna@example.com
            targets:
              - master: Bench
                ports: all
                tests: all
            """, out var errors);

        Assert.Empty(errors);
        Assert.Equal([new TimeOnly(6, 30), new TimeOnly(22, 0)], plan!.Schedule!.Times);
        Assert.Equal([DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Friday], plan.Schedule.Days);
        Assert.Equal("Europe/Berlin", plan.Schedule.TimeZone);
        Assert.Equal(["anna@example.com"], plan.Notify);
        Assert.Equal("Mon, Tue, Fri 06:30, 22:00 Europe/Berlin", plan.Schedule.Text());
    }

    [Fact]
    public void A_plan_without_a_schedule_has_none()
    {
        var plan = TestPlanParser.Parse("name: x\ntargets:\n  - master: Bench\n    ports: all\n    tests: all\n", out _);
        Assert.Null(plan!.Schedule);
        Assert.Empty(plan.Notify);
    }

    [Theory]
    [InlineData("schedule: { daily: \"25:00\" }", "schedule.daily", "is not a time")]
    [InlineData("schedule: { daily: \"10pm\" }", "schedule.daily", "is not a time")]
    [InlineData("schedule: { days: [mon] }", "schedule.daily", "is missing")]
    [InlineData("schedule: { daily: [\"22:00\", \"22:00\"] }", "schedule.daily[1]", "listed twice")]
    [InlineData("schedule: { daily: \"22:00\", days: [mon, funday] }", "schedule.days[1]", "is not a day")]
    [InlineData("schedule: { daily: \"22:00\", days: [mon, mon] }", "schedule.days[1]", "listed twice")]
    [InlineData("schedule: { daily: \"22:00\", timeZone: Mars/Olympus }", "schedule.timeZone", "not a known time zone")]
    [InlineData("schedule: { daily: \"22:00\", dayz: [mon] }", "schedule.dayz", "did you mean 'days'")]
    [InlineData("schedule: \"22:00\"", "schedule", "must be a mapping")]
    [InlineData("notify: [anna@example.com, not-an-address]", "notify[1]", "is not an e-mail address")]
    [InlineData("notify: [anna@example.com, Anna@Example.com]", "notify[1]", "listed twice")]
    [InlineData("notify: { to: anna@example.com }", "notify", "must be a list")]
    [InlineData("notfy: [anna@example.com]", "notfy", "did you mean 'notify'")]
    public void Schedule_and_notify_errors_name_the_place(string line, string path, string message)
    {
        var yaml = $"name: x\n{line}\ntargets:\n  - master: Bench\n    ports: all\n    tests: all\n";
        Assert.Null(TestPlanParser.Parse(yaml, out var errors));
        var error = Assert.Single(errors);
        Assert.Equal(path, error.Path);
        Assert.Contains(message, error.Message);
        Assert.Equal(2, error.Line);
    }

    [Fact]
    public void More_than_twenty_addresses_are_refused()
    {
        var list = string.Join(", ", Enumerable.Range(1, 21).Select(i => $"p{i}@example.com"));
        var yaml = $"name: x\nnotify: [{list}]\ntargets:\n  - master: Bench\n    ports: all\n    tests: all\n";
        Assert.Null(TestPlanParser.Parse(yaml, out var errors));
        Assert.Contains("at most 20", Assert.Single(errors).Message);
    }

    [Theory]
    [InlineData("anna@example.com", true)]
    [InlineData("a.b+c@sub.example.co.uk", true)]
    [InlineData("Anna <anna@example.com>", false)]
    [InlineData("anna@localhost", false)]
    [InlineData("anna@example.com, bob@example.com", false)]
    [InlineData("anna example.com", false)]
    public void Email_addresses_are_checked(string text, bool valid) => Assert.Equal(valid, TestPlanParser.IsEmail(text));

    // ---- next run, daylight saving ----

    private static PlanSchedule Daily(string time, params DayOfWeek[] days) =>
        new([TimeOnly.Parse(time)], days.Length > 0 ? days : null, "Europe/Berlin");

    [Fact]
    public void Twenty_two_o_clock_stays_local_in_winter_and_summer()
    {
        var s = Daily("22:00");
        Assert.Equal(Utc("2026-12-08T21:00"), ScheduleClock.NextAfter(s, Utc("2026-12-08T12:00"), Berlin));
        Assert.Equal(Utc("2027-07-08T20:00"), ScheduleClock.NextAfter(s, Utc("2027-07-08T12:00"), Berlin));
        // the night the clocks go forward (28 March 2027): still 22:00 local, now UTC+2
        Assert.Equal(Utc("2027-03-28T20:00"), ScheduleClock.NextAfter(s, Utc("2027-03-27T21:30"), Berlin));
    }

    [Fact]
    public void A_time_in_the_spring_gap_runs_at_the_end_of_the_gap()
    {
        // 28 March 2027: 02:00 → 03:00 in Berlin; 02:30 does not exist and runs at 03:00 CEST = 01:00 UTC
        var next = ScheduleClock.NextAfter(Daily("02:30"), Utc("2027-03-27T12:00"), Berlin);
        Assert.Equal(Utc("2027-03-28T01:00"), next);
        Assert.Equal(Utc("2027-03-29T00:30"), ScheduleClock.NextAfter(Daily("02:30"), next!.Value, Berlin));
    }

    [Fact]
    public void A_time_that_happens_twice_in_autumn_runs_once()
    {
        // 31 October 2027: 03:00 → 02:00 in Berlin; 02:30 happens at 00:30 and 01:30 UTC; it runs at the first only
        var first = ScheduleClock.NextAfter(Daily("02:30"), Utc("2027-10-30T12:00"), Berlin);
        Assert.Equal(Utc("2027-10-31T00:30"), first);
        Assert.Equal(Utc("2027-11-01T01:30"), ScheduleClock.NextAfter(Daily("02:30"), first!.Value, Berlin));
        Assert.Single(ScheduleClock.SlotsBetween(Daily("02:30"), Utc("2027-10-30T12:00"), Utc("2027-10-31T12:00"), Berlin));
    }

    [Fact]
    public void Weekdays_skip_the_weekend()
    {
        var workdays = Daily("22:00", DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
            DayOfWeek.Friday);
        // Friday 11 Dec 2026 23:00 Berlin → Monday 14 Dec 22:00
        Assert.Equal(Utc("2026-12-14T21:00"), ScheduleClock.NextAfter(workdays, Utc("2026-12-11T22:00"), Berlin));
        Assert.Equal("Mon–Fri 22:00 Europe/Berlin", workdays.Text());
    }

    [Fact]
    public void Without_a_time_zone_the_PC_zone_is_used()
    {
        var plan = TestPlanParser.Parse("name: x\nschedule: { daily: \"08:00\" }\ntargets:\n  - master: B\n    ports: all\n    tests: all\n", out _)!;
        var tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
        Assert.Equal(tokyo, plan.Schedule!.Zone(tokyo));
        Assert.Equal(Utc("2026-12-09T23:00"), ScheduleClock.NextAfter(plan.Schedule, Utc("2026-12-09T00:00"), tokyo));
        Assert.Contains("PC time", plan.Schedule.Text(tokyo));
    }

    // ---- scheduler ----

    [Fact]
    public async Task A_due_slot_starts_the_plan_on_its_own()
    {
        await using var bench = new Bench(Utc("2026-12-08T20:00"));
        bench.Save(Nightly);
        Assert.Empty(bench.Scheduler.Check()); // first start: nothing missed, nothing due

        bench.Clock.SetUtcNow(Utc("2026-12-08T21:00:05")); // 22:00:05 Berlin
        var (planId, slot) = Assert.Single(bench.Scheduler.Check());

        Assert.Equal("nightly-bench", planId);
        Assert.Equal(SlotOutcome.Started, slot.Outcome);
        var run = bench.Queue.Get(slot.RunId!)!;
        Assert.Equal("schedule", run.StartedBy.Kind);
        Assert.Equal("Daily 22:00 Europe/Berlin", run.StartedBy.Name);
        Assert.Equal(["anna@example.com", "qa@example.com"], run.Notify);
        await bench.Queue.WhenIdleAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("\"notify\"", File.ReadAllText(Path.Combine(bench.Results, run.RunId, "run.json")));

        // the same slot is not started twice
        bench.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Empty(bench.Scheduler.Check());
    }

    [Fact]
    public async Task A_slot_missed_while_the_agent_was_off_is_logged_and_not_run()
    {
        await using var bench = new Bench(Utc("2026-12-08T20:50"));
        bench.Save(Nightly);
        bench.Scheduler.Check();
        await bench.Scheduler.DisposeAsync(); // the agent stops at 21:50 Berlin

        bench.Clock.SetUtcNow(Utc("2026-12-08T22:30")); // starts again at 23:30 Berlin
        var restarted = bench.NewScheduler();
        var (_, slot) = Assert.Single(restarted.Check());

        Assert.Equal(SlotOutcome.Missed, slot.Outcome);
        Assert.Equal(Utc("2026-12-08T21:00"), slot.Slot);
        Assert.Empty(bench.Queue.List(50, null, null, null));
        Assert.Contains(bench.Logs, l => l.Contains("missed the slot") && l.Contains("2026-12-08 22:00"));
        Assert.Equal(SlotOutcome.Missed, restarted.LastSlot("nightly-bench")!.Outcome);
    }

    [Fact]
    public async Task Several_missed_slots_are_logged_in_one_line()
    {
        await using var bench = new Bench(Utc("2026-12-01T12:00"));
        bench.Save(Nightly);
        bench.Scheduler.Check();
        bench.Clock.SetUtcNow(Utc("2026-12-05T12:00"));
        var (_, slot) = Assert.Single(bench.Scheduler.Check());
        Assert.Equal(SlotOutcome.Missed, slot.Outcome);
        Assert.Contains(bench.Logs, l => l.Contains("missed 4 slots"));
    }

    [Fact]
    public async Task A_slot_is_skipped_while_the_previous_run_still_goes()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var bench = new Bench(Utc("2026-12-08T20:00"), new BlockingTest(gate.Task));
        bench.Save(Nightly.Replace("daily: \"22:00\"", "daily: [\"22:00\", \"22:10\"]"));
        bench.Scheduler.Check();

        bench.Clock.SetUtcNow(Utc("2026-12-08T21:00:01"));
        var first = Assert.Single(bench.Scheduler.Check()).Slot;
        Assert.Equal(SlotOutcome.Started, first.Outcome);

        bench.Clock.SetUtcNow(Utc("2026-12-08T21:10:01")); // the 22:00 run still goes
        var second = Assert.Single(bench.Scheduler.Check()).Slot;
        Assert.Equal(SlotOutcome.Skipped, second.Outcome);
        Assert.Equal(first.RunId, second.RunId);
        Assert.Single(bench.Queue.List(50, null, null, null));
        Assert.Contains(bench.Logs, l => l.Contains("skipped") && l.Contains(first.RunId!));

        gate.SetResult();
        await bench.Queue.WhenIdleAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_plan_saved_after_the_slot_does_not_run_it()
    {
        await using var bench = new Bench(Utc("2026-12-08T20:55"));
        bench.Scheduler.Check();
        bench.Clock.SetUtcNow(Utc("2026-12-08T21:00:30"));
        bench.Save(Nightly, savedAt: Utc("2026-12-08T21:00:20")); // saved 20 s after 22:00 Berlin
        Assert.Empty(bench.Scheduler.Check());
    }

    [Fact]
    public async Task A_slot_that_cannot_start_is_recorded_as_failed()
    {
        await using var bench = new Bench(Utc("2026-12-08T20:00"));
        bench.Save(Nightly.Replace("ports: [1]", "ports: [5]")); // no sensor on port 5
        bench.Scheduler.Check();
        bench.Clock.SetUtcNow(Utc("2026-12-08T21:00:01"));
        var (_, slot) = Assert.Single(bench.Scheduler.Check());
        Assert.Equal(SlotOutcome.Failed, slot.Outcome);
        Assert.Contains("port", slot.Message);
    }

    [Fact]
    public async Task The_running_scheduler_wakes_at_the_slot()
    {
        await using var bench = new Bench(Utc("2026-12-08T20:59:30"));
        bench.Save(Nightly);
        bench.Scheduler.Start();
        await WaitAsync(() => File.Exists(bench.StatePath));

        // step to 22:00 Berlin and a little past it (within the grace): the loop may register its timer only after a
        // step, so one big step could pass before the timer exists
        for (var i = 0; i < 18 && bench.Queue.List(50, null, null, null).Count == 0; i++)
        {
            bench.Clock.Advance(TimeSpan.FromSeconds(5));
            await WaitAsync(() => bench.Queue.List(50, null, null, null).Count == 1, 20);
        }

        Assert.Single(bench.Queue.List(50, null, null, null));
        Assert.Equal("schedule", bench.Queue.List(50, null, null, null)[0].StartedBy.Kind);
        await bench.Queue.WhenIdleAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ListPlans_shows_the_schedule_and_the_next_run()
    {
        await using var bench = new Bench(Utc("2026-12-08T12:00"));
        var saved = await bench.Commands.HandleAsync("savePlan", JsonSerializer.Serialize(new { yaml = Nightly }), default);
        Assert.Equal(200, saved.Status);

        var list = await bench.Commands.HandleAsync("listPlans", "{}", default);
        var plan = JsonDocument.Parse(list.Json).RootElement.GetProperty("plans")[0];
        Assert.Equal("Daily 22:00 Europe/Berlin", plan.GetProperty("schedule").GetProperty("text").GetString());
        Assert.Equal("22:00", plan.GetProperty("schedule").GetProperty("daily")[0].GetString());
        Assert.Equal(Utc("2026-12-08T21:00"), plan.GetProperty("nextRunAt").GetDateTimeOffset());
        Assert.Equal("qa@example.com", plan.GetProperty("notify")[1].GetString());
    }

    [Fact]
    public async Task SavePlan_keeps_the_device_descriptions_for_scheduled_runs()
    {
        await using var bench = new Bench(Utc("2026-12-08T12:00"), cacheDevices: false);
        var request = JsonSerializer.Serialize(new { yaml = Nightly, devices = new[] { Ub6000() } },
            OneDevice.Agent.Core.Cloud.CloudJson.Options);
        Assert.Equal(200, (await bench.Commands.HandleAsync("savePlan", request, default)).Status);
        Assert.NotNull(bench.Queue.Devices.Get(TestProtocols.IoLink, 1, 3147528));
    }

    // ---- helpers ----

    private static DateTimeOffset Utc(string text) => DateTimeOffset.Parse(text + "Z", System.Globalization.CultureInfo.InvariantCulture);

    private static async Task WaitAsync(Func<bool> condition, int? tries = null)
    {
        for (var i = 0; i < (tries ?? 500) && !condition(); i++) await Task.Delay(10);
        if (tries == null) Assert.True(condition());
    }

    private static DeviceSnapshot Ub6000() =>
        new(new DeviceModel(TestProtocols.IoLink, 1, 3147528, null, [], "IODD-Finder"), "1.1 2023-05-04");

    private static Mock<IMasterSession> Master()
    {
        var session = new Mock<IMasterSession>();
        session.SetupGet(s => s.Configuration).Returns(new MasterConfiguration
            { Id = BenchId, Name = "Bench", SensorPorts = [0] });
        session.SetupGet(s => s.Type).Returns(MasterCatalog.JsonIntegration);
        session.SetupGet(s => s.IsConnected).Returns(true);
        session.SetupGet(s => s.Ports).Returns([
            new PortStatus(0, PortState.SensorFound, new SensorIdentity
            {
                VendorId = 1, DeviceId = 3147528, IoLinkRevision = "1.1", ProcessDataInBits = 16,
                VendorName = "Pepperl+Fuchs", ProductName = "UB6000-F42-2EP-IO-V15", SerialNumber = "SN1",
                FirmwareRevision = "1.4.2", HardwareRevision = "2"
            })
        ]);
        session.SetupGet(s => s.Events).Returns(new PortEventLog());
        return session;
    }

    private sealed class Bench : IAsyncDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "odsched-" + Guid.NewGuid().ToString("N")[..8]);
        private readonly ListLogger _log = new();

        public Bench(DateTimeOffset now, IDeviceTest? test = null, bool cacheDevices = true)
        {
            Clock = new FakeTimeProvider(now);
            var master = Master();
            IReadOnlyList<IDeviceTest> tests = [test ?? new PassingTest()];
            Queue = new RunQueue(() => [master.Object], new RunStore(Results), new DeviceSnapshotCache(Path.Combine(_dir, "devices")),
                new PortLocks(), new RunAgent("agent-1", "1.2.3", "BENCH-PC"), available: _ => tests);
            if (cacheDevices) Queue.Devices.Put(Ub6000());
            Plans = new PlanStore(Path.Combine(_dir, "plans"));
            Scheduler = NewScheduler();
            Commands = new PlanCommandHandler(Plans, Queue, Scheduler);
        }

        public FakeTimeProvider Clock { get; }
        public RunQueue Queue { get; }
        public PlanStore Plans { get; }
        public PlanScheduler Scheduler { get; private set; }
        public PlanCommandHandler Commands { get; }
        public string Results => Path.Combine(_dir, "results");
        public string StatePath => Path.Combine(_dir, "schedule.json");
        public List<string> Logs => _log.Lines;

        public PlanScheduler NewScheduler() => Scheduler = new PlanScheduler(Plans, Queue, StatePath, Clock, _log, Berlin);

        /// <summary>Saves the plan with a saved time well before the fake clock (or the one given).</summary>
        public void Save(string yaml, DateTimeOffset? savedAt = null)
        {
            var plan = TestPlanParser.Parse(yaml, out var errors) ?? throw new InvalidOperationException(string.Join("; ", errors));
            Plans.Save(plan);
            File.SetLastWriteTimeUtc(Path.Combine(Plans.Directory, plan.Id + ".yaml"),
                (savedAt ?? Clock.GetUtcNow().AddDays(-30)).UtcDateTime);
        }

        public async ValueTask DisposeAsync()
        {
            await Scheduler.DisposeAsync();
            await Queue.DisposeAsync();
            if (!Directory.Exists(_dir)) return;
            foreach (var file in Directory.GetFiles(_dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_dir, true);
        }
    }

    private sealed class ListLogger : ILogger
    {
        private readonly List<string> _lines = [];

        public List<string> Lines
        {
            get
            {
                lock (_lines) return [.. _lines];
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add(formatter(state, exception));
        }
    }

    private sealed class PassingTest : IDeviceTest
    {
        public string Id => "SDCI_TC_0149";
        public string Name => "Read";
        public string Purpose => "Reads";
        public string Reference => "–";
        public bool AppliesTo(DeviceModel device) => true;

        public Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
            CancellationToken ct = default) =>
            Task.FromResult(new TestCaseResult(Id, Name, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                [new TestCheck("Value", "–", "1", "1", TestVerdict.Passed)]));
    }

    private sealed class BlockingTest(Task gate) : IDeviceTest
    {
        public string Id => "SDCI_TC_0149";
        public string Name => "Blocks";
        public string Purpose => "Waits";
        public string Reference => "–";
        public bool AppliesTo(DeviceModel device) => true;

        public async Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
            CancellationToken ct = default)
        {
            await gate.WaitAsync(ct);
            return new TestCaseResult(Id, Name, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                [new TestCheck("Value", "–", "1", "1", TestVerdict.Passed)]);
        }
    }
}
