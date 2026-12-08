using OneDevice.Agent.Core.Masters;
using OneDevice.Master.CanOpen.Testing;
using OneDevice.Master.IoLink.Testing;
using OneDevice.Master.Testing;
using TestTpdoObject = OneDevice.Master.Testing.TpdoObject;

namespace OneDevice.Agent.Core.Testing;

/// <summary>
///     One port (IO-Link) or node (CANopen) of a running master as the test cases reach it: every read and write goes
///     through the session, so the test is serialized with whatever else the Portal is doing on the master. Also gives
///     the cases the port's events and the master's Data Storage (SystemCommand cases), and a CANopen node's state and
///     process data (CANOPEN_TC_PDO).
/// </summary>
public sealed class SessionTestTarget(IMasterSession session, int port)
    : ITestTarget, IDeviceEventSource, IMasterDataStorage, ICanOpenNodeState, IProcessDataSource
{
    /// <summary>How often <see cref="WaitForProcessDataAsync" /> looks for a new sample.</summary>
    internal static TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    public string Protocol { get; } =
        session.Type.Protocol == MasterProtocol.CanOpen ? TestProtocols.CanOpen : TestProtocols.IoLink;

    public int Port { get; } = port;

    public async Task<AccessResult> ReadAsync(int index, int subindex, CancellationToken ct = default) =>
        ToResult(await session.ReadAsync(Port, (ushort)index, (byte)subindex, ct).ConfigureAwait(false));

    public async Task<AccessResult> WriteAsync(int index, int subindex, byte[] data, CancellationToken ct = default) =>
        ToResult(await session.WriteAsync(Port, (ushort)index, (byte)subindex, data, ct).ConfigureAwait(false));

    /// <summary>The port's events after <paramref name="after" /> (the session keeps the latest 500).</summary>
    public Task<DeviceEvents> EventsAfterAsync(long after, CancellationToken ct = default)
    {
        var last = session.Events.LastSequence;
        var events = after >= last
            ? []
            : session.Events.After(after, Port).Select(e => new DeviceEvent(e.Sequence, e.Timestamp, ToKind(e.Kind),
                e.Code, e.Mode, e.Type, e.LocalGenerated)).ToList();
        return Task.FromResult(new DeviceEvents(true, last, events));
    }

    public Task<bool> IsDataStorageEnabledAsync(CancellationToken ct = default) =>
        Task.FromResult(session.IsDataStorageEnabled(Port));

    public async Task<AccessResult> SetDataStorageAsync(bool enabled, CancellationToken ct = default)
    {
        var r = await session.SetDataStorageAsync(Port, enabled, ct).ConfigureAwait(false);
        return r.Success ? AccessResult.Ok([]) : AccessResult.Failed(r.ErrorText ?? "Data Storage could not be changed");
    }

    public Task<CanOpenNodeState?> GetNodeStateAsync(CancellationToken ct = default) =>
        Task.FromResult(session.GetCanOpenInfo(Port) is { } info
            ? new CanOpenNodeState(info.NmtState,
                info.TpdoMapping.Select(m => new TestTpdoObject(m.Tpdo, m.Index, m.Subindex, m.BitLength, m.BitOffset))
                    .ToList(), info.HeartbeatTimeMs)
            : null);

    /// <summary>
    ///     Process data of this port that arrives within <paramref name="timeout" />, or that arrived at most
    ///     <paramref name="timeout" /> before the call (a node that sends on change may have sent just before).
    /// </summary>
    public async Task<ProcessDataResult> WaitForProcessDataAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var started = DateTimeOffset.UtcNow;
        while (true)
        {
            if (session.LatestProcessData is { } sample && sample.Port == Port && sample.Data.Length > 0 &&
                sample.Timestamp >= started - timeout)
                return new ProcessDataResult(sample.Data);
            if (DateTimeOffset.UtcNow - started >= timeout) return new ProcessDataResult(null);
            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }
    }

    private static DeviceEventKind ToKind(PortEventKind kind) => kind switch
    {
        PortEventKind.CommunicationLost => DeviceEventKind.CommunicationLost,
        PortEventKind.CommunicationStarted => DeviceEventKind.CommunicationStarted,
        PortEventKind.Emergency => DeviceEventKind.Emergency,
        _ => DeviceEventKind.Event
    };

    /// <summary>
    ///     Turns the master's answer into the neutral result the test cases judge: an IO-Link ISDU error or a CANopen
    ///     SDO abort code, with the original code kept for the report.
    /// </summary>
    private AccessResult ToResult(IsduResult r) => Protocol == TestProtocols.CanOpen
        ? CanOpenErrors.ToResult(new SdoAnswer(r.Success, r.Data, r.AbortCode, r.ErrorText))
        : IoLinkErrors.ToResult(new IsduAnswer(r.Success, r.Data, r.IsduError, r.ErrorText));
}
