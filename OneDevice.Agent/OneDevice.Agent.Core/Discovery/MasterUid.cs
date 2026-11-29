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
    /// <summary>"usb" / "ethernet", as the website's registration API names the connection.</summary>
    public string ConnectionName => Kind == MasterConnectionKind.Ethernet ? "ethernet" : "usb";

    public string ToMasterId() =>
        $"{(Kind == MasterConnectionKind.Ethernet ? "eth" : "usb")}-{VendorId.ToLowerInvariant()}-" +
        $"{ProductId.ToLowerInvariant()}-{SerialNumber.ToLowerInvariant()}";

    /// <summary>Reads a cloud id back (serial number in lower case, ids in upper case).</summary>
    public static MasterUid? Parse(string? masterId)
    {
        var match = MasterIdRegex().Match(masterId ?? "");
        if (!match.Success) return null;
        return new MasterUid(match.Groups["kind"].Value == "eth" ? MasterConnectionKind.Ethernet : MasterConnectionKind.Usb,
            match.Groups["vid"].Value.ToUpperInvariant(), match.Groups["pid"].Value.ToUpperInvariant(),
            match.Groups["serial"].Value);
    }

    /// <summary>The UID stored for a master, null when it has none (yet).</summary>
    public static MasterUid? Of(MasterConfiguration master) =>
        MasterCatalog.Find(master.MasterType)?.IsEthernet == true
            ? Create(MasterConnectionKind.Ethernet, master.NetworkVendorId, master.NetworkProductId, master.NetworkSerialNumber)
            : Create(MasterConnectionKind.Usb, master.UsbVendorId, master.UsbProductId, master.UsbSerialNumber);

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

    [GeneratedRegex("^(?<kind>usb|eth)-(?<vid>[0-9a-f]{4})-(?<pid>[0-9a-f]{4})-(?<serial>[a-z0-9._-]{1,64})$",
        RegexOptions.IgnoreCase)]
    private static partial Regex MasterIdRegex();
}
