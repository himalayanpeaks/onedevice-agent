using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using OneDevice.Agent.Core.Cloud;
using OneDevice.Master.Testing;

namespace OneDevice.Agent.Core.Plans;

/// <summary>JSON of the files in the data folder: as the cloud contract (camelCase, enums as names), indented.</summary>
internal static class PlanJson
{
    public static readonly JsonSerializerOptions Options = new(CloudJson.Options) { WriteIndented = true };

    /// <summary>Writes to a temporary file and moves it into place, so a reader never sees half a file.</summary>
    public static void WriteAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>
///     A stored plan: its id (file name), name, label and targets, when it was saved, its schedule and notify list,
///     when the agent starts it next (UTC, null without a schedule) and what happened at its last scheduled slot.
/// </summary>
public sealed record PlanInfo(string Id, string Name, string? Label, IReadOnlyList<PlanTargetInfo> Targets,
    DateTimeOffset SavedAt, PlanScheduleInfo? Schedule = null, IReadOnlyList<string>? Notify = null,
    DateTimeOffset? NextRunAt = null, ScheduleSlot? LastSlot = null);

/// <summary>A plan's schedule as written (daily times "HH:mm", days mon … sun or null, time zone) and as text.</summary>
public sealed record PlanScheduleInfo(IReadOnlyList<string> Daily, IReadOnlyList<string>? Days, string? TimeZone,
    string Text)
{
    public static PlanScheduleInfo From(PlanSchedule s) => new(
        s.Times.Select(t => t.ToString("HH:mm", CultureInfo.InvariantCulture)).ToList(), s.DayNames, s.TimeZone,
        s.Text());
}

/// <summary>A target of a stored plan as written: "all" or the list.</summary>
public sealed record PlanTargetInfo(string Master, object Ports, object Tests)
{
    public static PlanTargetInfo From(PlanTarget t) => new(t.Master, (object?)t.Ports ?? TestPlanParser.All,
        (object?)t.Tests ?? TestPlanParser.All);
}

/// <summary>Plans in &lt;data&gt;/plans, one YAML file each, named after the plan's id. Saving a name again replaces it.</summary>
public sealed class PlanStore(string directory)
{
    public string Directory { get; } = directory;

    public PlanInfo Save(TestPlan plan)
    {
        PlanJson.WriteAtomic(PathOf(plan.Id), plan.Yaml);
        return Info(plan, File.GetLastWriteTimeUtc(PathOf(plan.Id)));
    }

    /// <summary>The plan and its text, or null when there is no plan with that id (or name).</summary>
    public (TestPlan Plan, DateTimeOffset SavedAt)? Get(string idOrName)
    {
        var id = TestPlan.Slug(idOrName);
        if (id.Length == 0 || !File.Exists(PathOf(id))) return null;
        var yaml = File.ReadAllText(PathOf(id));
        return TestPlanParser.Parse(yaml, out _) is { } plan
            ? (plan, new DateTimeOffset(File.GetLastWriteTimeUtc(PathOf(id)), TimeSpan.Zero))
            : null;
    }

    public IReadOnlyList<PlanInfo> List() => Plans()
        .Select(p => Info(p.Plan, p.SavedAt.UtcDateTime))
        .ToList();

    /// <summary>Every stored plan that still parses, with when it was saved, by name.</summary>
    public IReadOnlyList<(TestPlan Plan, DateTimeOffset SavedAt)> Plans()
    {
        if (!System.IO.Directory.Exists(Directory)) return [];
        return System.IO.Directory.GetFiles(Directory, "*.yaml")
            .Select(f => Get(Path.GetFileNameWithoutExtension(f)))
            .Where(p => p != null)
            .Select(p => p!.Value)
            .OrderBy(p => p.Plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool Delete(string idOrName)
    {
        var id = TestPlan.Slug(idOrName);
        if (id.Length == 0 || !File.Exists(PathOf(id))) return false;
        File.Delete(PathOf(id));
        return true;
    }

    private string PathOf(string id) => Path.Combine(Directory, id + ".yaml");

    private static PlanInfo Info(TestPlan plan, DateTime savedUtc) => new(plan.Id, plan.Name, plan.Label,
        plan.Targets.Select(PlanTargetInfo.From).ToList(), new DateTimeOffset(savedUtc, TimeSpan.Zero),
        plan.Schedule is { } s ? PlanScheduleInfo.From(s) : null, plan.Notify);
}

/// <summary>A device description as the caller sent it, with the version of the IODD or EDS it was built from.</summary>
public sealed record DeviceSnapshot(DeviceModel Device, string? DescriptorVersion = null);

/// <summary>
///     The device descriptions the Portal sent with startRun, kept in &lt;data&gt;/devices, so later runs (and runs not
///     started by the Portal) find them. One file per protocol, vendor and device id; the newest wins.
/// </summary>
public sealed class DeviceSnapshotCache(string directory)
{
    public void Put(DeviceSnapshot snapshot) =>
        PlanJson.WriteAtomic(Path.Combine(directory, FileName(snapshot.Device)),
            JsonSerializer.Serialize(snapshot, PlanJson.Options));

    public DeviceSnapshot? Get(string protocol, int vendorId, int deviceId)
    {
        var path = Path.Combine(directory, FileName(protocol, vendorId, deviceId));
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<DeviceSnapshot>(File.ReadAllText(path), PlanJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string FileName(DeviceModel device) => FileName(device.Protocol, device.VendorId, device.DeviceId);

    public static string FileName(string protocol, int vendorId, int deviceId) =>
        $"{protocol.ToLowerInvariant()}-{vendorId}-{deviceId}.json";
}

/// <summary>
///     Plan runs in &lt;data&gt;/results/&lt;run id&gt;: plan.yaml (the exact plan the run used), run.json (the
///     <see cref="RunRecord" />), devices/ (the device descriptions used) and, once over, junit.xml. Append-only: a run
///     that is over is never written again, and its files are read-only.
/// </summary>
public sealed class RunStore(string directory, TimeProvider? time = null, string? uploadsDirectory = null)
{
    private static readonly Regex RunIdPattern = new(@"^\d{8}T\d{6}Z-[0-9a-f]{6}$", RegexOptions.Compiled);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();

    public string Directory { get; } = directory;

    /// <summary>
    ///     Upload marks: &lt;data&gt;/uploads/&lt;run id&gt;.json (<c>{ uploadedAt }</c>), beside results/ so a run that is
    ///     over is never touched. Default: the folder "uploads" next to <see cref="Directory" />.
    /// </summary>
    public string UploadsDirectory { get; } =
        uploadsDirectory ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(directory)) ?? directory, "uploads");

    /// <summary>"20261208T210512Z-3f9a1c": UTC time and 6 random hex digits, so runs sort by time.</summary>
    public string NewRunId() =>
        _time.GetUtcNow().UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) + "-" +
        Convert.ToHexString(Guid.NewGuid().ToByteArray()[..3]).ToLowerInvariant();

    public static bool IsRunId(string? runId) => runId != null && RunIdPattern.IsMatch(runId);

    /// <summary>Creates the run's folder with the plan text, the device descriptions and the first run.json.</summary>
    public void Create(RunRecord run, string planYaml, IEnumerable<DeviceSnapshot> devices)
    {
        lock (_gate)
        {
            var folder = FolderOf(run.RunId);
            if (System.IO.Directory.Exists(folder)) throw new InvalidOperationException($"Run {run.RunId} exists already.");
            System.IO.Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "plan.yaml"), planYaml);
            foreach (var device in devices.DistinctBy(d => DeviceSnapshotCache.FileName(d.Device)))
                PlanJson.WriteAtomic(Path.Combine(folder, "devices", DeviceSnapshotCache.FileName(device.Device)),
                    JsonSerializer.Serialize(device, PlanJson.Options));
            WriteRecord(run);
        }
    }

    /// <summary>Writes run.json of a run that is still going on. Refused once the run is over.</summary>
    public void Update(RunRecord run)
    {
        lock (_gate)
        {
            EnsureOpen(run.RunId);
            if (RunRecord.IsFinal(run.Status))
                throw new InvalidOperationException("Use Finish to write the last state of a run.");
            WriteRecord(run);
        }
    }

    /// <summary>Writes the last run.json and junit.xml and makes the run's files read-only.</summary>
    public void Finish(RunRecord run)
    {
        lock (_gate)
        {
            EnsureOpen(run.RunId);
            if (!RunRecord.IsFinal(run.Status)) throw new InvalidOperationException("The run is not over yet.");
            run.Summary = run.Summarize();
            run.CurrentMasterId = null;
            run.CurrentPort = null;
            run.CurrentTestId = null;
            WriteRecord(run);
            var folder = FolderOf(run.RunId);
            PlanJson.WriteAtomic(Path.Combine(folder, "junit.xml"), RunReport.ToJUnitXml(run));
            foreach (var file in System.IO.Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
        }
    }

    public RunRecord? Get(string runId)
    {
        if (!IsRunId(runId)) return null;
        var path = Path.Combine(FolderOf(runId), "run.json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<RunRecord>(File.ReadAllText(path), PlanJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The plan text a run used.</summary>
    public string? GetPlanYaml(string runId) =>
        IsRunId(runId) && File.Exists(Path.Combine(FolderOf(runId), "plan.yaml"))
            ? File.ReadAllText(Path.Combine(FolderOf(runId), "plan.yaml"))
            : null;

    /// <summary>When a consumer (the Portal) confirmed it has stored the run; null when not yet.</summary>
    public DateTimeOffset? UploadedAt(string runId)
    {
        if (!IsRunId(runId)) return null;
        var path = Path.Combine(UploadsDirectory, runId + ".json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<UploadMark>(File.ReadAllText(path), PlanJson.Options)?.UploadedAt;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Marks a run that is over as uploaded (stored by the Portal). The first mark stays; the run's own files are
    ///     not changed. Returns the time of the mark.
    /// </summary>
    public DateTimeOffset MarkUploaded(string runId)
    {
        lock (_gate)
        {
            if (Get(runId) is not { } run) throw new ArgumentException($"Unknown run '{runId}'.");
            if (!RunRecord.IsFinal(run.Status)) throw new InvalidOperationException($"Run {runId} is not over yet.");
            if (UploadedAt(runId) is { } earlier) return earlier;
            var now = _time.GetUtcNow();
            PlanJson.WriteAtomic(Path.Combine(UploadsDirectory, runId + ".json"),
                JsonSerializer.Serialize(new UploadMark(now), PlanJson.Options));
            return now;
        }
    }

    private sealed record UploadMark(DateTimeOffset UploadedAt);

    /// <summary>All runs on disk, newest first.</summary>
    public IReadOnlyList<RunRecord> All()
    {
        if (!System.IO.Directory.Exists(Directory)) return [];
        return System.IO.Directory.GetDirectories(Directory)
            .Select(Path.GetFileName)
            .Where(IsRunId)
            .OrderByDescending(id => id, StringComparer.Ordinal)
            .Select(id => Get(id!))
            .Where(r => r != null)
            .Select(r => r!)
            .ToList();
    }

    /// <summary>
    ///     At start-up: a run that was queued or running when the agent stopped is marked aborted and finished, never
    ///     resumed. Its written parameters were restored by the test cases' finally blocks (unless the PC lost power).
    /// </summary>
    public IReadOnlyList<string> MarkUnfinishedAborted()
    {
        var aborted = new List<string>();
        foreach (var run in All().Where(r => !RunRecord.IsFinal(r.Status)))
        {
            var now = _time.GetUtcNow();
            run.Status = RunStatus.Aborted;
            run.FinishedAt = now;
            run.Note = "The agent stopped before the run was done (restart). Test cases restore written parameters " +
                       "in finally blocks; the run was not resumed.";
            foreach (var port in run.AllPorts.Where(p => p.Status is PortRunStatus.Queued or PortRunStatus.Running))
            {
                if (port.Status == PortRunStatus.Running) port.FinishedAt = now;
                port.Status = PortRunStatus.Aborted;
            }

            Finish(run);
            aborted.Add(run.RunId);
        }

        return aborted;
    }

    private void EnsureOpen(string runId)
    {
        var path = Path.Combine(FolderOf(runId), "run.json");
        if (File.Exists(path) && (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly) ||
                                  Get(runId) is { } stored && RunRecord.IsFinal(stored.Status)))
            throw new InvalidOperationException($"Run {runId} is over; its results are never changed.");
    }

    private void WriteRecord(RunRecord run) =>
        PlanJson.WriteAtomic(Path.Combine(FolderOf(run.RunId), "run.json"), JsonSerializer.Serialize(run, PlanJson.Options));

    private string FolderOf(string runId) =>
        IsRunId(runId) ? Path.Combine(Directory, runId) : throw new ArgumentException($"'{runId}' is not a run id.");
}

/// <summary>Reports of a plan run.</summary>
public static class RunReport
{
    /// <summary>
    ///     JUnit XML of a whole run: one &lt;testsuite&gt; per port (as <see cref="JUnitReport" /> writes it for one
    ///     port), in one &lt;testsuites&gt;. A port that could not be tested is a suite with one errored test case.
    /// </summary>
    public static string ToJUnitXml(RunRecord run)
    {
        var suites = new List<XElement>();
        foreach (var target in run.Targets)
        foreach (var port in target.Ports)
        {
            var name = $"{target.Master.Name} port {port.Port}" +
                       (port.Sensor is { } s ? $" – {s.ProductName ?? "sensor"} ({s.VendorId}/{s.DeviceId})" : "");
            if (port.Result is { } result)
            {
                suites.AddRange(XDocument.Parse(result.ToJUnitXml(name)).Root!.Elements("testsuite"));
                continue;
            }

            var testcase = new XElement("testcase", new XAttribute("name", name),
                new XAttribute("classname", target.Master.Name), new XAttribute("time", "0"));
            testcase.Add(port.Status == PortRunStatus.Error
                ? new XElement("error", new XAttribute("message", port.Error ?? "error"))
                : new XElement("skipped", new XAttribute("message", $"port {port.Status.ToString().ToLowerInvariant()}")));
            suites.Add(new XElement("testsuite", new XAttribute("name", name), new XAttribute("tests", 1),
                new XAttribute("failures", 0), new XAttribute("errors", port.Status == PortRunStatus.Error ? 1 : 0),
                new XAttribute("skipped", port.Status == PortRunStatus.Error ? 0 : 1), testcase));
        }

        var root = new XElement("testsuites", new XAttribute("name", $"{run.Plan} ({run.RunId})"),
            new XAttribute("tests", suites.Sum(s => (int)s.Attribute("tests")!)),
            new XAttribute("failures", suites.Sum(s => (int)s.Attribute("failures")!)),
            new XAttribute("errors", suites.Sum(s => (int)s.Attribute("errors")!)),
            new XAttribute("skipped", suites.Sum(s => (int)s.Attribute("skipped")!)),
            suites);
        if (run.StartedAt is { } started && run.FinishedAt is { } finished)
            root.Add(new XAttribute("time",
                (finished - started).TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)));
        return new XDocument(new XDeclaration("1.0", "utf-8", null), root).ToString();
    }
}
