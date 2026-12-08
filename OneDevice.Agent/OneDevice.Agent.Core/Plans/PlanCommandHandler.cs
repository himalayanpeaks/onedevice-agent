using System.Text.Json;
using OneDevice.Agent.Core.Cloud;
using OneDevice.Agent.Core.Masters;
using OneDevice.Master.Testing;

namespace OneDevice.Agent.Core.Plans;

/// <summary>Request of savePlan: the plan as YAML.</summary>
public sealed record SavePlanRequest(string? Yaml);

/// <summary>Request of getPlan / deletePlan: the plan's id (or name).</summary>
public sealed record PlanIdRequest(string? Id);

/// <summary>A stored plan with its text (savePlan, getPlan).</summary>
public sealed record PlanResponse(PlanInfo Plan, string Yaml)
{
    public int SchemaVersion => 1;
}

public sealed record PlanListResponse(IReadOnlyList<PlanInfo> Plans)
{
    public int SchemaVersion => 1;
}

public sealed record DeletePlanResponse(bool Deleted);

/// <summary>
///     Request of previewRun and startRun: a stored plan (<see cref="PlanId" />) or a plan text (<see cref="Yaml" />,
///     run as given, not saved), the device descriptions the caller has, and (startRun) who starts the run.
/// </summary>
public sealed record StartRunRequest(
    string? PlanId = null,
    string? Yaml = null,
    IReadOnlyList<DeviceSnapshot>? Devices = null,
    RunStarter? StartedBy = null);

public sealed record StartRunResponse(string RunId, RunStatus Status, int EstimatedSeconds)
{
    public int SchemaVersion => 1;
}

public sealed record ListRunsRequest(int? Limit = null, string? Plan = null, RunStatus? Status = null, bool? Uploaded = null);

public sealed record RunListResponse(IReadOnlyList<RunListItem> Runs)
{
    public int SchemaVersion => 1;
}

public sealed record RunIdRequest(string? RunId);

public sealed record CancelRunResponse(bool Cancelled);

/// <summary>Request of markUploaded: the runs the caller has stored.</summary>
public sealed record MarkUploadedRequest(IReadOnlyList<string>? RunIds);

/// <summary>
///     Answer of markUploaded: runs now (or already) marked, unknown run ids, and runs not over yet (never marked).
/// </summary>
public sealed record MarkUploadedResponse(IReadOnlyList<string> Marked, IReadOnlyList<string> Unknown,
    IReadOnlyList<string> NotOver)
{
    public int SchemaVersion => 1;
}

/// <summary>A plan that does not fit: 400 with every problem.</summary>
public sealed record PlanErrorResponse(string Error, IReadOnlyList<PlanError> Errors);

/// <summary>
///     The agent's plan and run commands. They belong to the agent, not to one master, so they answer on any of the
///     agent's masters (IoT Hub direct method, /api/local/masters/{id}/methods/{method}) and on /api/local/agent/methods/{method}.
///     <list type="bullet">
///         <item>savePlan {yaml} → {plan, yaml}, or 400 {error, errors[{path, message, line}]}</item>
///         <item>listPlans → {plans}</item>
///         <item>getPlan {id} → {plan, yaml}; deletePlan {id} → {deleted}</item>
///         <item>previewRun {planId | yaml, devices?} → what would run where, how long, and what is missing</item>
///         <item>startRun {planId | yaml, devices?, startedBy?} → {runId, status, estimatedSeconds}; the run is queued</item>
///         <item>listRuns {limit?, plan?, status?, uploaded?} → {runs}; getRun {runId} → run.json + planYaml + uploadedAt; cancelRun {runId} → {cancelled}</item>
///         <item>markUploaded {runIds} → {marked, unknown, notOver}: the caller (the Portal) has stored these runs</item>
///     </list>
/// </summary>
public sealed class PlanCommandHandler(PlanStore plans, RunQueue runs)
{
    private static readonly string[] Methods =
        ["saveplan", "listplans", "getplan", "deleteplan", "previewrun", "startrun", "listruns", "getrun", "cancelrun", "markuploaded"];

    public RunQueue Runs => runs;

    public static bool Handles(string method) => Methods.Contains(method.ToLowerInvariant());

    public Task<CommandResponse> HandleAsync(string method, string payloadJson, CancellationToken ct) =>
        Task.FromResult(Handle(method, payloadJson));

    private CommandResponse Handle(string method, string payloadJson)
    {
        switch (method.ToLowerInvariant())
        {
            case "saveplan":
            {
                if (!TryParse<SavePlanRequest>(payloadJson, out var request, out var error)) return error!;
                if (TestPlanParser.Parse(request!.Yaml, out var errors) is not { } plan) return Invalid(errors);
                if (PlanResolver.Resolve(plan, runs.Sessions, out errors, runs.Available) == null) return Invalid(errors);
                return CommandResponse.Ok(new PlanResponse(plans.Save(plan), plan.Yaml));
            }
            case "listplans":
                return CommandResponse.Ok(new PlanListResponse(plans.List()));
            case "getplan":
            {
                if (!TryParse<PlanIdRequest>(payloadJson, out var request, out var error)) return error!;
                return plans.Get(request!.Id ?? "") is { } stored
                    ? CommandResponse.Ok(new PlanResponse(plans.List().First(p => p.Id == stored.Plan.Id), stored.Plan.Yaml))
                    : CommandResponse.Error(404, $"Unknown plan '{request.Id}'");
            }
            case "deleteplan":
            {
                if (!TryParse<PlanIdRequest>(payloadJson, out var request, out var error)) return error!;
                return CommandResponse.Ok(new DeletePlanResponse(plans.Delete(request!.Id ?? "")));
            }
            case "previewrun":
            {
                if (!TryParse<StartRunRequest>(payloadJson, out var request, out var error)) return error!;
                if (PlanOf(request!, out error) is not { } plan) return error!;
                if (Devices(request!, out error) is not { } devices) return error!;
                return runs.Preview(plan, devices, out var errors) is { } preview
                    ? CommandResponse.Ok(preview)
                    : Invalid(errors);
            }
            case "startrun":
            {
                if (!TryParse<StartRunRequest>(payloadJson, out var request, out var error)) return error!;
                if (PlanOf(request!, out error) is not { } plan) return error!;
                if (Devices(request!, out error) is not { } devices) return error!;
                var by = request!.StartedBy ?? RunStarter.Api;
                if (!RunStarter.Kinds.Contains(by.Kind))
                    return CommandResponse.Error(400, $"startedBy.kind must be one of {string.Join(", ", RunStarter.Kinds)}");
                return runs.Enqueue(new RunRequest(plan, devices, by), out var errors) is { } run
                    ? CommandResponse.Ok(new StartRunResponse(run.RunId, run.Status, run.EstimatedSeconds))
                    : Invalid(errors);
            }
            case "listruns":
            {
                var request = new ListRunsRequest();
                if (!string.IsNullOrWhiteSpace(payloadJson) && payloadJson.Trim() != "null" &&
                    !TryParse(payloadJson, out request, out var error))
                    return error!;
                return CommandResponse.Ok(new RunListResponse(runs.List(request!.Limit ?? 50, request.Plan, request.Status, request.Uploaded)));
            }
            case "getrun":
            {
                if (!TryParse<RunIdRequest>(payloadJson, out var request, out var error)) return error!;
                if (runs.Get(request!.RunId ?? "") is not { } run)
                    return CommandResponse.Error(404, $"Unknown run '{request.RunId}'");
                // run.json plus the exact plan text the run used
                var json = JsonSerializer.SerializeToNode(run, CloudJson.Options)!.AsObject();
                json["planYaml"] = runs.Store.GetPlanYaml(run.RunId);
                if (runs.Store.UploadedAt(run.RunId) is { } uploadedAt)
                    json["uploadedAt"] = JsonSerializer.SerializeToNode(uploadedAt, CloudJson.Options);
                return new CommandResponse(200, json.ToJsonString(CloudJson.Options));
            }
            case "cancelrun":
            {
                if (!TryParse<RunIdRequest>(payloadJson, out var request, out var error)) return error!;
                return CommandResponse.Ok(new CancelRunResponse(runs.Cancel(request!.RunId ?? "")));
            }
            case "markuploaded":
            {
                if (!TryParse<MarkUploadedRequest>(payloadJson, out var request, out var error)) return error!;
                if (request!.RunIds is not { Count: > 0 } ids) return CommandResponse.Error(400, "runIds is required");
                List<string> marked = [], unknown = [], notOver = [];
                foreach (var id in ids.Distinct(StringComparer.Ordinal))
                    // the file on disk decides: a run is over only once its last run.json is written
                    if (runs.Store.Get(id ?? "") is not { } stored) unknown.Add(id ?? "");
                    else if (!RunRecord.IsFinal(stored.Status)) notOver.Add(stored.RunId);
                    else
                    {
                        runs.Store.MarkUploaded(stored.RunId);
                        marked.Add(stored.RunId);
                    }

                return CommandResponse.Ok(new MarkUploadedResponse(marked, unknown, notOver));
            }
            default:
                return CommandResponse.Error(404, $"Unknown method '{method}'");
        }
    }

    private TestPlan? PlanOf(StartRunRequest request, out CommandResponse? error)
    {
        error = null;
        if (!string.IsNullOrWhiteSpace(request.Yaml))
        {
            if (TestPlanParser.Parse(request.Yaml, out var errors) is { } plan) return plan;
            error = Invalid(errors);
            return null;
        }

        if (string.IsNullOrWhiteSpace(request.PlanId))
        {
            error = CommandResponse.Error(400, "planId or yaml is required");
            return null;
        }

        if (plans.Get(request.PlanId) is { } stored) return stored.Plan;
        error = CommandResponse.Error(404, $"Unknown plan '{request.PlanId}'");
        return null;
    }

    private static IReadOnlyList<DeviceSnapshot>? Devices(StartRunRequest request, out CommandResponse? error)
    {
        error = null;
        var devices = request.Devices ?? [];
        if (devices.Any(d => d?.Device == null || d.Device.Protocol is not (TestProtocols.IoLink or TestProtocols.CanOpen)))
        {
            error = CommandResponse.Error(400, "every entry of devices needs a device (protocol ioLink or canOpen)");
            return null;
        }

        return devices;
    }

    private static CommandResponse Invalid(IReadOnlyList<PlanError> errors) => new(400,
        JsonSerializer.Serialize(new PlanErrorResponse(
            errors.Count == 1 ? $"The plan has a problem: {errors[0]}" : $"The plan has {errors.Count} problems: {errors[0]}; …",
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
