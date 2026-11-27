using System.Text.Json.Nodes;

namespace CC2Moonraker;

internal sealed class TelemetryStore(PrinterState state) : BackgroundService
{
    private readonly object sync = new();
    private readonly Queue<JsonObject> gcode = new();
    private readonly Dictionary<string, Queue<(double Temperature, double? Target)>> temperatures = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var snapshot = state.Snapshot();
                if (!snapshot.Connected)
                {
                    lock (sync) temperatures.Clear();
                    continue;
                }
                lock (sync)
                    foreach (var (name, value) in snapshot.Objects)
                    {
                        if (JsonData.Number(value?["temperature"]) is not { } temperature) continue;
                        if (!temperatures.TryGetValue(name, out var history)) temperatures[name] = history = new();
                        history.Enqueue((temperature, JsonData.Number(value?["target"])));
                        while (history.Count > 1200) history.Dequeue();
                    }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public void AddGcode(string message, string type)
    {
        lock (sync)
        {
            gcode.Enqueue(new JsonObject
            {
                ["message"] = message, ["type"] = type, ["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
            });
            while (gcode.Count > 1000) gcode.Dequeue();
        }
    }

    public JsonObject Gcode(int count)
    {
        if (count is < 0 or > 1000) throw new BridgeException(400, "G-code count must be between 0 and 1000.");
        lock (sync) return new JsonObject
        {
            ["gcode_store"] = new JsonArray(gcode.TakeLast(count).Select(item => item.DeepClone()).ToArray())
        };
    }

    public JsonObject Temperatures()
    {
        lock (sync)
        {
            var result = new JsonObject();
            foreach (var (name, history) in temperatures)
            {
                var data = new JsonObject
                {
                    ["temperatures"] = new JsonArray(history.Select(item => JsonValue.Create(item.Temperature)).ToArray())
                };
                if (history.All(item => item.Target is not null))
                    data["targets"] = new JsonArray(history.Select(item => JsonValue.Create(item.Target)).ToArray());
                result[name] = data;
            }
            return result;
        }
    }
}
