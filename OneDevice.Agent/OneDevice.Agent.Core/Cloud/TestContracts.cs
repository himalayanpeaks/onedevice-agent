using OneDevice.Agent.Core.Testing;
using OneDevice.Master.Testing;

namespace OneDevice.Agent.Core.Cloud;

/// <summary>Answer of the direct method listTests: the test cases this agent can run on this master.</summary>
/// <param name="Protocol">"ioLink" or "canOpen": the protocol the cases are for.</param>
public sealed record TestCatalogResponse(string Protocol, IReadOnlyList<TestCaseInfo> Tests)
{
    public int SchemaVersion => 1;
}

/// <summary>
///     Request of the direct method runTest: run test cases on one port. The caller sends the device description with
///     it (<see cref="Device" />), so the agent needs no IODD file and no IODD-Finder key.
/// </summary>
/// <param name="TestIds">Ids from listTests; empty or null runs every case that fits the device.</param>
public sealed record RunTestRequest(int Port, IReadOnlyList<string>? TestIds = null, DeviceModel? Device = null);

/// <summary>Answer of runTest: the run has started; progress arrives as "testProgress", the result with getTestRun.</summary>
public sealed record RunTestResponse(string RunId, IReadOnlyList<string> TestIds)
{
    public int SchemaVersion => 1;
}

/// <summary>Request of the direct methods getTestRun and cancelTest.</summary>
public sealed record TestRunRequest(string RunId);

/// <summary>Answer of cancelTest.</summary>
/// <param name="Cancelled">
///     True when the run was asked to stop. The test case that is running still writes back what it had written.
/// </param>
public sealed record CancelTestResponse(bool Cancelled);

/// <summary>
///     Telemetry: how a test run is going. One message per finished check, one per finished test case, and one with
///     <see cref="Done" /> plus the complete <see cref="Result" /> when the run is over. Messages can be lost, so
///     getTestRun always gives the full picture.
/// </summary>
/// <param name="TestId">The test case the message belongs to; null in the final message.</param>
/// <param name="Check">A check that just finished; null otherwise.</param>
/// <param name="CaseResult">A test case that just finished; null otherwise.</param>
/// <param name="Done">The run is over (finished or cancelled).</param>
public sealed record TestProgressMessage(
    string MasterId,
    string RunId,
    int Port,
    string? TestId = null,
    TestCheck? Check = null,
    TestCaseResult? CaseResult = null,
    bool Done = false)
{
    /// <summary>Status of the run; only in the final message.</summary>
    public TestRunStatus? Status { get; init; }

    /// <summary>The complete run result; only in the final message.</summary>
    public TestRunResult? Result { get; init; }

    public string MessageType => "testProgress";
    public int SchemaVersion => 1;
}
