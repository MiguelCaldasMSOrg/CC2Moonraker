using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Formatter;

namespace CC2Moonraker;

internal sealed class Cc2Printer(BridgeOptions options, PrinterState state, ILogger<Cc2Printer> logger) : BackgroundService
{
    private sealed record Pending(int Method, TaskCompletionSource<JsonObject> Completion);
    private readonly ConcurrentDictionary<int, Pending> pending = new();
    private volatile IMqttClient? client;
    private TaskCompletionSource<JsonObject>? registration;
    private string serial = "";
    private string clientId = "";
    private int nextId;
    private volatile bool registered;
    private long lastPong;

    public bool Configured => options.PrinterHost.Length != 0;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Configured) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            using var session = new MqttClientFactory().CreateMqttClient();
            client = session;
            try
            {
                serial = options.SerialNumber;
                if (serial.Length == 0)
                {
                    var discovery = await DiscoverAsync(stoppingToken);
                    serial = JsonData.RequiredString(discovery, "sn");
                    if (JsonData.Integer(discovery["token_status"]) == 1 && options.AccessCode.Length == 0)
                        throw new BridgeException(401, "CC2 requires an access code. Set Bridge:AccessCode; no default-login attempts were made.");
                }
                if (serial.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
                    throw new BridgeException(502, "CC2 returned an invalid serial number.");
                clientId = "1_PC_" + RandomNumberGenerator.GetInt32(1000, 10000);
                registration = new(TaskCreationOptions.RunContinuationsAsynchronously);
                session.ApplicationMessageReceivedAsync += HandleMessageAsync;
                var connectionOptions = new MqttClientOptionsBuilder()
                    .WithTcpServer(options.PrinterHost, options.MqttPort)
                    .WithClientId(clientId)
                    .WithCredentials("elegoo", options.AccessCode.Length == 0 ? "123456" : options.AccessCode)
                    .WithProtocolVersion(MqttProtocolVersion.V311)
                    .WithCleanSession()
                    .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
                    .Build();
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(options.RequestTimeoutSeconds));
                    var result = await session.ConnectAsync(connectionOptions, timeout.Token);
                    if (result.ResultCode != MqttClientConnectResultCode.Success)
                        throw new BridgeException(401, $"MQTT connection rejected: {result.ResultCode}.");
                }
                var subscription = new MqttClientSubscribeOptionsBuilder();
                foreach (var topic in new[]
                {
                    $"elegoo/{serial}/{clientId}/api_response",
                    $"elegoo/{serial}/api_status",
                    $"elegoo/{serial}/{clientId}_req/register_response"
                })
                    subscription.WithTopicFilter(topic);
                var subscribed = await session.SubscribeAsync(subscription.Build(), stoppingToken);
                if (subscribed.Items.Any(item => (int)item.ResultCode >= 128))
                    throw new BridgeException(503, "CC2 rejected an MQTT subscription.");
                await PublishAsync($"elegoo/{serial}/api_register", new JsonObject
                {
                    ["client_id"] = clientId, ["request_id"] = clientId + "_req"
                }, stoppingToken);
                var registeredResponse = await registration.Task.WaitAsync(
                    TimeSpan.FromSeconds(options.RequestTimeoutSeconds), stoppingToken);
                if (JsonData.String(registeredResponse["client_id"]) != clientId ||
                    JsonData.String(registeredResponse["error"]) != "ok")
                    throw new BridgeException(503, "CC2 rejected client registration (check its connection limit).");
                registered = true;
                Interlocked.Exchange(ref lastPong, Stopwatch.GetTimestamp());
                await PublishAsync(CommandTopic, new JsonObject { ["type"] = "PING" }, stoppingToken);
                state.SetAttributes(await RequestAsync(1001, new(), stoppingToken));
                await RequestAsync(1002, new(), stoppingToken);
                logger.LogInformation("CC2 MQTT registration and initial status succeeded.");
                var canvasSupported = await RefreshCanvasAsync(stoppingToken);
                var lastHeartbeat = Stopwatch.GetTimestamp();
                var lastCanvas = lastHeartbeat;
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.PollSeconds));
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    if (!session.IsConnected) throw new BridgeException(503, "CC2 MQTT connection was lost.");
                    if (Stopwatch.GetElapsedTime(Interlocked.Read(ref lastPong)).TotalSeconds > 65)
                        throw new BridgeException(504, "CC2 application heartbeat timed out.");
                    if (Stopwatch.GetElapsedTime(lastHeartbeat).TotalSeconds >= 10)
                    {
                        await PublishAsync(CommandTopic, new JsonObject { ["type"] = "PING" }, stoppingToken);
                        lastHeartbeat = Stopwatch.GetTimestamp();
                    }
                    await RequestAsync(1002, new(), stoppingToken);
                    if (canvasSupported && Stopwatch.GetElapsedTime(lastCanvas).TotalSeconds >= 10)
                    {
                        canvasSupported = await RefreshCanvasAsync(stoppingToken);
                        lastCanvas = Stopwatch.GetTimestamp();
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error) when (error is BridgeException or MqttCommunicationException or
                SocketException or IOException or TimeoutException or OperationCanceledException or JsonException)
            {
                var description = error is BridgeException ? error.Message :
                    "CC2 connection failed or timed out; inspect the local log and printer network/access settings.";
                state.SetConnection(false, description);
                logger.LogWarning(error, "CC2 session failed. Read-only connection setup will be retried; commands are never retried.");
            }
            finally
            {
                registered = false;
                foreach (var request in pending.Values)
                    request.Completion.TrySetException(new BridgeException(503,
                        "CC2 disconnected before acknowledgment. The operation's result is uncertain; it was not retried."));
                client = null;
                if (session.IsConnected)
                {
                    try
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await session.DisconnectAsync(new MqttClientDisconnectOptions(), timeout.Token);
                    }
                    catch (Exception error) when (error is MqttCommunicationException or OperationCanceledException)
                    {
                        logger.LogDebug(error, "MQTT disconnect did not finish before session disposal.");
                    }
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
        state.SetConnection(false, "CC2 connection stopped.");
    }

    public async Task<JsonObject> RequestAsync(int method, JsonObject parameters, CancellationToken cancellationToken)
    {
        if (!registered || client?.IsConnected != true)
            throw new BridgeException(503, state.Snapshot().Message);
        var id = Interlocked.Increment(ref nextId);
        var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.TryAdd(id, new(method, completion)))
            throw new InvalidOperationException("Duplicate CC2 request ID.");
        try
        {
            await PublishAsync(CommandTopic, new JsonObject
            {
                ["id"] = id, ["method"] = method, ["params"] = parameters.DeepClone()
            }, cancellationToken);
            try
            {
                return await completion.Task.WaitAsync(TimeSpan.FromSeconds(options.RequestTimeoutSeconds), cancellationToken);
            }
            catch (TimeoutException)
            {
                throw new BridgeException(504, $"CC2 did not acknowledge method {method}. Its result is uncertain; it was not retried.");
            }
        }
        catch (MqttCommunicationException error)
        {
            logger.LogWarning(error, "CC2 transport failed while sending a correlated request.");
            throw new BridgeException(503, "CC2 transport failed before acknowledgment. The result is uncertain; the request was not retried.");
        }
        finally { pending.TryRemove(id, out _); }
    }

    private string CommandTopic => $"elegoo/{serial}/{clientId}/api_request";

    private async Task PublishAsync(string topic, JsonObject payload, CancellationToken cancellationToken)
    {
        var active = client;
        if (active?.IsConnected != true) throw new BridgeException(503, "CC2 is disconnected.");
        await active.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(topic)
            .WithPayload(payload.ToJsonString()).Build(), cancellationToken);
    }

    private Task HandleMessageAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        try
        {
            if (args.ApplicationMessage.Payload.Length > 1024 * 1024)
                throw new JsonException("CC2 MQTT payload exceeded 1 MiB.");
            var payload = JsonData.ParseObject(Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()));
            if (args.ApplicationMessage.Topic.EndsWith("/register_response", StringComparison.Ordinal))
            {
                registration?.TrySetResult(payload);
                return Task.CompletedTask;
            }
            if (JsonData.String(payload["type"]) == "PONG")
            {
                Interlocked.Exchange(ref lastPong, Stopwatch.GetTimestamp());
                return Task.CompletedTask;
            }
            var method = JsonData.Integer(payload["method"]);
            var id = JsonData.Integer(payload["id"]);
            if (method == 6000 && payload["result"] is JsonObject delta)
            {
                state.Update(delta, false);
                return Task.CompletedTask;
            }
            if (id is null || !pending.TryGetValue(id.Value, out var request) || request.Method != method)
                return Task.CompletedTask;
            if (payload["result"] is not JsonObject result || JsonData.Integer(result["error_code"]) is not { } code)
                request.Completion.TrySetException(new BridgeException(502, "CC2 response omitted result.error_code."));
            else if (code != 0)
                request.Completion.TrySetException(new BridgeException(code switch { 1000 => 401, 1001 => 501, 1003 => 400, _ => 502 },
                    $"CC2 method {method} failed with error code {code}."));
            else
            {
                if (method == 1002) state.Update(result, true);
                request.Completion.TrySetResult(result);
            }
        }
        catch (JsonException error)
        {
            logger.LogWarning(error, "Rejected malformed CC2 telemetry; no commands were inferred from it.");
        }
        return Task.CompletedTask;
    }

    private async Task<bool> RefreshCanvasAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await RequestAsync(2005, new(), cancellationToken);
            state.SetCanvas(result["canvas_info"] is JsonObject canvas ? canvas :
                throw new BridgeException(502, "CC2 Canvas response omitted canvas_info."));
            return true;
        }
        catch (BridgeException error) when (error.Status == 501)
        {
            logger.LogInformation("CC2 firmware does not expose Canvas status.");
            return false;
        }
    }

    private async Task<JsonObject> DiscoverAsync(CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(options.PrinterHost, cancellationToken);
        var address = addresses.FirstOrDefault(value => value.AddressFamily == AddressFamily.InterNetwork) ??
            throw new BridgeException(503, "CC2 discovery requires an IPv4 address; configure SerialNumber to bypass it.");
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        await udp.SendAsync(Encoding.UTF8.GetBytes("{\"id\":0,\"method\":7000}"),
            new IPEndPoint(address, options.DiscoveryPort), cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.RequestTimeoutSeconds));
        while (true)
        {
            var response = await udp.ReceiveAsync(timeout.Token);
            if (!response.RemoteEndPoint.Address.Equals(address)) continue;
            var document = JsonData.ParseObject(Encoding.UTF8.GetString(response.Buffer));
            return document["result"] as JsonObject ??
                throw new BridgeException(502, "CC2 discovery response omitted result.");
        }
    }
}
