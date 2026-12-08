using OneDevice.Agent.Service;
using OneDevice.Agent.Service.Components;
using OneDevice.Agent.Core.Cloud;
using OneDevice.Agent.Core.Configuration;
using OneDevice.Agent.Core.Discovery;
using OneDevice.Agent.Core.Runtime;
using Serilog;

// Runs as a Windows service (or from the console) and serves the setup page on localhost only.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

var configPath = builder.Configuration["Agent:ConfigPath"] ?? ConfigurationStore.DefaultPath;
// Installations from before the rename kept their data in %ProgramData%\OneDevice\MasterClient.
var migrated = builder.Configuration["Agent:ConfigPath"] is null && ConfigurationStore.MigrateLegacyData(configPath);
var dataDir = Path.GetDirectoryName(configPath)!;
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
    .WriteTo.Console()
    .WriteTo.File(Path.Combine(dataDir, "logs", "agent-.log"), rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14)
    .CreateLogger();
builder.Services.AddSerilog();
if (migrated) Log.Information("Moved configuration and logs from the old MasterClient folder to {DataDir}", dataDir);

builder.Host.UseWindowsService(o => o.ServiceName = "OneDevice Agent");

// Local page only: never reachable from the network.
var url = builder.Configuration["Agent:Url"] ?? "http://localhost:5080";
if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsLoopback)
    throw new InvalidOperationException($"Agent:Url must be a localhost address, got '{url}'.");
builder.WebHost.UseUrls(url);

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddSingleton(new ConfigurationStore(configPath));
builder.Services.AddSingleton<ISerialPortScanner, SerialPortScanner>();
builder.Services.AddSingleton<INetworkMasterScanner, NetworkMasterScanner>();
builder.Services.AddSingleton<ICanAdapterScanner, IxxatAdapterScanner>();
builder.Services.AddSingleton<MasterDiscovery>(); // "Scan for masters" on the home page: USB and network
builder.Services.AddSingleton(sp => new AgentRuntime(sp.GetRequiredService<ConfigurationStore>(),
    sp.GetRequiredService<ILoggerFactory>(), scanner: sp.GetRequiredService<ISerialPortScanner>(),
    networkScanner: sp.GetRequiredService<INetworkMasterScanner>(),
    canScanner: sp.GetRequiredService<ICanAdapterScanner>(),
    // plans, device descriptions and results; default the folder of agent.json (C:\ProgramData\OneDevice\Agent)
    dataPath: builder.Configuration["Agent:DataPath"] is { Length: > 0 } data ? data : dataDir));

// Registration on the OneDevice website ("Register this master").
var portalUrl = RegistrationClient.ParsePortalUrl(builder.Configuration["Cloud:PortalUrl"]);
builder.Services.AddHttpClient("onedevice", http => http.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<IRegistrationClient>(sp =>
    new RegistrationClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("onedevice"), portalUrl));
builder.Services.AddSingleton(sp =>
{
    var runtime = sp.GetRequiredService<AgentRuntime>();
    return new MasterRegistrar(sp.GetRequiredService<IRegistrationClient>(), sp.GetRequiredService<ISerialPortScanner>(),
        id => runtime.Configuration.Masters.FirstOrDefault(m => m.Id == id), m => runtime.SaveMasterAsync(m),
        sp.GetRequiredService<ILogger<MasterRegistrar>>(), networkScanner: sp.GetRequiredService<INetworkMasterScanner>(),
        canScanner: sp.GetRequiredService<ICanAdapterScanner>());
});
builder.Services.AddHostedService<AgentHostedService>();
// Local API (/api/local) for a Portal on this PC without the cloud; off unless Agent:LocalApi:Enabled.
builder.Services.AddSingleton(sp => new OneDevice.Agent.Core.Local.LocalAgentApi(sp.GetRequiredService<AgentRuntime>()));

var app = builder.Build();

if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAntiforgery();

app.MapStaticAssets();
app.MapLocalApi();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

Log.Information("OneDevice Agent {Version} – setup page {Url}", AgentRuntime.AgentVersion, url);
try
{
    app.Run();
}
finally
{
    Log.CloseAndFlush();
}
