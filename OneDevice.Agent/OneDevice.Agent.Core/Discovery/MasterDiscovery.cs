using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Agent.Core.Masters;

namespace OneDevice.Agent.Core.Discovery;

/// <summary>A master found by "Scan for masters": plugged in by USB, a CAN adapter, or answering on the network.</summary>
/// <param name="Kind">USB, CAN or Ethernet.</param>
/// <param name="Connection">COM port ("COM3"), CAN adapter with bit rate ("HW733508@250k") or IP address ("169.254.8.1").</param>
/// <param name="Description">What the master calls itself, e.g. "Comtrol (Pepperl+Fuchs Comtrol) ICE2-8IOL-G65L-V1D".</param>
/// <param name="SerialNumber">USB serial number or the serial number the Ethernet master reports, if known.</param>
/// <param name="MasterType">Recognised master model, null for an IO-Link master the agent does not support.</param>
/// <param name="PortCount">IO-Link ports the master reports (Ethernet) or its model has (USB).</param>
/// <param name="MacAddress">Ethernet only, when the PC's neighbour table has it.</param>
/// <param name="FirmwareRevision">Ethernet only, when the master reports it.</param>
/// <param name="Network">Ethernet only: the full answer of the master (with its EtherNet/IP vendor and product id).</param>
public sealed record FoundMaster(
    MasterConnectionKind Kind,
    string Connection,
    string Description,
    string? SerialNumber,
    MasterTypeInfo? MasterType,
    int? PortCount,
    string? MacAddress = null,
    string? FirmwareRevision = null,
    NetworkMasterInfo? Network = null)
{
    public bool IsSupported => MasterType != null;

    public static FoundMaster FromUsb(SerialPortInfo port) =>
        new(MasterConnectionKind.Usb, port.PortName, port.Description, port.UsbSerialNumber, port.MasterType,
            port.MasterType?.PortCount);

    /// <summary>A CAN adapter: Connection is its hardware ID with the default bit rate ("HW733508@250k").</summary>
    public static FoundMaster FromCan(CanAdapter adapter) =>
        new(MasterConnectionKind.Can, $"{adapter.HardwareId}@{OneDevice.Master.CanOpen.Products.CanConnection.DefaultBitrateKbit}k",
            $"Ixxat {adapter.Description}", adapter.UsbSerialNumber ?? adapter.HardwareId, adapter.MasterType, null,
            FirmwareRevision: adapter.HardwareVersion);

    public static FoundMaster FromNetwork(NetworkMasterInfo info) =>
        new(MasterConnectionKind.Ethernet, info.Address, info.Description, info.SerialNumber, info.MasterType,
            info.PortCount, info.MacAddress, info.FirmwareRevision, info);

    /// <summary>
    ///     The configured master this is: same serial number when both are known, otherwise the same COM port or IP
    ///     address. Null when the master is not configured yet.
    /// </summary>
    public MasterConfiguration? ConfiguredAs(IEnumerable<MasterConfiguration> masters)
    {
        var sameKind = masters.Where(m => MasterCatalog.Find(m.MasterType)?.ConnectionKind == Kind).ToList();
        if (!string.IsNullOrEmpty(SerialNumber))
        {
            var bySerial = sameKind.FirstOrDefault(m => string.Equals(SerialOf(m), SerialNumber, StringComparison.OrdinalIgnoreCase));
            if (bySerial != null) return bySerial;
        }

        // A configured master with another serial number at this port / address is a different master.
        return sameKind.FirstOrDefault(m =>
            string.Equals(HostOf(m.Connection), HostOf(Connection), StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(SerialOf(m)) || string.IsNullOrEmpty(SerialNumber)));
    }

    private string? SerialOf(MasterConfiguration master) =>
        Kind == MasterConnectionKind.Ethernet ? master.NetworkSerialNumber : master.UsbSerialNumber;

    // "192.168.1.10:4840" → "192.168.1.10", "HW733508@250k" → "HW733508"; COM ports have neither.
    private static string HostOf(string connection) => connection.Split(':', '@')[0].Trim();
}

/// <summary>
///     "Scan for masters": looks for every kind of master the agent supports at once, USB masters on the COM ports and
///     Ethernet masters on the PC's networks. Keeps the last result so every page shows the same list.
/// </summary>
public sealed class MasterDiscovery(
    ISerialPortScanner serialScanner,
    INetworkMasterScanner networkScanner,
    ILogger<MasterDiscovery>? logger = null,
    ICanAdapterScanner? canScanner = null)
{
    private readonly ILogger _logger = logger ?? NullLogger<MasterDiscovery>.Instance;
    private readonly object _lock = new();
    private Task? _running;
    private volatile bool _scanning;

    /// <summary>Masters found by the last scan (supported ones first), null before the first scan.</summary>
    public IReadOnlyList<FoundMaster>? Found { get; private set; }

    public DateTimeOffset? ScannedAt { get; private set; }

    public bool IsScanning => _scanning;

    /// <summary>Why the USB or network part of the last scan failed, null when both worked.</summary>
    public string? LastError { get; private set; }

    public event EventHandler? Changed;

    /// <summary>Scans USB and network. A scan already running is joined instead of starting another one.</summary>
    public Task ScanAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_scanning && _running != null) return _running;
            _scanning = true;
            _running = RunAsync(ct);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return _running;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        await Task.Yield(); // ScanAsync returns before the (blocking) COM port query starts.
        try
        {
            await ScanBothAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _scanning = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task ScanBothAsync(CancellationToken ct)
    {
        var errors = new List<string>();
        var usb = Task.Run(() => serialScanner.Scan(), ct);
        var can = Task.Run(() => canScanner?.Scan() ?? [], ct);
        var network = networkScanner.ScanAsync(ct);

        var found = new List<FoundMaster>();
        try
        {
            // Only COM ports with a master the agent recognises: every other COM port is not a master.
            found.AddRange((await usb.ConfigureAwait(false)).Where(p => p.MasterType != null).Select(FoundMaster.FromUsb));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Scanning the COM ports failed");
            errors.Add($"USB masters could not be listed: {ex.Message}");
        }

        try
        {
            found.AddRange((await can.ConfigureAwait(false)).Select(FoundMaster.FromCan));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Listing the CAN adapters failed");
            errors.Add($"CAN adapters could not be listed: {ex.Message}");
        }

        try
        {
            found.AddRange((await network.ConfigureAwait(false)).Select(FoundMaster.FromNetwork));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Searching the network for masters failed");
            errors.Add($"The network could not be searched: {ex.Message}");
        }

        Found = found.OrderByDescending(m => m.IsSupported).ThenBy(m => m.Kind).ThenBy(m => m.Connection).ToList();
        ScannedAt = DateTimeOffset.Now;
        LastError = errors.Count > 0 ? string.Join(" ", errors) : null;
        _logger.LogInformation("Scan for masters found {Count} master(s)", Found.Count);
    }
}
