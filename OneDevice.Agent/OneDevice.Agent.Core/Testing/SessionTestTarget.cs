using OneDevice.Agent.Core.Masters;
using OneDevice.Master.CanOpen.Testing;
using OneDevice.Master.IoLink.Testing;
using OneDevice.Master.Testing;

namespace OneDevice.Agent.Core.Testing;

/// <summary>
///     One port (IO-Link) or node (CANopen) of a running master as the test cases reach it: every read and write goes
///     through the session, so the test is serialized with whatever else the Portal is doing on the master.
/// </summary>
public sealed class SessionTestTarget(IMasterSession session, int port) : ITestTarget
{
    public string Protocol { get; } =
        session.Type.Protocol == MasterProtocol.CanOpen ? TestProtocols.CanOpen : TestProtocols.IoLink;

    public int Port { get; } = port;

    public async Task<AccessResult> ReadAsync(int index, int subindex, CancellationToken ct = default) =>
        ToResult(await session.ReadAsync(Port, (ushort)index, (byte)subindex, ct).ConfigureAwait(false));

    public async Task<AccessResult> WriteAsync(int index, int subindex, byte[] data, CancellationToken ct = default) =>
        ToResult(await session.WriteAsync(Port, (ushort)index, (byte)subindex, data, ct).ConfigureAwait(false));

    /// <summary>
    ///     Turns the master's answer into the neutral result the test cases judge: an IO-Link ISDU error or a CANopen
    ///     SDO abort code, with the original code kept for the report.
    /// </summary>
    private AccessResult ToResult(IsduResult r) => Protocol == TestProtocols.CanOpen
        ? CanOpenErrors.ToResult(new SdoAnswer(r.Success, r.Data, r.AbortCode, r.ErrorText))
        : IoLinkErrors.ToResult(new IsduAnswer(r.Success, r.Data, r.IsduError, r.ErrorText));
}
