using OneDevice.Framework.Libs.Validator;
using OneDevice.Master.IoLink.Products;
using OneDevice.Master.IoLink.Products.Comtrol;

namespace OneDevice.Agent.Core.Masters;

/// <summary>How a master is connected to this PC.</summary>
public enum MasterConnectionKind
{
    /// <summary>USB, seen as a COM port. Connection = "COM3".</summary>
    Usb,

    /// <summary>Ethernet. Connection = IP address, optionally with the OPC UA port ("192.168.1.10:4840").</summary>
    Ethernet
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

    /// <summary>
    ///     How often the communication state of the ports is read. An Ethernet master answers every read with HTTP
    ///     requests, so it is asked less often than a USB master.
    /// </summary>
    public TimeSpan StatusPollInterval => IsEthernet ? TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(200);

    /// <summary>Validates <see cref="Configuration.MasterConfiguration.Connection" /> for this kind of master.</summary>
    public IValidator CreateConnectionValidator() =>
        IsEthernet ? new IpAddressValidator() : new ComportValidator();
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

    public static IReadOnlyList<MasterTypeInfo> All { get; } = [TmgUsbV2, ComtrolEthernet];

    public static MasterTypeInfo? Find(string? key) =>
        All.FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Master type whose USB ids match, or null.</summary>
    public static MasterTypeInfo? FindByUsbId(string? vendorId, string? productId) =>
        All.FirstOrDefault(t =>
            t.UsbVendorId != null &&
            string.Equals(t.UsbVendorId, vendorId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(t.UsbProductId, productId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Creates the HAL for a master type.</summary>
    public static IMasterHAL CreateHal(MasterTypeInfo type) => type.Key switch
    {
        "TmgUsbV2" => new TmgMaster2 { ProcessDataReadDelayMs = 50 },
        "ComtrolEthernet" => new ComtrolMaster(type.PortCount) { ProcessDataReadDelayMs = 50 },
        _ => throw new NotSupportedException($"Master type '{type.Key}' is not supported.")
    };
}
