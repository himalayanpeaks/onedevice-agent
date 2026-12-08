using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using OneDevice.Framework.Libs.Validator;
using OneDevice.Master.IoLink.Products.JsonIntegration;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Agent.Core.Discovery;
using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Runtime;

namespace OneDevice.Agent.Core.UnitTest;

/// <summary>Generic IO-Link JSON Integration master: catalog entry, recognition by the scanner, port range.</summary>
public class JsonIntegrationMasterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "odmc-ji-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    // Shape of GET /iolink/v2/masters/1/identification and /capabilities (vendorId is an integer in the spec).
    private static readonly JsonNode Identification = JsonNode.Parse("""
        {"vendorName":"ACME","vendorId":4660,"masterId":42,"masterType":"Master_acc_V11","serialNumber":"A-0001",
         "productName":"ACME IOL-4","productId":"IOL-4","firmwareRevision":"2.1.0"}
        """)!;

    private static readonly JsonNode Capabilities = JsonNode.Parse("""{"numberOfPorts":4}""")!;

    [Fact]
    public void Catalog_CreatesTheJsonIntegrationHal_WithTheDefaultProfile()
    {
        var type = MasterCatalog.Find("JsonIntegration")!;
        Assert.Same(MasterCatalog.JsonIntegration, type);
        Assert.True(type.IsEthernet);
        Assert.Equal(8, type.PortCount);
        Assert.IsType<IpAddressValidator>(type.CreateConnectionValidator());
        var hal = Assert.IsType<JsonIntegrationMaster>(MasterCatalog.CreateHal(type));
        Assert.Same(JsonIntegrationProfile.Default, hal.Profile);
        Assert.Equal("/iolink/v2", hal.Profile.BasePath);
        Assert.Contains(MasterCatalog.All, t => t.Key == "LiftEthernet"); // still there
        Assert.Contains(MasterCatalog.All, t => t.Key == "ComtrolEthernet");
    }

    [Fact]
    public void UnknownMaster_OnV2_IsRecognisedAsJsonIntegration()
    {
        var info = NetworkMasterScanner.Parse("192.168.10.7", Identification, Capabilities, null, "/iolink/v2");

        Assert.Same(MasterCatalog.JsonIntegration, info.MasterType);
        Assert.Equal("ACME ACME IOL-4", info.Description);
        Assert.Equal(4, info.PortCount);
        Assert.Equal("2.1.0", info.FirmwareRevision);
        Assert.Equal("A-0001", info.SerialNumber);
        Assert.Equal("1234", info.VendorId); // integer vendorId as 4 hex digits
        Assert.Null(info.ProductId);         // not a 4-digit hex id
    }

    [Fact]
    public void UnknownMaster_OnV1_StaysUnsupported()
    {
        // The default profile uses /iolink/v2; a v1-only master needs a profile, which the agent can't choose yet.
        Assert.Null(NetworkMasterScanner.Parse("192.168.10.7", Identification, Capabilities, null, "/iolink/v1").MasterType);
        Assert.Null(NetworkMasterScanner.Parse("192.168.10.7", Identification, Capabilities, null).MasterType);
    }

    [Theory]
    [InlineData("""{"vendorName":"Lift","vendorId":"4C46","productId":"0001","serialNumber":"1"}""")]
    [InlineData("""{"vendorName":"x","vendorId":19526,"serialNumber":"1"}""")] // 0x4C46 as the spec's integer
    public void Lift_OnV2_StaysLift(string json)
    {
        var info = NetworkMasterScanner.Parse("10.0.0.5", JsonNode.Parse(json)!, null, null, "/iolink/v2");
        Assert.Same(MasterCatalog.LiftEthernet, info.MasterType);
    }

    [Fact]
    public void Comtrol_OnV2_StaysComtrol()
    {
        var info = NetworkMasterScanner.Parse("10.0.0.6",
            JsonNode.Parse("""{"vendorName":"Comtrol","productName":"IOLM DR-8-IOL","serialNumber":"IOLM000123"}""")!,
            JsonNode.Parse("""{"numberOfPorts":8}"""), null, "/iolink/v2");
        Assert.Same(MasterCatalog.ComtrolEthernet, info.MasterType);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("65536")]
    [InlineData("1.5")]
    public void IntegerVendorIds_OutOfRange_AreIgnored(string vendorId)
    {
        var info = NetworkMasterScanner.Parse("10.0.0.5",
            JsonNode.Parse($$"""{"vendorName":"ACME","vendorId":{{vendorId}},"serialNumber":"1"}""")!, null, null,
            "/iolink/v2");
        Assert.Null(info.VendorId);
    }

    [Fact]
    public void JsonIntegrationMaster_AllowsPorts1To8()
    {
        var store = new ConfigurationStore(Path.Combine(_dir, "agent.json"));
        var runtime = new AgentRuntime(store, NullLoggerFactory.Instance);
        runtime.StartAsync().GetAwaiter().GetResult();
        var master = new MasterConfiguration
        {
            Name = "ACME", MasterType = "JsonIntegration", Connection = "192.168.10.7", SensorPorts = [0, 7]
        };
        Assert.Null(runtime.Validate(master));
        master.Connection = "192.168.10.7:8080";
        Assert.Null(runtime.Validate(master));
        master.SensorPorts = [8];
        Assert.Contains("port(s) 1..8", runtime.Validate(master));
    }
}
