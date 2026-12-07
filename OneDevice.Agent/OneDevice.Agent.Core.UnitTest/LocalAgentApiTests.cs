using System.Text.Json;
using Moq;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Agent.Core.Local;
using OneDevice.Agent.Core.Masters;

namespace OneDevice.Agent.Core.UnitTest;

public class LocalAgentApiTests
{
    private static readonly Guid MasterId = Guid.Parse("7d0c8b0e-2f5e-4a4b-9d6f-1a2b3c4d5e6f");

    private static Mock<IMasterSession> Session()
    {
        var session = new Mock<IMasterSession>();
        session.SetupGet(s => s.Configuration).Returns(new MasterConfiguration { Id = MasterId, Name = "Bench TMG" });
        session.SetupGet(s => s.Type).Returns(MasterCatalog.TmgUsbV2);
        session.SetupGet(s => s.IsConnected).Returns(true);
        session.SetupGet(s => s.Ports).Returns(new List<PortStatus>());
        session.SetupGet(s => s.Events).Returns(new PortEventLog());
        return session;
    }

    private static LocalAgentApi Api(Mock<IMasterSession> session) => new(() => [session.Object], "1.2.3");

    [Fact]
    public void Masters_AreReported_LikeTheTwin()
    {
        var report = Assert.Single(Api(Session()).GetMasters());

        Assert.Equal(MasterId.ToString(), report.MasterId);
        Assert.Equal("Bench TMG", report.Name);
        Assert.True(report.Connected);
        Assert.Equal("1.2.3", report.AgentVersion);
    }

    [Fact]
    public void Master_IsFoundById_AnyCase()
    {
        var api = Api(Session());

        Assert.NotNull(api.GetMaster(MasterId.ToString().ToUpperInvariant()));
        Assert.Null(api.GetMaster(Guid.NewGuid().ToString()));
        Assert.Null(api.GetMaster("not-a-guid"));
    }

    [Fact]
    public async Task UnknownMaster_Is404()
    {
        var response = await Api(Session()).InvokeAsync(Guid.NewGuid().ToString(), "getState", "", default);

        Assert.Equal(404, response.Status);
    }

    [Fact]
    public async Task ReadParameter_RunsTheDirectMethod()
    {
        var session = Session();
        session.Setup(s => s.ReadAsync(0, 0x40, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IsduResult(true, [0x01, 0x02], 0, 0, "OK"));

        var response = await Api(session).InvokeAsync(MasterId.ToString(), "readParameter",
            """{"port":0,"index":64,"subindex":0}""", default);

        Assert.Equal(200, response.Status);
        using var json = JsonDocument.Parse(response.Json);
        Assert.True(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("0102", json.RootElement.GetProperty("data").GetString());
    }

    [Fact]
    public async Task WriteParameter_PassesTheBytes()
    {
        var session = Session();
        session.Setup(s => s.WriteAsync(1, 0x3C, 1, It.Is<byte[]>(d => d.SequenceEqual(new byte[] { 0x0A, 0xFF })),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IsduResult(true, [], 0, 0, "OK"))
            .Verifiable();

        var response = await Api(session).InvokeAsync(MasterId.ToString(), "writeParameter",
            """{"port":1,"index":60,"subindex":1,"data":"0AFF"}""", default);

        Assert.Equal(200, response.Status);
        session.Verify(); // only the write: the helper's other setups are not used on this path
    }

    [Theory]
    [InlineData("startProcessData")]
    [InlineData("stopProcessData")]
    public async Task ProcessDataLease_IsAlwaysOn(string method)
    {
        var response = await Api(Session()).InvokeAsync(MasterId.ToString(), method, """{"leaseSeconds":60}""", default);

        Assert.Equal(200, response.Status);
        using var json = JsonDocument.Parse(response.Json);
        Assert.True(json.RootElement.GetProperty("streaming").GetBoolean());
    }

    [Theory]
    [InlineData(null, null, "GET", null, null)]
    [InlineData(null, null, "POST", "application/json; charset=utf-8", null)]
    [InlineData(null, null, "POST", "text/plain", 415)] // a "simple" cross-site request from a browser
    [InlineData(null, null, "POST", null, 415)]
    [InlineData("secret", "secret", "POST", "application/json", null)]
    [InlineData("secret", "wrong", "GET", null, 401)]
    [InlineData("secret", null, "GET", null, 401)]
    public void Guard(string? configuredKey, string? givenKey, string method, string? contentType, int? refusedWith) =>
        Assert.Equal(refusedWith, LocalApiGuard.Check(configuredKey, givenKey, method, contentType)?.Status);
}
