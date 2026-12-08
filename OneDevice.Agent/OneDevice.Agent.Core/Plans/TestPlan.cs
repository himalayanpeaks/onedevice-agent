using System.Text;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace OneDevice.Agent.Core.Plans;

/// <summary>
///     A test plan: which test cases run on which ports of which masters. Written as YAML (by a person, or by Ondi
///     from a sentence), stored by the agent, and run from its queue without a chat or the Portal.
///     <code>
/// name: Comtrol all sensors
/// label: FW 1.4.2            # optional (firmware version, batch, ...)
/// targets:
///   - master: Comtrol        # the agent's master id or name
///     ports: all             # or [1, 2, 4]: IO-Link ports from 1 as on the setup page, CANopen node-IDs
///     tests: all             # or [SDCI_TC_0149, SDCI_TC_0152]
/// schedule:                  # optional: the agent starts the plan on its own
///   daily: "22:00"           # or ["06:00", "22:00"]
///   days: [mon, tue, wed, thu, fri]   # optional, default every day
///   timeZone: Europe/Berlin  # optional, default the PC's time zone
/// notify: [anna@example.com] # optional: the Portal mails the report of each run
///     </code>
/// </summary>
/// <param name="Yaml">The plan text exactly as it was given; a run keeps a copy of it.</param>
public sealed record TestPlan(string Name, string? Label, IReadOnlyList<PlanTarget> Targets, string Yaml)
{
    /// <summary>When the agent starts the plan on its own; null = only when started.</summary>
    public PlanSchedule? Schedule { get; init; }

    /// <summary>Who gets the report e-mail of each run (sent by the Portal); empty = nobody.</summary>
    public IReadOnlyList<string> Notify { get; init; } = [];

    /// <summary>The plan's id and file name: its name in lower case, runs of other characters as one '-'.</summary>
    public string Id => Slug(Name);

    /// <summary>"Comtrol all sensors" → "comtrol-all-sensors"; empty when the name has no letter or digit.</summary>
    public static string Slug(string name)
    {
        var slug = new StringBuilder();
        foreach (var c in name.Trim().ToLowerInvariant())
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') slug.Append(c);
            else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
        return slug.ToString().Trim('-');
    }
}

/// <summary>One line of a plan: a master, its ports and the test cases.</summary>
/// <param name="Master">The agent's master id (GUID) or name, as written.</param>
/// <param name="Ports">The ports as written (IO-Link from 1, CANopen node-IDs); null = all ports with a sensor.</param>
/// <param name="Tests">Test case ids; null = every unattended case that fits the sensor.</param>
/// <param name="Path">Where the target is in the plan, for error messages: "targets[0]".</param>
public sealed record PlanTarget(
    string Master,
    IReadOnlyList<int>? Ports,
    IReadOnlyList<string>? Tests,
    string Path,
    int Line = 0);

/// <summary>Something wrong with a plan, with where it is: "targets[0].ports[1]" and the YAML line when known.</summary>
public sealed record PlanError(string Path, string Message, int? Line = null)
{
    public override string ToString() => Line is { } line ? $"{Path} (line {line}): {Message}" : $"{Path}: {Message}";
}

/// <summary>
///     Reads a plan from YAML and checks its shape: required keys, unknown keys (with a hint), value types. Whether the
///     masters, ports and test cases exist is checked against the agent by <see cref="PlanResolver" />.
/// </summary>
public static class TestPlanParser
{
    public const string All = "all";
    public const int MaxNotify = 20;
    private static readonly string[] PlanKeys = ["name", "label", "targets", "schedule", "notify"];
    private static readonly string[] TargetKeys = ["master", "ports", "tests"];
    private static readonly string[] ScheduleKeys = ["daily", "days", "timeZone"];

    /// <summary>The plan, or null and every error found (parsing does not stop at the first).</summary>
    public static TestPlan? Parse(string? yaml, out IReadOnlyList<PlanError> errors)
    {
        var found = new List<PlanError>();
        errors = found;
        if (string.IsNullOrWhiteSpace(yaml))
        {
            found.Add(new PlanError("plan", "The plan is empty. It needs name and targets."));
            return null;
        }

        YamlMappingNode root;
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(yaml));
            if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode mapping)
            {
                found.Add(new PlanError("plan", "The plan must be a YAML mapping with name and targets."));
                return null;
            }

            if (stream.Documents.Count > 1)
                found.Add(new PlanError("plan", "Only one plan per text (found a second YAML document)."));
            root = mapping;
        }
        catch (YamlException ex)
        {
            found.Add(new PlanError("plan", $"Not valid YAML: {Inner(ex)}", (int)ex.Start.Line));
            return null;
        }

        CheckKeys(root, PlanKeys, "", found);
        var name = Scalar(root, "name", "name", found, required: true);
        var label = Scalar(root, "label", "label", found, required: false);
        if (name != null && TestPlan.Slug(name).Length == 0)
            found.Add(new PlanError("name", $"'{name}' needs at least one letter or digit.", Line(root, "name")));

        var targets = new List<PlanTarget>();
        switch (Value(root, "targets"))
        {
            case null:
                found.Add(new PlanError("targets", "is missing: list at least one target (master, ports, tests)."));
                break;
            case YamlSequenceNode { Children.Count: 0 } empty:
                found.Add(new PlanError("targets", "is empty: list at least one target.", Line(empty)));
                break;
            case YamlSequenceNode list:
                for (var i = 0; i < list.Children.Count; i++)
                    if (Target(list.Children[i], $"targets[{i}]", found) is { } target)
                        targets.Add(target);
                break;
            case var other:
                found.Add(new PlanError("targets", "must be a list of targets (each with master, ports, tests).",
                    Line(other)));
                break;
        }

        var schedule = Value(root, "schedule") is { } scheduleNode ? Schedule(scheduleNode, found) : null;
        var notify = Notify(Value(root, "notify"), found);

        return found.Count == 0
            ? new TestPlan(name!.Trim(), label?.Trim() is { Length: > 0 } l ? l : null, targets, yaml)
            {
                Schedule = schedule,
                Notify = notify
            }
            : null;
    }

    private static PlanSchedule? Schedule(YamlNode node, List<PlanError> errors)
    {
        if (node is not YamlMappingNode mapping)
        {
            errors.Add(new PlanError("schedule", "must be a mapping such as { daily: \"22:00\", days: [mon, tue], timeZone: Europe/Berlin }.", Line(node)));
            return null;
        }

        var before = errors.Count;
        CheckKeys(mapping, ScheduleKeys, "schedule.", errors);

        var times = new List<TimeOnly>();
        switch (Value(mapping, "daily"))
        {
            case null:
                errors.Add(new PlanError("schedule.daily", "is missing: write a time such as \"22:00\".", Line(mapping)));
                break;
            case YamlScalarNode scalar:
                AddTime(scalar, "schedule.daily", times, errors);
                break;
            case YamlSequenceNode { Children.Count: 0 } empty:
                errors.Add(new PlanError("schedule.daily", "is empty: write at least one time such as \"22:00\".", Line(empty)));
                break;
            case YamlSequenceNode list:
                for (var i = 0; i < list.Children.Count; i++)
                    if (list.Children[i] is YamlScalarNode item) AddTime(item, $"schedule.daily[{i}]", times, errors);
                    else errors.Add(new PlanError($"schedule.daily[{i}]", "must be a time such as \"22:00\".", Line(list.Children[i])));
                break;
            case var other:
                errors.Add(new PlanError("schedule.daily", "must be a time such as \"22:00\" or a list of times.", Line(other)));
                break;
        }

        List<DayOfWeek>? days = null;
        switch (Value(mapping, "days"))
        {
            case null:
                break;
            case YamlScalarNode { Value: var every } when IsAll(every):
                break;
            case YamlScalarNode scalar:
                days = [];
                AddDay(scalar, "schedule.days", days, errors);
                break;
            case YamlSequenceNode { Children.Count: 0 } empty:
                errors.Add(new PlanError("schedule.days", "is empty: leave it out for every day, or list days such as [mon, fri].", Line(empty)));
                break;
            case YamlSequenceNode list:
                days = [];
                for (var i = 0; i < list.Children.Count; i++)
                    if (list.Children[i] is YamlScalarNode item) AddDay(item, $"schedule.days[{i}]", days, errors);
                    else errors.Add(new PlanError($"schedule.days[{i}]", "must be a day: mon, tue, wed, thu, fri, sat or sun.", Line(list.Children[i])));
                break;
            case var other:
                errors.Add(new PlanError("schedule.days", "must be a list of days such as [mon, tue, wed, thu, fri].", Line(other)));
                break;
        }

        var zone = Scalar(mapping, "timeZone", "schedule.timeZone", errors, required: false)?.Trim();
        if (zone != null && !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _))
            errors.Add(new PlanError("schedule.timeZone",
                $"'{zone}' is not a known time zone: write an IANA id such as Europe/Berlin.", Line(mapping, "timeZone")));

        if (errors.Count != before) return null;
        times.Sort();
        days?.Sort((a, b) => PlanSchedule.DayIndex(a).CompareTo(PlanSchedule.DayIndex(b)));
        return new PlanSchedule(times, days is { Count: > 0 and < 7 } ? days : null, zone);
    }

    private static void AddTime(YamlScalarNode node, string path, List<TimeOnly> times, List<PlanError> errors)
    {
        var text = node.Value?.Trim() ?? "";
        if (!TimeOnly.TryParseExact(text, ["H:mm", "HH:mm"], System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var time))
            errors.Add(new PlanError(path, $"'{text}' is not a time: write 24-hour \"HH:mm\" such as \"22:00\".", Line(node)));
        else if (times.Contains(time))
            errors.Add(new PlanError(path, $"{time:HH:mm} is listed twice.", Line(node)));
        else times.Add(time);
    }

    private static void AddDay(YamlScalarNode node, string path, List<DayOfWeek> days, List<PlanError> errors)
    {
        var text = node.Value?.Trim() ?? "";
        if (PlanSchedule.ParseDay(text) is not { } day)
            errors.Add(new PlanError(path, $"'{text}' is not a day: write mon, tue, wed, thu, fri, sat or sun.", Line(node)));
        else if (days.Contains(day))
            errors.Add(new PlanError(path, $"{text} is listed twice.", Line(node)));
        else days.Add(day);
    }

    private static IReadOnlyList<string> Notify(YamlNode? node, List<PlanError> errors)
    {
        List<(YamlNode Node, string Path)>? items = node switch
        {
            null => [],
            YamlScalarNode { Value: var v } when string.IsNullOrWhiteSpace(v) => [],
            YamlScalarNode scalar => [(scalar, "notify")],
            YamlSequenceNode list => list.Children.Select((c, i) => (c, $"notify[{i}]")).ToList(),
            _ => null
        };
        if (items == null)
        {
            errors.Add(new PlanError("notify", "must be a list of e-mail addresses.", Line(node!)));
            return [];
        }

        var addresses = new List<string>();
        foreach (var (item, path) in items)
        {
            var text = item is YamlScalarNode { Value: { } v } ? v.Trim() : "";
            if (!IsEmail(text))
                errors.Add(new PlanError(path, $"'{(item is YamlScalarNode ? text : Text(item))}' is not an e-mail address.", Line(item)));
            else if (addresses.Contains(text, StringComparer.OrdinalIgnoreCase))
                errors.Add(new PlanError(path, $"{text} is listed twice.", Line(item)));
            else addresses.Add(text);
        }

        if (addresses.Count > MaxNotify)
            errors.Add(new PlanError("notify", $"lists {addresses.Count} addresses; at most {MaxNotify}.", Line(node!)));
        return addresses;
    }

    /// <summary>A single address such as anna@example.com (no display name, no list).</summary>
    public static bool IsEmail(string text) =>
        text.Length is > 2 and <= 254 && !text.Any(char.IsWhiteSpace) && text.Count(c => c == '@') == 1 &&
        System.Net.Mail.MailAddress.TryCreate(text, out var address) && address.Address == text &&
        address.Host.Contains('.') && !address.Host.StartsWith('.') && !address.Host.EndsWith('.');

    private static PlanTarget? Target(YamlNode node, string path, List<PlanError> errors)
    {
        if (node is not YamlMappingNode mapping)
        {
            errors.Add(new PlanError(path, "must be a mapping with master, ports and tests.", Line(node)));
            return null;
        }

        var before = errors.Count;
        CheckKeys(mapping, TargetKeys, path + ".", errors);
        var master = Scalar(mapping, "master", path + ".master", errors, required: true);
        var ports = Ports(mapping, path + ".ports", errors);
        var tests = Tests(mapping, path + ".tests", errors);
        return errors.Count == before
            ? new PlanTarget(master!.Trim(), ports, tests, path, Line(mapping) ?? 0)
            : null;
    }

    /// <summary>"all", one number, or a list of numbers. Null means all.</summary>
    private static IReadOnlyList<int>? Ports(YamlMappingNode target, string path, List<PlanError> errors)
    {
        switch (Value(target, "ports"))
        {
            case null:
                errors.Add(new PlanError(path, "is missing: write 'all' or a list such as [1, 2].", Line(target)));
                return null;
            case YamlScalarNode { Value: var all } when IsAll(all):
                return null;
            case YamlScalarNode scalar:
                return int.TryParse(scalar.Value, out var single)
                    ? [single]
                    : Error<IReadOnlyList<int>>(errors, path,
                        $"'{scalar.Value}' is not a port: write 'all' or a list such as [1, 2].", scalar);
            case YamlSequenceNode { Children.Count: 0 } empty:
                return Error<IReadOnlyList<int>>(errors, path, "is empty: write 'all' or at least one port.", empty);
            case YamlSequenceNode list:
                var ports = new List<int>();
                for (var i = 0; i < list.Children.Count; i++)
                {
                    var item = list.Children[i];
                    if (item is YamlScalarNode { Value: var text } && int.TryParse(text, out var port))
                    {
                        if (ports.Contains(port))
                            errors.Add(new PlanError($"{path}[{i}]", $"port {port} is listed twice.", Line(item)));
                        else ports.Add(port);
                    }
                    else
                        errors.Add(new PlanError($"{path}[{i}]", $"'{Text(item)}' is not a port number.", Line(item)));
                }

                return ports;
            case var other:
                return Error<IReadOnlyList<int>>(errors, path, "must be 'all' or a list of port numbers.", other);
        }
    }

    /// <summary>"all", one id, or a list of ids. Null means all.</summary>
    private static IReadOnlyList<string>? Tests(YamlMappingNode target, string path, List<PlanError> errors)
    {
        switch (Value(target, "tests"))
        {
            case null:
                errors.Add(new PlanError(path, "is missing: write 'all' or a list of test case ids.", Line(target)));
                return null;
            case YamlScalarNode { Value: var all } when IsAll(all):
                return null;
            case YamlScalarNode { Value: { Length: > 0 } id }:
                return [id.Trim()];
            case YamlSequenceNode { Children.Count: 0 } empty:
                return Error<IReadOnlyList<string>>(errors, path, "is empty: write 'all' or at least one test case id.",
                    empty);
            case YamlSequenceNode list:
                var ids = new List<string>();
                for (var i = 0; i < list.Children.Count; i++)
                {
                    var item = list.Children[i];
                    if (item is YamlScalarNode { Value: { Length: > 0 } text })
                    {
                        if (ids.Contains(text.Trim(), StringComparer.OrdinalIgnoreCase))
                            errors.Add(new PlanError($"{path}[{i}]", $"{text} is listed twice.", Line(item)));
                        else ids.Add(text.Trim());
                    }
                    else errors.Add(new PlanError($"{path}[{i}]", "must be a test case id.", Line(item)));
                }

                return ids;
            case var other:
                return Error<IReadOnlyList<string>>(errors, path, "must be 'all' or a list of test case ids.", other);
        }
    }

    private static T? Error<T>(List<PlanError> errors, string path, string message, YamlNode node) where T : class
    {
        errors.Add(new PlanError(path, message, Line(node)));
        return null;
    }

    private static bool IsAll(string? value) => string.Equals(value?.Trim(), All, StringComparison.OrdinalIgnoreCase);

    private static void CheckKeys(YamlMappingNode mapping, string[] known, string prefix, List<PlanError> errors)
    {
        foreach (var key in mapping.Children.Keys)
        {
            var name = Text(key);
            if (known.Contains(name)) continue;
            var hint = known.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase) ||
                                                 Distance(k, name.ToLowerInvariant()) <= 2);
            var where = prefix.Length == 0 ? "the plan" : prefix.TrimEnd('.');
            errors.Add(new PlanError(prefix + name,
                $"unknown key '{name}' in {where}" + (hint != null ? $"; did you mean '{hint}'?" : $" (known: {string.Join(", ", known)})."),
                Line(key)));
        }
    }

    private static string? Scalar(YamlMappingNode mapping, string key, string path, List<PlanError> errors, bool required)
    {
        switch (Value(mapping, key))
        {
            case null when required:
                errors.Add(new PlanError(path, "is missing.", Line(mapping)));
                return null;
            case null:
                return null;
            case YamlScalarNode { Value: { } text } when !string.IsNullOrWhiteSpace(text):
                return text;
            case YamlScalarNode when !required:
                return null;
            case YamlScalarNode empty:
                errors.Add(new PlanError(path, "is empty.", Line(empty)));
                return null;
            case var other:
                errors.Add(new PlanError(path, "must be a text.", Line(other)));
                return null;
        }
    }

    private static YamlNode? Value(YamlMappingNode mapping, string key) =>
        mapping.Children.FirstOrDefault(c => Text(c.Key) == key).Value;

    private static string Text(YamlNode node) => node is YamlScalarNode s ? s.Value ?? "" : node.ToString();

    private static int? Line(YamlNode node) => node.Start.Line > 0 ? (int)node.Start.Line : null;

    private static int? Line(YamlMappingNode mapping, string key) =>
        mapping.Children.FirstOrDefault(c => Text(c.Key) == key).Key is { } k ? Line(k) : null;

    private static string Inner(YamlException ex) => ex.InnerException?.Message ?? ex.Message;

    /// <summary>Edit distance (swapped neighbours count as one edit), for "did you mean".</summary>
    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
        for (var j = 1; j <= b.Length; j++)
        {
            d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) // swapped letters count once
                d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
        }
        return d[a.Length, b.Length];
    }
}
