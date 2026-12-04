using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OneDevice.Framework.Libs.Announcer;
using OneDevice.Framework.Libs.Validator;
using OneDevice.Master.CanOpen.Products;
using OneDevice.Agent.Core.Cloud;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Agent.Core.Discovery;
using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Runtime;
using ConnectionError = OneDevice.Module.Definition.ConnectionError;

namespace OneDevice.Agent.Core.UnitTest;

/// <summary>CANopen masters in the agent: catalog, UID, session (node-IDs as ports), cloud contract, discovery.</summary>
public class CanOpenMasterTests
{
    /// <summary>CANopen HAL with simulated nodes: identity, object dictionary, NMT state.</summary>
    internal sealed class FakeCanOpenHal : ICanOpenMasterHAL
    {
        public readonly Dictionary<int, CanOpenIdentity> Identities = new();
        public readonly Dictionary<(int Node, int Index, int Sub), byte[]> Objects = new();
        public readonly HashSet<(int Node, int Index, int Sub)> ReadOnly = [];
        public readonly Dictionary<int, NmtState> States = new();
        public readonly List<(NmtCommand Command, int Node)> Nmt = [];
        public readonly List<int> Selections = [];
        public string? OpenedWith;
        public bool AnnouncerRunning;
        private DataTunnel<CanOpenDataHAL>.DataEventHandler? _handler;
        private int _node = 1;

        public int SensorPortNumber
        {
            get => _node;
            set
            {
                _node = value;
                Selections.Add(value);
            }
        }

        public TimeSpan SdoTimeout { get; set; }
        public int NumberOfChannels => 128;

        public ConnectionError Open(string initString, IValidator validator)
        {
            OpenedWith = initString;
            return validator.Validate(initString) ? ConnectionError.NoError : ConnectionError.InvalidName;
        }

        public ConnectionError Close() => ConnectionError.NoError;
        public void StartProcessDataAnnouncer() => AnnouncerRunning = true;
        public void StopProcessDataAnnouncer() => AnnouncerRunning = false;
        public void AttachToProcessDataEvent(DataTunnel<CanOpenDataHAL>.DataEventHandler handler) => _handler = handler;
        public void Raise(CanOpenDataHAL sample) => _handler?.Invoke(this, sample);

        public SdoResult SdoUpload(ushort index, byte subIndex) =>
            Objects.TryGetValue((_node, index, subIndex), out var data)
                ? SdoResult.Ok(data)
                : SdoResult.Abort(Identities.ContainsKey(_node) ? SdoAbortCodes.ObjectDoesNotExist : SdoAbortCodes.Timeout);

        public SdoResult SdoDownload(ushort index, byte subIndex, byte[] data)
        {
            if (!Identities.ContainsKey(_node)) return SdoResult.Abort(SdoAbortCodes.Timeout);
            if (ReadOnly.Contains((_node, index, subIndex))) return SdoResult.Abort(SdoAbortCodes.ReadOnly);
            Objects[(_node, index, subIndex)] = data;
            return SdoResult.Ok([]);
        }

        public bool SendNmt(NmtCommand command, int nodeId)
        {
            Nmt.Add((command, nodeId));
            return true;
        }

        public NmtState GetNmtState(int nodeId) => States.GetValueOrDefault(nodeId, NmtState.Unknown);
        public DateTime? LastHeartbeat(int nodeId) => States.ContainsKey(nodeId) ? DateTime.UtcNow : null;

        public CanOpenIdentity? ReadIdentity(out SdoResult error)
        {
            error = SdoResult.Abort(SdoAbortCodes.Timeout);
            if (!Identities.TryGetValue(_node, out var identity)) return null;
            error = SdoResult.Ok([]);
            return identity;
        }

        public TpdoMapping CurrentTpdoMapping { get; private set; } = TpdoMapping.None;

        public TpdoMapping ReadTpdoMapping()
        {
            CurrentTpdoMapping = _node == 5
                ? new TpdoMapping([
                    new TpdoInfo(1, 0x185, true, 0xFE, 0, 3,
                        [new PdoMappingEntry(1, 0x6010, 0, 16, 0), new PdoMappingEntry(1, 0x1001, 0, 8, 16)])
                ])
                : TpdoMapping.None;
            return CurrentTpdoMapping;
        }

        public IReadOnlyList<int> ScanNodes(TimeSpan timeoutPerNode, IProgress<int>? progress = null,
            CancellationToken cancellationToken = default) => Identities.Keys.Order().ToList();
    }

    private static readonly CanOpenIdentity Inclinometer =
        new(0x1AB, 0x10203, 0x20001, 12345678, 0x80196, "Inclinometer SI-1000", "1.1", "2.3.4");

    private static MasterConfiguration CanMaster(params int[] nodes) => new()
    {
        Name = "CAN line 1", MasterType = "IxxatCanOpen", Connection = "HW733508@250k", SensorPorts = [.. nodes],
        UsbVendorId = "08D8", UsbProductId = "0014", UsbSerialNumber = "HW733508"
    };

    private static (CanOpenSession Session, FakeCanOpenHal Hal) Session(params int[] nodes)
    {
        var hal = new FakeCanOpenHal();
        hal.Identities[5] = Inclinometer;
        hal.Objects[(5, 0x1017, 0)] = [0xE8, 0x03];
        hal.Objects[(5, 0x1018, 1)] = [0xAB, 0x01, 0, 0];
        hal.ReadOnly.Add((5, 0x1018, 1));
        hal.States[5] = NmtState.Operational;
        var session = new CanOpenSession(CanMaster(nodes.Length == 0 ? [5] : nodes), MasterCatalog.IxxatCanOpen, hal,
            NullLogger.Instance);
        return (session, hal);
    }

    // ---------------------------------------------------------------- catalog, UID

    [Fact]
    public void Catalog_HasTheIxxatCanOpenMaster()
    {
        var type = MasterCatalog.Find("IxxatCanOpen")!;

        Assert.True(type.IsCan);
        Assert.Equal(MasterProtocol.CanOpen, type.Protocol);
        Assert.Equal(MasterConnectionKind.Can, type.ConnectionKind);
        Assert.Equal(128, type.PortCount);
        Assert.IsType<CanConnectionValidator>(type.CreateConnectionValidator());
        Assert.Equal(MasterProtocol.IoLink, MasterCatalog.TmgUsbV2.Protocol);
        Assert.Null(MasterCatalog.FindByUsbId("08D8", "0014")); // not a COM-port master
    }

    [Fact]
    public void Uid_OfACanMaster_IsTheAdaptersUsbIdentity()
    {
        var uid = MasterUid.Of(CanMaster(5))!;

        Assert.Equal(MasterConnectionKind.Can, uid.Kind);
        Assert.Equal("can-08d8-0014-hw733508", uid.ToMasterId());
        Assert.Equal("can", uid.ConnectionName);
        Assert.True(MasterUid.Parse("can-08d8-0014-hw733508")!.SameAs(uid));
    }

    [Fact]
    public void CanMaster_IsNotLookedForAmongComPorts()
    {
        Assert.False(MasterPortResolver.HasUsbIdentity(CanMaster(5)));
    }

    [Fact]
    public void IxxatUsbIds_AreParsedFromThePnpDeviceId()
    {
        Assert.Equal(("08D8", "0014", "HW733508"), IxxatAdapterScanner.ParseUsb(@"USB\VID_08D8&PID_0014\HW733508"));
        Assert.Null(IxxatAdapterScanner.ParseUsb(@"USB\VID_08D8&PID_0014\5&1A2B&0&3"));
    }

    // ---------------------------------------------------------------- validation

    private static AgentRuntime Runtime(out string dir, params MasterConfiguration[] existing)
    {
        dir = Path.Combine(Path.GetTempPath(), "od-can-" + Guid.NewGuid().ToString("N"));
        var store = new ConfigurationStore(Path.Combine(dir, "agent.json"));
        var config = new AgentConfiguration();
        config.Masters.AddRange(existing);
        store.Save(config);
        var runtime = new AgentRuntime(store, NullLoggerFactory.Instance, canOpenHalFactory: _ => new FakeCanOpenHal());
        runtime.StartAsync().GetAwaiter().GetResult();
        return runtime;
    }

    [Theory]
    [InlineData("HW733508@250k", new[] { 5, 12 }, null)]
    [InlineData("", new[] { 5 }, "Please select the CAN adapter.")]
    [InlineData("HW733508@333k", new[] { 5 }, "“HW733508@333k” is not a CAN adapter with bit rate (e.g. HW733508@250k).")]
    [InlineData("HW733508@250k", new int[0], "Please enter at least one CANopen node-ID.")]
    [InlineData("HW733508@250k", new[] { 0 }, "Node-IDs are 1..127.")]
    [InlineData("HW733508@250k", new[] { 128 }, "Node-IDs are 1..127.")]
    public async Task Validate_CanMasters(string connection, int[] nodes, string? error)
    {
        await using var runtime = Runtime(out var dir);
        var master = CanMaster(nodes);
        master.Connection = connection;

        Assert.Equal(error, runtime.Validate(master));
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Validate_RejectsASecondMasterOnTheSameAdapter()
    {
        var first = CanMaster(5);
        first.Enabled = false;
        await using var runtime = Runtime(out var dir, first);
        var second = CanMaster(12);
        second.Connection = "HW733508@500k";

        Assert.Contains("already used by “CAN line 1”", runtime.Validate(second));
        Directory.Delete(dir, true);
    }

    // ---------------------------------------------------------------- session

    [Fact]
    public async Task Connect_OpensTheAdapter_AndStartsTheAnnouncer()
    {
        var (session, hal) = Session();

        Assert.True(await session.ConnectAsync());

        Assert.Equal("HW733508@250k", hal.OpenedWith);
        Assert.True(hal.AnnouncerRunning);
    }

    [Fact]
    public async Task Probe_ReadsIdentityAndMapping_OfEveryNode()
    {
        var (session, hal) = Session(5, 9);
        await session.ConnectAsync();

        var ports = await session.ProbePortsAsync();

        var found = ports.Single(p => p.Port == 5);
        Assert.Equal(PortState.SensorFound, found.State);
        Assert.Equal(0x1AB, found.Sensor!.VendorId);
        Assert.Equal(0x10203, found.Sensor.DeviceId);
        Assert.Equal("Inclinometer SI-1000", found.Sensor.ProductName);
        Assert.Equal("12345678", found.Sensor.SerialNumber);
        Assert.Equal(24, found.Sensor.ProcessDataInBits);
        var missing = ports.Single(p => p.Port == 9);
        Assert.Equal(PortState.Empty, missing.State);
        Assert.Contains("timed out", missing.Error);
        Assert.Equal(5, hal.SensorPortNumber); // the node found first is streamed
    }

    [Fact]
    public async Task Read_IsAnSdoUpload_OfTheNode()
    {
        var (session, _) = Session();
        await session.ConnectAsync();

        var result = await session.ReadAsync(5, 0x1017, 0);

        Assert.True(result.Success);
        Assert.Equal("E803", result.DataHex);
    }

    [Fact]
    public async Task Write_ToAReadOnlyObject_ReportsTheSdoAbortCode()
    {
        var (session, _) = Session();
        await session.ConnectAsync();

        var result = await session.WriteAsync(5, 0x1018, 1, [0xAB, 0x01, 0, 0]);
        var response = ParameterResponse.From(result);

        Assert.False(result.Success);
        Assert.Equal(SdoAbortCodes.ReadOnly, result.AbortCode);
        Assert.Equal(SdoAbortCodes.ReadOnly, response.AbortCode);
        Assert.Equal(0, response.IsduError);
        Assert.Equal("Attempt to write a read only object", response.Error);
    }

    [Fact]
    public async Task ReadAndWrite_OfANodeThatIsNotConfigured_AreRefused()
    {
        var (session, hal) = Session(5);
        await session.ConnectAsync();
        hal.Identities[7] = Inclinometer;

        Assert.Contains("not configured", (await session.ReadAsync(7, 0x1018, 1)).ErrorText);
    }

    [Theory]
    [InlineData(PortMode.Operate, NmtCommand.Start)]
    [InlineData(PortMode.Preoperate, NmtCommand.EnterPreOperational)]
    [InlineData(PortMode.Deactivated, NmtCommand.Stop)]
    public async Task PortMode_SendsTheNmtCommand(PortMode mode, NmtCommand command)
    {
        var (session, hal) = Session();
        await session.ConnectAsync();

        Assert.True((await session.SetPortModeAsync(5, mode)).Success);

        Assert.Equal((command, 5), hal.Nmt.Single());
    }

    [Fact]
    public async Task PortMode_DigitalIo_DoesNotExistOnCanOpen()
    {
        var (session, hal) = Session();
        await session.ConnectAsync();

        Assert.False((await session.SetPortModeAsync(5, PortMode.DigitalInput)).Success);
        Assert.Empty(hal.Nmt);
    }

    [Fact]
    public void PortMode_FollowsTheNmtState()
    {
        var (session, hal) = Session();

        Assert.Equal(PortMode.Operate, session.GetPortMode(5));
        hal.States[5] = NmtState.Stopped;
        Assert.Equal(PortMode.Deactivated, session.GetPortMode(5));
        Assert.Equal(PortMode.Preoperate, session.GetPortMode(6)); // no heartbeat: where nodes start
    }

    [Fact]
    public async Task DataStorage_IsNotAvailable()
    {
        var (session, _) = Session();
        await session.ConnectAsync();

        Assert.False((await session.SetDataStorageAsync(5, false)).Success);
        Assert.False(session.IsDataStorageEnabled(5));
    }

    [Fact]
    public async Task Emergency_AndHeartbeatLoss_AreRecordedAsPortEvents()
    {
        var (session, hal) = Session(5);
        await session.ConnectAsync();

        hal.Raise(new CanOpenDataHAL { Kind = CanOpenSampleKind.Emergency, ChannelNumber = 5, EmergencyCode = 0x4210, ErrorRegister = 0x09 });
        hal.Raise(new CanOpenDataHAL { Kind = CanOpenSampleKind.Emergency, ChannelNumber = 33, EmergencyCode = 0x1000 }); // not configured
        hal.Raise(new CanOpenDataHAL
        {
            Kind = CanOpenSampleKind.NmtStateChanged, ChannelNumber = 5, NmtState = NmtState.Unknown,
            PreviousNmtState = NmtState.Operational, HeartbeatLost = true
        });

        var events = session.Events.After(0, 5);
        Assert.Equal([PortEventKind.Emergency, PortEventKind.CommunicationLost], events.Select(e => e.Kind));
        Assert.Equal(0x4210, events[0].Code);
        Assert.Equal(0x09u, events[0].SensorStatus);
        Assert.Empty(session.Events.After(0, 33));
    }

    [Fact]
    public async Task ProcessData_OfTheStreamedNode_IsPublished()
    {
        var (session, hal) = Session();
        await session.ConnectAsync();
        await session.ProbePortsAsync();

        hal.Raise(new CanOpenDataHAL { Kind = CanOpenSampleKind.ProcessData, ChannelNumber = 5, ProcessData = [0xFE, 0xFF, 0x03] });
        hal.Raise(new CanOpenDataHAL { Kind = CanOpenSampleKind.ProcessData, ChannelNumber = 6, ProcessData = [0x01] });

        Assert.Equal(5, session.LatestProcessData!.Port);
        Assert.Equal("FEFF03", session.LatestProcessData.DataHex);
    }

    // ---------------------------------------------------------------- cloud contract

    [Fact]
    public async Task Report_CarriesProtocolNmtStateIdentityAndMapping()
    {
        var (session, _) = Session();
        await session.ConnectAsync();
        await session.ProbePortsAsync();

        var json = JsonSerializer.Serialize(MasterReport.From(session, "1.0.0"), CloudJson.Options);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var node = root.GetProperty("ports").GetProperty("port5");

        Assert.Equal("canOpen", root.GetProperty("protocol").GetString());
        Assert.Equal("IxxatCanOpen", root.GetProperty("masterType").GetString());
        Assert.Equal("operate", node.GetProperty("mode").GetString());
        var canOpen = node.GetProperty("canOpen");
        Assert.Equal("operational", canOpen.GetProperty("nmtState").GetString());
        Assert.Equal(0x1ABu, canOpen.GetProperty("vendorId").GetUInt32());
        Assert.Equal(0x10203u, canOpen.GetProperty("productCode").GetUInt32());
        var mapped = canOpen.GetProperty("tpdoMapping").EnumerateArray().ToList();
        Assert.Equal(2, mapped.Count);
        Assert.Equal(0x6010, mapped[0].GetProperty("index").GetInt32());
        Assert.Equal(16, mapped[1].GetProperty("bitOffset").GetInt32());
    }

    [Fact]
    public async Task IoLinkReport_HasNoCanOpenFields()
    {
        var json = JsonSerializer.Serialize(new MasterReport("id", "n", "TmgUsbV2", "TMG", 1, true, "1",
            new Dictionary<string, PortReport> { ["port0"] = PortReport.From(new PortStatus(0, PortState.Empty)) }), CloudJson.Options);

        Assert.Contains("\"protocol\":\"ioLink\"", json);
        Assert.DoesNotContain("canOpen\":", json);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Command_SendNmt_ResetsTheNode()
    {
        var (session, hal) = Session();
        await session.ConnectAsync();
        var handler = new MasterCommandHandler(session, "1.0.0");

        var response = await handler.HandleAsync("sendNmt", """{"port":5,"command":"resetNode"}""", CancellationToken.None);

        Assert.Equal(200, response.Status);
        Assert.Equal((NmtCommand.ResetNode, 5), hal.Nmt.Single());
    }

    [Fact]
    public async Task Command_WriteParameter_ReturnsTheAbortCode()
    {
        var (session, _) = Session();
        await session.ConnectAsync();
        var handler = new MasterCommandHandler(session, "1.0.0");

        var response = await handler.HandleAsync("writeParameter", """{"port":5,"index":4120,"subindex":1,"data":"AB010000"}""",
            CancellationToken.None);

        var json = response.Json;
        Assert.True(json.Contains("\"abortCode\":100728834"), json); // 0x06010002
        Assert.Contains("\"success\":false", json);
    }

    // ---------------------------------------------------------------- discovery, runtime

    private sealed class FakeCanScanner(params CanAdapter[] adapters) : ICanAdapterScanner
    {
        public List<CanAdapter> Adapters { get; } = [.. adapters];
        public IReadOnlyList<CanAdapter> Scan() => Adapters;
        public Task<IReadOnlyList<int>> ScanNodesAsync(string connection, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<int>>([5]);
    }

    private static readonly CanAdapter Adapter = new("HW733508", "USB-to-CAN FD compact", "08D8", "0014", "HW733508",
        MasterCatalog.IxxatCanOpen);

    [Fact]
    public void FoundAdapter_IsMatchedToItsConfiguredMaster()
    {
        var found = FoundMaster.FromCan(Adapter);

        Assert.Equal(MasterConnectionKind.Can, found.Kind);
        Assert.Equal("HW733508@250k", found.Connection);
        Assert.Equal("can-08d8-0014-hw733508", Adapter.Uid!.ToMasterId());
        var configured = CanMaster(5);
        configured.Connection = "HW733508@500k";
        Assert.Same(configured, found.ConfiguredAs([configured]));
    }

    [Fact]
    public void Runtime_FindsTheAdapter_ByItsSerialNumber_AndKeepsTheBitrate()
    {
        var (session, _) = Session();
        session.Configuration.Connection = "0@500k";
        var runtime = new MasterRuntime(session, new OfflineCloudConnector(), "1", NullLogger.Instance,
            canScanner: new FakeCanScanner(Adapter));

        Assert.True(runtime.FindCanAdapter());
        Assert.Equal("HW733508@500k", session.Configuration.Connection);
    }

    [Fact]
    public void Runtime_ReportsAMissingAdapter()
    {
        var (session, _) = Session();
        var runtime = new MasterRuntime(session, new OfflineCloudConnector(), "1", NullLogger.Instance,
            canScanner: new FakeCanScanner());

        Assert.False(runtime.FindCanAdapter());
        Assert.Equal("CAN adapter HW733508 is not plugged in.", session.LastError);
    }

    [Fact]
    public async Task Runtime_ClosesTheSession_WhenTheAdapterIsUnplugged()
    {
        var (session, _) = Session();
        await session.ConnectAsync();
        var scanner = new FakeCanScanner(Adapter);
        var runtime = new MasterRuntime(session, new OfflineCloudConnector(), "1", NullLogger.Instance, canScanner: scanner);

        scanner.Adapters.Clear();
        await runtime.CheckPresenceAsync();

        Assert.False(session.IsConnected);
        Assert.Equal("The CAN adapter is not plugged in any more.", session.LastError);
    }
}
