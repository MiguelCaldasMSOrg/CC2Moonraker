using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace CC2Moonraker;

internal sealed class WebSocketHub : IDisposable
{
    internal sealed class Client(long id, WebSocket socket)
    {
        public long Id { get; } = id;
        public WebSocket Socket { get; } = socket;
        public object Sync { get; } = new();
        public JsonObject Subscription { get; set; } = new();
        public JsonObject LastStatus { get; set; } = new();
        public string Name { get; set; } = "";
        public bool SubscriptionPending { get; set; }
        public JsonObject? PendingStatus { get; set; }
        public long LastVersion { get; set; }
        public Channel<JsonNode> Outgoing { get; } = Channel.CreateBounded<JsonNode>(
            new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    }

    private readonly ConcurrentDictionary<long, Client> clients = new();
    private readonly PrinterState state;
    private readonly ILogger<WebSocketHub> logger;
    private long nextClient;
    private string lastKlippyState;
    private readonly object eventSync = new();
    private long lastVersion;

    public WebSocketHub(PrinterState state, ILogger<WebSocketHub> logger)
    {
        this.state = state;
        this.logger = logger;
        lastKlippyState = state.Snapshot().KlippyState;
        state.Changed += OnState;
    }

    public int Count => clients.Count;

    public JsonObject Subscribe(Client? client, JsonObject selection)
    {
        if (client is null) throw new BridgeException(400, "Subscriptions require an associated WebSocket connection.");
        var snapshot = state.Snapshot();
        if (!snapshot.Connected) throw new BridgeException(503, snapshot.Message);
        var filtered = JsonData.Filter(snapshot.Objects, selection);
        client.Subscription = (JsonObject)selection.DeepClone();
        client.LastStatus = (JsonObject)filtered.DeepClone();
        client.SubscriptionPending = true;
        client.LastVersion = snapshot.Version;
        return new JsonObject { ["status"] = filtered, ["eventtime"] = snapshot.EventTime };
    }

    public void Notify(string method, JsonNode? parameter)
    {
        foreach (var client in clients.Values)
            Enqueue(client, Notification(method, new JsonArray(parameter?.DeepClone())));
    }

    private void OnState(PrinterSnapshot snapshot)
    {
        lock (eventSync) ProcessState(snapshot);
    }

    private void ProcessState(PrinterSnapshot snapshot)
    {
        if (snapshot.Version <= lastVersion) return;
        lastVersion = snapshot.Version;
        var lifecycle = snapshot.KlippyState != lastKlippyState ? snapshot.KlippyState switch
        {
            "ready" => "notify_klippy_ready",
            "disconnected" => "notify_klippy_disconnected",
            "shutdown" => "notify_klippy_shutdown",
            _ => null
        } : null;
        lastKlippyState = snapshot.KlippyState;
        foreach (var client in clients.Values)
            lock (client.Sync)
            {
                if (snapshot.Version <= client.LastVersion) continue;
                client.LastVersion = snapshot.Version;
                if (lifecycle is not null) Enqueue(client, Notification(lifecycle, new()));
                if (client.Subscription.Count == 0) continue;
                var filtered = JsonData.Filter(snapshot.Objects, client.Subscription);
                if (JsonNode.DeepEquals(filtered, client.LastStatus)) continue;
                client.LastStatus = (JsonObject)filtered.DeepClone();
                var notification = Notification("notify_status_update", new(filtered, JsonValue.Create(snapshot.EventTime)));
                if (client.SubscriptionPending) client.PendingStatus = notification;
                else Enqueue(client, notification);
            }
    }

    public async Task ServeAsync(HttpContext context, MoonrakerApi api)
    {
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var client = new Client(Interlocked.Increment(ref nextClient), socket);
        clients.TryAdd(client.Id, client);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var sender = SendAsync(client, lifetime.Token);
        var buffer = new byte[16 * 1024];
        try
        {
            while (!lifetime.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult frame;
                do
                {
                    frame = await socket.ReceiveAsync(buffer, lifetime.Token);
                    if (frame.MessageType == WebSocketMessageType.Close) return;
                    if (frame.MessageType != WebSocketMessageType.Text)
                        throw new BridgeException(400, "JSON-RPC requires WebSocket text frames.");
                    if (message.Length + frame.Count > 1024 * 1024)
                        throw new BridgeException(413, "WebSocket message exceeds 1 MiB.");
                    message.Write(buffer, 0, frame.Count);
                } while (!frame.EndOfMessage);
                JsonNode? input;
                try
                {
                    input = JsonNode.Parse(new UTF8Encoding(false, true).GetString(message.ToArray()),
                        documentOptions: new JsonDocumentOptions { MaxDepth = 32 });
                }
                catch (Exception error) when (error is JsonException or DecoderFallbackException)
                {
                    Enqueue(client, Error(null, -32700, "Parse error."));
                    continue;
                }
                if (input is JsonArray batch)
                {
                    if (batch.Count is 0 or > 64)
                    {
                        Enqueue(client, Error(null, -32600, "Invalid JSON-RPC batch."));
                        continue;
                    }
                    var responses = new JsonArray();
                    foreach (var request in batch)
                        if (await ProcessAsync(request, client, api, lifetime.Token) is { } response) responses.Add(response);
                    if (responses.Count != 0) Enqueue(client, responses);
                }
                else if (await ProcessAsync(input, client, api, lifetime.Token) is { } response)
                    Enqueue(client, response);
                lock (client.Sync)
                {
                    client.SubscriptionPending = false;
                    if (client.PendingStatus is { } update) Enqueue(client, update);
                    client.PendingStatus = null;
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (WebSocketException error) { logger.LogDebug(error, "WebSocket client disconnected."); }
        catch (BridgeException error) { logger.LogWarning("Closed invalid WebSocket input: {Reason}", error.Message); }
        finally
        {
            clients.TryRemove(client.Id, out _);
            lifetime.Cancel();
            client.Outgoing.Writer.TryComplete();
            try { await sender; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (WebSocketException error) { logger.LogDebug(error, "WebSocket sender disconnected."); }
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", timeout.Token);
                }
                catch (Exception error) when (error is WebSocketException or OperationCanceledException)
                { logger.LogDebug(error, "WebSocket close handshake did not complete."); }
            }
        }
    }

    private async Task<JsonObject?> ProcessAsync(JsonNode? input, Client client, MoonrakerApi api, CancellationToken token)
    {
        if (input is not JsonObject request || JsonData.String(request["jsonrpc"]) != "2.0" ||
            JsonData.String(request["method"]) is not { Length: > 0 } method ||
            (request["params"] is not null && request["params"] is not JsonObject) ||
            (request["id"] is not null && JsonData.String(request["id"]) is null && JsonData.Number(request["id"]) is null))
            return Error(null, -32600, "Invalid JSON-RPC request.");
        var notification = !request.ContainsKey("id");
        var id = request["id"];
        try
        {
            var parameters = request["params"] as JsonObject ?? new();
            if (method == "printer.objects.subscribe")
            {
                lock (client.Sync)
                {
                    var result = Subscribe(client, MoonrakerApi.Selection(parameters));
                    return notification ? null : Success(id, result);
                }
            }
            var value = await api.InvokeAsync(method, parameters, client, token);
            return notification ? null : Success(id, value);
        }
        catch (BridgeException error)
        {
            logger.LogInformation("Moonraker method {Method} rejected: {Reason}", method, error.Message);
            return notification ? null : Error(id, error.Status == 404 ? -32601 : error.Status, error.Message);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogError(error, "Moonraker method {Method} failed.", method);
            return notification ? null : Error(id, -32603, "Internal error; inspect the bridge log.");
        }
    }

    private static async Task SendAsync(Client client, CancellationToken token)
    {
        await foreach (var message in client.Outgoing.Reader.ReadAllAsync(token))
            await client.Socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()).AsMemory(),
                WebSocketMessageType.Text, true, token);
    }

    private void Enqueue(Client client, JsonNode message)
    {
        if (client.Outgoing.Writer.TryWrite(message)) return;
        logger.LogWarning("A slow WebSocket client exceeded its queue; disconnecting so it can resubscribe.");
        client.Socket.Abort();
    }

    private static JsonObject Notification(string method, JsonArray parameters) =>
        new() { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters };
    private static JsonObject Success(JsonNode? id, JsonNode? result) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };
    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    public void Dispose() => state.Changed -= OnState;
}
