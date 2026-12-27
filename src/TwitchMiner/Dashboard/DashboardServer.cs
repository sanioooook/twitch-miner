using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TwitchMiner.Accounts;
using TwitchMiner.Analytics;
using TwitchMiner.Config;
using TwitchMiner.Drops;
using TwitchMiner.Mining;
using TwitchMiner.Notifications;
using TwitchMiner.Predictions;
using TwitchMiner.Twitch;
using TwitchMiner.Updates;

namespace TwitchMiner.Dashboard;

/// <summary>
/// Local web page for all accounts: points charts, live state, drop campaigns, and the settings
/// (channels, per-channel features, drops games, accounts). Settings are saved into the account's
/// config file and applied by the usual hot reload.
/// </summary>
public sealed partial class DashboardServer(
    IOptionsMonitor<MinerOptions> options,
    AccountsSupervisor accounts,
    MinerPaths mainPaths,
    UpdateChecker updates,
    Notifier notifier,
    ILogger<DashboardServer> logger) : BackgroundService
{
    // From the process start: a static initializer here ran only on the first dashboard request
    private static readonly DateTimeOffset StartedAt = new(System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime());
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private string _host = "localhost";
    private int _port;

    [GeneratedRegex("^[a-z0-9_-]{1,32}$")]
    private static partial Regex AccountNameRegex();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var settings = options.CurrentValue.Dashboard;
        if (!settings.Enabled)
            return;

        using var listener = new HttpListener();
        _host = settings.Host;
        _port = settings.Port;
        var prefix = $"http://{settings.Host}:{settings.Port}/";
        listener.Prefixes.Add(prefix);
        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            logger.LogWarning("Dashboard couldn't start on {Prefix}: {Message}", prefix, ex.Message);
            return;
        }
        logger.LogInformation("📊 Dashboard: {Url}", prefix.Replace("+", "localhost"));
        if (settings.Host != "localhost")
            logger.LogWarning("The dashboard is open to the network (dashboard.host = \"{Host}\") and has no password: " +
                              "anyone who can reach port {Port} can change the settings. Use it only on a trusted network; " +
                              "on a server, keep the port closed in the firewall", settings.Host, settings.Port);

        await using var stop = ct.Register(listener.Stop);
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (HttpListenerException ex)
            {
                logger.LogDebug("Dashboard accept failed: {Message}", ex.Message);
                continue;
            }
            _ = Task.Run(() => ServeAsync(context, ct), ct);
        }
    }

    private async Task ServeAsync(HttpListenerContext context, CancellationToken ct)
    {
        var request = context.Request;
        var response = context.Response;
        try
        {
            if (!IsTrusted(request))
            {
                await WriteAsync(response, 403, "text/plain", "Forbidden");
                return;
            }
            var path = request.Url?.AbsolutePath ?? "/";
            var query = request.QueryString;
            var method = request.HttpMethod;
            var account = accounts.Get(query["account"]);

            switch (method, path)
            {
                case ("GET", "/" or "/index.html"):
                    await WriteAsync(response, 200, "text/html; charset=utf-8", Page());
                    return;
                case ("GET", _) when path.StartsWith("/i18n/", StringComparison.Ordinal):
                    if (Translation(path["/i18n/".Length..]) is { } dictionary)
                        await WriteAsync(response, 200, "application/json; charset=utf-8", dictionary);
                    else
                        await WriteAsync(response, 404, "text/plain", "Not found");
                    return;
                case ("GET", "/api/accounts"):
                    await WriteJsonAsync(response, Accounts());
                    return;
                case ("POST", "/api/accounts"):
                    await WriteJsonAsync(response, AddAccount(await ReadJsonAsync(request, ct)));
                    return;
                case ("DELETE", "/api/accounts"):
                    await WriteJsonAsync(response, RemoveAccount(query["account"]));
                    return;
                case ("GET", "/api/update"):
                    await WriteJsonAsync(response, Update(UpdateChecker.CurrentVersion, updates.Status, options.CurrentValue.CheckUpdates));
                    return;
                case ("POST", "/api/update"):   // "Check for updates" button
                    await WriteJsonAsync(response, Update(UpdateChecker.CurrentVersion, await updates.CheckAsync(ct), options.CurrentValue.CheckUpdates));
                    return;
                // One setup for all accounts, in the main config
                case ("GET", "/api/notifications"):
                    await WriteJsonAsync(response, NotificationSettings.ForPage(options.CurrentValue.Notifications));
                    return;
                case ("PUT", "/api/notifications"):
                    await WriteJsonAsync(response, SaveNotifications(await ReadJsonAsync(request, ct)));
                    return;
                case ("POST", "/api/notifications/test"):
                    await WriteJsonAsync(response, await TestNotificationAsync(query["target"], await ReadJsonAsync(request, ct), ct));
                    return;
                case ("GET", "/api/search"):
                    await WriteJsonAsync(response, await SearchAsync(query["q"] ?? "", ct));
                    return;
                case ("GET", "/api/search/games"):
                    await WriteJsonAsync(response, await SearchGamesAsync(_http, query["q"] ?? "", ct,
                        json => logger.LogDebug("Game search: unexpected response {Data}", GqlClient.Truncate(json, 300))) ?? []);
                    return;
            }

            if (account is null)
            {
                await WriteJsonAsync(response, new JsonObject { ["error"] = "No such account" }, 404);
                return;
            }
            switch (method, path)
            {
                case ("GET", "/api/status"):
                    await WriteJsonAsync(response, Status(account));
                    return;
                case ("GET", "/api/series"):
                    var days = double.TryParse(query["days"], CultureInfo.InvariantCulture, out var d) ? d : 7;
                    await WriteJsonAsync(response, Series(account, query["login"] ?? "", days));
                    return;
                case ("GET", "/api/bets"):
                    var betDays = double.TryParse(query["days"], CultureInfo.InvariantCulture, out var bd) ? bd : 30;
                    await WriteJsonAsync(response, Bets(account, betDays));
                    return;
                case ("GET", "/api/config"):
                    await WriteJsonAsync(response, ReadConfig(account));
                    return;
                case ("PUT", "/api/config"):
                    await WriteJsonAsync(response, SaveConfig(account, await ReadJsonAsync(request, ct)));
                    return;
                case ("POST", "/api/login"):
                    var body = await ReadJsonAsync(request, ct);
                    account.Auth.SubmitLogin(body?["url"]?.GetValue<string>() ?? "");
                    await WriteJsonAsync(response, new JsonObject { ["ok"] = true });
                    return;
            }
            await WriteAsync(response, 404, "text/plain", "Not found");
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or InvalidOperationException)
        {
            try { await WriteJsonAsync(response, new JsonObject { ["error"] = ex.Message }, 400); } catch { /* gone */ }
        }
        catch (Exception ex)
        {
            logger.LogDebug("Dashboard request failed: {Message}", ex.Message);
            try { response.Abort(); } catch { /* client gone */ }
        }
    }

    /// <summary>
    /// The page can change settings, so: requests must name this host (no DNS rebinding), and changes
    /// must come as JSON from this page's own origin (a foreign web page can't send those without
    /// a CORS preflight, which is never answered).
    /// </summary>
    private bool IsTrusted(HttpListenerRequest request) =>
        IsTrusted(_host, request.UserHostName, request.HttpMethod, request.Headers["Origin"], request.ContentType);

    /// <param name="configuredHost">dashboard.host: "+" accepts any Host header (LAN, Docker).</param>
    /// <param name="host">The request's Host header, with the port.</param>
    internal static bool IsTrusted(string configuredHost, string? host, string method, string? origin, string? contentType)
    {
        host ??= "";
        var hostName = host.Contains(':') ? host[..host.LastIndexOf(':')] : host;
        if (configuredHost != "+" && hostName is not ("localhost" or "127.0.0.1" or "[::1]"))
            return false;
        if (method is "GET" or "HEAD")
            return true;
        if (origin is not null && !string.Equals(origin, $"http://{host}", StringComparison.OrdinalIgnoreCase))
            return false;
        return contentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static async Task<JsonNode?> ReadJsonAsync(HttpListenerRequest request, CancellationToken ct)
    {
        if (request.ContentLength64 > 1_000_000)
            throw new InvalidDataException("Request too large");
        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(ct);
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    private static Task WriteJsonAsync(HttpListenerResponse response, JsonNode body, int status = 200) =>
        WriteAsync(response, status, "application/json", body.ToJsonString());

    private static async Task WriteAsync(HttpListenerResponse response, int status, string type, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        response.StatusCode = status;
        response.ContentType = type;
        response.Headers["Cache-Control"] = "no-store";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }

    private static string? _page;

    private static string Page()
    {
        if (_page is not null)
            return _page;
        using var stream = typeof(DashboardServer).Assembly.GetManifestResourceStream("dashboard.html")!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return _page = reader.ReadToEnd();
    }

    /// <summary>A dashboard dictionary, e.g. "uk.json" (embedded from Dashboard/i18n).</summary>
    internal static string? Translation(string file)
    {
        if (!TranslationName().IsMatch(file))
            return null;
        using var stream = typeof(DashboardServer).Assembly.GetManifestResourceStream("i18n." + file);
        if (stream is null)
            return null;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [GeneratedRegex("^[a-z]{2}\\.json$")]
    private static partial Regex TranslationName();

    internal static JsonObject Update(string version, UpdateStatus status, bool automatic) => new()
    {
        ["current"] = version.Split('+')[0],
        ["commit"] = UpdateChecker.Commit(version)?[..7],
        ["source"] = UpdateChecker.Kind(version) == UpdateChecker.BuildKind.Local,
        ["docker"] = UpdateChecker.DockerImage, // the published image has no update script
        ["modified"] = UpdateChecker.Modified(version),
        ["state"] = status.State.ToString(),
        ["ahead"] = status.Comparison?.Ahead,   // builds from source: commits against the release
        ["behind"] = status.Comparison?.Behind,
        ["latest"] = status.Latest?.Version,
        ["url"] = status.Latest?.Url,
        ["checkedAt"] = status.CheckedAt?.ToUnixTimeMilliseconds(),
        ["failed"] = status.Failed,
        ["automatic"] = automatic,
    };

    // === Accounts ===

    private JsonArray Accounts()
    {
        var list = new JsonArray();
        foreach (var a in accounts.Accounts)
        {
            var auth = a.Auth;
            list.Add((JsonNode)new JsonObject
            {
                ["key"] = a.Key,
                ["main"] = a.IsMain,
                ["login"] = auth.IsLoggedIn ? auth.State.Login : null,
                ["loginUrl"] = auth.PendingLoginUrl,
                ["running"] = a.Worker is not null,
            });
        }
        // Listed in config but not running (disabled or broken): still shown so they can be turned on
        var running = accounts.Accounts.Select(a => a.Key).ToHashSet();
        foreach (var a in options.CurrentValue.Accounts.Where(a => !running.Contains(AccountsSupervisor.KeyOf(a.Name))))
            list.Add((JsonNode)new JsonObject
            {
                ["key"] = AccountsSupervisor.KeyOf(a.Name),
                ["main"] = false,
                ["login"] = null,
                ["disabled"] = !a.Enabled,
                ["running"] = false,
            });
        return list;
    }

    /// <summary>A normalized account key: 1-32 of a-z 0-9 _ -, and not the main account's key.</summary>
    internal static bool IsValidAccountName(string key) => AccountNameRegex().IsMatch(key) && key != AccountsSupervisor.MainKey;

    private JsonObject AddAccount(JsonNode? body)
    {
        var name = AccountsSupervisor.KeyOf(body?["name"]?.GetValue<string>() ?? "");
        if (!IsValidAccountName(name))
            throw new InvalidDataException("Name: 1-32 characters, a-z 0-9 _ -, not \"main\"");
        if (options.CurrentValue.Accounts.Any(a => AccountsSupervisor.KeyOf(a.Name) == name))
            throw new InvalidDataException($"Account {name} already exists");

        var file = accounts.ConfigFileOf(new AccountOptions { Name = name });
        if (!File.Exists(file))
        {
            // Start the new account with the main account's drops games, no channels yet
            var games = new JsonArray();
            foreach (var g in options.CurrentValue.Drops.Games)
                games.Add((JsonNode)g);
            ConfigStore.Update(file, root =>
            {
                root["version"] = ConfigUpgrade.CurrentVersion;
                root["channels"] = new JsonArray();
                root["followers"] = false;
                root["priority"] = new JsonArray("Drops", "Streak", "Order");
                root["drops"] = new JsonObject { ["games"] = games };
            });
        }
        ConfigStore.Update(mainPaths.ConfigFile, root =>
        {
            if (root["accounts"] is not JsonArray list)
                root["accounts"] = list = [];
            list.Add((JsonNode)new JsonObject { ["name"] = name });
        });
        logger.LogInformation("Account {Name} added from the dashboard ({File})", name, file);
        return new JsonObject { ["ok"] = true, ["key"] = name };
    }

    /// <summary>Takes the account out of the list; its folder (token, history) stays on disk.</summary>
    private JsonObject RemoveAccount(string? key)
    {
        if (string.IsNullOrEmpty(key) || key == AccountsSupervisor.MainKey)
            throw new InvalidDataException("The main account can't be removed");
        ConfigStore.Update(mainPaths.ConfigFile, root =>
        {
            if (root["accounts"] is not JsonArray list)
                return;
            foreach (var item in list.Where(i => AccountsSupervisor.KeyOf(i?["name"]?.GetValue<string>() ?? "") == key).ToList())
                list.Remove(item);
        });
        logger.LogInformation("Account {Name} removed from the dashboard (its folder is kept)", key);
        return new JsonObject { ["ok"] = true };
    }

    // === Config ===

    /// <summary>The sections the settings page edits, straight from the file.</summary>
    private static readonly string[] EditableKeys = ["channels", "followers", "blacklist", "priority", "defaults", "drops"];

    private static JsonObject ReadConfig(AccountRuntime account)
    {
        var root = ConfigStore.Read(account.ConfigFile);
        var result = new JsonObject { ["file"] = account.ConfigFile };
        foreach (var key in EditableKeys)
            result[key] = root[key]?.DeepClone();
        return result;
    }

    private JsonObject SaveConfig(AccountRuntime account, JsonNode? body)
    {
        if (body is not JsonObject changes)
            throw new InvalidDataException("Expected a JSON object");
        if (changes["channels"] is { } channels and not JsonArray)
            throw new InvalidDataException("\"channels\" must be a list");
        ConfigStore.Update(account.ConfigFile, root => ApplyConfigChanges(root, changes));
        logger.LogInformation("Settings of {Account} saved from the dashboard", Label(account));
        return new JsonObject { ["ok"] = true };
    }

    /// <summary>Copies only the editable sections from the page into the config; null removes a section.
    /// Anything else in the request (dataDir, accounts, dashboard...) is ignored.</summary>
    internal static void ApplyConfigChanges(JsonObject root, JsonObject changes)
    {
        foreach (var key in EditableKeys)
            if (changes.ContainsKey(key))
            {
                var value = changes[key]?.DeepClone();
                if (value is null)
                    root.Remove(key);
                else
                    root[key] = value;
            }
    }

    // === Notifications ===

    private JsonObject SaveNotifications(JsonNode? body)
    {
        if (body is not JsonObject page)
            throw new InvalidDataException("Expected a JSON object");
        var saved = NotificationSettings.FromPage(page, options.CurrentValue.Notifications);
        ConfigStore.Update(mainPaths.ConfigFile, root => root["notifications"] = NotificationSettings.ForFile(saved));
        logger.LogInformation("Notification settings saved from the dashboard");
        return new JsonObject { ["ok"] = true };
    }

    /// <summary>Sends a test with what is in the form now, saved or not. Telegram without a chat: looks up who wrote
    /// to the bot last and returns that chat for the form.</summary>
    private async Task<JsonObject> TestNotificationAsync(string? name, JsonNode? body, CancellationToken ct)
    {
        if (!Enum.TryParse<NotificationTarget>(name, ignoreCase: true, out var target) || !Enum.IsDefined(target) || body is not JsonObject page)
            throw new InvalidDataException("Expected a target and a JSON object");
        var form = NotificationSettings.FromPage(page, options.CurrentValue.Notifications);
        var result = new JsonObject();
        if (target == NotificationTarget.Telegram && form.Telegram.ChatId.Length == 0)
        {
            var (id, chat, error) = await notifier.Sender.FindTelegramChatAsync(form, ct);
            if (id is null)
                return new JsonObject { ["ok"] = false, ["error"] = error, ["noChat"] = error is null };
            form.Telegram.ChatId = id;
            result["chatId"] = id;
            result["chatName"] = chat;
        }
        var test = new Notification(NotificationEvent.UpdateAvailable, "test", null, null,
            Notifier.Text(form.Language, "n.test", []), "", [], DateTimeOffset.UtcNow);
        var sent = await notifier.Sender.SendAsync(form, target, test, ct);
        result["ok"] = sent.Error is null;
        result["error"] = sent.Error;
        return result;
    }

    private static string Label(AccountRuntime account) => account.Auth.IsLoggedIn ? account.Auth.State.Login : account.Key;

    // === Search ===

    /// <summary>Twitch channel search, as in the site's search box (anonymous web GQL).</summary>
    private async Task<JsonArray> SearchAsync(string text, CancellationToken ct) =>
        await SearchAsync(_http, text, ct, json => logger.LogDebug("Channel search: unexpected response {Data}", GqlClient.Truncate(json, 300))) ?? [];

    /// <summary>
    /// Sends the search; null if Twitch didn't answer with a channel list. Twitch sometimes answers the first
    /// request of a fresh process with an empty <c>{"data":{}}</c>, so an empty answer is retried once.
    /// </summary>
    internal static Task<JsonArray?> SearchAsync(HttpClient http, string text, CancellationToken ct, Action<JsonNode?>? onUnexpected = null) =>
        SendSearchAsync(http, () => SearchRequest(text), ParseSearch, ct, onUnexpected);

    /// <summary>Twitch game (category) search, for the drops game list: gives the exact names drops match on.</summary>
    internal static Task<JsonArray?> SearchGamesAsync(HttpClient http, string text, CancellationToken ct, Action<JsonNode?>? onUnexpected = null) =>
        SendSearchAsync(http, () => GameSearchRequest(text), ParseGameSearch, ct, onUnexpected);

    private static async Task<JsonArray?> SendSearchAsync(HttpClient http, Func<HttpRequestMessage?> makeRequest,
        Func<JsonNode?, JsonArray?> parse, CancellationToken ct, Action<JsonNode?>? onUnexpected)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            if (makeRequest() is not { } request)
                return [];
            JsonNode? json;
            using (request)
            using (var response = await http.SendAsync(request, ct))
                json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            if (parse(json) is { } result)
                return result;
            onUnexpected?.Invoke(json);
        }
        return null;
    }

    /// <summary>The anonymous web GQL channel search request; null for queries shorter than 2 characters.</summary>
    internal static HttpRequestMessage? SearchRequest(string text) =>
        SearchRequest(text, "channels{items{login displayName followers{totalCount} stream{game{displayName}} profileImageURL(width:50)}}");

    /// <summary>The anonymous web GQL game search request; null for queries shorter than 2 characters.</summary>
    internal static HttpRequestMessage? GameSearchRequest(string text) =>
        SearchRequest(text, "games{items{name displayName boxArtURL(width:40,height:53) viewersCount}}");

    private static HttpRequestMessage? SearchRequest(string text, string fields)
    {
        text = text.Trim();
        if (text.Length < 2)
            return null;
        var payload = new JsonObject
        {
            ["query"] = "query($q:String!){searchFor(userQuery:$q,platform:\"web\"){" + fields + "}}",
            ["variables"] = new JsonObject { ["q"] = text },
        };
        var request = new HttpRequestMessage(HttpMethod.Post, "https://gql.twitch.tv/gql")
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        // As the Android app, like the miner: since 2026-12-18 Twitch wants an integrity token for the web client's search
        request.Headers.TryAddWithoutValidation("Client-Id", TwitchConstants.ClientId);
        return request;
    }

    /// <summary>Up to 10 channels from a search response; null if the response has no channel list.</summary>
    internal static JsonArray? ParseSearch(JsonNode? json)
    {
        if (json?["data"]?["searchFor"]?["channels"]?["items"] is not JsonArray items)
            return null;
        var result = new JsonArray();
        foreach (var item in items.Take(10))
        {
            if (item?["login"]?.GetValue<string>() is not { } login)
                continue;
            result.Add((JsonNode)new JsonObject
            {
                ["login"] = login,
                ["name"] = item["displayName"]?.GetValue<string>() ?? login,
                ["followers"] = item["followers"]?["totalCount"]?.GetValue<int>() ?? 0,
                ["live"] = item["stream"] is JsonObject,
                ["game"] = item["stream"]?["game"]?["displayName"]?.GetValue<string>(),
                ["avatar"] = item["profileImageURL"]?.GetValue<string>(),
            });
        }
        return result;
    }

    /// <summary>Up to 10 games from a game search response; null if the response has no game list.</summary>
    internal static JsonArray? ParseGameSearch(JsonNode? json)
    {
        if (json?["data"]?["searchFor"]?["games"]?["items"] is not JsonArray items)
            return null;
        var result = new JsonArray();
        foreach (var item in items)
        {
            var name = item?["displayName"]?.GetValue<string>() ?? item?["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name))
                continue;
            result.Add((JsonNode)new JsonObject
            {
                ["name"] = name,
                ["box"] = item!["boxArtURL"]?.GetValue<string>(),
                ["viewers"] = item["viewersCount"]?.GetValue<int>() ?? 0,
            });
            if (result.Count == 10)
                break;
        }
        return result;
    }

    // === Status and charts ===

    private JsonObject Status(AccountRuntime account)
    {
        var now = DateTimeOffset.UtcNow;
        var services = account.Services;
        var registry = services.GetRequiredService<ChannelRegistry>();
        var watched = services.GetRequiredService<WatchLoop>().WatchedLogins;
        var hunter = services.GetRequiredService<DropsHunter>();
        var analytics = services.GetRequiredService<AnalyticsStore>();
        var config = services.GetRequiredService<IOptionsMonitor<MinerOptions>>().CurrentValue;

        var channels = new JsonArray();
        foreach (var c in registry.All.OrderBy(c => c.Source == ChannelSource.Drops).ThenBy(c => c.Order))
        {
            var session = new JsonObject();
            foreach (var (reason, h) in c.History.OrderBy(h => h.Key))
                session[reason] = new JsonObject { ["count"] = h.Count, ["amount"] = h.Amount };
            channels.Add((JsonNode)new JsonObject
            {
                ["login"] = c.Login,
                ["points"] = c.Points,
                ["online"] = c.IsOnline,
                ["watching"] = watched.Contains(c.Login),
                ["source"] = c.Source.ToString(),
                ["game"] = c.IsOnline ? c.Game?.DisplayName : null,
                ["title"] = c.IsOnline ? c.Title : null,
                ["streakMissing"] = c.IsOnline && c.WatchStreakMissing,
                ["gained"] = c.History.Values.Sum(h => h.Amount),
                ["session"] = session,
            });
        }
        // Channels switched off in config: listed, not mined
        var disabled = new JsonArray();
        foreach (var c in config.Channels.Where(c => !c.Enabled))
            disabled.Add((JsonNode)c.Login.Trim().ToLowerInvariant());

        // History files of channels no longer mined still get a chart
        var known = registry.All.Select(c => c.Login).Concat(disabled.Select(d => d!.GetValue<string>())).ToHashSet();
        var archived = new JsonArray();
        foreach (var login in analytics.KnownLogins().Where(l => !known.Contains(l)).Order())
            archived.Add((JsonNode)login);

        var campaigns = new JsonArray();
        foreach (var campaign in hunter.Campaigns.Where(c => c.IsActiveNow(now)).OrderBy(c => c.EndAt))
        {
            var drops = new JsonArray();
            foreach (var drop in campaign.Drops.OrderBy(d => d.RequiredMinutes))
                drops.Add((JsonNode)new JsonObject
                {
                    ["name"] = drop.Name,
                    ["current"] = drop.CurrentMinutes,
                    ["required"] = drop.RequiredMinutes,
                    ["claimed"] = drop.IsClaimed,
                });
            campaigns.Add((JsonNode)new JsonObject
            {
                ["game"] = campaign.Game.DisplayName,
                ["name"] = campaign.Name,
                ["endAt"] = campaign.EndAt.ToUnixTimeMilliseconds(),
                ["linked"] = campaign.IsAccountLinked,
                ["drops"] = drops,
            });
        }

        return new JsonObject
        {
            ["user"] = account.Auth.IsLoggedIn ? account.Auth.State.Login : null,
            ["loginUrl"] = account.Auth.PendingLoginUrl,
            ["startedAt"] = StartedAt.ToUnixTimeMilliseconds(),
            ["now"] = now.ToUnixTimeMilliseconds(),
            ["channels"] = channels,
            ["disabled"] = disabled,
            ["archived"] = archived,
            ["campaigns"] = campaigns,
        };
    }

    /// <summary>Bet results of an account: in total, per channel and per strategy, plus what the limits say right now.</summary>
    private static JsonObject Bets(AccountRuntime account, double days)
    {
        var analytics = account.Services.GetRequiredService<AnalyticsStore>();
        var registry = account.Services.GetRequiredService<ChannelRegistry>();
        var now = DateTimeOffset.Now;
        var since = days <= 0 ? 0 : now.AddDays(-days).ToUnixTimeMilliseconds();
        var all = new List<BetRecord>();
        var channels = new List<(BetTotals Totals, JsonObject Row)>();
        foreach (var login in analytics.KnownLogins())
        {
            var history = analytics.ReadBets(login);
            var bets = history.Where(b => b.Time >= since).ToList();
            all.AddRange(bets);
            var totals = BetHistory.Totals(bets);
            var row = BetRow(totals);
            row["login"] = login;
            var settings = registry.GetByLogin(login)?.Settings;
            var limits = settings is { MakePredictions: true, Bet: { } bet }
                ? BetHistory.Limits(history, new Dictionary<string, int>(), bet, now) : null;
            row["pausedUntil"] = limits?.PausedUntil?.ToUnixTimeMilliseconds();
            row["limitUsed"] = limits?.Allowance < PredictionService.MinimumBet;
            if (totals.Won + totals.Lost + totals.Refunded > 0 || limits?.PausedUntil is not null)
                channels.Add((totals, row));
        }
        var result = BetRow(BetHistory.Totals(all));
        result["channels"] = new JsonArray(channels.OrderByDescending(c => c.Totals.Net).Select(c => (JsonNode?)c.Row).ToArray());
        result["strategies"] = new JsonArray(all.Where(b => b.Type != "PREDICTION_MADE").GroupBy(b => b.Strategy)
            .Select(g => (g.Key, Totals: BetHistory.Totals(g)))
            .OrderBy(g => g.Key is null).ThenByDescending(g => g.Totals.Net)
            .Select(g =>
            {
                var row = BetRow(g.Totals);
                row["strategy"] = g.Key; // null: bets from before the strategy was recorded
                return (JsonNode?)row;
            }).ToArray());
        return result;
    }

    private static JsonObject BetRow(BetTotals t) => new() { ["won"] = t.Won, ["lost"] = t.Lost, ["refunded"] = t.Refunded, ["net"] = t.Net };

    private static JsonObject Series(AccountRuntime account, string login, double days)
    {
        var analytics = account.Services.GetRequiredService<AnalyticsStore>();
        var since = days <= 0 ? DateTimeOffset.MinValue : DateTimeOffset.UtcNow.AddDays(-days);
        var (series, annotations, first) = analytics.Read(login, since);
        var points = new JsonArray();
        foreach (var s in series)
            points.Add((JsonNode)new JsonArray(s.Time, s.Balance, s.Reason));
        var marks = new JsonArray();
        foreach (var a in annotations)
            marks.Add((JsonNode)new JsonObject { ["x"] = a.Time, ["type"] = a.Type, ["text"] = a.Text });
        return new JsonObject { ["login"] = login, ["first"] = first, ["series"] = points, ["annotations"] = marks };
    }
}
