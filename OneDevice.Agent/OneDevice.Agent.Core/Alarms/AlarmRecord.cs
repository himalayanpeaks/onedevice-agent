namespace OneDevice.Agent.Core.Alarms;

public static class AlarmStates
{
    /// <summary>The problem is there (acknowledging is the Portal's business; the agent only knows active and cleared).</summary>
    public const string Active = "active";

    /// <summary>Over: the problem ended, or the rule was switched off or deleted (<see cref="AlarmRecord.ClearReason" />).</summary>
    public const string Cleared = "cleared";
}

public static class ClearReasons
{
    /// <summary>The problem ended: the Portal sends "all clear".</summary>
    public const string Resolved = "resolved";

    /// <summary>The rule (or the default rule for this sensor) was switched off: no "all clear".</summary>
    public const string RuleOff = "ruleOff";

    /// <summary>The rule was deleted: no "all clear".</summary>
    public const string RuleDeleted = "ruleDeleted";
}

/// <summary>
///     One alarm: one problem from when it started until it cleared. A problem that comes again while the alarm is active
///     updates it (<see cref="Count" />, <see cref="LastSeenAt" />); after it cleared, it opens a new alarm.
///     Kept in &lt;data&gt;/alarms/log/&lt;alarm id&gt;.json; every change gets a new <see cref="Revision" /> (the pick-up reads
///     the changes after the revision it has).
/// </summary>
public sealed record AlarmRecord
{
    public int SchemaVersion { get; init; } = 1;
    public string AlarmId { get; init; } = "";
    public long Revision { get; init; }
    public string RuleId { get; init; } = "";
    public string RuleName { get; init; } = "";
    public string Severity { get; init; } = Severities.Warning;

    /// <summary>offline, threshold, deviceEvent, portProblem or masterOffline.</summary>
    public string Kind { get; init; } = "";

    /// <summary>What makes it the same problem: rule, kind, master, port (and event code).</summary>
    public string Key { get; init; } = "";

    public string State { get; init; } = AlarmStates.Active;
    public string? ClearReason { get; init; }
    public string? AgentId { get; init; }
    public string MasterId { get; init; } = "";
    public string Master { get; init; } = "";

    /// <summary>Port from 1; null for masterOffline.</summary>
    public int? Port { get; init; }

    public AlarmSensorRef? Sensor { get; init; }

    /// <summary>Short: "Offline", "Distance above 900 mm", "Device error: Device hardware fault (0x5000)".</summary>
    public string Title { get; init; } = "";

    /// <summary>What happened, in plain words.</summary>
    public string Message { get; init; } = "";

    /// <summary>Likely cause.</summary>
    public string Cause { get; init; } = "";

    /// <summary>The first thing to check.</summary>
    public string Check { get; init; } = "";

    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset LastSeenAt { get; init; }
    public DateTimeOffset? ClearedAt { get; init; }
    public int Count { get; init; } = 1;

    /// <summary>threshold: the value when the alarm started, the last value when it cleared; in <see cref="Unit" /> (scaled as the IODD says).</summary>
    public double? Value { get; init; }

    /// <summary>threshold: the IODD's unit symbol; null when the IODD gives none.</summary>
    public string? Unit { get; init; }

    /// <summary>threshold: <see cref="Value" /> as the sensor sent it (not scaled).</summary>
    public double? RawValue { get; init; }

    /// <summary>deviceEvent, portProblem: the IO-Link EventCode.</summary>
    public int? EventCode { get; init; }

    /// <summary>deviceEvent, portProblem: 1 single shot (clears 15 min after the last one), 3 appears (clears on its disappears).</summary>
    public int? EventMode { get; init; }

    /// <summary>The rule's recipients when the alarm started.</summary>
    public IReadOnlyList<string> Notify { get; init; } = [];

    /// <summary>The rule's reminder time (ISO 8601).</summary>
    public string RemindAfter { get; init; } = "PT4H";
}
