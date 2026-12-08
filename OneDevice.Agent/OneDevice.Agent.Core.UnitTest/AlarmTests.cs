using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using OneDevice.Agent.Core.Alarms;
using OneDevice.Agent.Core.Cloud;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Plans;

namespace OneDevice.Agent.Core.UnitTest;

/// <summary>
///     Alarm rules in the agent: format and checks, threshold with duration and hysteresis, offline, master offline,
///     events (appears/disappears, single shot), one alarm per problem, rule on/off and delete, combined rules stored but
///     not checked, and the revision pick-up. Fake clock, fake master session.
/// </summary>
public class AlarmTests
{
    private static readonly Guid MasterId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string AgentId = "agent-1";

    // ---- threshold ----

    [Fact]
    public async Task Threshold_fires_after_its_duration_and_clears_below_the_hysteresis_value()
    {
        await using var bench = new Bench();
        bench.SaveRule(DistanceRule());
        bench.Session.Distance = 950;
        bench.Check();
        bench.Advance(30);
        Assert.Empty(bench.Active());

        bench.Advance(31); // above 900 for more than 1 min
        var alarm = Assert.Single(bench.Active());
        Assert.Equal(ConditionKinds.Threshold, alarm.Kind);
        Assert.Equal("Distance above 900 mm", alarm.Title);
        Assert.Equal(950, alarm.Value);
        Assert.Contains("UB6000 (serial SN1) on Comtrol 1, port 5", alarm.Message);
        Assert.Equal(bench.Start, alarm.StartedAt); // since when the value was above

        bench.Session.Distance = 890; // between the limits: still active
        bench.Advance(5);
        Assert.Single(bench.Active());

        bench.Session.Distance = 870;
        bench.Advance(1);
        Assert.Empty(bench.Active());
        var cleared = bench.Store.Get(alarm.AlarmId)!;
        Assert.Equal(AlarmStates.Cleared, cleared.State);
        Assert.Equal(ClearReasons.Resolved, cleared.ClearReason);
        Assert.Equal(870, cleared.Value);
    }

    [Fact]
    public async Task Threshold_timer_starts_again_when_the_value_drops_back_in_between()
    {
        await using var bench = new Bench();
        bench.SaveRule(DistanceRule());
        bench.Session.Distance = 950;
        bench.Check();
        bench.Advance(50);
        bench.Session.Distance = 500;
        bench.Advance(1);
        bench.Session.Distance = 950;
        bench.Advance(1);
        bench.Advance(50);
        Assert.Empty(bench.Active());
        bench.Advance(11);
        Assert.Single(bench.Active());
    }

    [Fact]
    public async Task Threshold_holds_while_there_is_no_fresh_value()
    {
        await using var bench = new Bench();
        bench.SaveRule(DistanceRule() with { Conditions = [DistanceCondition() with { For = null }] });
        bench.Session.Distance = 950;
        bench.Check();
        Assert.Single(bench.Active());
        bench.Session.InputsAt = bench.Clock.GetUtcNow(); // stops updating
        bench.Session.FreezeInputs = true;
        bench.Advance(60);
        Assert.Single(bench.Active()); // not cleared without a value
        Assert.Contains(4, bench.Session.Watched); // port 5 = index 4 is read for the rule
    }

    [Theory]
    [InlineData(new byte[] { 0x03, 0x84 }, 0, 16, "uint", 900d)]
    [InlineData(new byte[] { 0xFF, 0x38 }, 0, 16, "int", -200d)]
    [InlineData(new byte[] { 0x03, 0x84, 0x01 }, 8, 16, "uint", 900d)]
    [InlineData(new byte[] { 0x00, 0x05 }, 0, 1, "bool", 1d)]
    [InlineData(new byte[] { 0x42, 0x48, 0x00, 0x00 }, 0, 32, "float32", 50d)]
    public void Values_are_decoded_like_the_iodd_says(byte[] data, int offset, int length, string type, double expected) =>
        Assert.Equal(expected, AlarmRules.Decode(new AlarmValue { Name = "v", BitOffset = offset, BitLength = length, Type = type }, data));

    [Fact]
    public void Decode_gives_the_raw_value_and_scale_the_shown_one()
    {
        var value = new AlarmValue { Name = "p", BitOffset = 0, BitLength = 16, Type = "uint", Gradient = 0.1, Offset = -1 };
        Assert.Equal(900, AlarmRules.Decode(value, [0x03, 0x84]));
        Assert.Equal(89, AlarmRules.Scale(value, 900), 9);
        Assert.Null(AlarmRules.Decode(value with { BitOffset = 8 }, [0x03, 0x84]));
    }

    [Fact]
    public async Task A_scaled_threshold_compares_raw_and_shows_the_iodd_unit()
    {
        await using var bench = new Bench();
        // the IODD says 0.1 cm per digit: 90 cm = raw 900, clear below 88 cm = raw 880
        bench.SaveRule(DistanceRule() with
        {
            Conditions =
            [
                DistanceCondition() with
                {
                    Value = DistanceCondition().Value! with { Unit = "cm", Gradient = 0.1 },
                    Display = new AlarmLimits { Above = 90, ClearBelow = 88 }
                }
            ]
        });
        bench.Session.Distance = 950;
        bench.Check();
        bench.Advance(61);
        var alarm = Assert.Single(bench.Active());
        Assert.Equal("Distance above 90 cm", alarm.Title);
        Assert.Equal(95, alarm.Value!.Value, 9);
        Assert.Equal(950, alarm.RawValue);
        Assert.Equal("cm", alarm.Unit);
        Assert.Contains("Distance is 95 cm, above the limit of 90 cm for 1 min", alarm.Message);

        bench.Session.Distance = 885; // 88.5 cm: between the limits
        bench.Advance(2);
        Assert.Single(bench.Active());
        bench.Session.Distance = 870;
        bench.Advance(1);
        Assert.Empty(bench.Active());
    }

    [Fact]
    public void Texts_follow_the_shown_unit_also_with_a_negative_gradient_or_raw_values()
    {
        var c = DistanceCondition();
        Assert.Equal("distance above 900 mm for 1 min, clear below 880 mm", AlarmText.Condition(c));

        // no unit and no scaling in the IODD: raw
        var raw = c with { Value = c.Value! with { Unit = null } };
        Assert.Equal("distance above 900 (raw) for 1 min, clear below 880 (raw)", AlarmText.Condition(raw));

        // gradient -1 (e.g. a level from a distance): raw below -50 is shown as above 50
        var negative = c with
        {
            Value = c.Value! with { Gradient = -1 }, Above = null, ClearBelow = null, Below = -50, ClearAbove = -40, Display = null
        };
        Assert.Equal((true, 50d, (double?)40d), AlarmRules.Shown(negative));
        Assert.Equal("distance above 50 mm for 1 min, clear below 40 mm", AlarmText.Condition(negative));
    }

    [Fact]
    public void A_gradient_of_zero_is_refused()
    {
        var rule = DistanceRule() with { Conditions = [DistanceCondition() with { Value = DistanceCondition().Value! with { Gradient = 0 } }] };
        Assert.Contains(AlarmRules.Validate(rule, (_, _) => null), e => e.Path.EndsWith("value.gradient"));
    }

    // ---- offline ----

    [Fact]
    public async Task A_sensor_that_stops_communicating_raises_offline_after_10_s_and_clears_when_back()
    {
        await using var bench = new Bench();
        bench.Check();
        bench.Session.Communicating = false;
        bench.Check();
        bench.Advance(5);
        Assert.Empty(bench.Active());
        bench.Advance(5);
        var alarm = Assert.Single(bench.Active());
        Assert.Equal(AlarmDefaults.RuleId, alarm.RuleId);
        Assert.Equal("Offline", alarm.Title);
        Assert.Equal(Severities.Error, alarm.Severity);
        Assert.Equal(5, alarm.Port);
        Assert.Contains("stopped communicating", alarm.Message);
        Assert.Contains("cable", alarm.Check);

        for (var i = 0; i < 5; i++) bench.Advance(1); // still offline: the same alarm, nothing new
        Assert.Single(bench.Store.Changes(0, 100));

        bench.Session.Communicating = true;
        bench.Advance(1);
        Assert.Empty(bench.Active());
        Assert.Equal(ClearReasons.Resolved, bench.Store.Get(alarm.AlarmId)!.ClearReason);
    }

    [Fact]
    public async Task A_master_that_does_not_answer_raises_one_alarm_not_one_per_sensor()
    {
        await using var bench = new Bench();
        bench.Check();
        bench.Session.Connected = false;
        bench.Session.Communicating = false;
        bench.Check();
        bench.Advance(10);
        var alarm = Assert.Single(bench.Active());
        Assert.Equal(AlarmKinds.MasterOffline, alarm.Kind);
        Assert.Equal("Master offline", alarm.Title);
        Assert.Null(alarm.Port);
        Assert.Contains("192.168.1.10", alarm.Check);

        bench.Session.Connected = true;
        bench.Session.Communicating = true;
        bench.Advance(1);
        Assert.Empty(bench.Active());
    }

    [Fact]
    public async Task A_master_gets_time_to_connect_after_the_agent_starts()
    {
        await using var bench = new Bench(connected: false);
        bench.Check();
        bench.Advance(20);
        Assert.Empty(bench.Active());
        bench.Advance(11);
        Assert.Equal(AlarmKinds.MasterOffline, Assert.Single(bench.Active()).Kind);
    }

    // ---- events ----

    [Fact]
    public async Task An_appearing_error_event_raises_an_alarm_its_repeat_counts_and_its_disappearing_clears_it()
    {
        await using var bench = new Bench();
        bench.Event(0x5000, EventModes.Appears, EventTypes.Error);
        bench.Check();
        var alarm = Assert.Single(bench.Active());
        Assert.Equal("Device error: Device hardware fault (0x5000)", alarm.Title);
        Assert.Equal(EventModes.Appears, alarm.EventMode);

        bench.Event(0x5000, EventModes.Appears, EventTypes.Error);
        bench.Advance(1);
        Assert.Equal(2, Assert.Single(bench.Active()).Count);

        bench.Event(0x5000, EventModes.Disappears, EventTypes.Error);
        bench.Advance(1);
        Assert.Empty(bench.Active());
    }

    [Fact]
    public async Task A_single_shot_event_clears_15_min_after_its_last_repeat()
    {
        await using var bench = new Bench();
        bench.Event(0x6000, EventModes.SingleShot, EventTypes.Error);
        bench.Check();
        Assert.Single(bench.Active());
        bench.Advance(600);
        bench.Event(0x6000, EventModes.SingleShot, EventTypes.Error);
        bench.Advance(1);
        bench.Advance(600);
        Assert.Single(bench.Active()); // 10 min after the repeat
        bench.Advance(300);
        Assert.Empty(bench.Active());
    }

    [Fact]
    public async Task Warnings_and_notifications_do_not_raise_the_default_rule_but_a_rule_for_warnings_does()
    {
        await using var bench = new Bench();
        bench.Event(0x8C42, EventModes.Appears, EventTypes.Warning);
        bench.Check();
        Assert.Empty(bench.Active());

        bench.SaveRule(new AlarmRule
        {
            Name = "UB6000 warnings",
            Conditions = [new AlarmCondition { Kind = ConditionKinds.DeviceEvent, Sensor = Sensor(), Types = ["warning"], Texts = new Dictionary<string, string> { ["0x8C42"] = "Clean the sensor face" } }]
        });
        bench.Event(0x8C42, EventModes.Appears, EventTypes.Warning);
        bench.Advance(1);
        var alarm = Assert.Single(bench.Active());
        Assert.Equal("Device warning: Clean the sensor face (0x8C42)", alarm.Title);
        Assert.Equal("ub6000-warnings", alarm.RuleId);
    }

    [Fact]
    public async Task Port_problems_come_from_master_events_and_the_port_status()
    {
        await using var bench = new Bench();
        bench.SaveRule(new AlarmRule { Name = "Port 5 wiring", Conditions = [new AlarmCondition { Kind = ConditionKinds.PortProblem, Sensor = Sensor() }] });
        bench.Session.Events.Add(4, bench.Clock.GetUtcNow(), PortEventKind.Event, 0x1806, EventModes.Appears, EventTypes.Error, localGenerated: true);
        bench.Check();
        var shortCircuit = Assert.Single(bench.Active());
        Assert.Equal("Port problem: Short circuit at L+", shortCircuit.Title);
        Assert.Contains("short circuit", shortCircuit.Cause);

        bench.Session.Status = PortStatusInfo.PortDiag;
        bench.Advance(1);
        bench.Advance(5);
        Assert.Equal(2, bench.Active().Count);
        bench.Session.Status = PortStatusInfo.Operate;
        bench.Advance(1);
        Assert.Single(bench.Active());
    }

    // ---- default rule, rules on/off, delete ----

    [Fact]
    public async Task An_own_offline_rule_replaces_the_default_one_for_that_port()
    {
        await using var bench = new Bench();
        bench.SaveRule(new AlarmRule
        {
            Name = "UB6000 offline", Severity = Severities.Warning, Notify = ["anna@example.com"],
            Conditions = [new AlarmCondition { Kind = ConditionKinds.Offline, Sensor = Sensor(), For = "PT30S" }]
        });
        bench.Session.Communicating = false;
        bench.Check();
        bench.Advance(10);
        Assert.Empty(bench.Active());
        bench.Advance(20);
        var alarm = Assert.Single(bench.Active());
        Assert.Equal("ub6000-offline", alarm.RuleId);
        Assert.Equal(["anna@example.com"], alarm.Notify);
    }

    [Fact]
    public async Task The_default_rule_can_be_switched_off_for_a_sensor_or_as_a_whole()
    {
        await using var bench = new Bench();
        bench.Session.Communicating = false;
        bench.Check();
        bench.Advance(10);
        var alarm = Assert.Single(bench.Active());

        Assert.Equal(200, bench.Call("saveAlarmDefaults", new
        {
            defaults = new AlarmDefaults { Except = [new AlarmSensorRef { MasterId = MasterId.ToString(), Port = 5 }] }
        }).Status);
        Assert.Empty(bench.Active());
        Assert.Equal(ClearReasons.RuleOff, bench.Store.Get(alarm.AlarmId)!.ClearReason);

        bench.Call("saveAlarmDefaults", new { defaults = new AlarmDefaults() });
        bench.Advance(1);
        bench.Advance(10);
        Assert.Single(bench.Active());
        bench.Call("setAlarmRuleEnabled", new { id = "default", enabled = false });
        Assert.Empty(bench.Active());
        Assert.False(bench.Store.Defaults().Enabled);
    }

    [Fact]
    public async Task Switching_a_rule_off_and_deleting_it_end_its_alarms_without_all_clear()
    {
        await using var bench = new Bench();
        bench.SaveRule(DistanceRule() with { Conditions = [DistanceCondition() with { For = null }] });
        bench.Session.Distance = 950;
        bench.Check();
        var first = Assert.Single(bench.Active());

        var off = bench.Call("setAlarmRuleEnabled", new { id = "ub6000-distance-high", enabled = false });
        Assert.Equal(200, off.Status);
        Assert.False(JsonDocument.Parse(off.Json).RootElement.GetProperty("rule").GetProperty("rule").GetProperty("enabled").GetBoolean());
        Assert.Empty(bench.Active());
        Assert.Equal(ClearReasons.RuleOff, bench.Store.Get(first.AlarmId)!.ClearReason);

        bench.Call("setAlarmRuleEnabled", new { id = "ub6000-distance-high", enabled = true });
        bench.Advance(1);
        var second = Assert.Single(bench.Active());
        Assert.NotEqual(first.AlarmId, second.AlarmId);

        var deleted = bench.Call("deleteAlarmRule", new { id = "ub6000-distance-high" });
        Assert.True(JsonDocument.Parse(deleted.Json).RootElement.GetProperty("deleted").GetBoolean());
        Assert.Empty(bench.Active());
        Assert.Equal(ClearReasons.RuleDeleted, bench.Store.Get(second.AlarmId)!.ClearReason);
        var list = JsonDocument.Parse(bench.Call("listAlarmRules", new { }).Json).RootElement;
        Assert.Equal(0, list.GetProperty("rules").GetArrayLength());
        Assert.Equal(400, bench.Call("deleteAlarmRule", new { id = "default" }).Status);
    }

    // ---- format ----

    [Fact]
    public async Task A_rule_is_saved_with_its_plain_words_and_this_agents_id()
    {
        await using var bench = new Bench();
        var saved = bench.Call("saveAlarmRule", new { rule = DistanceRule() });
        Assert.Equal(200, saved.Status);
        var info = JsonDocument.Parse(saved.Json).RootElement.GetProperty("rule");
        Assert.True(info.GetProperty("runnable").GetBoolean());
        Assert.Equal("UB6000 on Comtrol 1 port 5: distance above 900 mm for 1 min, clear below 880 mm",
            info.GetProperty("text").GetString());
        Assert.Equal(AgentId, info.GetProperty("rule").GetProperty("conditions")[0].GetProperty("sensor").GetProperty("agentId").GetString());
        Assert.Equal("ub6000-distance-high", info.GetProperty("rule").GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_combined_rule_is_stored_and_listed_but_not_checked()
    {
        await using var bench = new Bench();
        var otherAgent = new AlarmSensorRef { AgentId = "agent-2", MasterId = "m-2", Master = "Lift 2", Port = 1, Product = "PT100" };
        var rule = new AlarmRule
        {
            Name = "Line 2 down", Match = "any",
            Conditions =
            [
                new AlarmCondition { Kind = ConditionKinds.Offline, Sensor = Sensor() },
                new AlarmCondition { Kind = ConditionKinds.Offline, Sensor = otherAgent }
            ]
        };
        Assert.Equal(200, bench.Call("saveAlarmRule", new { rule }).Status);
        var listed = JsonDocument.Parse(bench.Call("listAlarmRules", new { }).Json).RootElement.GetProperty("rules")[0];
        Assert.False(listed.GetProperty("runnable").GetBoolean());
        Assert.Equal(AlarmRules.CombinedLater, listed.GetProperty("problem").GetString());
        Assert.Equal("UB6000 on Comtrol 1 port 5: offline for 10 s OR PT100 on Lift 2 port 1: offline for 10 s",
            listed.GetProperty("text").GetString());

        bench.SaveDefaults(new AlarmDefaults { Enabled = false });
        bench.Session.Communicating = false;
        bench.Check();
        bench.Advance(60);
        Assert.Empty(bench.Active()); // stored, not checked
    }

    [Fact]
    public async Task Rule_problems_are_reported_with_their_path()
    {
        await using var bench = new Bench();
        var bad = new AlarmRule
        {
            Name = "Bad", Severity = "panic", Notify = ["anna@example.com", "nope"], RemindAfter = "PT1M",
            Conditions =
            [
                new AlarmCondition { Kind = "smoke", Sensor = Sensor() },
                DistanceCondition() with { Below = 100 },
                new AlarmCondition { Kind = ConditionKinds.Offline, Sensor = Sensor() with { MasterId = "Nowhere" } },
                new AlarmCondition { Kind = ConditionKinds.Offline, Sensor = Sensor() with { Port = 7 } },
                DistanceCondition() with { ClearBelow = 950, For = "1 minute" }
            ]
        };
        var answer = bench.Call("saveAlarmRule", new { rule = bad });
        Assert.Equal(400, answer.Status);
        var paths = JsonDocument.Parse(answer.Json).RootElement.GetProperty("errors").EnumerateArray()
            .Select(e => e.GetProperty("path").GetString()).ToList();
        Assert.Contains("severity", paths);
        Assert.Contains("notify[1]", paths);
        Assert.Contains("remindAfter", paths);
        Assert.Contains("conditions[0].kind", paths);
        Assert.Contains("conditions[1]", paths); // above and below
        Assert.Contains("conditions[2].sensor.masterId", paths);
        Assert.Contains("conditions[3].sensor", paths);
        Assert.Contains("conditions[4].clearBelow", paths);
        Assert.Contains("conditions[4].for", paths);
        Assert.Empty(bench.Store.Rules());
    }

    // ---- pick-up ----

    [Fact]
    public async Task ListAlarms_gives_the_changes_after_a_revision_in_order()
    {
        await using var bench = new Bench();
        bench.Session.Communicating = false;
        bench.Check();
        bench.Advance(10); // raised: revision 1
        bench.Session.Communicating = true;
        bench.Advance(1); // cleared: revision 2

        var all = JsonDocument.Parse(bench.Call("listAlarms", new { }).Json).RootElement;
        Assert.Equal(2, all.GetProperty("revision").GetInt64());
        var alarms = all.GetProperty("alarms");
        Assert.Equal(1, alarms.GetArrayLength()); // one alarm, its newest state
        Assert.Equal("cleared", alarms[0].GetProperty("state").GetString());
        Assert.Equal(2, alarms[0].GetProperty("revision").GetInt64());

        var none = JsonDocument.Parse(bench.Call("listAlarms", new { afterRevision = 2 }).Json).RootElement;
        Assert.Equal(0, none.GetProperty("alarms").GetArrayLength());

        bench.Event(0x5000, EventModes.Appears, EventTypes.Error);
        bench.Event(0x5010, EventModes.Appears, EventTypes.Error);
        bench.Advance(1);
        var page = JsonDocument.Parse(bench.Call("listAlarms", new { afterRevision = 2, limit = 1 }).Json).RootElement;
        Assert.Equal(1, page.GetProperty("alarms").GetArrayLength());
        Assert.True(page.GetProperty("more").GetBoolean());
        var id = page.GetProperty("alarms")[0].GetProperty("alarmId").GetString();
        Assert.Equal(200, bench.Call("getAlarm", new { alarmId = id }).Status);
        Assert.Equal(404, bench.Call("getAlarm", new { alarmId = "..\\x" }).Status);
    }

    [Fact]
    public async Task Active_alarms_survive_a_restart_and_clear_when_the_problem_is_gone()
    {
        await using var bench = new Bench();
        bench.Session.Communicating = false;
        bench.Check();
        bench.Advance(10);
        var alarm = Assert.Single(bench.Active());

        await using var restarted = bench.Restart();
        Assert.Equal(alarm.AlarmId, Assert.Single(restarted.ActiveAlarms()).AlarmId);
        bench.Session.Communicating = true;
        restarted.Check();
        Assert.Empty(restarted.ActiveAlarms());
        Assert.Equal(2, restarted.Store.Revision);
    }

    [Fact]
    public void Alarm_methods_go_through_the_agent_level_path() =>
        Assert.True(PlanCommandHandler.Handles("listAlarms") && PlanCommandHandler.Handles("saveAlarmRule") &&
                    PlanCommandHandler.Handles("savePlan") && !PlanCommandHandler.Handles("readParameter"));

    // ---- helpers ----

    private static AlarmSensorRef Sensor() => new()
    {
        MasterId = MasterId.ToString(), Master = "Comtrol 1", Port = 5, VendorId = 1, DeviceId = 3147528, Serial = "SN1",
        Product = "UB6000"
    };

    private static AlarmCondition DistanceCondition() => new()
    {
        Kind = ConditionKinds.Threshold, Sensor = Sensor(),
        Value = new AlarmValue { Name = "Distance", BitOffset = 0, BitLength = 16, Type = "uint", Unit = "mm" },
        Above = 900, ClearBelow = 880, For = "PT1M"
    };

    private static AlarmRule DistanceRule() => new()
    {
        Name = "UB6000 distance high", Notify = ["anna@example.com"], Conditions = [DistanceCondition()]
    };

    private sealed class Bench : IAsyncDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "odalarm-" + Guid.NewGuid().ToString("N")[..8]);

        public Bench(bool connected = true)
        {
            Clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 8, 14, 0, 0, TimeSpan.Zero));
            Start = Clock.GetUtcNow();
            Session = new FakeSession(Clock) { Connected = connected };
            Store = new AlarmStore(_dir, Clock);
            Monitor = new AlarmMonitor(Store, () => [Session], AgentId, Clock);
            Commands = new AlarmCommandHandler(Monitor, () => [Session]);
        }

        public FakeTimeProvider Clock { get; }
        public DateTimeOffset Start { get; }
        public FakeSession Session { get; }
        public AlarmStore Store { get; }
        public AlarmMonitor Monitor { get; }
        public AlarmCommandHandler Commands { get; }

        public void Check() => Monitor.Check();

        public void Advance(int seconds)
        {
            Clock.Advance(TimeSpan.FromSeconds(seconds));
            Monitor.Check();
        }

        public IReadOnlyList<AlarmRecord> Active() => Monitor.ActiveAlarms();

        public void SaveRule(AlarmRule rule) => Assert.Equal(200, Call("saveAlarmRule", new { rule }).Status);

        public void SaveDefaults(AlarmDefaults defaults) => Store.SaveDefaults(defaults);

        public CommandResponse Call(string method, object payload) =>
            Commands.Handle(method, JsonSerializer.Serialize(payload, CloudJson.Options));

        public void Event(int code, int mode, int type) =>
            Session.Events.Add(4, Clock.GetUtcNow(), PortEventKind.Event, code, mode, type);

        public AlarmMonitor Restart() => new(new AlarmStore(_dir, Clock), () => [Session], AgentId, Clock);

        public async ValueTask DisposeAsync()
        {
            await Monitor.DisposeAsync();
            if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
        }
    }

    /// <summary>A Comtrol with the UB6000 on port 5 (index 4); distance in the first two octets.</summary>
    private sealed class FakeSession(TimeProvider clock) : IMasterSession
    {
        public bool Connected { get; set; } = true;
        public bool? Communicating { get; set; } = true;
        public PortStatusInfo? Status { get; set; } = PortStatusInfo.Operate;
        public int Distance { get; set; } = 500;
        public bool FreezeInputs { get; set; }
        public DateTimeOffset InputsAt { get; set; }
        public IReadOnlyCollection<int> Watched { get; private set; } = [];

        public MasterConfiguration Configuration { get; } = new()
        {
            Id = MasterId, Name = "Comtrol 1", Connection = "192.168.1.10", MasterType = "Comtrol", SensorPorts = [3, 4]
        };

        public MasterTypeInfo Type => MasterCatalog.JsonIntegration;
        public bool IsConnected => Connected;
        public string? LastError => null;
        public TimeSpan MasterLostAfter => TimeSpan.FromSeconds(10);
        public ProcessDataSample? LatestProcessData => null;

        public IReadOnlyList<PortStatus> Ports =>
        [
            new(3, PortState.Empty),
            new(4, PortState.SensorFound, new SensorIdentity
            {
                VendorId = 1, DeviceId = 3147528, IoLinkRevision = "1.1", ProcessDataInBits = 16, ProductName = "UB6000",
                SerialNumber = "SN1"
            })
        ];

        public PortEventLog Events { get; } = new();
        public uint? SensorStatus(int port) => 0;
        public bool? IsCommunicating(int port) => port == 4 ? Communicating : false;
        public PortStatusInfo? GetPortStatusInfo(int port) => port == 4 ? Status : PortStatusInfo.NoDevice;
        public PortMode GetPortMode(int port) => PortMode.Operate;
        public bool IsDataStorageEnabled(int port) => true;

        public ProcessDataSample? LatestInputs(int port) => port != 4
            ? null
            : new ProcessDataSample(4, [(byte)(Distance >> 8), (byte)Distance], true,
                FreezeInputs ? InputsAt : clock.GetUtcNow());

        public void WatchInputs(IReadOnlyCollection<int> ports) => Watched = ports;

        public event EventHandler<ProcessDataSample>? ProcessDataChanged { add { } remove { } }
        public event EventHandler? StateChanged { add { } remove { } }
        public void ReportUnavailable(string error) { }
        public Task<bool> ConnectAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyList<PortStatus>> ProbePortsAsync(CancellationToken ct = default) => Task.FromResult(Ports);
        public Task<IsduResult> ReadAsync(int port, ushort index, byte subindex, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IsduResult> WriteAsync(int port, ushort index, byte subindex, byte[] data, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IsduResult> SetDataStorageAsync(int port, bool enabled, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IsduResult> SetPortModeAsync(int port, PortMode mode, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task MarkLostAsync(string reason) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
