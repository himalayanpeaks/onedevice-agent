using System.Buffers.Binary;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OneDevice.Master.IoLink.Products.Comtrol;
using OneDevice.Agent.Core.Masters;

namespace OneDevice.Agent.Core.Discovery;

/// <summary>An IO-Link master found on the network.</summary>
/// <param name="Address">IP address, e.g. "169.254.8.1".</param>
/// <param name="MacAddress">"00-0D-81-12-A8-D8", when the PC's neighbour (ARP) table has it.</param>
/// <param name="VendorName">e.g. "Comtrol (Pepperl+Fuchs Comtrol)".</param>
/// <param name="ProductName">e.g. "ICE2-8IOL-G65L-V1D".</param>
/// <param name="SerialNumber">Serial number the master reports, e.g. "9708-003047": the master's UID.</param>
/// <param name="FirmwareRevision">e.g. "EtherNet/IP 1.6.54".</param>
/// <param name="PortCount">Number of IO-Link ports the master reports, if it does.</param>
/// <param name="MasterType">Recognised master model, or null for an IO-Link master we do not support.</param>
/// <param name="VendorId">EtherNet/IP vendor id (hex), e.g. "0039"; null when the master does not speak EtherNet/IP.</param>
/// <param name="ProductId">EtherNet/IP product code (hex), e.g. "0176".</param>
public sealed record NetworkMasterInfo(
    string Address,
    string? MacAddress,
    string? VendorName,
    string? ProductName,
    string? SerialNumber,
    string? FirmwareRevision,
    int? PortCount,
    MasterTypeInfo? MasterType,
    string? VendorId = null,
    string? ProductId = null)
{
    /// <summary>"Comtrol (Pepperl+Fuchs Comtrol) ICE2-8IOL-G65L-V1D" or the address when the master reports no names.</summary>
    public string Description =>
        $"{VendorName} {ProductName}".Trim() is { Length: > 0 } name ? name : Address;

    /// <summary>The master's UID (cloud id "eth-…"), null when vendor id, product id or serial number is unknown.</summary>
    public MasterUid? Uid => MasterUid.Create(MasterConnectionKind.Ethernet, VendorId, ProductId, SerialNumber);
}

public interface INetworkMasterScanner
{
    /// <summary>Searches the local networks for IO-Link masters (takes a few seconds).</summary>
    Task<IReadOnlyList<NetworkMasterInfo>> ScanAsync(CancellationToken ct = default);

    /// <summary>Asks the device at <paramref name="address" /> ("ip" or "ip:port") who it is; null when nothing answers.</summary>
    Task<NetworkMasterInfo?> IdentifyAsync(string address, CancellationToken ct = default);
}

/// <summary>
///     Finds Ethernet IO-Link masters:
///     <list type="bullet">
///         <item>
///             EtherNet/IP "ListIdentity" broadcast on every adapter: finds masters without knowing their address, also
///             on a cable with link-local 169.254.x.x addresses.
///         </item>
///         <item>Every host of the PC's own subnets (at most a /24 per adapter) with the OPC UA or HTTP port open.</item>
///         <item>Every neighbour with a Comtrol MAC address.</item>
///     </list>
///     Each candidate is identified over OPC UA (Comtrol model: serial number, model, manufacturer) or the IO-Link JSON
///     REST API (<c>/iolink/v2</c>, then <c>/iolink/v1/masters/1/identification</c>).
/// </summary>
/// <remarks>
///     A master in a different subnet than every PC adapter cannot be reached (only, with luck, seen by its
///     ListIdentity answer); give the PC an address in the master's subnet.
/// </remarks>
public sealed class NetworkMasterScanner : INetworkMasterScanner, IDisposable
{
    /// <summary>IEEE OUI of Comtrol Corporation.</summary>
    internal const string ComtrolOui = "00-C0-4E";

    internal const int EtherNetIpPort = 44818;
    private const int OpcUaPort = 4840;
    private const int RestPort = 80;

    /// <summary>Base path of the JSON Integration default profile (the spec's default).</summary>
    internal const string JsonIntegrationBasePath = "/iolink/v2";

    private static readonly string[] RestBasePaths = [JsonIntegrationBasePath, "/iolink/v1"];
    private const int MaxParallelProbes = 64;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan IdentifyConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(3);
    // Devices answer a broadcast ListIdentity after a random delay of up to 2 s (EtherNet/IP encapsulation).
    private static readonly TimeSpan ListIdentityWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan OpcUaIdentifyTimeout = TimeSpan.FromSeconds(5);
    private const int OpcUaAttempts = 2;

    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly Func<string, ComtrolMasterIdentity?> _opcUaIdentify;

    // One OPC UA identification at a time: they are quick (~0.2 s) and the OPC UA stack dislikes parallel setups.
    private readonly SemaphoreSlim _opcUaGate = new(1, 1);

    /// <param name="opcUaIdentify">Reads a master's identity over OPC UA (tests replace it).</param>
    public NetworkMasterScanner(ILogger<NetworkMasterScanner>? logger = null,
        Func<string, ComtrolMasterIdentity?>? opcUaIdentify = null)
    {
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _opcUaIdentify = opcUaIdentify ?? (address => ComtrolMaster.Identify(address, OpcUaIdentifyTimeout));
        _http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(1), UseProxy = false })
            { Timeout = RequestTimeout };
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public async Task<IReadOnlyList<NetworkMasterInfo>> ScanAsync(CancellationToken ct = default)
    {
        var adapters = LocalSubnets().ToList();

        // 1. EtherNet/IP: masters announce themselves with vendor id, product code and address.
        var identities = await ListIdentityAsync(adapters.Select(a => a.Address), null, ct).ConfigureAwait(false);

        // 2. Hosts of the PC's subnets with the OPC UA or HTTP port open, and neighbours with a Comtrol MAC.
        var candidates = new HashSet<IPAddress>(identities.Keys);
        foreach (var (ip, mac) in ReadNeighbours())
            if (IsComtrolMac(mac))
                candidates.Add(ip);
        var swept = SubnetHosts(adapters).Where(ip => !candidates.Contains(ip)).ToList();
        _logger.LogInformation("Network scan: {Answered} EtherNet/IP answer(s), probing {Count} more addresses",
            identities.Count, swept.Count);

        using var gate = new SemaphoreSlim(MaxParallelProbes);
        var found = new List<NetworkMasterInfo>();

        async Task IdentifyAllAsync(IEnumerable<IPAddress> hosts) =>
            await Task.WhenAll(hosts.Select(async ip =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var info = await IdentifyAsync(ip.ToString(), identities.GetValueOrDefault(ip), ct).ConfigureAwait(false);
                    if (info != null)
                        lock (found) found.Add(info);
                }
                finally
                {
                    gate.Release();
                }
            })).ConfigureAwait(false);

        // 3. Identify the masters that announced themselves before sweeping: while hundreds of connection attempts to
        //    absent hosts are pending, Windows holds back new connections (also to the masters) for seconds, and the
        //    OPC UA identification would time out.
        await IdentifyAllAsync(candidates).ConfigureAwait(false);

        var open = new List<IPAddress>();
        await Task.WhenAll(swept.Select(async ip =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (await IsPortOpenAsync(ip, OpcUaPort, ct).ConfigureAwait(false) ||
                    await IsPortOpenAsync(ip, RestPort, ct).ConfigureAwait(false))
                    lock (open) open.Add(ip);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);

        // 4. Identify the hosts the sweep found (their ports answered, so the sweep is over for them).
        await IdentifyAllAsync(open).ConfigureAwait(false);

        // MAC addresses are known now: the probes filled the neighbour table.
        var macs = ReadNeighbours();
        var result = found
            .Select(m => m.MacAddress != null ? m : m with { MacAddress = MacOf(macs, m.Address) })
            .OrderBy(m => m.MasterType == null)
            .ThenBy(m => ToUInt32(IPAddress.Parse(m.Address)))
            .ToList();
        _logger.LogInformation("Network scan: {Count} IO-Link master(s) found", result.Count);
        return result;
    }

    public async Task<NetworkMasterInfo?> IdentifyAsync(string address, CancellationToken ct = default)
    {
        var host = HostOf(address);
        if (host == null) return null;
        var ip = IPAddress.Parse(host);
        var identities = await ListIdentityAsync(LocalSubnets().Select(a => a.Address), ip, ct).ConfigureAwait(false);
        return await IdentifyAsync(address, identities.GetValueOrDefault(ip), ct).ConfigureAwait(false);
    }

    private async Task<NetworkMasterInfo?> IdentifyAsync(string address, EtherNetIpIdentity? eip, CancellationToken ct)
    {
        var host = HostOf(address)!;
        var mac = MacOf(ReadNeighbours(), host);

        // OPC UA first (Comtrol model), keeping a port given with the address.
        var opcUaAddress = address.Contains(':') ? address.Trim() : $"{host}:{OpcUaPort}";
        var opcUaPort = int.Parse(opcUaAddress[(opcUaAddress.LastIndexOf(':') + 1)..]);
        // Generous timeout: the first connection after a quiet period waits for the address resolution (ARP), and
        // Windows repeats a lost connection request only after 3 s.
        // Two attempts: right after a scan the first connection to a master can get no answer for seconds (seen on a
        // directly cabled master); the master then counted as "EtherNet/IP only", without serial number and type.
        for (var attempt = 1; attempt <= OpcUaAttempts; attempt++)
        {
            if (!await IsPortOpenAsync(IPAddress.Parse(host), opcUaPort, ct, IdentifyConnectTimeout).ConfigureAwait(false))
                continue;
            await _opcUaGate.WaitAsync(ct).ConfigureAwait(false);
            ComtrolMasterIdentity? opcUa;
            try
            {
                opcUa = await Task.Run(() => _opcUaIdentify(opcUaAddress), ct).ConfigureAwait(false);
            }
            finally
            {
                _opcUaGate.Release();
            }
            if (opcUa != null) return FromOpcUa(host, opcUa, eip, mac);
            if (attempt < OpcUaAttempts)
                _logger.LogInformation("{Address} did not answer over OPC UA, asking again", opcUaAddress);
        }

        // IO-Link JSON Integration REST API: the spec's base path v2 first, then v1 (older firmware).
        foreach (var basePath in RestBasePaths)
        {
            var identification = await GetJsonAsync($"http://{host}:{RestPort}{basePath}/masters/1/identification", ct)
                .ConfigureAwait(false);
            if (identification is not JsonObject) continue;
            var capabilities = await GetJsonAsync($"http://{host}:{RestPort}{basePath}/masters/1/capabilities", ct)
                .ConfigureAwait(false);
            // EtherNet/IP ids when the master announced itself, otherwise the ids of its REST identification (Lift).
            var parsed = Parse(host, identification, capabilities, mac, basePath);
            return parsed with
            {
                VendorId = eip?.VendorIdHex ?? parsed.VendorId, ProductId = eip?.ProductCodeHex ?? parsed.ProductId
            };
        }

        // Answered ListIdentity only: listed (so the user sees it), but without serial number and type. Its UID is
        // only known once it answers over OPC UA, so the cloud id never depends on which interface answered.
        return eip == null
            ? null
            : new NetworkMasterInfo(host, mac, null, eip.ProductName, null, eip.Revision, null, null, eip.VendorIdHex,
                eip.ProductCodeHex);
    }

    /// <summary>Master info from the OPC UA identity (and the EtherNet/IP ids, when the master answered ListIdentity).</summary>
    internal static NetworkMasterInfo FromOpcUa(string address, ComtrolMasterIdentity opcUa, EtherNetIpIdentity? eip,
        string? mac)
    {
        var isComtrol = opcUa.Manufacturer?.Contains("comtrol", StringComparison.OrdinalIgnoreCase) == true ||
                        IsComtrolMac(mac);
        return new NetworkMasterInfo(address, mac, opcUa.Manufacturer, opcUa.Model ?? eip?.ProductName,
            opcUa.SerialNumber ?? eip?.SerialNumberHex, opcUa.Version ?? eip?.Revision,
            opcUa.PortCount > 0 ? opcUa.PortCount : null, isComtrol ? MasterCatalog.ComtrolEthernet : null,
            eip?.VendorIdHex, eip?.ProductCodeHex);
    }

    /// <summary>Builds the master info from the REST identification (and capabilities) answer.</summary>
    /// <param name="basePath">
    ///     Base path that answered. A master that is neither Comtrol nor Lift and answers on
    ///     <see cref="JsonIntegrationBasePath" /> is driven as <see cref="MasterCatalog.JsonIntegration" />; on another path
    ///     it stays unsupported (the JSON Integration master's default profile uses <c>/iolink/v2</c>).
    /// </param>
    internal static NetworkMasterInfo Parse(string address, JsonNode identification, JsonNode? capabilities, string? mac,
        string basePath = "/iolink/v1")
    {
        var vendor = Text(identification["vendorName"]);
        var product = Text(identification["productName"]) ?? Text(identification["masterType"]);
        var serial = Text(identification["serialNumber"]);
        var firmware = Text(identification["firmwareRevision"]) ?? Text(identification["softwareRevision"]);
        var ports = PortCountOf(capabilities) ?? PortCountOf(identification);
        // Vendor / product id (4 hex digits) when the master reports them over REST (the Lift master does).
        var vendorId = HexId(identification["vendorId"]);
        var productId = HexId(identification["productId"]);
        var isComtrol = vendor?.Contains("comtrol", StringComparison.OrdinalIgnoreCase) == true || IsComtrolMac(mac);
        var isLift = string.Equals(vendorId, MasterCatalog.LiftVendorId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(vendor, MasterCatalog.LiftVendorName, StringComparison.OrdinalIgnoreCase);
        var type = isComtrol ? MasterCatalog.ComtrolEthernet
            : isLift ? MasterCatalog.LiftEthernet
            : basePath == JsonIntegrationBasePath ? MasterCatalog.JsonIntegration
            : null;
        return new NetworkMasterInfo(address, mac, vendor, product, serial, firmware, ports, type, vendorId, productId);
    }

    private static int? PortCountOf(JsonNode? node) =>
        int.TryParse(node?["numberOfPorts"]?.ToString(), out var n) && n > 0 ? n : null;

    /// <summary>
    ///     A 4-digit hex id in upper case ("4C46"): a string of 4 hex digits (Lift) or a number 0..65535 (the spec's
    ///     integer vendorId); null otherwise.
    /// </summary>
    private static string? HexId(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.Number
            ? value.TryGetValue(out int n) && n is >= 0 and <= 0xFFFF ? n.ToString("X4") : null
            : Text(node) is { Length: 4 } s && s.All(Uri.IsHexDigit) ? s.ToUpperInvariant() : null;

    // ---------------------------------------------------------------- EtherNet/IP ListIdentity

    /// <summary>Identity item of an EtherNet/IP ListIdentity answer.</summary>
    internal sealed record EtherNetIpIdentity(IPAddress Address, ushort VendorId, ushort DeviceType, ushort ProductCode,
        string Revision, uint SerialNumber, string ProductName)
    {
        public string VendorIdHex => VendorId.ToString("X4");
        public string ProductCodeHex => ProductCode.ToString("X4");
        public string SerialNumberHex => SerialNumber.ToString("X8");
    }

    /// <summary>ListIdentity request: encapsulation header with command 0x0063, everything else 0.</summary>
    internal static readonly byte[] ListIdentityRequest =
        [0x63, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>Parses a ListIdentity answer; null when it is none.</summary>
    internal static EtherNetIpIdentity? ParseListIdentity(ReadOnlySpan<byte> reply, IPAddress sender)
    {
        // Encapsulation header (24) + item count (2) + item type 0x000C (2) + length (2) + version (2) + socket
        // address (16) + vendor (2) + device type (2) + product code (2) + revision (2) + status (2) + serial (4) +
        // product name (1 + n).
        if (reply.Length < 63 || BinaryPrimitives.ReadUInt16LittleEndian(reply) != 0x0063 ||
            BinaryPrimitives.ReadUInt16LittleEndian(reply[26..]) != 0x000C)
            return null;
        var address = new IPAddress(reply.Slice(36, 4));
        if (address.Equals(IPAddress.Any)) address = sender;
        var nameLength = reply[62];
        var name = reply.Length >= 63 + nameLength ? Encoding.ASCII.GetString(reply.Slice(63, nameLength)) : "";
        return new EtherNetIpIdentity(address,
            BinaryPrimitives.ReadUInt16LittleEndian(reply[48..]),
            BinaryPrimitives.ReadUInt16LittleEndian(reply[50..]),
            BinaryPrimitives.ReadUInt16LittleEndian(reply[52..]),
            $"{reply[54]}.{reply[55]}",
            BinaryPrimitives.ReadUInt32LittleEndian(reply[58..]),
            name.Trim());
    }

    /// <summary>
    ///     Sends ListIdentity from every local address (as broadcast, or to <paramref name="target" /> only) and collects
    ///     the answers.
    /// </summary>
    private async Task<Dictionary<IPAddress, EtherNetIpIdentity>> ListIdentityAsync(IEnumerable<IPAddress> localAddresses,
        IPAddress? target, CancellationToken ct)
    {
        var result = new Dictionary<IPAddress, EtherNetIpIdentity>();
        await Task.WhenAll(localAddresses.Distinct().Select(async local =>
        {
            try
            {
                using var udp = new UdpClient(new IPEndPoint(local, 0)) { EnableBroadcast = true };
                await udp.SendAsync(ListIdentityRequest, new IPEndPoint(target ?? IPAddress.Broadcast, EtherNetIpPort), ct)
                    .ConfigureAwait(false);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(ListIdentityWait);
                while (true)
                {
                    var answer = await udp.ReceiveAsync(wait.Token).ConfigureAwait(false);
                    if (ParseListIdentity(answer.Buffer, answer.RemoteEndPoint.Address) is { } identity)
                        lock (result) result[answer.RemoteEndPoint.Address] = identity;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // waited long enough
            }
            catch (SocketException ex)
            {
                _logger.LogDebug("ListIdentity from {Local}: {Error}", local, ex.Message);
            }
        })).ConfigureAwait(false);
        return result;
    }

    // ---------------------------------------------------------------- helpers

    internal static bool IsComtrolMac(string? mac) =>
        mac != null && NormalizeMac(mac).StartsWith(ComtrolOui, StringComparison.OrdinalIgnoreCase);

    /// <summary>"192.168.1.10:4840" → "192.168.1.10"; null when it is not an IPv4 address.</summary>
    internal static string? HostOf(string address)
    {
        var host = address.Trim();
        var colon = host.IndexOf(':');
        if (colon > 0) host = host[..colon];
        return IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork ? ip.ToString() : null;
    }

    /// <summary>
    ///     All host addresses of the subnets, without network/broadcast address and without the PC's own addresses.
    ///     Subnets larger than /24 are narrowed to the /24 around the PC's address; link-local 169.254/16 is skipped
    ///     (65 534 hosts; masters there answer ListIdentity).
    /// </summary>
    internal static IEnumerable<IPAddress> SubnetHosts(IEnumerable<(IPAddress Address, int PrefixLength)> subnets)
    {
        var list = subnets.ToList();
        var own = list.Select(s => s.Address).ToHashSet();
        foreach (var (address, prefixLength) in list)
        {
            var bytes = address.GetAddressBytes();
            if (bytes[0] == 169 && bytes[1] == 254) continue;
            var prefix = Math.Clamp(prefixLength, 24, 30);
            var mask = uint.MaxValue << (32 - prefix);
            var network = ToUInt32(address) & mask;
            var broadcast = network | ~mask;
            for (var host = network + 1; host < broadcast; host++)
            {
                var candidate = new IPAddress([(byte)(host >> 24), (byte)(host >> 16), (byte)(host >> 8), (byte)host]);
                if (!own.Contains(candidate)) yield return candidate;
            }
        }
    }

    private static uint ToUInt32(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return (uint)b[0] << 24 | (uint)b[1] << 16 | (uint)b[2] << 8 | b[3];
    }

    private static string NormalizeMac(string mac) => mac.Trim().Replace(':', '-').ToUpperInvariant();

    private static string? Text(JsonNode? node) =>
        node is JsonValue && node.ToString() is { Length: > 0 } s ? s.Trim() : null;

    private static string? MacOf(IReadOnlyList<(IPAddress Ip, string Mac)> neighbours, string address) =>
        neighbours.Where(n => n.Ip.ToString() == address).Select(n => n.Mac).FirstOrDefault();

    private async Task<JsonNode?> GetJsonAsync(string url, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug("GET {Url}: {Error}", url, ex.Message);
            return null;
        }
    }

    private static async Task<bool> IsPortOpenAsync(IPAddress ip, int port, CancellationToken ct, TimeSpan? wait = null)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(wait ?? ConnectTimeout);
        try
        {
            await socket.ConnectAsync(ip, port, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>IPv4 addresses of the adapters that are up (physical adapters; Hyper-V switches are skipped).</summary>
    private static IEnumerable<(IPAddress Address, int PrefixLength)> LocalSubnets() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                        n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) &&
                        !n.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase))
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
            .Select(a => (a.Address, a.PrefixLength));

    /// <summary>The PC's IPv4 neighbour (ARP) table: address and MAC ("00-C0-4E-…").</summary>
    private IReadOnlyList<(IPAddress Ip, string Mac)> ReadNeighbours()
    {
        var result = new List<(IPAddress, string)>();
        try
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope(@"root\StandardCimv2"),
                new ObjectQuery("SELECT IPAddress, LinkLayerAddress FROM MSFT_NetNeighbor WHERE AddressFamily = 2"));
            foreach (var entry in searcher.Get().Cast<ManagementObject>())
                if (IPAddress.TryParse(entry["IPAddress"] as string, out var ip) &&
                    entry["LinkLayerAddress"] is string { Length: 17 } mac && mac != "00-00-00-00-00-00" &&
                    mac != "FF-FF-FF-FF-FF-FF")
                    result.Add((ip, NormalizeMac(mac)));
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Neighbour table could not be read: {Error}", ex.Message);
        }

        return result;
    }

    public void Dispose()
    {
        _http.Dispose();
        _opcUaGate.Dispose();
    }
}
