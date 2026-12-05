using System.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Moq;
using OneDevice.Framework.Libs.Validator;
using OneDevice.Master.IoLink.Products;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Agent.Core.Masters;
using static OneDevice.Master.IoLink.Products.Definition;

namespace OneDevice.Agent.Core.UnitTest;

/// <summary>
///     MasterSession with an Ethernet HAL (<see cref="IMasterHALAsync" />): its calls are awaited, and cancelling the
///     caller's token ends a request the master never answers.
/// </summary>
public class MasterSessionAsyncHalTests
{
    private static readonly byte[] Dpp = Convert.FromHexString("0022211B11C300000130070800000000");

    private sealed class Fixture
    {
        public readonly Mock<IMasterHALAsync> Hal = new();
        public readonly MasterSession Session;

        public Fixture()
        {
            Hal.SetupProperty(h => h.SensorPortNumber);
            Hal.Setup(h => h.OpenAsync("192.168.10.2", It.IsAny<IValidator>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(OneDevice.Module.Definition.ConnectionError.NoError);
            Hal.Setup(h => h.ConnectSensorWithMasterAsync(It.IsAny<t_eTargetMode>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(t_eInternal_Return_Codes.RETURN_OK);
            Hal.Setup(h => h.ReadRecordAsync(It.IsAny<ushort>(), It.IsAny<byte>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RecordReadResult(t_eInternal_Return_Codes.RETURN_DEVICE_ERROR, [], 0x80, 0x11));
            Hal.Setup(h => h.ReadRecordAsync(0, 0, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RecordReadResult(t_eInternal_Return_Codes.RETURN_OK, Dpp, 0, 0));

            var config = new MasterConfiguration
                { Name = "Lift", MasterType = "LiftEthernet", Connection = "192.168.10.2", SensorPorts = [0] };
            // Fake time: the communication monitor does not tick during the tests.
            Session = new MasterSession(config, MasterCatalog.LiftEthernet, Hal.Object,
                time: new FakeTimeProvider(DateTimeOffset.Parse("2026-12-05T12:00:00Z")));
        }

        /// <summary>The master stops answering this request: it ends only when the caller cancels.</summary>
        public void Hang(ushort index) =>
            Hal.Setup(h => h.ReadRecordAsync(index, 0, It.IsAny<CancellationToken>()))
                .Returns<ushort, byte, CancellationToken>(async (_, _, ct) =>
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    return default;
                });
    }

    [Fact]
    public async Task ConnectAndProbe_UseTheAsyncHal_NotTheBlockingMethods()
    {
        var f = new Fixture();

        Assert.True(await f.Session.ConnectAsync());
        var port = Assert.Single(await f.Session.ProbePortsAsync());

        Assert.Equal(PortState.SensorFound, port.State);
        Assert.Equal(3147528, port.Sensor!.DeviceId);
        f.Hal.Verify(h => h.OpenAsync(It.IsAny<string>(), It.IsAny<IValidator>(), It.IsAny<CancellationToken>()), Times.Once);
        f.Hal.Verify(h => h.Open(It.IsAny<string>(), It.IsAny<IValidator>()), Times.Never);
        f.Hal.Verify(h => h.ConnectSensorWithMaster(It.IsAny<t_eTargetMode>()), Times.Never);
    }

    [Fact]
    public async Task Read_Cancelled_EndsAHangingRequest_AndFreesTheMaster()
    {
        var f = new Fixture();
        await f.Session.ConnectAsync();
        await f.Session.ProbePortsAsync();
        f.Hang(0x10);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Session.ReadAsync(0, 0x10, 0, cts.Token));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"took {sw.Elapsed}");

        // The master is not blocked by the abandoned request: the next read goes through.
        var next = await f.Session.ReadAsync(0, 0, 0).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(next.Success);
    }

    [Fact]
    public async Task SetPortMode_Cancelled_KeepsThePreviousMode_AndRestartsStreaming()
    {
        var f = new Fixture();
        await f.Session.ConnectAsync();
        await f.Session.ProbePortsAsync();
        f.Hal.Setup(h => h.SetModeAsync(It.IsAny<t_eTargetMode>(), It.IsAny<t_ePortModeDetails>(),
                It.IsAny<t_eDsConfigureCommands>(), It.IsAny<t_eIoLinkVersion>(), It.IsAny<CancellationToken>()))
            .Returns<t_eTargetMode, t_ePortModeDetails, t_eDsConfigureCommands, t_eIoLinkVersion, CancellationToken>(
                async (_, _, _, _, ct) =>
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    return t_eInternal_Return_Codes.RETURN_OK;
                });
        f.Hal.Invocations.Clear();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            f.Session.SetPortModeAsync(0, PortMode.Preoperate, cts.Token));

        Assert.Equal(PortMode.Operate, f.Session.GetPortMode(0));
        f.Hal.Verify(h => h.StartProcessDataAnnouncer(), Times.Once); // streaming of port 0 resumed
    }
}
