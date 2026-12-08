using OneDevice.Master.Testing;

namespace OneDevice.Agent.Core.Plans;

/// <summary>How far a plan run got. Finished, Cancelled and Aborted are final: the run is never changed again.</summary>
public enum RunStatus
{
    Queued,
    Running,
    Finished,
    Cancelled,

    /// <summary>The agent stopped (restart, crash) before the run was done. Never resumed.</summary>
    Aborted
}

/// <summary>How far one port of a plan run got.</summary>
public enum PortRunStatus
{
    Queued,
    Running,
    Finished,
    Cancelled,
    Aborted,

    /// <summary>The port could not be tested (master offline, sensor gone or changed, port busy); see the error.</summary>
    Error
}

/// <summary>Who started a run. Kind: user, cli, api, schedule or ci.</summary>
public sealed record RunStarter(string Kind, string? Name = null)
{
    public static readonly RunStarter Api = new("api");
    public static readonly string[] Kinds = ["user", "cli", "api", "schedule", "ci"];

    public override string ToString() => Name is { Length: > 0 } name ? name : Kind;
}

/// <summary>The agent that ran a run.</summary>
public sealed record RunAgent(string Id, string Version, string Machine);

/// <summary>The master of a target, as it was when the run was queued.</summary>
public sealed record RunMaster(string Id, string Name, string Type, string Protocol);

/// <summary>Where the device description of a sensor came from: "IODD-Finder", an uploaded file, "EDS"; and its version.</summary>
public sealed record RunDescriptor(string? Source, string? Version);

/// <summary>The sensor on a port when its tests started.</summary>
public sealed record RunSensor(
    int VendorId,
    string? VendorName,
    int DeviceId,
    string? ProductName,
    string? SerialNumber,
    string? FirmwareRevision,
    string? HardwareRevision,
    RunDescriptor? Descriptor);

/// <summary>Counts over a run: test cases by verdict, and ports that could not be tested.</summary>
public sealed record RunSummary(int Ports, int Passed, int Failed, int Skipped, int PortErrors);

/// <summary>One port of a plan run.</summary>
public sealed class RunPortRecord
{
    /// <summary>The port as written in plans: IO-Link from 1, CANopen node-ID.</summary>
    public int Port { get; set; }

    public PortRunStatus Status { get; set; }
    public string? Error { get; set; }

    /// <summary>The test cases picked for the port, in the order they run.</summary>
    public List<string> TestIds { get; set; } = [];

    public int EstimatedSeconds { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public RunSensor? Sensor { get; set; }

    /// <summary>Per test case: verdict, checks, start and end (duration); partial while the port runs.</summary>
    public TestRunResult? Result { get; set; }
}

/// <summary>One master of a plan run and its ports, in the order they run.</summary>
public sealed class RunTargetRecord
{
    public required RunMaster Master { get; set; }
    public List<RunPortRecord> Ports { get; set; } = [];
}

/// <summary>
///     A plan run as results/&lt;run id&gt;/run.json stores it. Written while the run goes on and once more when it is
///     over; after that it is never changed (the files are made read-only).
/// </summary>
public sealed class RunRecord
{
    public int SchemaVersion { get; set; } = 1;
    public required string RunId { get; set; }

    /// <summary>The plan's name and id at the time of the run (results/&lt;run id&gt;/plan.yaml has its text).</summary>
    public required string Plan { get; set; }

    public required string PlanId { get; set; }
    public string? Label { get; set; }

    /// <summary>The plan's notify list when the run was queued (the Portal mails the report to it); null = nobody.</summary>
    public List<string>? Notify { get; set; }

    public required RunStarter StartedBy { get; set; }
    public RunStatus Status { get; set; }
    public DateTimeOffset QueuedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>Why a run ended early (cancelled, aborted by a restart).</summary>
    public string? Note { get; set; }

    public required RunAgent Agent { get; set; }

    /// <summary>The test case packages and their versions, e.g. OneDevice.Master.IoLink.Testing 3.7.0.</summary>
    public Dictionary<string, string> TestPackages { get; set; } = [];

    public int EstimatedSeconds { get; set; }
    public RunSummary? Summary { get; set; }
    public List<RunTargetRecord> Targets { get; set; } = [];

    /// <summary>While running: the port being tested (as in plans) and its master id.</summary>
    public string? CurrentMasterId { get; set; }

    public int? CurrentPort { get; set; }
    public string? CurrentTestId { get; set; }

    public static bool IsFinal(RunStatus status) => status is RunStatus.Finished or RunStatus.Cancelled or RunStatus.Aborted;

    public IEnumerable<RunPortRecord> AllPorts => Targets.SelectMany(t => t.Ports);

    public RunSummary Summarize()
    {
        var results = AllPorts.Where(p => p.Result != null).Select(p => p.Result!).ToList();
        return new RunSummary(AllPorts.Count(), results.Sum(r => r.Passed), results.Sum(r => r.Failed),
            results.Sum(r => r.Skipped), AllPorts.Count(p => p.Status == PortRunStatus.Error));
    }
}

/// <summary>A run in a list: no checks.</summary>
public sealed record RunListItem(
    string RunId,
    string Plan,
    string? Label,
    RunStarter StartedBy,
    RunStatus Status,
    DateTimeOffset QueuedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    IReadOnlyList<string> Masters,
    RunSummary Summary,
    DateTimeOffset? UploadedAt = null)
{
    public static RunListItem From(RunRecord r, DateTimeOffset? uploadedAt = null) => new(r.RunId, r.Plan, r.Label,
        r.StartedBy, r.Status, r.QueuedAt, r.StartedAt, r.FinishedAt, r.Targets.Select(t => t.Master.Name).ToList(),
        r.Summary ?? r.Summarize(), uploadedAt);
}
