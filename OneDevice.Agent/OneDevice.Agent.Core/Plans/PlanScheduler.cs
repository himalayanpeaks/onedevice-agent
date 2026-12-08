using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace OneDevice.Agent.Core.Plans;

/// <summary>What happened at a plan's scheduled slot.</summary>
public static class SlotOutcome
{
    /// <summary>The run was queued (<see cref="ScheduleSlot.RunId" />).</summary>
    public const string Started = "started";

    /// <summary>The plan's previous run was still queued or running.</summary>
    public const string Skipped = "skipped";

    /// <summary>The agent was not running (or the PC slept) at that time; the slot is not run later.</summary>
    public const string Missed = "missed";

    /// <summary>The run could not be queued (no sensor on a port, unknown master, ...).</summary>
    public const string Failed = "failed";
}

/// <summary>A plan's scheduled slot (UTC) and what happened then.</summary>
public sealed record ScheduleSlot(DateTimeOffset Slot, string Outcome, string? RunId = null, string? Message = null);

/// <summary>
///     Starts scheduled plans on its own, with the Portal and the chat closed (startedBy { kind: "schedule" }).
///     <list type="bullet">
///         <item>Slots are computed in the plan's time zone (<see cref="ScheduleClock" />), so they follow daylight saving.</item>
///         <item>A slot runs when the agent sees it within <see cref="Grace" />; an older slot (agent off, PC asleep) is
///             logged as missed and not run later.</item>
///         <item>When the plan's previous run is still queued or running, the slot is skipped and logged.</item>
///         <item>A plan saved after a slot's time does not run that slot.</item>
///     </list>
///     The last check and the last slot per plan are kept in &lt;data&gt;/schedule.json, so slots missed while the
///     agent was off are logged when it starts again.
/// </summary>
public sealed class PlanScheduler : IAsyncDisposable
{
    private readonly PlanStore _plans;
    private readonly RunQueue _runs;
    private readonly string _statePath;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly TimeZoneInfo _local;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private SchedulerState _state;
    private Task? _loop;

    public PlanScheduler(PlanStore plans, RunQueue runs, string statePath, TimeProvider? time = null,
        ILogger? logger = null, TimeZoneInfo? localZone = null)
    {
        _plans = plans;
        _runs = runs;
        _statePath = statePath;
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
        _local = localZone ?? TimeZoneInfo.Local;
        _state = Load();
    }

    /// <summary>How late a slot may still start (the loop wakes at the slot; this covers a busy or slow PC).</summary>
    public TimeSpan Grace { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>The longest wait between two checks (plan files changed by hand are seen within it).</summary>
    public TimeSpan MaxWait { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The time zone of plans without one: the PC's.</summary>
    public TimeZoneInfo LocalZone => _local;

    /// <summary>Checks at once (a slot missed while the agent was off is logged now), then keeps checking.</summary>
    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    /// <summary>Checks again now (a plan was saved or deleted).</summary>
    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // a check is requested already
        }
    }

    /// <summary>When the plan runs next (UTC), or null without a schedule.</summary>
    public DateTimeOffset? NextRunAt(TestPlan plan) =>
        plan.Schedule is { } s ? ScheduleClock.NextAfter(s, _time.GetUtcNow(), s.Zone(_local)) : null;

    /// <summary>What happened at the plan's last slot, or null when none came yet.</summary>
    public ScheduleSlot? LastSlot(string planId)
    {
        lock (_gate) return _state.Plans.GetValueOrDefault(planId);
    }

    /// <summary>The plan info with <see cref="PlanInfo.NextRunAt" /> and <see cref="PlanInfo.LastSlot" /> filled in.</summary>
    public PlanInfo Describe(PlanInfo info, TestPlan plan) =>
        info with { NextRunAt = NextRunAt(plan), LastSlot = LastSlot(plan.Id) };

    /// <summary>
    ///     One check at the current time: every slot since the last check is started (when due) or logged as missed or
    ///     skipped. Returns what happened, per plan id.
    /// </summary>
    public IReadOnlyList<(string PlanId, ScheduleSlot Slot)> Check()
    {
        var now = _time.GetUtcNow();
        DateTimeOffset lastCheck;
        lock (_gate) lastCheck = _state.LastCheckedAt ?? now; // the very first start: nothing was missed
        var outcomes = new List<(string, ScheduleSlot)>();
        var plans = _plans.Plans();
        var scheduled = false;

        foreach (var (plan, savedAt) in plans)
        {
            if (plan.Schedule is not { } schedule) continue;
            scheduled = true;
            var zone = schedule.Zone(_local);
            var since = savedAt > lastCheck ? savedAt : lastCheck;
            var slots = ScheduleClock.SlotsBetween(schedule, since, now, zone);
            if (slots.Count == 0) continue;

            var latest = slots[^1];
            var missed = now - latest > Grace ? slots : slots.Take(slots.Count - 1).ToList();
            if (missed.Count > 0)
            {
                var slot = new ScheduleSlot(missed[^1], SlotOutcome.Missed,
                    Message: "The agent was not running at that time; a missed slot is not run later.");
                if (missed.Count == 1)
                    _logger.LogWarning("Plan {Plan}: missed the slot at {Slot} (the agent was not running); not run later",
                        plan.Name, Local(missed[0], zone));
                else
                    _logger.LogWarning(
                        "Plan {Plan}: missed {Count} slots from {First} to {Last} (the agent was not running); not run later",
                        plan.Name, missed.Count, Local(missed[0], zone), Local(missed[^1], zone));
                outcomes.Add((plan.Id, slot));
            }

            if (now - latest <= Grace) outcomes.Add((plan.Id, StartSlot(plan, latest, zone)));
        }

        lock (_gate)
        {
            _state.LastCheckedAt = now;
            foreach (var (id, slot) in outcomes) _state.Plans[id] = slot;
            // plans deleted since: forget their last slot
            var ids = plans.Select(p => p.Plan.Id).ToHashSet(StringComparer.Ordinal);
            var gone = _state.Plans.Keys.Where(k => !ids.Contains(k)).ToList();
            foreach (var id in gone) _state.Plans.Remove(id);
            // without scheduled plans there is nothing to remember (a plan scheduled later counts from its saved time)
            if (scheduled || outcomes.Count > 0 || gone.Count > 0) Save();
        }

        return outcomes;
    }

    private ScheduleSlot StartSlot(TestPlan plan, DateTimeOffset slot, TimeZoneInfo zone)
    {
        var when = Local(slot, zone);
        if (_runs.ActiveRunOf(plan.Id) is { } busy)
        {
            _logger.LogWarning("Plan {Plan}: slot {Slot} skipped, its run {RunId} is still going", plan.Name, when, busy);
            return new ScheduleSlot(slot, SlotOutcome.Skipped, busy, $"Run {busy} of this plan was still going.");
        }

        var by = new RunStarter("schedule", plan.Schedule!.Text(_local));
        var run = _runs.Enqueue(new RunRequest(plan, [], by), out var errors);
        if (run != null)
        {
            _logger.LogInformation("Plan {Plan}: slot {Slot} started run {RunId}", plan.Name, when, run.RunId);
            return new ScheduleSlot(slot, SlotOutcome.Started, run.RunId);
        }

        var message = string.Join("; ", errors.Select(e => e.ToString()));
        _logger.LogWarning("Plan {Plan}: slot {Slot} could not start: {Errors}", plan.Name, when, message);
        return new ScheduleSlot(slot, SlotOutcome.Failed, Message: message);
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
                _logger.LogError(ex, "Schedule check failed");
            }

            var wait = MaxWait;
            try
            {
                var now = _time.GetUtcNow();
                foreach (var (plan, _) in _plans.Plans())
                    if (NextRunAt(plan) is { } next && next - now < wait)
                        wait = next - now;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Schedule: cannot read the plans");
            }

            if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
            using var round = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                await Task.WhenAny(Task.Delay(wait, _time, round.Token), _wake.WaitAsync(round.Token))
                    .ConfigureAwait(false);
            }
            finally
            {
                round.Cancel();
            }
        }
    }

    private static string Local(DateTimeOffset slot, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(slot, zone).ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture);

    private SchedulerState Load()
    {
        try
        {
            if (File.Exists(_statePath))
                return JsonSerializer.Deserialize<SchedulerState>(File.ReadAllText(_statePath), PlanJson.Options) ?? new();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Schedule: cannot read {Path}; starting fresh", _statePath);
        }

        return new SchedulerState();
    }

    private void Save()
    {
        try
        {
            PlanJson.WriteAtomic(_statePath, JsonSerializer.Serialize(_state, PlanJson.Options));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Schedule: cannot write {Path}", _statePath);
        }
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

    /// <summary>&lt;data&gt;/schedule.json.</summary>
    internal sealed class SchedulerState
    {
        public int SchemaVersion { get; set; } = 1;
        public DateTimeOffset? LastCheckedAt { get; set; }
        public Dictionary<string, ScheduleSlot> Plans { get; set; } = new(StringComparer.Ordinal);
    }
}
