using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using TwitchMiner.Twitch;

namespace TwitchMiner.PubSub;

/// <summary>A PubSub topic such as "raid.123". User topics need the auth token.</summary>
public readonly record struct Topic(string Name, string Id, bool IsUserTopic)
{
    public override string ToString() => $"{Name}.{Id}";
}

/// <summary>A decoded PubSub message: the topic name, the id after the dot and the inner message JSON.</summary>
public sealed record PubSubMessage(string TopicName, string TopicId, JsonNode Message)
{
    public string? Type => Message["type"]?.GetValue<string>();
    public JsonNode? Data => Message["data"];
}

/// <summary>
/// Connections to Twitch PubSub. Twitch allows 50 topics per connection, so topics are spread
/// over as many connections as needed. Each connection reconnects by itself.
/// </summary>
public sealed class PubSubPool(AuthService auth, ILoggerFactory loggerFactory) : IAsyncDisposable
{
    private const int MaxTopicsPerConnection = 50;

    private readonly List<PubSubConnection> _connections = [];
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<PubSubMessage> _messages = System.Threading.Channels.Channel.CreateUnbounded<PubSubMessage>(
        new UnboundedChannelOptions { SingleReader = true });

    public ChannelReader<PubSubMessage> Messages => _messages.Reader;

    public void Listen(Topic topic)
    {
        lock (_lock)
        {
            if (_connections.Any(c => c.Has(topic)))
                return;
            var connection = _connections.FirstOrDefault(c => c.TopicCount < MaxTopicsPerConnection);
            if (connection is null)
            {
                connection = new PubSubConnection(_connections.Count, auth, _messages.Writer,
                    loggerFactory.CreateLogger<PubSubConnection>());
                _connections.Add(connection);
                connection.Start(_cts.Token);
            }
            connection.Add(topic);
        }
    }

    public void Unlisten(Topic topic)
    {
        lock (_lock)
            _connections.FirstOrDefault(c => c.Has(topic))?.Remove(topic);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        List<PubSubConnection> connections;
        lock (_lock)
            connections = [.. _connections];
        foreach (var connection in connections)
            await connection.StopAsync();
        _cts.Dispose();
    }
}

internal sealed class PubSubConnection(int index, AuthService auth, ChannelWriter<PubSubMessage> output, ILogger logger)
{
    /// <summary>Twitch drops a connection that hasn't pinged for 5 minutes.</summary>
    private static readonly TimeSpan PingInterval = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan PongTimeout = TimeSpan.FromSeconds(10);

    private readonly HashSet<Topic> _topics = [];
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ClientWebSocket? _socket;
    private Task? _loop;
    private DateTimeOffset _lastPong = DateTimeOffset.UtcNow;

    public int TopicCount { get { lock (_lock) return _topics.Count; } }

    public bool Has(Topic topic) { lock (_lock) return _topics.Contains(topic); }

    public void Start(CancellationToken ct) => _loop = Task.Run(() => RunAsync(ct), ct);

    public async Task StopAsync()
    {
        try
        {
            if (_socket is { State: WebSocketState.Open } socket)
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        }
        catch (WebSocketException) { }
        if (_loop is not null)
            await _loop.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    public void Add(Topic topic)
    {
        lock (_lock)
            if (!_topics.Add(topic))
                return;
        _ = SendTopicAsync("LISTEN", topic);
    }

    public void Remove(Topic topic)
    {
        lock (_lock)
            if (!_topics.Remove(topic))
                return;
        _ = SendTopicAsync("UNLISTEN", topic);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            using var socket = new ClientWebSocket();
            _socket = socket;
            try
            {
                await socket.ConnectAsync(new Uri(TwitchConstants.PubSubUrl), ct);
                logger.LogDebug("PubSub #{Index} connected", index);
                backoff = TimeSpan.FromSeconds(1);
                _lastPong = DateTimeOffset.UtcNow;

                Topic[] topics;
                lock (_lock)
                    topics = [.. _topics];
                foreach (var topic in topics)
                    await SendTopicAsync("LISTEN", topic);

                using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var pinger = PingLoopAsync(sessionCts.Token);
                try
                {
                    await ReceiveLoopAsync(socket, sessionCts.Token);
                }
                finally
                {
                    await sessionCts.CancelAsync();
                    await pinger.ContinueWith(_ => { }, TaskScheduler.Default);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or HttpRequestException or OperationCanceledException)
            {
                logger.LogWarning("PubSub #{Index}: {Message}", index, ex.Message);
            }
            finally
            {
                _socket = null;
            }

            if (ct.IsCancellationRequested)
                break;
            var delay = backoff + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 1000));
            logger.LogInformation("PubSub #{Index} reconnecting in {Seconds:F0}s", index, delay.TotalSeconds);
            await Task.Delay(delay, ct).ContinueWith(_ => { }, TaskScheduler.Default);
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 120));
        }
    }

    private async Task PingLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(PingInterval + TimeSpan.FromSeconds(Random.Shared.Next(-20, 20)), ct);
            var sentAt = DateTimeOffset.UtcNow;
            await SendRawAsync("""{"type":"PING"}""", ct);
            await Task.Delay(PongTimeout, ct);
            if (_lastPong < sentAt)
            {
                logger.LogWarning("PubSub #{Index}: no PONG, reconnecting", index);
                _socket?.Abort();
                return;
            }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            message.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    logger.LogInformation("PubSub #{Index} closed by server: {Status}", index, result.CloseStatus);
                    return;
                }
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            if (!HandleFrame(text))
                return; // RECONNECT requested
        }
    }

    /// <returns>False when the server asks to reconnect.</returns>
    private bool HandleFrame(string text)
    {
        JsonNode? frame;
        try { frame = JsonNode.Parse(text); }
        catch (JsonException) { logger.LogDebug("PubSub #{Index}: bad frame {Text}", index, text); return true; }

        switch (frame?["type"]?.GetValue<string>())
        {
            case "PONG":
                _lastPong = DateTimeOffset.UtcNow;
                break;
            case "RECONNECT":
                logger.LogInformation("PubSub #{Index}: server requested reconnect", index);
                return false;
            case "RESPONSE":
                var error = frame["error"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(error))
                {
                    logger.LogError("PubSub #{Index} LISTEN error: {Error}{Hint}", index, error,
                        error == "ERR_BADAUTH" ? " (token rejected: delete data/auth.json and log in again)" : "");
                }
                break;
            case "MESSAGE":
                if (ParseMessage(frame) is { } message)
                    output.TryWrite(message);
                else
                    logger.LogDebug("PubSub #{Index}: bad message {Frame}", index, text);
                break;
        }
        return true;
    }

    /// <summary>A MESSAGE frame → topic name, the id after the first dot, and the inner JSON; null if malformed.</summary>
    internal static PubSubMessage? ParseMessage(JsonNode frame)
    {
        var topic = frame["data"]?["topic"]?.GetValue<string>();
        var inner = frame["data"]?["message"]?.GetValue<string>();
        if (topic is null || inner is null)
            return null;
        var dot = topic.IndexOf('.');
        if (dot <= 0)
            return null;
        try
        {
            return JsonNode.Parse(inner) is { } parsed ? new PubSubMessage(topic[..dot], topic[(dot + 1)..], parsed) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private Task SendTopicAsync(string type, Topic topic)
    {
        var data = new JsonObject { ["topics"] = new JsonArray(topic.ToString()) };
        if (topic.IsUserTopic)
            data["auth_token"] = auth.State.AccessToken;
        var request = new JsonObject
        {
            ["type"] = type,
            ["nonce"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(15)),
            ["data"] = data,
        };
        return SendRawAsync(request.ToJsonString(), CancellationToken.None);
    }

    private async Task SendRawAsync(string json, CancellationToken ct)
    {
        var socket = _socket;
        if (socket is not { State: WebSocketState.Open })
            return; // sent on (re)connect
        await _sendLock.WaitAsync(ct);
        try
        {
            await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            logger.LogDebug("PubSub #{Index} send failed: {Message}", index, ex.Message);
        }
        finally
        {
            _sendLock.Release();
        }
    }
}
