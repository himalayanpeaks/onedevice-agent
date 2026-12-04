using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OneDevice.Agent.Core.Cloud;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Agent.Core.Discovery;
using OneDevice.Agent.Core.Masters;

namespace OneDevice.Agent.Core.Runtime;

public enum RegistrationPhase
{
    Idle,
    Starting,

    /// <summary>The claim link is ready: the user confirms on the website.</summary>
    WaitingForUser,

    /// <summary>Confirmed; the master now connects through DPS.</summary>
    Completed,
    Failed
}

public sealed record RegistrationState(
    RegistrationPhase Phase,
    string? ClaimUrl = null,
    string? Code = null,
    DateTimeOffset? ExpiresAt = null,
    string? Message = null)
{
    public static readonly RegistrationState Idle = new(RegistrationPhase.Idle);
}

/// <summary>
///     "Register this master" (USB and Ethernet alike): reads the master's UID, starts a claim on the OneDevice website, waits until
///     the user confirmed it there and switches the master to DPS with the key it received (stored encrypted).
/// </summary>
public sealed class MasterRegistrar(
    IRegistrationClient client,
    ISerialPortScanner scanner,
    Func<Guid, MasterConfiguration?> findMaster,
    Func<MasterConfiguration, Task> saveMaster,
    ILogger<MasterRegistrar> logger,
    TimeProvider? time = null,
    INetworkMasterScanner? networkScanner = null,
    ICanAdapterScanner? canScanner = null) : IDisposable
{
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _running = new();
    private readonly ConcurrentDictionary<Guid, RegistrationState> _states = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public bool IsAvailable => client.PortalUrl != null;


    public event EventHandler? Changed;

    public RegistrationState State(Guid masterId) => _states.GetValueOrDefault(masterId, RegistrationState.Idle);

    /// <summary>Starts (or restarts) the registration and returns once the claim link is ready or it failed.</summary>
    public async Task<RegistrationState> StartAsync(Guid masterId, CancellationToken ct = default)
    {
        Cancel(masterId);
        var master = findMaster(masterId);
        if (master == null) return Set(masterId, new RegistrationState(RegistrationPhase.Failed, Message: "Master not found."));
        if (!IsAvailable)
            return Set(masterId, new RegistrationState(RegistrationPhase.Failed,
                Message: "The OneDevice website address is not configured (Cloud:PortalUrl)."));

        Set(masterId, new RegistrationState(RegistrationPhase.Starting));
        var (found, error) = MasterCatalog.Find(master.MasterType)?.ConnectionKind switch
        {
            MasterConnectionKind.Ethernet => await FindNetworkMasterAsync(master, ct).ConfigureAwait(false),
            MasterConnectionKind.Can => FindCanAdapter(master),
            _ => FindUsbMaster(master)
        };
        if (found == null) return Set(masterId, new RegistrationState(RegistrationPhase.Failed, Message: error));
        var (uid, connection) = found.Value;

        ClaimTicket ticket;
        try
        {
            ticket = await client.StartAsync(uid, master.MasterType, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Registration of {Name} could not be started", master.Name);
            return Set(masterId, new RegistrationState(RegistrationPhase.Failed,
                Message: $"Cannot reach the OneDevice website: {ex.Message}"));
        }

        logger.LogInformation("Registration of {Name} ({MasterId}) started: code {Code}", master.Name, uid.ToMasterId(),
            ticket.Code);
        var cts = new CancellationTokenSource();
        _running[masterId] = cts;
        var waiting = Set(masterId, new RegistrationState(RegistrationPhase.WaitingForUser, ticket.ClaimUrl, ticket.Code, ticket.ExpiresAt));
        _ = Task.Run(() => WaitForApprovalAsync(masterId, ticket, uid, connection, cts.Token));
        return waiting;
    }

    /// <summary>The USB master's UID and COM port: by its UID when known, otherwise by the configured COM port.</summary>
    private ((MasterUid Uid, string Connection)? Found, string? Error) FindUsbMaster(MasterConfiguration master)
    {
        var ports = scanner.Scan();
        var port = MasterPortResolver.HasUsbIdentity(master)
            ? ports.FirstOrDefault(p => MasterPortResolver.Matches(p, master.UsbVendorId!, master.UsbProductId!, master.UsbSerialNumber!))
            : ports.FirstOrDefault(p => string.Equals(p.PortName, master.Connection, StringComparison.OrdinalIgnoreCase));
        if (port?.UsbVendorId == null || port.UsbProductId == null)
            return (null, MasterPortResolver.HasUsbIdentity(master)
                ? $"Master {master.UsbSerialNumber} is not plugged in."
                : $"No USB master found on {master.Connection}. Is it plugged in?");
        if (port.UsbSerialNumber == null)
            return (null, $"The device on {master.Connection} reports no USB serial number, so it cannot be registered.");
        return ((new MasterUid(MasterConnectionKind.Usb, port.UsbVendorId, port.UsbProductId, port.UsbSerialNumber),
            port.PortName), null);
    }

    /// <summary>
    ///     The CAN master's UID: the adapter's USB ids and serial number (= its hardware ID), e.g.
    ///     "can-08d8-0014-hw733508". The nodes on the bus are the master's ports.
    /// </summary>
    private ((MasterUid Uid, string Connection)? Found, string? Error) FindCanAdapter(MasterConfiguration master)
    {
        if (canScanner == null) return (null, "CAN adapters cannot be registered by this agent.");
        IReadOnlyList<CanAdapter> adapters;
        try
        {
            adapters = canScanner.Scan();
        }
        catch (Exception ex)
        {
            return (null, $"CAN adapters could not be listed: {ex.Message}");
        }

        var name = master.UsbSerialNumber ?? master.Connection.Split('@')[0].Trim();
        var adapter = adapters.FirstOrDefault(a => string.Equals(a.HardwareId, name, StringComparison.OrdinalIgnoreCase) ||
                                                   string.Equals(a.UsbSerialNumber, name, StringComparison.OrdinalIgnoreCase));
        if (adapter == null) return (null, $"CAN adapter {name} is not plugged in.");
        if (adapter.Uid is not { } uid)
            return (null, $"The USB ids of CAN adapter {name} are not known, so it cannot be registered.");
        var rate = master.Connection.Contains('@') ? master.Connection[master.Connection.IndexOf('@')..] : "@250k";
        return ((uid, adapter.HardwareId + rate), null);
    }

    /// <summary>The Ethernet master's UID, read from the master at the configured address.</summary>
    private async Task<((MasterUid Uid, string Connection)? Found, string? Error)> FindNetworkMasterAsync(
        MasterConfiguration master, CancellationToken ct)
    {
        if (networkScanner == null) return (null, "Ethernet masters cannot be registered by this agent.");
        NetworkMasterInfo? info;
        try
        {
            info = await networkScanner.IdentifyAsync(master.Connection, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Identifying {Name} at {Address} failed", master.Name, master.Connection);
            info = null;
        }

        if (info == null)
            return (null, $"No master answers at {master.Connection}. Is it switched on and connected to this PC?");
        if (!string.IsNullOrEmpty(master.NetworkSerialNumber) &&
            !string.Equals(info.SerialNumber, master.NetworkSerialNumber, StringComparison.OrdinalIgnoreCase))
            return (null, $"Another master (serial {info.SerialNumber ?? "unknown"}) answers at {master.Connection}, " +
                          $"not master {master.NetworkSerialNumber}.");
        if (info.Uid is not { } uid)
            return (null, $"The master at {master.Connection} does not report its vendor id, product code and serial " +
                          "number (EtherNet/IP and OPC UA), so it cannot be registered.");
        return ((uid, master.Connection), null);
    }

    public void Cancel(Guid masterId)
    {
        if (_running.TryRemove(masterId, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }

        if (State(masterId).Phase is RegistrationPhase.Starting or RegistrationPhase.WaitingForUser)
            Set(masterId, RegistrationState.Idle);
    }

    public void Dispose()
    {
        foreach (var id in _running.Keys) Cancel(id);
    }

    private async Task WaitForApprovalAsync(Guid masterId, ClaimTicket ticket, MasterUid uid, string connection,
        CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(ticket.PollIntervalSeconds, 1, 30));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(interval, _time, ct).ConfigureAwait(false);
                ClaimPollResult result;
                try
                {
                    result = await client.PollAsync(ticket, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Network hiccup: keep trying until the link expires.
                    logger.LogDebug(ex, "Polling registration {Code}", ticket.Code);
                    if (_time.GetUtcNow() < ticket.ExpiresAt) continue;
                    Finish(masterId, RegistrationPhase.Failed, "The registration link expired. Please start again.");
                    return;
                }

                switch (result.Status)
                {
                    case ClaimPollStatus.Pending:
                        continue;
                    case ClaimPollStatus.Approved when result.Dps != null:
                        await ApplyAsync(masterId, result.Dps, uid, connection).ConfigureAwait(false);
                        return;
                    case ClaimPollStatus.Rejected:
                        Finish(masterId, RegistrationPhase.Failed,
                            "This master is registered to another OneDevice account and cannot be used with yours.");
                        return;
                    case ClaimPollStatus.Expired:
                    case ClaimPollStatus.Unknown:
                        Finish(masterId, RegistrationPhase.Failed, "The registration link expired. Please start again.");
                        return;
                    default:
                        Finish(masterId, RegistrationPhase.Failed, "The registration was completed elsewhere. Please start again.");
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // cancelled by the user or the agent stopping
        }
    }

    private async Task ApplyAsync(Guid masterId, DpsCredentials dps, MasterUid uid, string connection)
    {
        var current = findMaster(masterId);
        if (current == null)
        {
            Finish(masterId, RegistrationPhase.Failed, "The master was removed while registering.");
            return;
        }

        // Edit a copy: the runtime restarts the master with the new cloud settings.
        var master = JsonSerializer.Deserialize<MasterConfiguration>(JsonSerializer.Serialize(current))!;
        // From now on the agent finds this master by its UID, never just by the COM port or IP address.
        master.Connection = connection;
        if (uid.Kind == MasterConnectionKind.Ethernet)
        {
            master.NetworkVendorId = uid.VendorId;
            master.NetworkProductId = uid.ProductId;
            master.NetworkSerialNumber = uid.SerialNumber;
        }
        else
        {
            master.UsbVendorId = uid.VendorId;
            master.UsbProductId = uid.ProductId;
            master.UsbSerialNumber = uid.SerialNumber;
        }
        master.Cloud = new CloudConfiguration
        {
            Mode = CloudMode.Dps,
            DpsGlobalEndpoint = dps.GlobalEndpoint,
            DpsIdScope = dps.IdScope,
            DpsRegistrationId = dps.RegistrationId,
            DpsSymmetricKey = dps.SymmetricKey
        };
        try
        {
            await saveMaster(master).ConfigureAwait(false);
            logger.LogInformation("Master {Name} registered as {RegistrationId}; connecting through DPS", master.Name,
                dps.RegistrationId);
            Finish(masterId, RegistrationPhase.Completed, "Registered. The master is connecting to the cloud.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Saving the registration of {Name} failed", master.Name);
            Finish(masterId, RegistrationPhase.Failed, $"Registered, but the key could not be saved: {ex.Message}");
        }
    }

    private void Finish(Guid masterId, RegistrationPhase phase, string message)
    {
        if (_running.TryRemove(masterId, out var cts)) cts.Dispose();
        Set(masterId, new RegistrationState(phase, Message: message));
    }

    private RegistrationState Set(Guid masterId, RegistrationState state)
    {
        _states[masterId] = state;
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Changed handler threw");
        }

        return state;
    }
}
