using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TwitchMiner.Analytics;
using TwitchMiner.Chat;
using TwitchMiner.Config;
using TwitchMiner.Drops;
using TwitchMiner.Mining;
using TwitchMiner.Notifications;
using TwitchMiner.Predictions;
using TwitchMiner.PubSub;
using TwitchMiner.Twitch;
using TwitchMiner.Watching;

namespace TwitchMiner.Accounts;

/// <summary>
/// One Twitch account inside the process: its own config file, data folder (token, analytics),
/// HttpClient, PubSub connections and every mining service. Accounts share nothing but the logs,
/// the console and the dashboard.
/// </summary>
public sealed class AccountRuntime : IAsyncDisposable
{
    public string Key { get; }
    public string ConfigFile { get; }
    public ServiceProvider Services { get; }
    public MinerPaths Paths { get; }
    public AuthService Auth => Services.GetRequiredService<AuthService>();
    public MinerWorker? Worker { get; private set; }
    public bool IsMain { get; }

    private readonly CancellationTokenSource _stop = new();
    /// <summary>Cancelled when the account is removed (ends a pending login too).</summary>
    public CancellationToken Stopping => _stop.Token;

    private AccountRuntime(string key, string configFile, bool isMain, ServiceProvider services, MinerPaths paths)
    {
        Key = key;
        ConfigFile = configFile;
        IsMain = isMain;
        Services = services;
        Paths = paths;
    }

    /// <param name="configuration">The main account reuses the host's configuration; others load their own file.</param>
    public static AccountRuntime Create(string key, string configFile, bool isMain, IConfiguration? configuration, ILoggerFactory rootLoggers,
        Notifier notifier)
    {
        if (!isMain) // the main config is upgraded in Program, before the host reads it
        {
            var logger = new AccountLoggerFactory(key, rootLoggers).CreateLogger("Config");
            foreach (var (level, message) in ConfigUpgrade.Prepare(configFile))
                logger.Log(level, "{Message}", message);
        }
        var config = configuration ?? new ConfigurationBuilder()
            .AddJsonFile(configFile, optional: false, reloadOnChange: true)
            .Build();
        var configDir = Path.GetDirectoryName(configFile)!;
        var dataSetting = config["dataDir"] ?? "data";
        var dataDir = Path.IsPathRooted(dataSetting) ? dataSetting : Path.Combine(configDir, dataSetting);
        var paths = new MinerPaths(dataDir, configFile);

        var services = new ServiceCollection();
        services.AddSingleton(config);
        services.AddOptions();
        services.Configure<MinerOptions>(config);
        services.AddSingleton<ILoggerFactory>(new AccountLoggerFactory(key, rootLoggers));
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton(paths);
        services.AddSingleton(new AccountNotifier(notifier, key));

        // Own pooled HttpClient per account (GQL, playlists, segments, spade)
        services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            MaxConnectionsPerServer = 8,
        })
        {
            Timeout = TimeSpan.FromSeconds(20),
        });

        services.AddSingleton<AuthService>();
        services.AddSingleton<GqlClient>();
        services.AddSingleton<TwitchApi>();
        services.AddSingleton<PubSubPool>();
        services.AddSingleton<ChannelRegistry>();
        services.AddSingleton<ChannelManager>();
        services.AddSingleton<PubSubHandler>();
        services.AddSingleton<HlsPlayback>();
        services.AddSingleton<SpadeReporter>();
        services.AddSingleton<WatchLoop>();
        services.AddSingleton<ClaimedDrops>();
        services.AddSingleton<DropsClaimer>();
        services.AddSingleton<DropsHunter>();
        services.AddSingleton<AnalyticsStore>();
        services.AddSingleton<PredictionService>();
        services.AddSingleton<IrcChat>();
        services.AddSingleton<MinerWorker>();

        return new AccountRuntime(key, configFile, isMain, services.BuildServiceProvider(), paths);
    }

    public async Task StartAsync(CancellationToken ct)
    {
        Worker = Services.GetRequiredService<MinerWorker>();
        await Worker.StartAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (Worker is not null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try { await Worker.StopAsync(timeout.Token); }
            catch (OperationCanceledException) { }
        }
        await Services.DisposeAsync();
    }
}

/// <summary>Gives every logger of one account the category "{key}::{category}" (see <see cref="AccountTags"/>).</summary>
internal sealed class AccountLoggerFactory(string key, ILoggerFactory inner) : ILoggerFactory
{
    public ILogger CreateLogger(string categoryName) => inner.CreateLogger(AccountTags.Category(key, categoryName));

    public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

    public void Dispose() { } // the root owns the providers
}
