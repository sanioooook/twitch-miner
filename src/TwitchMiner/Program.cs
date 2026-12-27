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
// Without one: config.json in the current folder, else next to the executable.
// TwitchMiner --version prints the build's version (the update scripts use it).
Console.OutputEncoding = System.Text.Encoding.UTF8;
if (args.Contains("--version"))
{
    Console.WriteLine(TwitchMiner.Updates.UpdateChecker.CurrentVersion);
    return 0;
}

var configPath = GetArg(args, "--config")
                 ?? Environment.GetEnvironmentVariable("TWITCHMINER_CONFIG")
                 ?? (File.Exists("config.json") ? "config.json" : Path.Combine(AppContext.BaseDirectory, "config.json"));
configPath = Path.GetFullPath(configPath);
var firstStart = !File.Exists(configPath);
if (firstStart)
{
    // A downloaded build has no config yet: start with an empty one, channels go in from the dashboard
    Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
    File.WriteAllText(configPath, StarterConfig);
    Console.WriteLine($"Created {configPath}");
    Console.WriteLine("Add your channels on the dashboard (http://localhost:5012/) or in that file.");
    Console.WriteLine("All options are described in config.example.json.");
    Console.WriteLine();
}

// Older config formats are upgraded before anything reads the file; messages are logged once logging is up
var configMessages = ConfigUpgrade.Prepare(configPath);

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

builder.Services.AddSingleton(new MinerPaths(dataDir, configPath));

// Every account (main config + "accounts") gets its own services inside the supervisor
builder.Services.AddSingleton<TwitchMiner.Notifications.Notifier>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TwitchMiner.Notifications.Notifier>());
builder.Services.AddSingleton<TwitchMiner.Accounts.AccountsSupervisor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TwitchMiner.Accounts.AccountsSupervisor>());
builder.Services.AddSingleton<TwitchMiner.Dashboard.DashboardServer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TwitchMiner.Dashboard.DashboardServer>());
builder.Services.AddSingleton<TwitchMiner.Updates.UpdateChecker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TwitchMiner.Updates.UpdateChecker>());

using var host = builder.Build();
Console.WriteLine($"Config: {configPath}");
Console.WriteLine($"Detailed log: {Path.Combine(dataDir, "logs")}   (Ctrl+C to stop)");
Console.WriteLine();
// Through the logger, so the version is in the log file too; the update check adds the latest release
host.Services.GetRequiredService<ILogger<TwitchMiner.Updates.UpdateChecker>>()
    .LogInformation("🚀 TwitchMiner {Version}", TwitchMiner.Updates.UpdateChecker.Describe(TwitchMiner.Updates.UpdateChecker.CurrentVersion));
var configLogger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Config");
foreach (var (level, message) in configMessages)
    configLogger.Log(level, "{Message}", message);
if (firstStart && OperatingSystem.IsWindows())
    OpenDashboardSoon(config);
await host.RunAsync();
return 0;

static void OpenDashboardSoon(IConfiguration config)
{
    var port = config["dashboard:port"] ?? "5012";
    _ = Task.Run(async () =>
    {
        await Task.Delay(TimeSpan.FromSeconds(3));
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo($"http://localhost:{port}/") { UseShellExecute = true }); }
        catch { /* no browser: the URL is in the console */ }
    });
}

static string? GetArg(string[] args, string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

partial class Program
{
    internal const string StarterConfig = """
        {
          // Created on the first start. Add channels on the dashboard (http://localhost:5012/) or here.
          "version": 1,
          // Every option is described in config.example.json.
          "channels": [],
          "followers": false,
          "priority": [ "Drops", "Streak", "Order" ],
          "drops": { "games": [] },
          "dashboard": { "enabled": true, "host": "localhost", "port": 5012 }
        }

        """;
}
