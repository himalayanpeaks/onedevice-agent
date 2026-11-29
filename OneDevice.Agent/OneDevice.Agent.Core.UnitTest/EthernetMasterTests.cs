using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OneDevice.Framework.Libs.Announcer;
using OneDevice.Framework.Libs.Validator;
using OneDevice.Master.IoLink.Products;
using OneDevice.Master.IoLink.Products.Comtrol;
using OneDevice.Agent.Core.Cloud;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Agent.Core.Discovery;
using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Runtime;
using static OneDevice.Master.IoLink.Products.Definition;

namespace OneDevice.Agent.Core.UnitTest;

/// <summary>Comtrol Ethernet master: network search, identity check by serial number, multi-port process data.</summary>
public class EthernetMasterTests : IDisposable
{
    private const string SerialA = "IOLM000123", SerialB = "IOLM000456";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "odmc-eth-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static MasterConfiguration Comtrol(string address = "192.168.178.40", string? serial = SerialA) => new()
    {
        Name = "Comtrol", MasterType = "ComtrolEthernet", Connection = address, SensorPorts = [0, 1],
        NetworkSerialNumber = serial
    };

    private static NetworkMasterInfo Found(string address, string serial) =>
        new(address, null, "Comtrol", "IOLM DR-8-IOL", serial, "1.6.3", 8, MasterCatalog.ComtrolEthernet);

    // ---- catalog ----

    [Fact]
    public void Catalog_CreatesTheComtrolHal_WithEightPorts()
    {
        var type = MasterCatalog.Find("ComtrolEthernet")!;
        Assert.True(type.IsEthernet);
        Assert.Equal(8, type.PortCount);
        Assert.IsType<IpAddressValidator>(type.CreateConnectionValidator());
        Assert.IsType<ComportValidator>(MasterCatalog.TmgUsbV2.CreateConnectionValidator());
        Assert.True(type.StatusPollInterval > MasterCatalog.TmgUsbV2.StatusPollInterval);
        var hal = Assert.IsType<ComtrolMaster>(MasterCatalog.CreateHal(type));
        Assert.Equal(8, hal.NumberOfChannels);
    }

    // ---- scanner ----

    [Fact]
    public void Identification_IsParsed_AndComtrolRecognised()
    {
        var identification = JsonNode.Parse("""
            {"vendorName":"Comtrol","productName":"IOLM DR-8-IOL","serialNumber":"IOLM000123","firmwareRevision":"1.6.3"}
            """)!;
        var capabilities = JsonNode.Parse("""{"numberOfPorts":8,"maxPowerSupply":{"value":3.5,"unit":"A"}}""");

        var info = NetworkMasterScanner.Parse("192.168.178.40", identification, capabilities, "00-C0-4E-01-02-03");

        Assert.Equal(Found("192.168.178.40", SerialA) with { MacAddress = "00-C0-4E-01-02-03" }, info);
        Assert.Equal("Comtrol IOLM DR-8-IOL", info.Description);
    }

    [Fact]
    public void OtherVendorsRestMaster_IsListed_ButNotSupported()
    {
        var info = NetworkMasterScanner.Parse("10.0.0.5", JsonNode.Parse("""{"vendorName":"ACME","serialNumber":"1"}""")!,
            null, "AA-BB-CC-00-00-01");
        Assert.Null(info.MasterType);
        Assert.Null(info.PortCount);
    }

    [Fact]
    public void ComtrolMac_IsRecognised_EvenWhenTheVendorNameIsDifferent()
    {
        var info = NetworkMasterScanner.Parse("10.0.0.5", JsonNode.Parse("""{"vendorName":"Pepperl+Fuchs"}""")!, null,
            "00:c0:4e:aa:bb:cc");
        Assert.Equal(MasterCatalog.ComtrolEthernet, info.MasterType);
    }

    [Theory]
    [InlineData("192.168.1.10", "192.168.1.10")]
    [InlineData("192.168.1.10:4840", "192.168.1.10")]
    [InlineData(" 10.0.0.1 ", "10.0.0.1")]
    [InlineData("COM3", null)]
    [InlineData("master.local", null)]
    public void HostOf_TakesTheIpAddress(string address, string? host) =>
        Assert.Equal(host, NetworkMasterScanner.HostOf(address));

    [Fact]
    public void SubnetHosts_SweepsTheOwnSlash24_WithoutOwnAddressAndBroadcast()
    {
        var hosts = NetworkMasterScanner.SubnetHosts([(IPAddress.Parse("192.168.178.83"), 24)]).ToList();
        Assert.Equal(253, hosts.Count);
        Assert.Equal(IPAddress.Parse("192.168.178.1"), hosts[0]);
        Assert.Equal(IPAddress.Parse("192.168.178.254"), hosts[^1]);
        Assert.DoesNotContain(IPAddress.Parse("192.168.178.83"), hosts);
    }

    [Fact]
    public void SubnetHosts_NarrowsLargeNetworks_AndSkipsLinkLocal()
    {
        var hosts = NetworkMasterScanner.SubnetHosts([
            (IPAddress.Parse("10.1.2.3"), 16), (IPAddress.Parse("169.254.33.57"), 16)
        ]).ToList();
        Assert.Equal(253, hosts.Count);
        Assert.All(hosts, h => Assert.StartsWith("10.1.2.", h.ToString()));
    }

    // ---- validation ----

    private AgentRuntime Agent(params MasterConfiguration[] masters)
    {
        var store = new ConfigurationStore(Path.Combine(_dir, "agent.json"));
        store.Save(new AgentConfiguration { Masters = [.. masters.Select(m => { m.Enabled = false; return m; })] });
        var runtime = new AgentRuntime(store, NullLoggerFactory.Instance);
        runtime.StartAsync().GetAwaiter().GetResult();
        return runtime;
    }

    [Theory]
    [InlineData("192.168.1.10", null)]
    [InlineData("192.168.1.10:4840", null)]
    [InlineData("", "Please enter the master's IP address.")]
    [InlineData("COM3", "is not an IP address")]
    [InlineData("192.168.1.300", "is not an IP address")]
    public void EthernetMaster_NeedsAnIpAddress(string address, string? error)
    {
        var result = Agent().Validate(Comtrol(address));
        if (error == null) Assert.Null(result);
        else Assert.Contains(error, result);
    }

    [Fact]
    public void EthernetMaster_AllowsAllEightPorts()
    {
        var master = Comtrol();
        master.SensorPorts = [0, 7];
        Assert.Null(Agent().Validate(master));
        master.SensorPorts = [8];
        Assert.Contains("port(s) 1..8", Agent().Validate(master));
    }

    [Fact]
    public void SameEthernetMasterTwice_IsRefused_EvenAtAnotherAddress()
    {
        var runtime = Agent(Comtrol("192.168.178.40"));
        var again = Comtrol("192.168.178.41");
        Assert.Contains($"Master {SerialA} is already configured", runtime.Validate(again));
        Assert.Null(runtime.Validate(Comtrol("192.168.178.41", SerialB)));
    }

    // ---- EtherNet/IP ListIdentity and OPC UA identity (answers of the real ICE2-8IOL-G65L-V1D) ----

    // 82-byte ListIdentity answer captured from the master at 169.254.8.1.
    private const string ListIdentityReply =
        "63-00-3A-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-01-00-0C-00-34-00-01-00-00-02-AF-12-" +
        "A9-FE-08-01-00-00-00-00-00-00-00-00-39-00-2B-00-76-01-01-39-00-00-E7-0B-00-00-12-49-43-45-32-2D-38-49-4F-4C-" +
        "2D-47-36-35-4C-2D-56-31-44-03";

    [Fact]
    public void ListIdentityAnswer_IsParsed()
    {
        var reply = Convert.FromHexString(ListIdentityReply.Replace("-", ""));

        var identity = NetworkMasterScanner.ParseListIdentity(reply, IPAddress.Parse("169.254.8.1"))!;

        Assert.Equal(IPAddress.Parse("169.254.8.1"), identity.Address);
        Assert.Equal("0039", identity.VendorIdHex);
        Assert.Equal("0176", identity.ProductCodeHex);
        Assert.Equal(3047u, identity.SerialNumber);
        Assert.Equal("1.57", identity.Revision);
        Assert.Equal("ICE2-8IOL-G65L-V1D", identity.ProductName);
        Assert.Null(NetworkMasterScanner.ParseListIdentity(new byte[10], IPAddress.Loopback));
    }

    [Fact]
    public void OpcUaIdentity_GivesTheUid_WithTheEtherNetIpIds()
    {
        var opcUa = new ComtrolMasterIdentity("Comtrol (Pepperl+Fuchs Comtrol)", "ICE2-8IOL-G65L-V1D", "9708-003047",
            "EtherNet/IP 1.6.54", 8);
        var eip = new NetworkMasterScanner.EtherNetIpIdentity(IPAddress.Parse("169.254.8.1"), 0x39, 0x2B, 0x176, "1.57",
            3047, "ICE2-8IOL-G65L-V1D");

        var info = NetworkMasterScanner.FromOpcUa("169.254.8.1", opcUa, eip, "00-0D-81-12-A8-D8");

        Assert.Equal(MasterCatalog.ComtrolEthernet, info.MasterType);
        Assert.Equal(8, info.PortCount);
        Assert.Equal("9708-003047", info.SerialNumber);
        Assert.Equal("eth-0039-0176-9708-003047", info.Uid!.ToMasterId());
        Assert.Null(NetworkMasterScanner.FromOpcUa("169.254.8.1", opcUa, null, null).Uid); // no EtherNet/IP: no UID
    }

    [Fact]
    public void MasterUid_RoundTrips_ForUsbAndEthernet()
    {
        Assert.Equal(new MasterUid(MasterConnectionKind.Ethernet, "0039", "0176", "9708-003047"),
            MasterUid.Parse("eth-0039-0176-9708-003047"));
        Assert.Equal(MasterConnectionKind.Usb, MasterUid.Parse("usb-2843-0201-1392765243")!.Kind);
        Assert.Null(MasterUid.Parse("powersupply-001"));
    }

    // ---- runtime: connects the right master ----

    private sealed class FakeNetwork : INetworkMasterScanner
    {
        public readonly Dictionary<string, NetworkMasterInfo> Devices = new();
        public int Scans;

        public Task<IReadOnlyList<NetworkMasterInfo>> ScanAsync(CancellationToken ct = default)
        {
            Scans++;
            return Task.FromResult<IReadOnlyList<NetworkMasterInfo>>(Devices.Values.ToList());
        }

        public Task<NetworkMasterInfo?> IdentifyAsync(string address, CancellationToken ct = default) =>
            Task.FromResult(Devices.GetValueOrDefault(NetworkMasterScanner.HostOf(address) ?? address));
    }

    private static (MasterRuntime Runtime, List<string> Opened, Mock<IMasterHAL> Hal) Runtime(MasterConfiguration master,
        INetworkMasterScanner? network)
    {
        var opened = new List<string>();
        var hal = new Mock<IMasterHAL>();
        hal.SetupProperty(h => h.SensorPortNumber);
        hal.Setup(h => h.AttachToProcessDataEvent(It.IsAny<DataTunnel<InternalDataHAL>.DataEventHandler>()));
        hal.Setup(h => h.Open(It.IsAny<string>(), It.IsAny<IValidator>()))
            .Callback<string, IValidator>((address, validator) =>
            {
                Assert.IsType<IpAddressValidator>(validator);
                lock (opened) opened.Add(address);
            })
            .Returns(OneDevice.Module.Definition.ConnectionError.NoError);
        hal.Setup(h => h.ConnectSensorWithMaster(It.IsAny<t_eTargetMode>())).Returns(t_eInternal_Return_Codes.RETURN_OK);
        byte[] none = [];
        byte len = 0, ec = 0, ac = 0;
        hal.Setup(h => h.ReadRecord(It.IsAny<ushort>(), It.IsAny<byte>(), out none, out len, out ec, out ac))
            .Returns(t_eInternal_Return_Codes.No_details);
        var session = new MasterSession(master, MasterCatalog.ComtrolEthernet, hal.Object);
        return (new MasterRuntime(session, new OfflineCloudConnector(), "1.0.0", NullLogger.Instance,
            networkScanner: network), opened, hal);
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }

    [Fact]
    public async Task Runtime_ConnectsTheMasterAtItsAddress()
    {
        var network = new FakeNetwork { Devices = { ["192.168.178.40"] = Found("192.168.178.40", SerialA) } };
        var (runtime, opened, _) = Runtime(Comtrol(), network);
        await using var _ = runtime;

        runtime.Start();

        await Eventually(() => runtime.Session.IsConnected);
        Assert.Equal(["192.168.178.40"], opened);
        Assert.Equal(0, network.Scans);
    }

    [Fact]
    public async Task Runtime_AnotherMasterAtTheAddress_IsNotConnected()
    {
        var network = new FakeNetwork { Devices = { ["192.168.178.40"] = Found("192.168.178.40", SerialB) } };
        var (runtime, opened, _) = Runtime(Comtrol(), network);
        await using var _ = runtime;

        runtime.Start();

        await Eventually(() => runtime.Session.LastError != null);
        Assert.Contains($"Another master (serial {SerialB}) answers at 192.168.178.40", runtime.Session.LastError);
        Assert.Empty(opened);
    }

    [Fact]
    public async Task Runtime_MasterThatMoved_IsFoundOnTheNetwork_KeepingTheOpcUaPort()
    {
        var master = Comtrol("192.168.178.40:4840");
        var network = new FakeNetwork { Devices = { ["192.168.178.77"] = Found("192.168.178.77", SerialA) } };
        var (runtime, opened, _) = Runtime(master, network);
        await using var _ = runtime;

        runtime.Start();

        await Eventually(() => runtime.Session.IsConnected);
        Assert.Equal(["192.168.178.77:4840"], opened);
        Assert.Equal("192.168.178.77:4840", master.Connection);
        Assert.Equal(1, network.Scans);
    }

    [Fact]
    public async Task Runtime_MasterNowhere_SaysSo_AndDoesNotScanAgainAtOnce()
    {
        var network = new FakeNetwork();
        var (runtime, opened, _) = Runtime(Comtrol(), network);
        await using var _ = runtime;

        Assert.False(await runtime.FindNetworkMasterAsync(default));
        Assert.Contains("was not found on the network", runtime.Session.LastError);
        Assert.False(await runtime.FindNetworkMasterAsync(default));
        Assert.Equal(1, network.Scans);
        Assert.Empty(opened);
    }

    [Fact]
    public async Task Runtime_WithoutSerialNumber_UsesTheAddressAsIs()
    {
        var (runtime, opened, _) = Runtime(Comtrol(serial: null), new FakeNetwork());
        await using var _ = runtime;

        runtime.Start();

        await Eventually(() => runtime.Session.IsConnected);
        Assert.Equal(["192.168.178.40"], opened);
    }

    [Fact]
    public async Task Disconnect_LeavesTheEthernetMastersPortsInIoLinkMode()
    {
        var (runtime, _, hal) = Runtime(Comtrol(serial: null), null);
        runtime.Start();
        await Eventually(() => runtime.Session.IsConnected);

        await runtime.DisposeAsync();

        hal.Verify(h => h.Close(), Times.Once);
        hal.Verify(h => h.DisconnectSensorFromMaster(), Times.Never);
    }

    // ---- process data of a multi-port master ----

    [Fact]
    public async Task ProcessData_OfOtherPorts_AndRepeatedData_AreNotStreamed()
    {
        DataTunnel<InternalDataHAL>.DataEventHandler? tunnel = null;
        var hal = new Mock<IMasterHAL>();
        hal.SetupProperty(h => h.SensorPortNumber);
        hal.Setup(h => h.AttachToProcessDataEvent(It.IsAny<DataTunnel<InternalDataHAL>.DataEventHandler>()))
            .Callback<DataTunnel<InternalDataHAL>.DataEventHandler>(h => tunnel = h);
        hal.Setup(h => h.Open(It.IsAny<string>(), It.IsAny<IValidator>())).Returns(OneDevice.Module.Definition.ConnectionError.NoError);
        hal.Setup(h => h.ConnectSensorWithMaster(It.IsAny<t_eTargetMode>())).Returns(t_eInternal_Return_Codes.RETURN_OK);
        var page = Convert.FromHexString("0022211B11C300000130070800000000"); // UB6000 direct parameter page 1
        byte len = 16, ec = 0, ac = 0;
        hal.Setup(h => h.ReadRecord(0, 0, out page, out len, out ec, out ac)).Returns(t_eInternal_Return_Codes.RETURN_OK);
        byte[] none = [];
        hal.Setup(h => h.ReadRecord(It.IsNotIn<ushort>(0), It.IsAny<byte>(), out none, out len, out ec, out ac))
            .Returns(t_eInternal_Return_Codes.No_details);

        await using var session = new MasterSession(Comtrol(serial: null), MasterCatalog.ComtrolEthernet, hal.Object);
        var samples = new List<ProcessDataSample>();
        session.ProcessDataChanged += (_, s) => samples.Add(s);
        await session.ConnectAsync();
        await session.ProbePortsAsync(); // streams port 0, the first port with a sensor

        void Push(int channel, params byte[] data) =>
            tunnel!(hal.Object, new InternalDataHAL(channel, data, 0, 0, 0, 0, 0, 1, 0, 0x89)
                { ProcessDataChanged = true, IsProcessDataValid = true });

        Push(0, 0x01, 0x02);
        Push(1, 0x09, 0x09); // port 2 polled by the communication monitor
        Push(0, 0x01, 0x02); // port 1 again after the switch back: same data

        Assert.Equal([0x01, 0x02], session.LatestProcessData!.Data);
        Assert.Equal(0, session.LatestProcessData.Port);
        await Task.Delay(1500); // past the 1 s throttle: nothing else may come
        var sample = Assert.Single(samples);
        Assert.Equal([0x01, 0x02], sample.Data);
    }
}
