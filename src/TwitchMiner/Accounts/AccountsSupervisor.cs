using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TwitchMiner.Config;
using TwitchMiner.Twitch;

namespace TwitchMiner.Accounts;

/// <summary>
/// Runs every account: the main one from config.json plus the ones listed under "accounts".
/// Logins go one at a time (they share the console), and each account starts mining as soon as it is
/// logged in. Adding, removing or disabling an account in config.json applies without a restart.
/// </summary>
public sealed class AccountsSupervisor(
    IConfiguration configuration,
    IOptionsMonitor<MinerOptions> options,
    MinerPaths mainPaths,
    ILoggerFactory loggers,
    Notifications.Notifier notifier,
    ILogger<AccountsSupervisor> logger) : BackgroundService
{
    public const string MainKey = "main";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, AccountRuntime> _accounts = [];
    private readonly SemaphoreSlim _loginGate = new(1, 1);
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    /// <summary>Running accounts, main first.</summary>
    public IReadOnlyList<AccountRuntime> Accounts
    {
        get
        {
            lock (_lock)
                return _accounts.Values.OrderBy(a => !a.IsMain).ThenBy(a => a.Key).ToList();
        }
    }

    public AccountRuntime? Get(string? key)
    {
        lock (_lock)
            return _accounts.GetValueOrDefault(string.IsNullOrEmpty(key) ? MainKey : key);
    }

    /// <summary>Where an extra account's config lives.</summary>
    public string ConfigFileOf(AccountOptions account)
    {
        var dir = Path.GetDirectoryName(mainPaths.ConfigFile)!;
        var file = string.IsNullOrWhiteSpace(account.Config)
            ? Path.Combine("accounts", account.Name, "config.json")
            : account.Config;
        return Path.GetFullPath(Path.IsPathRooted(file) ? file : Path.Combine(dir, file));
    }

    public static string KeyOf(string name) => name.Trim().ToLowerInvariant();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var reload = options.OnChange(_ => { Task.Run(() => SyncAsync(ct), ct); });
        await SyncAsync(ct);
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException) { }
    }

    public override async Task StopAsync(CancellationToken ct)
    {
        await base.StopAsync(ct);
        List<AccountRuntime> all;
        lock (_lock)
        {
            all = [.. _accounts.Values];
            _accounts.Clear();
        }
        await Task.WhenAll(all.Select(a => a.DisposeAsync().AsTask()));
    }

    /// <summary>Starts accounts that appeared in config, stops the removed or disabled ones.</summary>
    private async Task SyncAsync(CancellationToken ct)
    {
        await _syncGate.WaitAsync(ct);
        try
        {
            var wanted = new Dictionary<string, string> { [MainKey] = mainPaths.ConfigFile };
            foreach (var account in options.CurrentValue.Accounts.Where(a => a.Enabled && !string.IsNullOrWhiteSpace(a.Name)))
            {
                var key = KeyOf(account.Name);
                if (key == MainKey || wanted.ContainsKey(key))
                {
                    logger.LogWarning("Account name {Name} is used twice (or is \"main\"), skipped", account.Name);
                    continue;
                }
                wanted[key] = ConfigFileOf(account);
            }

            List<AccountRuntime> removed;
            lock (_lock)
            {
                removed = _accounts.Values.Where(a => !wanted.TryGetValue(a.Key, out var file) || file != a.ConfigFile).ToList();
                foreach (var a in removed)
                    _accounts.Remove(a.Key);
            }
            foreach (var account in removed)
            {
                logger.LogInformation("Stopping account {Account}", account.Auth.IsLoggedIn ? account.Auth.State.Login : account.Key);
                await account.DisposeAsync();
                AccountTags.Unregister(account.Key);
            }

            foreach (var (key, file) in wanted)
            {
                lock (_lock)
                    if (_accounts.ContainsKey(key))
                        continue;
                if (!File.Exists(file))
                {
                    logger.LogWarning("Account {Account}: config not found at {File}", key, file);
                    continue;
                }
                AccountRuntime runtime;
                try
                {
                    runtime = AccountRuntime.Create(key, file, key == MainKey, key == MainKey ? configuration : null, loggers, notifier);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError("Account {Account}: can't load {File}: {Message}", key, file, ex.Message);
                    continue;
                }
                lock (_lock)
                    _accounts[key] = runtime;
                AccountTags.Register(key, key);
                _ = Task.Run(() => StartAsync(runtime, ct), ct);
            }
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task StartAsync(AccountRuntime account, CancellationToken hostCt)
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(hostCt, account.Stopping);
            var ct = linked.Token;
            // One login prompt at a time: they share the console
            await _loginGate.WaitAsync(ct);
            try
            {
                var user = await account.Auth.EnsureLoggedInAsync(ct);
                AccountTags.Register(account.Key, user.Login);
            }
            finally
            {
                _loginGate.Release();
            }
            await account.StartAsync(hostCt);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { } // removed while logging in
        catch (Exception ex)
        {
            logger.LogError(ex, "Account {Account} failed to start", account.Key);
        }
    }
}
