using System.Globalization;
using System.Text.Json;
using OneDevice.Agent.Core.Plans;

namespace OneDevice.Agent.Core.Alarms;

/// <summary>
///     The agent's alarm files in &lt;data&gt;/alarms:
///     <code>
///     rules\&lt;rule id&gt;.json   one rule each (the id is the slug of its name)
///     defaults.json           the default rule (offline + device errors for every sensor)
///     log\&lt;alarm id&gt;.json     one alarm each, rewritten while it changes
///     revision.json           the last revision given to an alarm change
///     </code>
///     Thread-safe; every write goes to a temporary file first.
/// </summary>
public sealed class AlarmStore
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private long _revision;

    public AlarmStore(string directory, TimeProvider? time = null)
    {
        Directory = directory;
        _time = time ?? TimeProvider.System;
        _revision = ReadRevision();
    }

    public string Directory { get; }
    private string RulesDir => Path.Combine(Directory, "rules");
    private string LogDir => Path.Combine(Directory, "log");
    private string DefaultsPath => Path.Combine(Directory, "defaults.json");
    private string RevisionPath => Path.Combine(Directory, "revision.json");

    /// <summary>The newest revision given to an alarm change (0 = none yet).</summary>
    public long Revision
    {
        get
        {
            lock (_gate) return _revision;
        }
    }

    /// <summary>Raised after a rule or the defaults changed (the monitor checks again).</summary>
    public event EventHandler? RulesChanged;

    // ---- rules ----

    public IReadOnlyList<AlarmRule> Rules()
    {
        lock (_gate)
        {
            if (!System.IO.Directory.Exists(RulesDir)) return [];
            return System.IO.Directory.GetFiles(RulesDir, "*.json").Select(ReadRule).OfType<AlarmRule>()
                .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public AlarmRule? GetRule(string idOrName)
    {
        var id = TestPlan.Slug(idOrName);
        lock (_gate)
        {
            var path = Path.Combine(RulesDir, id + ".json");
            return File.Exists(path) ? ReadRule(path) : null;
        }
    }

    /// <summary>Saves the rule under the slug of its name (the same name replaces it) and returns it as stored.</summary>
    public AlarmRule SaveRule(AlarmRule rule)
    {
        var stored = rule with { Id = TestPlan.Slug(rule.Name), SavedAt = _time.GetUtcNow(), SchemaVersion = 1 };
        lock (_gate)
            PlanJson.WriteAtomic(Path.Combine(RulesDir, stored.Id + ".json"), JsonSerializer.Serialize(stored, PlanJson.Options));
        RulesChanged?.Invoke(this, EventArgs.Empty);
        return stored;
    }

    public bool DeleteRule(string idOrName)
    {
        var id = TestPlan.Slug(idOrName);
        bool deleted;
        lock (_gate)
        {
            var path = Path.Combine(RulesDir, id + ".json");
            deleted = File.Exists(path);
            if (deleted) File.Delete(path);
        }

        if (deleted) RulesChanged?.Invoke(this, EventArgs.Empty);
        return deleted;
    }

    public AlarmDefaults Defaults()
    {
        lock (_gate)
        {
            try
            {
                return File.Exists(DefaultsPath)
                    ? JsonSerializer.Deserialize<AlarmDefaults>(File.ReadAllText(DefaultsPath), PlanJson.Options) ?? new()
                    : new AlarmDefaults();
            }
            catch (JsonException)
            {
                return new AlarmDefaults();
            }
        }
    }

    public AlarmDefaults SaveDefaults(AlarmDefaults defaults)
    {
        lock (_gate) PlanJson.WriteAtomic(DefaultsPath, JsonSerializer.Serialize(defaults, PlanJson.Options));
        RulesChanged?.Invoke(this, EventArgs.Empty);
        return defaults;
    }

    private static AlarmRule? ReadRule(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<AlarmRule>(File.ReadAllText(path), PlanJson.Options);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    // ---- alarm log ----

    /// <summary>"20261208T143205Z-3f9a1c".</summary>
    public string NewAlarmId() =>
        _time.GetUtcNow().UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) + "-" +
        Convert.ToHexString(Guid.NewGuid().ToByteArray()[..3]).ToLowerInvariant();

    /// <summary>Writes the alarm with the next revision and returns it as stored.</summary>
    public AlarmRecord Write(AlarmRecord alarm)
    {
        lock (_gate)
        {
            var stored = alarm with { Revision = ++_revision };
            PlanJson.WriteAtomic(Path.Combine(LogDir, stored.AlarmId + ".json"), JsonSerializer.Serialize(stored, PlanJson.Options));
            PlanJson.WriteAtomic(RevisionPath, JsonSerializer.Serialize(new { revision = _revision }, PlanJson.Options));
            return stored;
        }
    }

    public AlarmRecord? Get(string alarmId)
    {
        if (alarmId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || alarmId.Contains("..")) return null;
        lock (_gate)
        {
            var path = Path.Combine(LogDir, alarmId + ".json");
            return File.Exists(path) ? ReadAlarm(path) : null;
        }
    }

    /// <summary>Alarms changed after <paramref name="afterRevision" />, oldest change first (at most <paramref name="limit" />).</summary>
    public IReadOnlyList<AlarmRecord> Changes(long afterRevision, int limit, bool? active = null) =>
        All().Where(a => a.Revision > afterRevision && (active == null || (a.State == AlarmStates.Active) == active))
            .OrderBy(a => a.Revision).Take(limit).ToList();

    public IReadOnlyList<AlarmRecord> Active() => All().Where(a => a.State == AlarmStates.Active).ToList();

    private List<AlarmRecord> All()
    {
        lock (_gate)
        {
            if (!System.IO.Directory.Exists(LogDir)) return [];
            return System.IO.Directory.GetFiles(LogDir, "*.json").Select(ReadAlarm).OfType<AlarmRecord>().ToList();
        }
    }

    private static AlarmRecord? ReadAlarm(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<AlarmRecord>(File.ReadAllText(path), PlanJson.Options);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    private long ReadRevision()
    {
        long fromFile = 0;
        try
        {
            if (File.Exists(RevisionPath))
                fromFile = JsonDocument.Parse(File.ReadAllText(RevisionPath)).RootElement.GetProperty("revision").GetInt64();
        }
        catch (Exception ex) when (ex is JsonException or IOException or KeyNotFoundException or InvalidOperationException)
        {
            // rebuilt from the log below
        }

        // never below an alarm on disk (a crash between the two writes)
        var fromLog = All().Select(a => a.Revision).DefaultIfEmpty(0).Max();
        return Math.Max(fromFile, fromLog);
    }
}
