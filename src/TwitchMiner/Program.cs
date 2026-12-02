using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TwitchMiner.Config;
using TwitchMiner.Drops;
using TwitchMiner.Logging;
using TwitchMiner.Mining;
using TwitchMiner.PubSub;
using TwitchMiner.Twitch;
using TwitchMiner.Watching;

// Usage: TwitchMiner [--config path/to/config.json]   (env TWITCHMINER_CONFIG works too)
Console.OutputEncoding = System.Text.Encoding.UTF8;

var configPath = GetArg(args, "--config")
                 ?? Environment.GetEnvironmentVariable("TWITCHMINER_CONFIG")
                 ?? "config.json";
configPath = Path.GetFullPath(configPath);
if (!File.Exists(configPath))
{
    Console.Error.WriteLine($"Config not found: {configPath}");
    Console.Error.WriteLine("Copy config.example.json to config.json and edit it.");
    return 1;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = Path.GetDirectoryName(configPath)!,
    DisableDefaults = true,
});

builder.Configuration.AddJsonFile(configPath, optional: false, reloadOnChange: true);
builder.Configuration.AddEnvironmentVariables("TWITCHMINER_");

var configDir = Path.GetDirectoryName(configPath)!;
var dataDirSetting = builder.Configuration["dataDir"] ?? "data";
var dataDir = Path.IsPathRooted(dataDirSetting) ? dataDirSetting : Path.Combine(configDir, dataDirSetting);

// Two outputs: a compact console for watching it live (Information and up), and a detailed
// daily file (Debug, categories, stack traces). The config's "Logging" section tunes the file;
// provider-specific rules always win, so the console stays readable whatever the file level is.
builder.Logging.ClearProviders();
builder.Logging.SetMinimumLevel(LogLevel.Debug);
builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));
builder.Logging.AddProvider(new FileLoggerProvider(Path.Combine(dataDir, "logs")));
var config = builder.Configuration;
builder.Logging.AddProvider(new PrettyConsoleLoggerProvider(
    () => !bool.TryParse(config["console:emoji"], out var emoji) || emoji));
builder.Logging.AddFilter<PrettyConsoleLoggerProvider>(null, LogLevel.Information);
builder.Logging.AddFilter<PrettyConsoleLoggerProvider>("Microsoft", LogLevel.Warning);
builder.Logging.AddFilter<PrettyConsoleLoggerProvider>("System", LogLevel.Warning);

builder.Services.Configure<MinerOptions>(builder.Configuration);
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(10));

builder.Services.AddSingleton(new MinerPaths(dataDir));

// One pooled HttpClient for everything (GQL, playlists, segments, spade)
builder.Services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler
{
    AutomaticDecompression = DecompressionMethods.All,
    PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    ConnectTimeout = TimeSpan.FromSeconds(10),
    MaxConnectionsPerServer = 8,
})
{
    Timeout = TimeSpan.FromSeconds(20),
});

builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton<GqlClient>();
builder.Services.AddSingleton<TwitchApi>();
builder.Services.AddSingleton<PubSubPool>();
builder.Services.AddSingleton<ChannelRegistry>();
builder.Services.AddSingleton<ChannelManager>();
builder.Services.AddSingleton<PubSubHandler>();
builder.Services.AddSingleton<HlsPlayback>();
builder.Services.AddSingleton<SpadeReporter>();
builder.Services.AddSingleton<WatchLoop>();
builder.Services.AddSingleton<DropsClaimer>();
builder.Services.AddSingleton<DropsHunter>();
builder.Services.AddHostedService<MinerWorker>();

using var host = builder.Build();
Console.WriteLine($"TwitchMiner · config {configPath}");
Console.WriteLine($"Detailed log: {Path.Combine(dataDir, "logs")}   (Ctrl+C to stop)");
Console.WriteLine();
await host.RunAsync();
return 0;

static string? GetArg(string[] args, string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
