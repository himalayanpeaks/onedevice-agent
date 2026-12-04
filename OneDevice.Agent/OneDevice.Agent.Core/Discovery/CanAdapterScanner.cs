using System.Management;
using System.Text.RegularExpressions;
using OneDevice.Agent.Core.Masters;
using OneDevice.Master.CanOpen.Products;

namespace OneDevice.Agent.Core.Discovery;

/// <summary>A CAN adapter plugged into this PC.</summary>
/// <param name="HardwareId">Unique hardware ID from the driver, e.g. "HW733508": the adapter part of the connection.</param>
/// <param name="Description">e.g. "USB-to-CAN FD compact".</param>
/// <param name="UsbVendorId">USB vendor id (hex, upper case), e.g. "08D8"; null when not found in the USB device list.</param>
/// <param name="UsbProductId">USB product id, e.g. "0014".</param>
/// <param name="UsbSerialNumber">USB serial number (the instance id), e.g. "HW733508".</param>
public sealed record CanAdapter(
    string HardwareId,
    string Description,
    string? UsbVendorId,
    string? UsbProductId,
    string? UsbSerialNumber,
    MasterTypeInfo MasterType,
    string? HardwareVersion = null,
    string? DriverVersion = null)
{
    /// <summary>The adapter's UID (cloud id "can-08d8-0014-hw733508"), null when the USB ids are unknown.</summary>
    public MasterUid? Uid => MasterUid.Create(MasterConnectionKind.Can, UsbVendorId, UsbProductId, UsbSerialNumber);
}

/// <summary>Finds CAN adapters (not COM ports: they have their own driver).</summary>
public interface ICanAdapterScanner
{
    IReadOnlyList<CanAdapter> Scan();

    /// <summary>
    ///     Node-IDs that answer on the adapter's bus (read-only: SDO read of 0x1018 sub 1 per node-ID, ~7 s). Throws when
    ///     the adapter cannot be opened.
    /// </summary>
    Task<IReadOnlyList<int>> ScanNodesAsync(string connection, CancellationToken ct = default);
}

/// <summary>Ixxat adapters from the VCI driver, with their USB ids from the Windows device list (WMI).</summary>
public sealed partial class IxxatAdapterScanner : ICanAdapterScanner
{
    public IReadOnlyList<CanAdapter> Scan()
    {
        var adapters = IxxatCanBus.ListAdapters();
        if (adapters.Count == 0) return [];
        var usb = UsbDevices();
        return adapters.Select(a =>
        {
            var match = usb.FirstOrDefault(u => string.Equals(u.Serial, a.HardwareId, StringComparison.OrdinalIgnoreCase));
            return new CanAdapter(a.HardwareId, a.Description, match.Vid ?? MasterCatalog.IxxatUsbVendorId,
                match.Pid, match.Serial ?? a.HardwareId, MasterCatalog.IxxatCanOpen, a.HardwareVersion, a.DriverVersion);
        }).ToList();
    }

    public async Task<IReadOnlyList<int>> ScanNodesAsync(string connection, CancellationToken ct = default)
    {
        if (!CanConnection.TryParse(connection, out _))
            throw new ArgumentException($"'{connection}' is not a CAN connection (e.g. HW733508@250k).");
        return await Task.Run(() =>
        {
            using var master = new CanOpenMaster();
            var opened = master.Open(connection, new CanConnectionValidator());
            if (opened != OneDevice.Module.Definition.ConnectionError.NoError)
                throw new InvalidOperationException($"The CAN adapter could not be opened ({connection}).");
            return master.ScanNodes(TimeSpan.FromMilliseconds(50), cancellationToken: ct);
        }, ct).ConfigureAwait(false);
    }

    private static List<(string? Vid, string? Pid, string? Serial)> UsbDevices()
    {
        var result = new List<(string?, string?, string?)>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $@"SELECT PNPDeviceID FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'USB\\VID_{MasterCatalog.IxxatUsbVendorId}%' AND Present = TRUE");
            foreach (var device in searcher.Get().Cast<ManagementObject>())
                if (ParseUsb(device["PNPDeviceID"] as string) is { } parsed)
                    result.Add(parsed);
        }
        catch (Exception)
        {
            // WMI not available: adapters are listed without USB ids
        }

        return result;
    }

    /// <summary>"USB\VID_08D8&amp;PID_0014\HW733508" → ("08D8", "0014", "HW733508").</summary>
    internal static (string? Vid, string? Pid, string? Serial)? ParseUsb(string? pnpDeviceId)
    {
        var match = UsbId().Match(pnpDeviceId ?? "");
        return match.Success
            ? (match.Groups["vid"].Value.ToUpperInvariant(), match.Groups["pid"].Value.ToUpperInvariant(),
                match.Groups["serial"].Value)
            : null;
    }

    [GeneratedRegex(@"^USB\\VID_(?<vid>[0-9A-Fa-f]{4})&PID_(?<pid>[0-9A-Fa-f]{4})\\(?<serial>[^\\&]+)$")]
    private static partial Regex UsbId();
}
