using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using OneDevice.Agent.Core.Cloud;
using OneDevice.Agent.Core.Local;
using OneDevice.Agent.Core.Masters;
using OneDevice.Agent.Core.Testing;

namespace OneDevice.Agent.Service;

/// <summary>
///     /api/local: the agent's commands over HTTP on localhost, for a Portal running without the cloud.
///     <list type="bullet">
///         <item>GET /api/local/masters → reports of all masters (same JSON as the twin's "oneDevice" property)</item>
///         <item>GET /api/local/masters/{id} → report of one master</item>
///         <item>POST /api/local/masters/{id}/methods/{method} → same request and response as the direct method</item>
///         <item>
///             POST /api/local/agent/methods/{method} → the agent's plan and run commands (savePlan, startRun, getRun,
///             ...), same request and response as the direct method on any master
///         </item>
///         <item>
///             GET /api/local/masters/{id}/stream → server-sent events: processData, portEvent and testProgress
///             telemetry messages
///         </item>
///     </list>
///     Off unless Agent:LocalApi:Enabled is true. Agent:LocalApi:Key, when set, must be sent in the X-OneDevice-Key header.
/// </summary>
internal static class LocalApiEndpoints
{
    /// <summary>A comment line is sent when nothing else was, so proxies and clients see the stream is alive.</summary>
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

    public static void MapLocalApi(this WebApplication app)
    {
        if (!app.Configuration.GetValue("Agent:LocalApi:Enabled", false)) return;
        var key = app.Configuration["Agent:LocalApi:Key"];
        var group = app.MapGroup("/api/local").AddEndpointFilter(async (context, next) =>
        {
            var request = context.HttpContext.Request;
            if (LocalApiGuard.Check(key, request.Headers[LocalApiGuard.KeyHeader].FirstOrDefault(), request.Method,
                    request.ContentType) is { } refusal)
                return Results.Json(new { error = refusal.Error }, CloudJson.Options, statusCode: refusal.Status);
            return await next(context);
        });

        group.MapGet("/masters", (LocalAgentApi api) => Results.Json(api.GetMasters(), CloudJson.Options));
        group.MapGet("/masters/{id}", (string id, LocalAgentApi api) => api.GetMaster(id) is { } report
            ? Results.Json(report, CloudJson.Options)
            : Results.Json(new { error = $"Unknown master '{id}'" }, CloudJson.Options, statusCode: 404));
        group.MapPost("/masters/{id}/methods/{method}", async (string id, string method, HttpRequest request,
            LocalAgentApi api, CancellationToken ct) =>
        {
            using var reader = new StreamReader(request.Body, Encoding.UTF8);
            var payload = await reader.ReadToEndAsync(ct);
            var response = await api.InvokeAsync(id, method, payload, ct);
            return Results.Content(response.Json, "application/json", Encoding.UTF8, response.Status);
        });
        group.MapPost("/agent/methods/{method}", async (string method, HttpRequest request, LocalAgentApi api,
            CancellationToken ct) =>
        {
            using var reader = new StreamReader(request.Body, Encoding.UTF8);
            var payload = await reader.ReadToEndAsync(ct);
            var response = await api.InvokeAgentAsync(method, payload, ct);
            return Results.Content(response.Json, "application/json", Encoding.UTF8, response.Status);
        });
        group.MapGet("/masters/{id}/stream", StreamAsync);
        app.Logger.LogWarning("Local API enabled on /api/local{Key}", string.IsNullOrEmpty(key) ? " without a key" : "");
    }

    /// <summary>
    ///     Pushes the master's process data and port events as server-sent events until the client goes away, the agent
    ///     stops, or the master is restarted (its session replaced): the client then connects again.
    /// </summary>
    private static async Task StreamAsync(string id, HttpContext context, LocalAgentApi api,
        IHostApplicationLifetime lifetime)
    {
        if (api.Find(id) is not { } session)
        {
            context.Response.StatusCode = 404;
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);
        var ct = stop.Token;
        var masterId = session.Configuration.Id.ToString();
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(1000)
            { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

        void OnProcessData(object? sender, ProcessDataSample sample) =>
            channel.Writer.TryWrite(JsonSerializer.Serialize(ProcessDataMessage.From(session, sample), CloudJson.Options));

        void OnPortEvent(object? sender, PortEvent e) =>
            channel.Writer.TryWrite(JsonSerializer.Serialize(PortEventMessage.From(masterId, e), CloudJson.Options));

        void OnTestProgress(object? sender, TestProgressMessage message)
        {
            if (message.MasterId == masterId)
                channel.Writer.TryWrite(JsonSerializer.Serialize(message, CloudJson.Options));
        }

        session.ProcessDataChanged += OnProcessData;
        session.Events.Added += OnPortEvent;
        if (api.Tests != null) api.Tests.Progress += OnTestProgress;
        try
        {
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            if (session.LatestProcessData is { } latest) OnProcessData(null, latest);
            await context.Response.WriteAsync(": connected\n\n", ct);
            await context.Response.Body.FlushAsync(ct);
            while (!ct.IsCancellationRequested)
            {
                string message;
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    wait.CancelAfter(KeepAlive);
                    try
                    {
                        message = await channel.Reader.ReadAsync(wait.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        if (!ReferenceEquals(api.Find(id), session)) return; // master restarted: client reconnects
                        await context.Response.WriteAsync(": keep-alive\n\n", ct);
                        await context.Response.Body.FlushAsync(ct);
                        continue;
                    }
                }

                await context.Response.WriteAsync($"data: {message}\n\n", ct);
                await context.Response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // client gone or agent stopping
        }
        finally
        {
            session.ProcessDataChanged -= OnProcessData;
            session.Events.Added -= OnPortEvent;
            if (api.Tests != null) api.Tests.Progress -= OnTestProgress;
        }
    }
}
