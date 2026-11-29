using Moq;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Agent.Core.Discovery;
using OneDevice.Agent.Core.Masters;

namespace OneDevice.Agent.Core.UnitTest;

/// <summary>"Scan for masters" on the home page: USB and network masters in one list, matched to configured masters.</summary>
public class MasterDiscoveryTests
{
    private static SerialPortInfo TmgPort(string port = "COM3", string? serial = "1392765243") =>
        new(port, "TMG IO-Link USB Master", "2843", "0201", MasterCatalog.TmgUsbV2, serial);

    private static NetworkMasterInfo Comtrol(string address = "169.254.8.1", string? serial = "9708-003047") =>
        new(address, "00-0D-81-12-A8-D8", "Comtrol (Pepperl+Fuchs Comtrol)", "ICE2-8IOL-G65L-V1D", serial,
            "EtherNet/IP 1.6.54", 8, MasterCatalog.ComtrolEthernet, "0039", "0176");

    private static MasterDiscovery Discovery(IReadOnlyList<SerialPortInfo> ports, IReadOnlyList<NetworkMasterInfo> network,
        Exception? networkError = null)
    {
        var serial = new Mock<ISerialPortScanner>();
        serial.Setup(s => s.Scan()).Returns(ports);
        var net = new Mock<INetworkMasterScanner>();
        if (networkError != null)
            net.Setup(s => s.ScanAsync(It.IsAny<CancellationToken>())).ThrowsAsync(networkError);
        else
            net.Setup(s => s.ScanAsync(It.IsAny<CancellationToken>())).ReturnsAsync(network);
        return new MasterDiscovery(serial.Object, net.Object);
    }

    [Fact]
    public async Task Scan_FindsUsbAndNetworkMasters_AndSkipsComPortsWithoutAMaster()
    {
        var discovery = Discovery(
            [TmgPort(), new SerialPortInfo("COM1", "Communications Port", null, null, null)],
            [Comtrol()]);

        await discovery.ScanAsync();

        Assert.False(discovery.IsScanning);
        Assert.NotNull(discovery.ScannedAt);
        Assert.Null(discovery.LastError);
        Assert.Collection(discovery.Found!,
            usb =>
            {
                Assert.Equal(MasterConnectionKind.Usb, usb.Kind);
                Assert.Equal("COM3", usb.Connection);
                Assert.Equal("1392765243", usb.SerialNumber);
                Assert.Same(MasterCatalog.TmgUsbV2, usb.MasterType);
            },
            eth =>
            {
                Assert.Equal(MasterConnectionKind.Ethernet, eth.Kind);
                Assert.Equal("169.254.8.1", eth.Connection);
                Assert.Equal("9708-003047", eth.SerialNumber);
                Assert.Same(MasterCatalog.ComtrolEthernet, eth.MasterType);
                Assert.Equal(8, eth.PortCount);
                // The Add master page takes the full identity from here instead of asking the master again.
                Assert.Equal("eth-0039-0176-9708-003047", eth.Network!.Uid!.ToMasterId());
            });
    }

    [Fact]
    public async Task Scan_ListsUnsupportedNetworkMastersAfterSupportedOnes()
    {
        var other = new NetworkMasterInfo("192.168.1.20", null, "Other", "IOLM", "X1", null, 4, null);
        var discovery = Discovery([], [other, Comtrol()]);

        await discovery.ScanAsync();

        Assert.Equal(["169.254.8.1", "192.168.1.20"], discovery.Found!.Select(f => f.Connection));
        Assert.False(discovery.Found![1].IsSupported);
    }

    [Fact]
    public async Task Scan_KeepsUsbMasters_WhenTheNetworkSearchFails()
    {
        var discovery = Discovery([TmgPort()], [], new InvalidOperationException("no adapter"));

        await discovery.ScanAsync();

        Assert.Single(discovery.Found!);
        Assert.Contains("no adapter", discovery.LastError);
        Assert.False(discovery.IsScanning);
    }

    [Fact]
    public async Task Scan_RaisesChanged_AfterTheScanFinished()
    {
        var discovery = Discovery([TmgPort()], []);
        var scanningAtLastEvent = true;
        discovery.Changed += (_, _) => scanningAtLastEvent = discovery.IsScanning;

        await discovery.ScanAsync();

        Assert.False(scanningAtLastEvent);
    }

    [Fact]
    public void ConfiguredAs_MatchesByUsbSerialNumber_OnAnyComPort()
    {
        var configured = new MasterConfiguration
            { Name = "TMG", MasterType = "TmgUsbV2", Connection = "COM7", UsbSerialNumber = "1392765243" };

        Assert.Same(configured, FoundMaster.FromUsb(TmgPort("COM3")).ConfiguredAs([configured]));
    }

    [Fact]
    public void ConfiguredAs_MatchesByNetworkSerialNumber_AtAnyAddress()
    {
        var configured = new MasterConfiguration
            { Name = "Comtrol", MasterType = "ComtrolEthernet", Connection = "192.168.1.5:4840", NetworkSerialNumber = "9708-003047" };

        Assert.Same(configured, FoundMaster.FromNetwork(Comtrol()).ConfiguredAs([configured]));
    }

    [Fact]
    public void ConfiguredAs_MatchesByAddress_WhenTheConfiguredMasterHasNoSerialNumber()
    {
        var configured = new MasterConfiguration
            { Name = "Comtrol", MasterType = "ComtrolEthernet", Connection = "169.254.8.1:4840" };

        Assert.Same(configured, FoundMaster.FromNetwork(Comtrol()).ConfiguredAs([configured]));
    }

    [Fact]
    public void ConfiguredAs_IsNull_ForAnotherMasterAtTheSameAddress()
    {
        var configured = new MasterConfiguration
            { Name = "Comtrol", MasterType = "ComtrolEthernet", Connection = "169.254.8.1", NetworkSerialNumber = "9708-000001" };

        Assert.Null(FoundMaster.FromNetwork(Comtrol()).ConfiguredAs([configured]));
    }

    [Fact]
    public void ConfiguredAs_IsNull_ForAUsbMasterWhenOnlyAnEthernetMasterIsConfigured()
    {
        var configured = new MasterConfiguration
            { Name = "Comtrol", MasterType = "ComtrolEthernet", Connection = "169.254.8.1", NetworkSerialNumber = "1392765243" };

        Assert.Null(FoundMaster.FromUsb(TmgPort()).ConfiguredAs([configured]));
    }
}
