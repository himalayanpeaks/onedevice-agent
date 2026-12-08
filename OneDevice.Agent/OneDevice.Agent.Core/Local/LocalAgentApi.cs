using System.Security.Cryptography;
using System.Text;
using OneDevice.Agent.Core.Cloud;
using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Plans;
using OneDevice.Agent.Core.Runtime;
using OneDevice.Agent.Core.Testing;

namespace OneDevice.Agent.Core.Local;

/// <summary>
///     Local API of the agent: the same commands as the IoT Hub direct methods (<see cref="MasterCommandHandler" />),
///     for a Portal or tool running on this PC without the cloud. The service maps it to /api/local on the agent's
///     localhost address (off unless Agent:LocalApi:Enabled is true).
/// </summary>
/// <remarks>
///     Master ids are <see cref="Configuration.MasterConfiguration.Id" /> (the masterId of the reports and telemetry).
///     Process data and port events are pushed by the stream endpoint all the time, so startProcessData /
///     stopProcessData only report that streaming is on and change nothing (no cloud messages are involved).
/// </remarks>
/// <param name="plans">The agent's plan and run commands (resolved per call: the runtime creates them at start).</param>
public sealed class LocalAgentApi(
    Func<IEnumerable<IMasterSession>> sessions,
    string agentVersion,
    TestRunRegistry? tests = null,
    PortLocks? locks = null,
    Func<PlanCommandHandler?>? plans = null)
{
    public LocalAgentApi(AgentRuntime runtime) : this(() => runtime.Masters.Select(m => m.Session),
        AgentRuntime.AgentVersion, runtime.Tests, runtime.Locks, () => runtime.Plans)
    {
    }

    /// <summary>The agent's test runs, so the stream endpoint can push their progress; null when there is none.</summary>
    public TestRunRegistry? Tests => tests;

    public IReadOnlyList<MasterReport> GetMasters() =>
        sessions().Select(s => MasterReport.From(s, agentVersion, locks)).ToList();

    public MasterReport? GetMaster(string id) => Find(id) is { } session ? MasterReport.From(session, agentVersion, locks) : null;

    /// <summary>The running session of a master, or null when the id is unknown or not a GUID.</summary>
    public IMasterSession? Find(string id) =>
        Guid.TryParse(id, out var guid) ? sessions().FirstOrDefault(s => s.Configuration.Id == guid) : null;

    /// <summary>Runs a direct-method command (readParameter, writeParameter, getEvents, setPortMode, ...) on a master.</summary>
    public Task<CommandResponse> InvokeAsync(string id, string method, string payloadJson, CancellationToken ct)
    {
        if (Find(id) is not { } session) return Task.FromResult(CommandResponse.Error(404, $"Unknown master '{id}'"));
        switch (method.ToLowerInvariant())
        {
            case "startprocessdata":
            case "stopprocessdata":
                return Task.FromResult(CommandResponse.Ok(new StreamingStatus(true, null,
                    Math.Max(1, session.Configuration.TelemetryIntervalSeconds),
                    (int)TelemetryGate.KeepAliveInterval.TotalSeconds)));
            default:
                return new MasterCommandHandler(session, agentVersion, tests: tests, locks: locks, plans: plans?.Invoke())
                    .HandleAsync(method, payloadJson, ct);
        }
    }

    /// <summary>
    ///     Runs one of the agent's own commands (savePlan, listPlans, getPlan, deletePlan, previewRun, startRun,
    ///     listRuns, getRun, cancelRun): POST /api/local/agent/methods/{method}.
    /// </summary>
    public Task<CommandResponse> InvokeAgentAsync(string method, string payloadJson, CancellationToken ct)
    {
        if (plans?.Invoke() is not { } handler)
            return Task.FromResult(CommandResponse.Error(501, "Test plans are not available"));
        return PlanCommandHandler.Handles(method)
            ? handler.HandleAsync(method, payloadJson, ct)
            : Task.FromResult(CommandResponse.Error(404, $"Unknown agent method '{method}'"));
    }
}

/// <summary>Checks a request to the local API before it runs.</summary>
public static class LocalApiGuard
{
    /// <summary>Header that carries Agent:LocalApi:Key when one is configured.</summary>
    public const string KeyHeader = "X-OneDevice-Key";

    /// <summary>
    ///     Null when the request may run, otherwise the HTTP status and reason. Requests must carry the configured key
    ///     (when one is set), and requests with a body must be JSON: a web page in the user's browser cannot send that
    ///     to localhost without a CORS preflight, which the agent never allows, so other websites cannot drive sensors.
    ///     Host names other than localhost are already refused by AllowedHosts.
    /// </summary>
    public static (int Status, string Error)? Check(string? configuredKey, string? givenKey, string httpMethod,
        string? contentType)
    {
        if (!string.IsNullOrEmpty(configuredKey) && !KeyMatches(configuredKey, givenKey))
            return (401, $"Missing or wrong {KeyHeader} header");
        if (HttpMethods.HasBody(httpMethod) &&
            (contentType == null || !contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)))
            return (415, "Content-Type must be application/json");
        return null;
    }

    private static bool KeyMatches(string configured, string? given) =>
        given != null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(configured),
            Encoding.UTF8.GetBytes(given));

    private static class HttpMethods
    {
        public static bool HasBody(string method) => !(string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) ||
                                                       string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase) ||
                                                       string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase) ||
                                                       string.Equals(method, "DELETE", StringComparison.OrdinalIgnoreCase));
    }
}
