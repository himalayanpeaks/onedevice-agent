using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OneDevice.Agent.Core.Masters;

namespace OneDevice.Agent.Core.Alarms;

/// <summary>
///     Checks the alarm rules on what the agent sees, continuously and with the Portal closed (plain code, no AI):
///     <list type="bullet">
///         <item>offline: the port stops communicating for the condition's time (default 10 s), while its master answers;</item>
///         <item>masterOffline: a master that a rule watches does not answer for 10 s (its sensors' offline alarms are held back);</item>
///         <item>threshold: the decoded input value above/below the limit for the time; clears past the hysteresis value;</item>
///         <item>deviceEvent / portProblem: an APPEARS event opens the alarm and its DISAPPEARS clears it; a single-shot
///             event clears 15 min after its last repeat. Port problems also come from the port status (wrong sensor).</item>
///     </list>
///     One alarm per problem: a repeat while active updates it. The default rule (<see cref="AlarmDefaults" />) covers
///     every sensor seen, except the kinds an own rule already watches on that port.
/// </summary>
public sealed class AlarmMonitor : IAsyncDisposable
{
    private readonly AlarmStore _store;
    private readonly Func<IEnumerable<IMasterSession>> _sessions;
    private readonly string _agentId;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _check = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly DateTimeOffset _startedAt;

    private readonly Dictionary<string, AlarmRecord> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<IMasterSession, long> _lastSequence = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(string Master, int Port), SensorIdentity> _seen = new();
    private readonly Dictionary<string, DateTimeOffset> _masterDown = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _masterSeenUp = new(StringComparer.OrdinalIgnoreCase);
    private Task? _loop;

    public AlarmMonitor(AlarmStore store, Func<IEnumerable<IMasterSession>> sessions, string agentId,
        TimeProvider? time = null, ILogger? logger = null)
    {
        _store = store;
        _sessions = sessions;
        _agentId = agentId;
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
        _startedAt = _time.GetUtcNow();
        foreach (var alarm in store.Active()) _active[alarm.Key] = alarm;
        store.RulesChanged += (_, _) => Wake();
    }

    public string AgentId => _agentId;
    public AlarmStore Store => _store;

    /// <summary>How often the rules are checked.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>A watched master that does not answer this long raises "master offline".</summary>
    public TimeSpan MasterOfflineFor { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>After the agent starts, masters get this long to connect before "master offline".</summary>
    public TimeSpan StartupGrace { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>A single-shot event's alarm clears this long after its last repeat.</summary>
    public TimeSpan SingleShotClearAfter { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Wrong sensor / port mode (port status) must last this long.</summary>
    public TimeSpan PortDiagFor { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Input data older than this is not used for a threshold (the alarm holds its state).</summary>
    public TimeSpan MaxInputAge { get; init; } = TimeSpan.FromSeconds(30);

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // already asked
        }
    }

    /// <summary>The active alarms (newest first).</summary>
    public IReadOnlyList<AlarmRecord> ActiveAlarms()
    {
        lock (_check) return _active.Values.OrderByDescending(a => a.StartedAt).ToList();
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Check();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Alarm check failed");
            }

            using var round = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                await Task.WhenAny(Task.Delay(Interval, _time, round.Token), _wake.WaitAsync(round.Token)).ConfigureAwait(false);
            }
            finally
            {
                round.Cancel();
            }
        }
    }

    /// <summary>One unit of work: one condition on one sensor, from a rule or the default rule.</summary>
    private sealed record Unit(string RuleId, string RuleName, string Severity, AlarmCondition Condition,
        IMasterSession Session, string MasterId, int Port, IReadOnlyList<string> Notify, string RemindAfter)
    {
        /// <summary>rule|kind|master|port: the problem's key without the event code.</summary>
        public string BaseKey => $"{RuleId}|{Condition.Kind}|{MasterId}|{Port}";
    }

    /// <summary>Checks every rule once, at the current time.</summary>
    public void Check()
    {
        lock (_check)
        {
            var now = _time.GetUtcNow();
            var sessions = _sessions().ToList();
            var rules = _store.Rules();
            var defaults = _store.Defaults();
            var events = NewEvents(sessions);
            RememberSensors(sessions);
            var units = Units(sessions, rules, defaults);

            foreach (var group in units.GroupBy(u => u.Session))
                group.Key.WatchInputs(group.Where(u => u.Condition.Kind == ConditionKinds.Threshold).Select(u => u.Port - 1)
                    .Distinct().ToList());
            foreach (var session in sessions.Where(s => units.All(u => u.Session != s))) session.WatchInputs([]);

            var keep = new HashSet<string>(StringComparer.Ordinal);
            CheckMasters(sessions, units, defaults, now, keep);
            foreach (var unit in units)
            {
                keep.Add(unit.BaseKey);
                if (!unit.Session.IsConnected) continue; // the master's own alarm covers it
                var portEvents = events.GetValueOrDefault(unit.Session)?.Where(e => e.Port == unit.Port - 1).ToList() ?? [];
                switch (unit.Condition.Kind)
                {
                    case ConditionKinds.Offline:
                        CheckOffline(unit, now);
                        break;
                    case ConditionKinds.Threshold:
                        CheckThreshold(unit, now);
                        break;
                    case ConditionKinds.DeviceEvent:
                        CheckEvents(unit, portEvents.Where(e => !e.LocalGenerated && IsDeviceEvent(unit.Condition, e)), now);
                        break;
                    case ConditionKinds.PortProblem:
                        CheckEvents(unit, portEvents.Where(e => AlarmText.IsPortProblem(e.Code)), now);
                        CheckPortDiag(unit, now);
                        break;
                }
            }

            // single-shot event alarms clear 15 min after the last one
            foreach (var alarm in _active.Values.Where(a => a.EventMode == EventModes.SingleShot &&
                                                            now - a.LastSeenAt >= SingleShotClearAfter).ToList())
                Clear(alarm, ClearReasons.Resolved, now);

            // alarms whose rule is gone, off, or no longer covers the sensor
            foreach (var alarm in _active.Values.Where(a => !keep.Contains(BaseKeyOf(a.Key))).ToList())
            {
                var ruleExists = alarm.RuleId == AlarmDefaults.RuleId || rules.Any(r => r.Id == alarm.RuleId);
                Clear(alarm, ruleExists ? ClearReasons.RuleOff : ClearReasons.RuleDeleted, now);
            }

            foreach (var key in _pending.Keys.Where(k => !keep.Contains(BaseKeyOf(k))).ToList()) _pending.Remove(key);
        }
    }

    private static string BaseKeyOf(string key) => string.Join('|', key.Split('|').Take(4));

    private static bool IsDeviceEvent(AlarmCondition c, PortEvent e)
    {
        if (e.Kind != PortEventKind.Event) return false;
        var types = c.Types is { Count: > 0 } t ? t : ["error"];
        var type = e.Type switch { EventTypes.Error => "error", EventTypes.Warning => "warning", _ => "" };
        return types.Contains(type) && (c.Codes is not { Count: > 0 } codes || codes.Contains(e.Code));
    }

    // ---- units ----

    private List<Unit> Units(List<IMasterSession> sessions, IReadOnlyList<AlarmRule> rules, AlarmDefaults defaults)
    {
        var units = new List<Unit>();
        foreach (var rule in rules.Where(r => r.Enabled && AlarmRules.NotRunnable(r, _agentId) == null))
        {
            var condition = rule.Conditions[0];
            if (condition.Sensor is not { } sensor || FindSession(sessions, sensor) is not { } session) continue;
            units.Add(new Unit(rule.Id, rule.Name, rule.Severity, condition, session, Id(session), sensor.Port,
                rule.Notify ?? [], rule.RemindAfter ?? "PT4H"));
        }

        if (!defaults.Enabled) return units;
        foreach (var session in sessions)
        {
            var masterId = Id(session);
            foreach (var ((master, port0), identity) in _seen.Where(s => string.Equals(s.Key.Master, masterId, StringComparison.OrdinalIgnoreCase)))
            {
                var port = port0 + 1;
                if (defaults.Excludes(masterId, port)) continue;
                var sensor = SensorRef(session, port, identity);
                void Add(AlarmCondition c)
                {
                    // an own rule of the same kind on this port wins: one alarm per problem
                    if (units.Any(u => u.MasterId == masterId && u.Port == port && Covers(u.Condition, c))) return;
                    units.Add(new Unit(AlarmDefaults.RuleId, "Default rule", defaults.Severity, c, session, masterId, port,
                        defaults.Notify, defaults.RemindAfter ?? "PT4H"));
                }

                if (defaults.Offline) Add(new AlarmCondition { Kind = ConditionKinds.Offline, Sensor = sensor });
                if (defaults.DeviceErrors) Add(new AlarmCondition { Kind = ConditionKinds.DeviceEvent, Sensor = sensor, Types = ["error"] });
            }
        }

        return units;
    }

    /// <summary>An own rule's condition already raises what the default condition would (then the default one is left out).</summary>
    private static bool Covers(AlarmCondition own, AlarmCondition fallback) => own.Kind == fallback.Kind && own.Kind switch
    {
        ConditionKinds.DeviceEvent => own.Codes is not { Count: > 0 } && (own.Types is not { Count: > 0 } t || t.Contains("error")),
        _ => true
    };

    private AlarmSensorRef SensorRef(IMasterSession session, int port, SensorIdentity identity) => new()
    {
        AgentId = _agentId,
        MasterId = Id(session),
        Master = session.Configuration.Name,
        Port = port,
        VendorId = identity.VendorId,
        DeviceId = identity.DeviceId,
        Serial = identity.SerialNumber,
        Product = identity.ProductName,
        Location = identity.ApplicationSpecificTag is { Length: > 0 } tag && tag != "***" ? tag : null
    };

    private static string Id(IMasterSession session) => session.Configuration.Id.ToString();

    private static IMasterSession? FindSession(List<IMasterSession> sessions, AlarmSensorRef sensor) =>
        sessions.FirstOrDefault(s => string.Equals(Id(s), sensor.MasterId, StringComparison.OrdinalIgnoreCase)) ??
        sessions.FirstOrDefault(s => string.Equals(s.Configuration.Name, sensor.MasterId, StringComparison.OrdinalIgnoreCase));

    private void RememberSensors(List<IMasterSession> sessions)
    {
        foreach (var session in sessions)
        foreach (var port in session.Ports)
            if (port is { State: PortState.SensorFound, Sensor: { } identity })
                _seen[(Id(session), port.Port)] = identity;
    }

    private Dictionary<IMasterSession, List<PortEvent>> NewEvents(List<IMasterSession> sessions)
    {
        var result = new Dictionary<IMasterSession, List<PortEvent>>(ReferenceEqualityComparer.Instance);
        foreach (var session in sessions)
        {
            var after = _lastSequence.GetValueOrDefault(session);
            var events = session.Events.After(after).OrderBy(e => e.Sequence).ToList();
            if (events.Count > 0) _lastSequence[session] = events[^1].Sequence;
            result[session] = events;
        }

        foreach (var gone in _lastSequence.Keys.Where(s => !sessions.Contains(s)).ToList()) _lastSequence.Remove(gone);
        return result;
    }

    // ---- checks ----

    private void CheckMasters(List<IMasterSession> sessions, List<Unit> units, AlarmDefaults defaults, DateTimeOffset now,
        HashSet<string> keep)
    {
        foreach (var session in sessions)
        {
            var masterId = Id(session);
            var watching = units.Where(u => u.Session == session).ToList();
            var key = MasterKey(masterId);
            if (session.IsConnected)
            {
                _masterDown.Remove(masterId);
                _masterSeenUp.Add(masterId);
                if (_active.TryGetValue(key, out var up)) Clear(up, ClearReasons.Resolved, now);
                if (watching.Count > 0 || defaults.Enabled) keep.Add(BaseKeyOf(key));
                continue;
            }

            if (watching.Count == 0 && !defaults.Enabled) continue; // nobody watches this master
            keep.Add(BaseKeyOf(key));
            var since = _masterDown.TryGetValue(masterId, out var down) ? down : _masterDown[masterId] = now;
            if (_active.TryGetValue(key, out var active))
            {
                _ = active; // still down
                continue;
            }

            var grace = _masterSeenUp.Contains(masterId) ? since + MasterOfflineFor : Max(since + MasterOfflineFor, _startedAt + StartupGrace);
            if (now < grace) continue;
            var ruleId = defaults.Enabled ? AlarmDefaults.RuleId : watching[0].RuleId;
            var ruleName = defaults.Enabled ? "Default rule" : watching[0].RuleName;
            var notify = watching.SelectMany(u => u.Notify).Concat(defaults.Enabled ? defaults.Notify : [])
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var text = AlarmText.MasterOffline(session.Configuration.Name, session.Configuration.Connection);
            Raise(key, new AlarmRecord
            {
                RuleId = ruleId,
                RuleName = ruleName,
                Severity = Severities.Error,
                Kind = AlarmKinds.MasterOffline,
                MasterId = masterId,
                Master = session.Configuration.Name,
                Notify = notify,
                RemindAfter = defaults.Enabled ? defaults.RemindAfter ?? "PT4H" : watching[0].RemindAfter
            }, text, since, now);
        }

        // a master removed from the agent: its alarm is over
        foreach (var alarm in _active.Values.Where(a => a.Kind == AlarmKinds.MasterOffline &&
                                                        sessions.All(s => !string.Equals(Id(s), a.MasterId, StringComparison.OrdinalIgnoreCase))).ToList())
            Clear(alarm, ClearReasons.RuleOff, now);
    }

    /// <summary>Master alarms use the key master|masterOffline|&lt;id&gt;|0 (no rule: several rules may watch the master).</summary>
    private static string MasterKey(string masterId) => $"master|{AlarmKinds.MasterOffline}|{masterId}|0";

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private void CheckOffline(Unit unit, DateTimeOffset now)
    {
        var key = unit.BaseKey;
        switch (unit.Session.IsCommunicating(unit.Port - 1))
        {
            case false:
                var since = _pending.TryGetValue(key, out var s) ? s : _pending[key] = now;
                if (!_active.ContainsKey(key) && now - since >= AlarmRules.For(unit.Condition))
                    Raise(key, Template(unit), AlarmText.Offline(SensorText(unit)), since, now);
                break;
            case true:
                _pending.Remove(key);
                if (_active.TryGetValue(key, out var alarm)) Clear(alarm, ClearReasons.Resolved, now);
                break;
        }
    }

    private void CheckThreshold(Unit unit, DateTimeOffset now)
    {
        var key = unit.BaseKey;
        var c = unit.Condition;
        var sample = unit.Session.LatestInputs(unit.Port - 1);
        if (sample == null || now - sample.Timestamp > MaxInputAge || sample.IsValid == false ||
            unit.Session.IsCommunicating(unit.Port - 1) == false ||
            AlarmRules.Decode(c.Value!, sample.Data) is not { } raw)
        {
            _pending.Remove(key); // no fresh value: hold the alarm as it is
            return;
        }

        // raw against raw limits; the shown value (IODD unit) goes into the alarm
        var value = AlarmRules.Scale(c.Value!, raw);
        var over = c.Above is { } above ? raw > above : raw < c.Below!.Value;
        var clear = c.Above is { } a ? raw < (c.ClearBelow ?? a) : raw > (c.ClearAbove ?? c.Below!.Value);
        if (over)
        {
            var since = _pending.TryGetValue(key, out var s) ? s : _pending[key] = now;
            if (!_active.ContainsKey(key) && now - since >= AlarmRules.For(c))
                Raise(key, Template(unit) with { Value = value, RawValue = raw, Unit = c.Value!.Unit },
                    AlarmText.Threshold(SensorText(unit), c, value), since, now);
            return;
        }

        _pending.Remove(key);
        if (clear && _active.TryGetValue(key, out var alarm))
            Clear(alarm with { Value = value, RawValue = raw }, ClearReasons.Resolved, now);
    }

    private void CheckEvents(Unit unit, IEnumerable<PortEvent> events, DateTimeOffset now)
    {
        foreach (var e in events)
        {
            var key = $"{unit.BaseKey}|{AlarmText.CodeText(e.Code)}";
            if (e.Mode == EventModes.Disappears)
            {
                if (_active.TryGetValue(key, out var gone)) Clear(gone, ClearReasons.Resolved, now);
                continue;
            }

            var mode = e.Mode == EventModes.Appears ? EventModes.Appears : EventModes.SingleShot;
            if (_active.TryGetValue(key, out var active))
            {
                Write(active with { Count = active.Count + 1, LastSeenAt = e.Timestamp, EventMode = mode });
                continue;
            }

            var text = unit.Condition.Kind == ConditionKinds.PortProblem
                ? AlarmText.PortProblem(SensorText(unit), e.Code)
                : AlarmText.DeviceEvent(SensorText(unit), e.Code, e.Type, unit.Condition.Texts);
            Raise(key, Template(unit) with { EventCode = e.Code, EventMode = mode }, text, e.Timestamp, now);
        }
    }

    private void CheckPortDiag(Unit unit, DateTimeOffset now)
    {
        var key = $"{unit.BaseKey}|diag";
        var status = unit.Session.GetPortStatusInfo(unit.Port - 1);
        if (status == PortStatusInfo.PortDiag)
        {
            var since = _pending.TryGetValue(key, out var s) ? s : _pending[key] = now;
            if (!_active.ContainsKey(key) && now - since >= PortDiagFor)
                Raise(key, Template(unit), AlarmText.PortProblem(SensorText(unit), null), since, now);
            return;
        }

        if (status == null) return;
        _pending.Remove(key);
        if (_active.TryGetValue(key, out var alarm)) Clear(alarm, ClearReasons.Resolved, now);
    }

    // ---- alarm changes ----

    private AlarmRecord Template(Unit unit) => new()
    {
        RuleId = unit.RuleId,
        RuleName = unit.RuleName,
        Severity = unit.Severity,
        Kind = unit.Condition.Kind,
        MasterId = unit.MasterId,
        Master = unit.Session.Configuration.Name,
        Port = unit.Port,
        Sensor = unit.Condition.Sensor,
        Notify = unit.Notify,
        RemindAfter = unit.RemindAfter
    };

    private static string SensorText(Unit unit) =>
        AlarmText.Sensor(unit.Condition.Sensor, unit.Session.Configuration.Name, unit.Port);

    private void Raise(string key, AlarmRecord template, (string Title, string Message, string Cause, string Check) text,
        DateTimeOffset since, DateTimeOffset now)
    {
        var alarm = Write(template with
        {
            AlarmId = _store.NewAlarmId(),
            Key = key,
            AgentId = _agentId,
            State = AlarmStates.Active,
            Title = text.Title,
            Message = text.Message,
            Cause = text.Cause,
            Check = text.Check,
            StartedAt = since,
            LastSeenAt = now,
            Count = 1
        });
        _logger.LogWarning("Alarm {AlarmId} ({Severity}): {Message} Rule: {Rule}", alarm.AlarmId, alarm.Severity,
            alarm.Message, alarm.RuleName);
    }

    private void Clear(AlarmRecord alarm, string reason, DateTimeOffset now)
    {
        Write(alarm with { State = AlarmStates.Cleared, ClearReason = reason, ClearedAt = now });
        _logger.LogInformation("Alarm {AlarmId} cleared ({Reason}): {Title}, {Master} port {Port}", alarm.AlarmId, reason,
            alarm.Title, alarm.Master, alarm.Port);
    }

    private AlarmRecord Write(AlarmRecord alarm)
    {
        var stored = _store.Write(alarm);
        if (stored.State == AlarmStates.Active) _active[stored.Key] = stored;
        else _active.Remove(stored.Key);
        return stored;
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
                // stopping
            }

        _stop.Dispose();
    }
}
