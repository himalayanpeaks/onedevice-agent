using OneDevice.Framework.Libs.Validator;
using OneDevice.Master.CanOpen.Products;
using OneDevice.Master.IoLink.Products;
using OneDevice.Master.IoLink.Products.Comtrol;
using OneDevice.Master.IoLink.Products.JsonIntegration;
using OneDevice.Master.IoLink.Products.LiftEthernet;

namespace OneDevice.Agent.Core.Masters;

/// <summary>How a master is connected to this PC.</summary>
public enum MasterConnectionKind
{
    /// <summary>USB, seen as a COM port. Connection = "COM3".</summary>
    Usb,

    /// <summary>Ethernet. Connection = IP address, optionally with the OPC UA port ("192.168.1.10:4840").</summary>
    Ethernet,

    /// <summary>
    ///     CAN adapter (USB device, not a COM port). Connection = adapter hardware ID and bit rate ("HW733508@250k");
    ///     the master's "ports" are CANopen node-IDs 1..127.
    /// </summary>
    Can
}

/// <summary>Fieldbus protocol of a master's devices.</summary>
public enum MasterProtocol
{
    IoLink,
    CanOpen
}

/// <summary>A supported IO-Link master model.</summary>
/// <param name="Key">Stable identifier stored in the configuration.</param>
/// <param name="DisplayName">Name shown to the customer.</param>
/// <param name="PortCount">Number of IO-Link ports.</param>
/// <param name="UsbVendorId">USB vendor id used to recognise the master on a COM port (hex, upper case).</param>
/// <param name="UsbProductId">USB product id (hex, upper case).</param>
/// <param name="ConnectionKind">USB (COM port) or Ethernet (IP address).</param>
public sealed record MasterTypeInfo(
    string Key,
    string DisplayName,
    int PortCount,
    string? UsbVendorId,
    string? UsbProductId,
    MasterConnectionKind ConnectionKind = MasterConnectionKind.Usb)
{
    public bool IsEthernet => ConnectionKind == MasterConnectionKind.Ethernet;

    public bool IsCan => ConnectionKind == MasterConnectionKind.Can;

    public MasterProtocol Protocol => IsCan ? MasterProtocol.CanOpen : MasterProtocol.IoLink;

    /// <summary>
    ///     How often the communication state of the ports is read. An Ethernet master answers every read with HTTP
    ///     requests, so it is asked less often than a USB master.
    /// </summary>
    public TimeSpan StatusPollInterval => ConnectionKind switch
    {
        MasterConnectionKind.Ethernet => TimeSpan.FromSeconds(1),
        MasterConnectionKind.Can => TimeSpan.FromMilliseconds(500), // NMT states come from heartbeats: only read locally
        _ => TimeSpan.FromMilliseconds(200)
    };

    /// <summary>Validates <see cref="Configuration.MasterConfiguration.Connection" /> for this kind of master.</summary>
    public IValidator CreateConnectionValidator() => ConnectionKind switch
    {
        MasterConnectionKind.Ethernet => new IpAddressValidator(),
        MasterConnectionKind.Can => new CanConnectionValidator(),
        _ => new ComportValidator()
    };
}

/// <summary>Masters the agent can drive, and how to create their HAL.</summary>
public static class MasterCatalog
{
    public static readonly MasterTypeInfo TmgUsbV2 =
        new("TmgUsbV2", "TMG IO-Link USB Master V2", 1, "2843", "0201");

    /// <summary>Comtrol (Pepperl+Fuchs Comtrol) Ethernet IO-Link master, 8 ports (4-port models use ports 1..4).</summary>
    public static readonly MasterTypeInfo ComtrolEthernet =
        new("ComtrolEthernet", "Comtrol IO-Link Master (Ethernet)", ComtrolMaster.DefaultNumberOfPorts, null, null,
            MasterConnectionKind.Ethernet);

    /// <summary>
    ///     Lift Ethernet IO-Link master (STM32H753 + MAX14819), 2 ports, REST API (IO-Link JSON Integration subset).
    ///     Connection = "ip" or "ip:httpPort". The master reports its own vendor/product id (<see cref="LiftVendorId" />,
    ///     product 0001 = eval board) and the STM32 UID as serial number, e.g. UID eth-4c46-0001-3130….
    /// </summary>
    public static readonly MasterTypeInfo LiftEthernet =
        new("LiftEthernet", "Lift Ethernet IO-Link Master", LiftEthernetMaster.DefaultNumberOfPorts, null, null,
            MasterConnectionKind.Ethernet);

    /// <summary>Vendor id ("LF") and vendor name the Lift master reports in its REST identification.</summary>
    public const string LiftVendorId = "4C46";
    public const string LiftVendorName = "Lift";

    /// <summary>
    ///     Any Ethernet IO-Link master that implements the IO-Link JSON Integration REST API (<c>/iolink/v2</c>, plain
    ///     spec, no authentication). Up to 8 ports; the master reports its real port count. Connection = "ip" or
    ///     "ip:httpPort".
    /// </summary>
    public static readonly MasterTypeInfo JsonIntegration =
        new("JsonIntegration", "IO-Link Master (JSON Integration REST API)", 8, null, null,
            MasterConnectionKind.Ethernet);

    /// <summary>
    ///     CANopen devices on an Ixxat CAN adapter (USB-to-CAN, USB-to-CAN FD). One "port" per CANopen node-ID
    ///     (1..127); the adapter is found by the Ixxat VCI driver, not as a COM port.
    /// </summary>
    public static readonly MasterTypeInfo IxxatCanOpen =
        new("IxxatCanOpen", "Ixxat USB-to-CAN (CANopen)", CanOpenMaster.MaxNodeId + 1, null, null,
            MasterConnectionKind.Can);

    /// <summary>USB vendor id of Ixxat / HMS adapters (hex, upper case).</summary>
    public const string IxxatUsbVendorId = "08D8";

    public static IReadOnlyList<MasterTypeInfo> All { get; } = [TmgUsbV2, ComtrolEthernet, LiftEthernet, JsonIntegration, IxxatCanOpen];

    public static MasterTypeInfo? Find(string? key) =>
        All.FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Master type whose USB ids match, or null.</summary>
    public static MasterTypeInfo? FindByUsbId(string? vendorId, string? productId) =>
        All.FirstOrDefault(t =>
            t.UsbVendorId != null &&
            string.Equals(t.UsbVendorId, vendorId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(t.UsbProductId, productId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Creates the HAL of a CANopen master type.</summary>
    public static ICanOpenMasterHAL CreateCanOpenHal(MasterTypeInfo type) => type.Key switch
    {
        "IxxatCanOpen" => new CanOpenMaster { ProcessDataReadDelayMs = 20 },
        _ => throw new NotSupportedException($"Master type '{type.Key}' is not a CANopen master.")
    };

    /// <summary>Creates the HAL for an IO-Link master type.</summary>
    public static IMasterHAL CreateHal(MasterTypeInfo type) => type.Key switch
    {
        "TmgUsbV2" => new TmgMaster2 { ProcessDataReadDelayMs = 50 },
        "ComtrolEthernet" => new ComtrolMaster(type.PortCount) { ProcessDataReadDelayMs = 50 },
        "LiftEthernet" => new LiftEthernetMaster(null, type.PortCount) { ProcessDataReadDelayMs = 50 },
        "JsonIntegration" => new JsonIntegrationMaster(JsonIntegrationProfile.Default) { ProcessDataReadDelayMs = 50 },
        _ => throw new NotSupportedException($"Master type '{type.Key}' is not supported.")
    };
}
