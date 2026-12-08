using System.Globalization;
using System.Xml;
using OneDevice.Agent.Core.Plans;

namespace OneDevice.Agent.Core.Alarms;

/// <summary>Kinds of alarm conditions.</summary>
public static class ConditionKinds
{
    /// <summary>The sensor stops communicating (the master answers, the port does not).</summary>
    public const string Offline = "offline";

    /// <summary>A process-data value above or below a limit for a time, with hysteresis.</summary>
    public const string Threshold = "threshold";

    /// <summary>Error (and optionally warning) events reported by the sensor.</summary>
    public const string DeviceEvent = "deviceEvent";

    /// <summary>Short circuit, overload, wrong sensor or port mode, where the master reports it.</summary>
    public const string PortProblem = "portProblem";

    public static readonly string[] All = [Offline, Threshold, DeviceEvent, PortProblem];
}

/// <summary>Kinds of alarms: the condition kinds plus <see cref="MasterOffline" />.</summary>
public static class AlarmKinds
{
    /// <summary>The master does not answer (unplugged, switched off, network down). Raised by the agent for every master a rule watches.</summary>
    public const string MasterOffline = "masterOffline";
}

/// <summary>
///     The sensor a condition is about. <see cref="Port" /> counts from 1, as on the setup page and in test plans.
///     Identity and names are copied in when the rule is made, so the rule and its alarms read well when the sensor is
///     gone. <see cref="AgentId" /> says which agent the sensor is on (a combined rule may name several).
/// </summary>
public sealed record AlarmSensorRef
{
    public string? AgentId { get; init; }
    public string? MasterId { get; init; }
    public string? Master { get; init; }
    public int Port { get; init; }
    public int? VendorId { get; init; }
    public int? DeviceId { get; init; }
    public string? Serial { get; init; }
    public string? Product { get; init; }
    public string? Location { get; init; }
}

/// <summary>
///     Where a value sits in the input process data and how to read it: the IODD's bit offset (counted from the last
///     octet's lowest bit) and length, the type, and the IODD's unit and scaling (ProcessDataRefCollection: shown value
///     = raw · gradient + offset). The Portal fills it from the IODD, so the agent needs none. The agent compares raw
///     values; unit and scaling are for the texts only. No unit and no scaling: the value is shown as raw.
/// </summary>
public sealed record AlarmValue
{
    public string Name { get; init; } = "";
    public int BitOffset { get; init; }
    public int BitLength { get; init; }

    /// <summary>uint, int, float32 or bool.</summary>
    public string Type { get; init; } = "uint";

    /// <summary>The IODD's unit symbol (e.g. "mm"); null when the IODD gives none.</summary>
    public string? Unit { get; init; }

    public double? Gradient { get; init; }
    public double? Offset { get; init; }

    public static readonly string[] Types = ["uint", "int", "float32", "bool"];
}

/// <summary>A threshold's limits as the user entered them, in the IODD's unit (for the texts; the agent compares the raw limits).</summary>
public sealed record AlarmLimits
{
    public double? Above { get; init; }
    public double? Below { get; init; }
    public double? ClearBelow { get; init; }
    public double? ClearAbove { get; init; }
}

/// <summary>One condition of a rule.</summary>
public sealed record AlarmCondition
{
    public string Kind { get; init; } = "";
    public AlarmSensorRef? Sensor { get; init; }

    /// <summary>threshold: the value watched.</summary>
    public AlarmValue? Value { get; init; }

    /// <summary>threshold: active when the raw value is above this (or below <see cref="Below" />).</summary>
    public double? Above { get; init; }

    public double? Below { get; init; }

    /// <summary>threshold: an alarm above the limit clears when the value falls below this (hysteresis); default the limit.</summary>
    public double? ClearBelow { get; init; }

    /// <summary>threshold: an alarm below the limit clears when the value rises above this; default the limit.</summary>
    public double? ClearAbove { get; init; }

    /// <summary>threshold: the limits in the IODD's unit, as entered (texts only); null: shown from the raw limits.</summary>
    public AlarmLimits? Display { get; init; }

    /// <summary>offline, threshold: how long the problem must last (ISO 8601, e.g. PT1M); offline default 10 s, threshold 0.</summary>
    public string? For { get; init; }

    /// <summary>deviceEvent: the event types that raise it: error (default) and/or warning.</summary>
    public IReadOnlyList<string>? Types { get; init; }

    /// <summary>deviceEvent: only these event codes (empty = all of the types).</summary>
    public IReadOnlyList<int>? Codes { get; init; }

    /// <summary>deviceEvent: the IODD's text per event code, keys "0x5000".</summary>
    public IReadOnlyDictionary<string, string>? Texts { get; init; }
}

/// <summary>
///     An alarm rule: conditions joined by <see cref="Match" /> (all = AND, any = OR). The agent checks rules with one
///     condition; a rule with more conditions (also on sensors of other masters or agents) is stored and listed but
///     not checked yet. Where it will be checked: on this agent when all its sensors are on it, in the Portal otherwise.
/// </summary>
public sealed record AlarmRule
{
    public int SchemaVersion { get; init; } = 1;
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Enabled { get; init; } = true;

    /// <summary>warning or error.</summary>
    public string Severity { get; init; } = Severities.Warning;

    /// <summary>all (AND) or any (OR).</summary>
    public string Match { get; init; } = "all";

    public IReadOnlyList<AlarmCondition> Conditions { get; init; } = [];

    /// <summary>Who gets the e-mails (sent by the Portal).</summary>
    public IReadOnlyList<string>? Notify { get; init; }

    /// <summary>One reminder when the alarm is still active and not acknowledged after this (ISO 8601); default PT4H.</summary>
    public string? RemindAfter { get; init; }

    /// <summary>Who made the rule (the Portal's user, "ondi", ...).</summary>
    public string? CreatedBy { get; init; }

    public DateTimeOffset? SavedAt { get; init; }

    public static readonly TimeSpan DefaultRemindAfter = TimeSpan.FromHours(4);
}

public static class Severities
{
    public const string Warning = "warning";
    public const string Error = "error";
    public static readonly string[] All = [Warning, Error];
}

/// <summary>
///     The rule every sensor gets without being written: offline and device error events (one file per agent,
///     &lt;data&gt;/alarms/defaults.json). Off as a whole with <see cref="Enabled" />, or for single sensors with
///     <see cref="Except" /> (master id + port). Its alarms use the rule id <see cref="RuleId" />.
/// </summary>
public sealed record AlarmDefaults
{
    public const string RuleId = "default";

    public int SchemaVersion { get; init; } = 1;
    public bool Enabled { get; init; } = true;
    public bool Offline { get; init; } = true;
    public bool DeviceErrors { get; init; } = true;
    public string Severity { get; init; } = Severities.Error;
    public IReadOnlyList<string> Notify { get; init; } = [];
    public string? RemindAfter { get; init; }
    public IReadOnlyList<AlarmSensorRef> Except { get; init; } = [];

    public bool Excludes(string masterId, int port) => Except.Any(e =>
        string.Equals(e.MasterId, masterId, StringComparison.OrdinalIgnoreCase) && e.Port == port);
}

/// <summary>Checks rules, reads durations and decodes values.</summary>
public static class AlarmRules
{
    public static readonly TimeSpan DefaultOfflineFor = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaxFor = TimeSpan.FromHours(24);
    public static readonly TimeSpan MinRemind = TimeSpan.FromMinutes(5);

    public const string CombinedLater =
        "Combined rules come later: this rule is stored but not checked (one condition per rule for now).";

    public const string OtherAgent = "This rule's sensor is on another agent: it is stored here but checked there.";

    /// <summary>"PT1M" → 1 min; null when empty or not a duration.</summary>
    public static TimeSpan? Duration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            return XmlConvert.ToTimeSpan(text.Trim());
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static TimeSpan For(AlarmCondition c) =>
        Duration(c.For) ?? (c.Kind == ConditionKinds.Offline ? DefaultOfflineFor : TimeSpan.Zero);

    public static TimeSpan RemindAfter(string? text) => Duration(text) ?? AlarmRule.DefaultRemindAfter;

    /// <summary>
    ///     The shape problems of a rule (empty = fine). Masters and ports are checked by the caller against what the
    ///     agent has: <paramref name="checkPort" /> (master id, port from 1) returns a problem or null.
    /// </summary>
    public static IReadOnlyList<PlanError> Validate(AlarmRule rule, Func<string, int, string?>? checkPort = null)
    {
        var errors = new List<PlanError>();
        if (string.IsNullOrWhiteSpace(rule.Name)) errors.Add(new PlanError("name", "is required"));
        else if (TestPlan.Slug(rule.Name).Length == 0) errors.Add(new PlanError("name", "needs a letter or digit"));
        if (!Severities.All.Contains(rule.Severity))
            errors.Add(new PlanError("severity", $"'{rule.Severity}' is not one of {string.Join(", ", Severities.All)}"));
        if (rule.Match is not ("all" or "any"))
            errors.Add(new PlanError("match", $"'{rule.Match}' is not all (AND) or any (OR)"));
        if (rule.Conditions is not { Count: > 0 }) errors.Add(new PlanError("conditions", "needs at least one condition"));
        else
            for (var i = 0; i < rule.Conditions.Count; i++)
                ValidateCondition(rule.Conditions[i], $"conditions[{i}]", errors, checkPort);

        var notify = rule.Notify ?? [];
        for (var i = 0; i < notify.Count; i++)
            if (!TestPlanParser.IsEmail(notify[i] ?? ""))
                errors.Add(new PlanError($"notify[{i}]", $"'{notify[i]}' is not an e-mail address"));
            else if (notify.Take(i).Contains(notify[i], StringComparer.OrdinalIgnoreCase))
                errors.Add(new PlanError($"notify[{i}]", $"'{notify[i]}' is listed twice"));
        if (notify.Count > TestPlanParser.MaxNotify)
            errors.Add(new PlanError("notify", $"lists {notify.Count} addresses; at most {TestPlanParser.MaxNotify}"));
        if (rule.RemindAfter is { } remind && (Duration(remind) is not { } r || r < MinRemind))
            errors.Add(new PlanError("remindAfter", $"'{remind}' is not a duration of at least 5 minutes (e.g. PT4H)"));
        return errors;
    }

    private static void ValidateCondition(AlarmCondition c, string path, List<PlanError> errors,
        Func<string, int, string?>? checkPort)
    {
        if (!ConditionKinds.All.Contains(c.Kind))
        {
            errors.Add(new PlanError($"{path}.kind", $"'{c.Kind}' is not one of {string.Join(", ", ConditionKinds.All)}"));
            return;
        }

        if (c.Sensor is not { } sensor) errors.Add(new PlanError($"{path}.sensor", "is required"));
        else
        {
            if (string.IsNullOrWhiteSpace(sensor.MasterId)) errors.Add(new PlanError($"{path}.sensor.masterId", "is required"));
            if (sensor.Port < 1) errors.Add(new PlanError($"{path}.sensor.port", "counts from 1"));
            else if (!string.IsNullOrWhiteSpace(sensor.MasterId) && checkPort?.Invoke(sensor.MasterId, sensor.Port) is { } problem)
                errors.Add(new PlanError($"{path}.sensor", problem));
        }

        if (c.For is { } text && (Duration(text) is not { } f || f < TimeSpan.Zero || f > MaxFor))
            errors.Add(new PlanError($"{path}.for", $"'{text}' is not a duration up to 24 h (e.g. PT10S, PT5M)"));

        switch (c.Kind)
        {
            case ConditionKinds.Threshold:
                if (c.Value is not { } value) errors.Add(new PlanError($"{path}.value", "is required for a threshold"));
                else
                {
                    if (string.IsNullOrWhiteSpace(value.Name)) errors.Add(new PlanError($"{path}.value.name", "is required"));
                    if (!AlarmValue.Types.Contains(value.Type))
                        errors.Add(new PlanError($"{path}.value.type", $"'{value.Type}' is not one of {string.Join(", ", AlarmValue.Types)}"));
                    if (value.BitLength is < 1 or > 64 || (value.Type == "float32" && value.BitLength != 32))
                        errors.Add(new PlanError($"{path}.value.bitLength", $"{value.BitLength} does not fit type {value.Type}"));
                    if (value.BitOffset < 0) errors.Add(new PlanError($"{path}.value.bitOffset", "must be 0 or more"));
                    if (value.Gradient == 0) errors.Add(new PlanError($"{path}.value.gradient", "must not be 0"));
                }

                if (c.Above is null == c.Below is null)
                    errors.Add(new PlanError(path, "needs exactly one of above or below"));
                else if (c.Above is { } above && c.ClearBelow is { } clearBelow && clearBelow > above)
                    errors.Add(new PlanError($"{path}.clearBelow", $"{Number(clearBelow)} must not be above the limit {Number(above)}"));
                else if (c.Below is { } below && c.ClearAbove is { } clearAbove && clearAbove < below)
                    errors.Add(new PlanError($"{path}.clearAbove", $"{Number(clearAbove)} must not be below the limit {Number(below)}"));
                break;
            case ConditionKinds.DeviceEvent:
                foreach (var type in c.Types ?? [])
                    if (type is not ("error" or "warning"))
                        errors.Add(new PlanError($"{path}.types", $"'{type}' is not error or warning"));
                break;
        }
    }

    /// <summary>Why a valid rule is not checked here (combined, or on another agent); null when it is.</summary>
    public static string? NotRunnable(AlarmRule rule, string agentId)
    {
        if (rule.Conditions.Count != 1) return CombinedLater;
        var agent = rule.Conditions[0].Sensor?.AgentId;
        return agent != null && !string.Equals(agent, agentId, StringComparison.OrdinalIgnoreCase) ? OtherAgent : null;
    }

    /// <summary>
    ///     Decodes the raw value from input process data: IODD bit offset (from the last octet's lowest bit) and
    ///     length, big-endian as on the wire; not scaled (see <see cref="Scale" />). Null when the data is too short.
    /// </summary>
    public static double? Decode(AlarmValue value, byte[] data)
    {
        var total = data.Length * 8;
        var start = total - value.BitOffset - value.BitLength; // first bit, counted from the first octet's highest bit
        if (start < 0 || value.BitLength is < 1 or > 64) return null;
        ulong raw = 0;
        for (var i = 0; i < value.BitLength; i++)
        {
            var bit = start + i;
            raw = raw << 1 | (ulong)((data[bit / 8] >> (7 - bit % 8)) & 1);
        }

        double number = value.Type switch
        {
            "int" when value.BitLength < 64 && (raw >> (value.BitLength - 1) & 1) == 1 =>
                (long)(raw | ~0UL << value.BitLength),
            "int" => (long)raw,
            "float32" => BitConverter.Int32BitsToSingle((int)(uint)raw),
            "bool" => raw != 0 ? 1 : 0,
            _ => raw
        };
        return number;
    }

    /// <summary>The value as shown, in the IODD's unit: raw · gradient + offset.</summary>
    public static double Scale(AlarmValue value, double raw) => raw * (value.Gradient ?? 1) + (value.Offset ?? 0);

    /// <summary>The IODD gives neither unit nor scaling: values are shown as raw.</summary>
    public static bool IsRaw(AlarmValue? value) =>
        value == null || (string.IsNullOrWhiteSpace(value.Unit) && value.Gradient == null && value.Offset == null);

    /// <summary>
    ///     A threshold in the shown unit: direction, limit and clear value. From <see cref="AlarmCondition.Display" />
    ///     when given, otherwise scaled from the raw limits (a negative gradient turns above into below).
    /// </summary>
    public static (bool Above, double Limit, double? Clear) Shown(AlarmCondition c)
    {
        if (c.Display is { } d && (d.Above ?? d.Below) is { } entered)
            return (d.Above != null, entered, d.Above != null ? d.ClearBelow : d.ClearAbove);
        var value = c.Value ?? new AlarmValue();
        var rawAbove = c.Above != null;
        var limit = Scale(value, c.Above ?? c.Below ?? 0);
        var clear = (rawAbove ? c.ClearBelow : c.ClearAbove) is { } raw ? Scale(value, raw) : (double?)null;
        return (rawAbove != value.Gradient < 0, limit, clear);
    }

    public static string Number(double value) => Math.Round(value, 6).ToString("0.######", CultureInfo.InvariantCulture);
}
