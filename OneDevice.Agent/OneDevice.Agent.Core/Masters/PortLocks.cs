using System.Globalization;

namespace OneDevice.Agent.Core.Masters;

/// <summary>What holds a port.</summary>
public enum PortHolderKind
{
    /// <summary>A plan run (startRun) is testing the port.</summary>
    Run,

    /// <summary>A single test run (runTest) is going on the port.</summary>
    Test
}

/// <summary>Who holds a port and until when, roughly. Reported as <c>busy</c> in the port report.</summary>
/// <param name="By">Who started it: the plan run's starter, or "runTest".</param>
/// <param name="RunId">The run that holds the port.</param>
/// <param name="Plan">The plan's name for a plan run.</param>
/// <param name="Until">Estimated end; the port is released when the run is done, earlier or later.</param>
public sealed record PortHolder(
    PortHolderKind Kind,
    string RunId,
    string? By,
    string? Plan,
    DateTimeOffset Since,
    DateTimeOffset Until);

/// <summary>
///     Port locks of this agent. While a test run changes a port (writes, restores), other test runs and writes on that
///     port are refused with "port N is busy with … until about …"; reads are never blocked. A single write takes no
///     lock of its own, but a run waits until the writes going on have finished before it takes the port.
/// </summary>
public sealed class PortLocks(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Master, int Port), PortHolder> _holders = new();
    private readonly Dictionary<(string Master, int Port), int> _writes = new();

    /// <summary>A port was taken or released (the master's report shows <c>busy</c>).</summary>
    public event EventHandler<string>? Changed;

    /// <summary>The port as people see it: IO-Link ports from 1, CANopen node-IDs as they are.</summary>
    public static int DisplayPort(MasterProtocol protocol, int port) =>
        protocol == MasterProtocol.CanOpen ? port : port + 1;

    /// <summary>"port 2 is busy with run … (Comtrol all sensors) until about 21:14 UTC".</summary>
    public static string BusyMessage(int displayPort, PortHolder holder)
    {
        var what = holder.Kind == PortHolderKind.Run
            ? $"run {holder.RunId}" + (holder.Plan != null ? $" ({holder.Plan})" : "")
            : $"test run {holder.RunId}";
        return $"port {displayPort} is busy with {what} until about " +
               holder.Until.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture) + " UTC";
    }

    /// <summary>Who holds the port, or null.</summary>
    public PortHolder? Holder(string masterId, int port)
    {
        lock (_gate) return _holders.GetValueOrDefault((masterId, port));
    }

    /// <summary>
    ///     Takes the port for a run. Null and the current holder when another run holds it; null and no holder when only
    ///     writes are going on (try again in a moment).
    /// </summary>
    public IDisposable? TryAcquire(string masterId, int port, PortHolder holder, out PortHolder? current)
    {
        lock (_gate)
        {
            current = _holders.GetValueOrDefault((masterId, port));
            if (current != null || _writes.GetValueOrDefault((masterId, port)) > 0) return null;
            _holders[(masterId, port)] = holder;
        }

        Raise(masterId);
        return new Release(() =>
        {
            lock (_gate)
            {
                if (_holders.GetValueOrDefault((masterId, port)) is { } h && h.RunId == holder.RunId)
                    _holders.Remove((masterId, port));
            }

            Raise(masterId);
        });
    }

    /// <summary>
    ///     Takes the port for a run, waiting up to <paramref name="waitForWrites" /> for writes going on to finish.
    ///     Null and the holder when another run holds the port.
    /// </summary>
    public async Task<(IDisposable? Lock, PortHolder? Current)> AcquireAsync(string masterId, int port,
        PortHolder holder, TimeSpan waitForWrites, CancellationToken ct)
    {
        var deadline = _time.GetUtcNow() + waitForWrites;
        while (true)
        {
            var taken = TryAcquire(masterId, port, holder, out var current);
            if (taken != null || current != null || _time.GetUtcNow() >= deadline) return (taken, current);
            await Task.Delay(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     A write (or port mode, Data Storage, NMT) wants to change the port: refused with the holder when a run holds
    ///     it, otherwise counted until the returned handle is disposed.
    /// </summary>
    public IDisposable? TryBeginWrite(string masterId, int port, out PortHolder? current)
    {
        lock (_gate)
        {
            current = _holders.GetValueOrDefault((masterId, port));
            if (current != null) return null;
            _writes[(masterId, port)] = _writes.GetValueOrDefault((masterId, port)) + 1;
        }

        return new Release(() =>
        {
            lock (_gate)
            {
                var left = _writes.GetValueOrDefault((masterId, port)) - 1;
                if (left > 0) _writes[(masterId, port)] = left;
                else _writes.Remove((masterId, port));
            }
        });
    }

    /// <summary>Moves the estimated end of a holder (a run that takes longer than estimated).</summary>
    public void Extend(string masterId, int port, string runId, DateTimeOffset until)
    {
        lock (_gate)
        {
            if (_holders.GetValueOrDefault((masterId, port)) is { } h && h.RunId == runId && until > h.Until)
                _holders[(masterId, port)] = h with { Until = until };
        }
    }

    private void Raise(string masterId)
    {
        try
        {
            Changed?.Invoke(this, masterId);
        }
        catch
        {
            // a report handler must not break a run
        }
    }

    private sealed class Release(Action release) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) release();
        }
    }
}
