using System.Text.Json;
using OneDevice.Agent.Core.Cloud;
using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Plans;

namespace OneDevice.Agent.Core.Alarms;

/// <summary>A rule as listed: the rule, whether this agent checks it (and why not), and the rule in plain words.</summary>
public sealed record AlarmRuleInfo(AlarmRule Rule, bool Runnable, string? Problem, string Text);

public sealed record AlarmRuleResponse(AlarmRuleInfo Rule)
{
    public int SchemaVersion => 1;
}

public sealed record AlarmRuleListResponse(AlarmDefaults Defaults, string DefaultsText, IReadOnlyList<AlarmRuleInfo> Rules)
{
    public int SchemaVersion => 1;
}

public sealed record SaveAlarmRuleRequest(AlarmRule? Rule);

public sealed record AlarmRuleIdRequest(string? Id);

public sealed record SetAlarmRuleEnabledRequest(string? Id, bool Enabled);

public sealed record SaveAlarmDefaultsRequest(AlarmDefaults? Defaults);

public sealed record ListAlarmsRequest(long? AfterRevision = null, bool? Active = null, int? Limit = null);

/// <summary><see cref="Revision" />: the newest revision; pass it as afterRevision next time.</summary>
public sealed record AlarmListResponse(string AgentId, long Revision, IReadOnlyList<AlarmRecord> Alarms, bool More)
{
    public int SchemaVersion => 1;
}

public sealed record AlarmIdRequest(string? AlarmId);

public sealed record DeletedResponse(bool Deleted);

/// <summary>
///     The agent's alarm methods (agent-level like the plan methods: any master's direct method and
///     /api/local/agent/methods/{method}):
///     <list type="bullet">
///         <item>saveAlarmRule {rule} → {rule: {rule, runnable, problem, text}}, or 400 {error, errors[{path, message}]}</item>
///         <item>listAlarmRules → {defaults, defaultsText, rules}; getAlarmRule {id}; deleteAlarmRule {id} → {deleted}</item>
///         <item>setAlarmRuleEnabled {id, enabled} (id "default" = the default rule)</item>
///         <item>getAlarmDefaults → {defaults, defaultsText, rules: []}; saveAlarmDefaults {defaults}</item>
///         <item>listAlarms {afterRevision?, active?, limit?} → {agentId, revision, alarms (oldest change first), more}; getAlarm {alarmId}</item>
///     </list>
/// </summary>
public sealed class AlarmCommandHandler(AlarmMonitor monitor, Func<IEnumerable<IMasterSession>> sessions)
{
    private static readonly string[] Methods =
    [
        "savealarmrule", "listalarmrules", "getalarmrule", "deletealarmrule", "setalarmruleenabled",
        "getalarmdefaults", "savealarmdefaults", "listalarms", "getalarm"
    ];

    public const int MaxList = 500;

    public AlarmMonitor Monitor => monitor;

    public static bool Handles(string method) => Methods.Contains(method.ToLowerInvariant());

    public CommandResponse Handle(string method, string payloadJson)
    {
        var store = monitor.Store;
        switch (method.ToLowerInvariant())
        {
            case "savealarmrule":
            {
                if (!TryParse<SaveAlarmRuleRequest>(payloadJson, out var request, out var error)) return error!;
                if (request!.Rule is not { } rule) return CommandResponse.Error(400, "rule is required");
                rule = rule with { Conditions = rule.Conditions ?? [] };
                var errors = AlarmRules.Validate(rule, CheckPort).ToList();
                for (var i = 0; i < rule.Conditions.Count; i++)
                    if (rule.Conditions[i].Sensor is { MasterId: { Length: > 0 } master } s &&
                        (s.AgentId == null || string.Equals(s.AgentId, monitor.AgentId, StringComparison.OrdinalIgnoreCase)) &&
                        Find(master) == null)
                        errors.Add(new PlanError($"conditions[{i}].sensor.masterId",
                            $"'{master}' is not a master of this agent (known: {string.Join(", ", sessions().Select(x => x.Configuration.Name))})"));
                if (errors.Count > 0) return Invalid(errors);
                // this agent's sensors carry its id, so a combined rule later knows where each one is
                rule = rule with
                {
                    Conditions = rule.Conditions.Select(c => c.Sensor is { AgentId: null } s && IsMine(s)
                        ? c with { Sensor = s with { AgentId = monitor.AgentId } }
                        : c).ToList()
                };
                var saved = store.SaveRule(rule);
                return CommandResponse.Ok(new AlarmRuleResponse(Info(saved)));
            }
            case "listalarmrules":
                return CommandResponse.Ok(ListRules());
            case "getalarmrule":
            {
                if (!TryParse<AlarmRuleIdRequest>(payloadJson, out var request, out var error)) return error!;
                return store.GetRule(request!.Id ?? "") is { } rule
                    ? CommandResponse.Ok(new AlarmRuleResponse(Info(rule)))
                    : CommandResponse.Error(404, $"Unknown alarm rule '{request.Id}'");
            }
            case "deletealarmrule":
            {
                if (!TryParse<AlarmRuleIdRequest>(payloadJson, out var request, out var error)) return error!;
                if (string.Equals(request!.Id, AlarmDefaults.RuleId, StringComparison.OrdinalIgnoreCase))
                    return CommandResponse.Error(400, "The default rule cannot be deleted; switch it off instead.");
                var deleted = store.DeleteRule(request.Id ?? "");
                if (deleted) monitor.Check(); // its alarms end now (cleared, ruleDeleted)
                return CommandResponse.Ok(new DeletedResponse(deleted));
            }
            case "setalarmruleenabled":
            {
                if (!TryParse<SetAlarmRuleEnabledRequest>(payloadJson, out var request, out var error)) return error!;
                if (string.Equals(request!.Id, AlarmDefaults.RuleId, StringComparison.OrdinalIgnoreCase))
                {
                    store.SaveDefaults(store.Defaults() with { Enabled = request.Enabled });
                    monitor.Check();
                    return CommandResponse.Ok(ListRules());
                }

                if (store.GetRule(request.Id ?? "") is not { } rule)
                    return CommandResponse.Error(404, $"Unknown alarm rule '{request.Id}'");
                var saved = store.SaveRule(rule with { Enabled = request.Enabled });
                monitor.Check();
                return CommandResponse.Ok(new AlarmRuleResponse(Info(saved)));
            }
            case "getalarmdefaults":
                return CommandResponse.Ok(new AlarmRuleListResponse(store.Defaults(), AlarmText.Defaults(store.Defaults()), []));
            case "savealarmdefaults":
            {
                if (!TryParse<SaveAlarmDefaultsRequest>(payloadJson, out var request, out var error)) return error!;
                if (request!.Defaults is not { } defaults) return CommandResponse.Error(400, "defaults is required");
                defaults = defaults with { Notify = defaults.Notify ?? [], Except = defaults.Except ?? [] };
                var check = AlarmRules.Validate(new AlarmRule
                {
                    Name = "default", Severity = defaults.Severity, Notify = defaults.Notify, RemindAfter = defaults.RemindAfter,
                    Conditions = [new AlarmCondition { Kind = ConditionKinds.Offline, Sensor = new AlarmSensorRef { MasterId = "-", Port = 1 } }]
                });
                if (check.Count > 0) return Invalid(check);
                store.SaveDefaults(defaults);
                monitor.Check();
                return CommandResponse.Ok(new AlarmRuleListResponse(defaults, AlarmText.Defaults(defaults), []));
            }
            case "listalarms":
            {
                var request = new ListAlarmsRequest();
                if (!string.IsNullOrWhiteSpace(payloadJson) && payloadJson.Trim() != "null" &&
                    !TryParse(payloadJson, out request, out var error))
                    return error!;
                var limit = Math.Clamp(request!.Limit ?? 200, 1, MaxList);
                var revision = store.Revision;
                var changes = store.Changes(request.AfterRevision ?? 0, limit + 1, request.Active);
                return CommandResponse.Ok(new AlarmListResponse(monitor.AgentId, revision, changes.Take(limit).ToList(), changes.Count > limit));
            }
            case "getalarm":
            {
                if (!TryParse<AlarmIdRequest>(payloadJson, out var request, out var error)) return error!;
                return store.Get(request!.AlarmId ?? "") is { } alarm
                    ? CommandResponse.Ok(alarm)
                    : CommandResponse.Error(404, $"Unknown alarm '{request.AlarmId}'");
            }
            default:
                return CommandResponse.Error(404, $"Unknown method '{method}'");
        }
    }

    private AlarmRuleListResponse ListRules()
    {
        var defaults = monitor.Store.Defaults();
        return new AlarmRuleListResponse(defaults, AlarmText.Defaults(defaults), monitor.Store.Rules().Select(Info).ToList());
    }

    private AlarmRuleInfo Info(AlarmRule rule)
    {
        var problem = AlarmRules.NotRunnable(rule, monitor.AgentId);
        return new AlarmRuleInfo(rule, problem == null, problem, AlarmText.Rule(rule));
    }

    private bool IsMine(AlarmSensorRef sensor) => Find(sensor.MasterId!) != null;

    private IMasterSession? Find(string master) =>
        sessions().FirstOrDefault(s => string.Equals(s.Configuration.Id.ToString(), master, StringComparison.OrdinalIgnoreCase)) ??
        sessions().FirstOrDefault(s => string.Equals(s.Configuration.Name, master, StringComparison.OrdinalIgnoreCase));

    /// <summary>A sensor of this agent: its master must exist and the port be a sensor port. Other agents' sensors pass.</summary>
    private string? CheckPort(string master, int port)
    {
        if (Find(master) is not { } session) return null; // another agent's master (combined rules) or one removed
        var port0 = port - 1;
        return session.Configuration.SensorPorts.Contains(port0)
            ? null
            : $"port {port} is not a sensor port of {session.Configuration.Name}";
    }

    private static CommandResponse Invalid(IReadOnlyList<PlanError> errors) => new(400,
        JsonSerializer.Serialize(new PlanErrorResponse(
            errors.Count == 1 ? $"The rule has a problem: {errors[0]}" : $"The rule has {errors.Count} problems: {errors[0]}; …",
            errors), CloudJson.Options));

    private static bool TryParse<T>(string json, out T? request, out CommandResponse? error) where T : class
    {
        try
        {
            request = JsonSerializer.Deserialize<T>(string.IsNullOrWhiteSpace(json) ? "{}" : json, CloudJson.Options);
            error = request == null ? CommandResponse.Error(400, "Request body is missing") : null;
            return request != null;
        }
        catch (JsonException ex)
        {
            request = null;
            error = CommandResponse.Error(400, $"Invalid request: {ex.Message}");
            return false;
        }
    }
}
