using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using OneDevice.Framework.Libs.Validator;
using OneDevice.Master.IoLink.Products.LiftEthernet;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Agent.Core.Discovery;
using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Runtime;

namespace OneDevice.Agent.Core.UnitTest;

/// <summary>Lift Ethernet master: catalog entry, REST identification and UID, port range.</summary>
public class LiftEthernetMasterTests : IDisposable
{
    private const string Uid = "313037343233510800330038"; // STM32 96-bit UID of the eval board
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "odmc-lift-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    // Answer of the firmware (0.3.0) to GET /iolink/v1/masters/1/identification and /capabilities.
    private static readonly JsonNode Identification = JsonNode.Parse($$"""
        {"vendorName":"Lift","vendorId":"4C46","productName":"LiftEthernetMaster","productId":"0001",
         "serialNumber":"{{Uid}}","hardwareRevision":"NUCLEO-H753ZI + Pinetek PT-1201 (MAX14819)",
         "firmwareRevision":"0.3.0","ioLinkRevision":"1.1","numberOfPorts":2,"portTypes":["CLASS_A","CLASS_A"]}
        """)!;

    private static readonly JsonNode Capabilities = JsonNode.Parse("""
        {"numberOfPorts":2,"portModes":["DEACTIVATED","IOLINK_MANUAL","IOLINK_AUTOSTART","DIGITAL_INPUT","DIGITAL_OUTPUT"]}
        """)!;

    [Fact]
    public void Catalog_CreatesTheLiftHal_WithTwoPorts()
    {
        var type = MasterCatalog.Find("LiftEthernet")!;
        Assert.Same(MasterCatalog.LiftEthernet, type);
        Assert.True(type.IsEthernet);
        Assert.Equal(2, type.PortCount);
        Assert.IsType<IpAddressValidator>(type.CreateConnectionValidator());
        var hal = Assert.IsType<LiftEthernetMaster>(MasterCatalog.CreateHal(type));
        Assert.Equal(2, hal.NumberOfChannels);
        Assert.Contains(MasterCatalog.All, t => t.Key == "ComtrolEthernet"); // still there
    }

    [Fact]
    public void Identification_IsRecognisedAsLift_WithItsUid()
    {
        var info = NetworkMasterScanner.Parse("192.168.10.2", Identification, Capabilities, "02-48-3F-A9-F0-5C");

        Assert.Same(MasterCatalog.LiftEthernet, info.MasterType);
        Assert.Equal("Lift LiftEthernetMaster", info.Description);
        Assert.Equal(2, info.PortCount);
        Assert.Equal("0.3.0", info.FirmwareRevision);
        Assert.Equal("4C46", info.VendorId);
        Assert.Equal("0001", info.ProductId);
        Assert.Equal($"eth-4c46-0001-{Uid}", info.Uid!.ToMasterId());
    }

    [Fact]
    public void Identification_WithoutCapabilities_TakesThePortCountFromTheIdentification()
    {
        var info = NetworkMasterScanner.Parse("192.168.10.2", Identification, null, null);
        Assert.Equal(2, info.PortCount);
    }

    [Theory]
    [InlineData("""{"vendorName":"Lift","serialNumber":"1"}""", true)]           // older firmware: name only, no ids
    [InlineData("""{"vendorName":"x","vendorId":"4c46","productId":"0002","serialNumber":"1"}""", true)] // own board
    [InlineData("""{"vendorName":"ACME","vendorId":"1234","productId":"0001","serialNumber":"1"}""", false)]
    public void LiftIsRecognised_ByVendorNameOrVendorId(string json, bool isLift)
    {
        var info = NetworkMasterScanner.Parse("10.0.0.5", JsonNode.Parse(json)!, null, null);
        Assert.Equal(isLift ? MasterCatalog.LiftEthernet : null, info.MasterType);
    }

    [Theory]
    [InlineData("4C4")]
    [InlineData("4C46F")]
    [InlineData("XYZW")]
    public void InvalidIds_AreIgnored_SoThereIsNoUid(string vendorId)
    {
        var info = NetworkMasterScanner.Parse("10.0.0.5",
            JsonNode.Parse($$"""{"vendorName":"ACME","vendorId":"{{vendorId}}","productId":"0001","serialNumber":"1"}""")!,
            null, null);
        Assert.Null(info.VendorId);
        Assert.Null(info.Uid);
    }

    [Fact]
    public void ComtrolIdentification_IsUnchanged()
    {
        var info = NetworkMasterScanner.Parse("192.168.178.40",
            JsonNode.Parse("""{"vendorName":"Comtrol","productName":"IOLM DR-8-IOL","serialNumber":"IOLM000123"}""")!,
            JsonNode.Parse("""{"numberOfPorts":8}"""), null);
        Assert.Same(MasterCatalog.ComtrolEthernet, info.MasterType);
        Assert.Null(info.Uid); // Comtrol's ids come from EtherNet/IP ListIdentity, not from REST
    }

    [Fact]
    public void LiftMaster_AllowsPorts1And2_Only()
    {
        var store = new ConfigurationStore(Path.Combine(_dir, "agent.json"));
        var runtime = new AgentRuntime(store, NullLoggerFactory.Instance);
        runtime.StartAsync().GetAwaiter().GetResult();
        var master = new MasterConfiguration
        {
            Name = "Lift", MasterType = "LiftEthernet", Connection = "192.168.10.2", SensorPorts = [0, 1],
            NetworkSerialNumber = Uid, NetworkVendorId = "4C46", NetworkProductId = "0001"
        };
        Assert.Null(runtime.Validate(master));
        master.Connection = "192.168.10.2:8080";
        Assert.Null(runtime.Validate(master));
        master.SensorPorts = [2];
        Assert.Contains("port(s) 1..2", runtime.Validate(master));
        Assert.Equal($"eth-4c46-0001-{Uid}", MasterUid.Of(master)!.ToMasterId());
    }
}
