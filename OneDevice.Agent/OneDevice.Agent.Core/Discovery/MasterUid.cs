using System.Text.RegularExpressions;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Agent.Core.Masters;

namespace OneDevice.Agent.Core.Discovery;

/// <summary>
///     The UID of a master, the same on every PC: vendor id, product id and the serial number stored in the master.
///     USB masters: USB VID / PID / USB serial number. Ethernet masters: EtherNet/IP vendor id / product code / the
///     serial number the master reports. The cloud id ("usb-2843-0201-1392765243", "eth-0039-0176-9708-003047") is
///     DPS registration id and IoT Hub device id.
/// </summary>
public sealed partial record MasterUid(MasterConnectionKind Kind, string VendorId, string ProductId, string SerialNumber)
{
    /// <summary>"usb" / "ethernet" / "can", as the website's registration API names the connection.</summary>
    public string ConnectionName => Kind switch
    {
        MasterConnectionKind.Ethernet => "ethernet",
        MasterConnectionKind.Can => "can",
        _ => "usb"
    };

    /// <summary>"usb-…", "eth-…" or "can-…" (CAN adapter: its USB ids and serial number).</summary>
    public string ToMasterId() =>
        $"{Prefix(Kind)}-{VendorId.ToLowerInvariant()}-{ProductId.ToLowerInvariant()}-{SerialNumber.ToLowerInvariant()}";

    private static string Prefix(MasterConnectionKind kind) => kind switch
    {
        MasterConnectionKind.Ethernet => "eth",
        MasterConnectionKind.Can => "can",
        _ => "usb"
    };

    /// <summary>Reads a cloud id back (serial number in lower case, ids in upper case).</summary>
    public static MasterUid? Parse(string? masterId)
    {
        var match = MasterIdRegex().Match(masterId ?? "");
        if (!match.Success) return null;
        var kind = match.Groups["kind"].Value.ToLowerInvariant() switch
        {
            "eth" => MasterConnectionKind.Ethernet,
            "can" => MasterConnectionKind.Can,
            _ => MasterConnectionKind.Usb
        };
        return new MasterUid(kind,
            match.Groups["vid"].Value.ToUpperInvariant(), match.Groups["pid"].Value.ToUpperInvariant(),
            match.Groups["serial"].Value);
    }

    /// <summary>The UID stored for a master, null when it has none (yet).</summary>
    /// <remarks>A CAN adapter is a USB device: its identity is stored in the Usb* fields.</remarks>
    public static MasterUid? Of(MasterConfiguration master) =>
        MasterCatalog.Find(master.MasterType)?.ConnectionKind switch
        {
            MasterConnectionKind.Ethernet => Create(MasterConnectionKind.Ethernet, master.NetworkVendorId,
                master.NetworkProductId, master.NetworkSerialNumber),
            MasterConnectionKind.Can => Create(MasterConnectionKind.Can, master.UsbVendorId, master.UsbProductId,
                master.UsbSerialNumber),
            _ => Create(MasterConnectionKind.Usb, master.UsbVendorId, master.UsbProductId, master.UsbSerialNumber)
        };

    /// <summary>A UID when all three parts are known, otherwise null.</summary>
    public static MasterUid? Create(MasterConnectionKind kind, string? vendorId, string? productId, string? serialNumber) =>
        string.IsNullOrEmpty(vendorId) || string.IsNullOrEmpty(productId) || string.IsNullOrEmpty(serialNumber)
            ? null
            : new MasterUid(kind, vendorId, productId, serialNumber);

    /// <summary>Same master (ids and serial number compared without case).</summary>
    public bool SameAs(MasterUid other) =>
        Kind == other.Kind && string.Equals(VendorId, other.VendorId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(ProductId, other.ProductId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(SerialNumber, other.SerialNumber, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("^(?<kind>usb|eth|can)-(?<vid>[0-9a-f]{4})-(?<pid>[0-9a-f]{4})-(?<serial>[a-z0-9._-]{1,64})$",
        RegexOptions.IgnoreCase)]
    private static partial Regex MasterIdRegex();
}
