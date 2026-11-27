using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace CC2Moonraker;

internal sealed class MoonrakerApi(BridgeOptions options, PrinterState state, Cc2Printer printer,
    GcodeFiles files, BridgeDatabase database, GcodeTranslator gcode, TelemetryStore telemetry,
    BridgeAuthentication authentication, WebSocketHub hub)
{
    public const string Version = "v0.2.0-cc2moonraker";

    public async Task<JsonNode?> InvokeAsync(string method, JsonObject parameters, WebSocketHub.Client? client,
        CancellationToken cancellationToken)
    {
        switch (method)
        {
            case "server.info": return ServerInfo();
            case "server.config": return new JsonObject
            {
                ["config"] = new JsonObject
                {
                    ["file_manager"] = new JsonObject { ["queue_gcode_uploads"] = false },
                    ["authorization"] = new JsonObject { ["force_logins"] = authentication.Required },
                    ["server"] = new JsonObject { ["max_upload_size"] = options.MaxUploadBytes / 1024 / 1024 }
                },
                ["orig"] = new JsonObject(), ["files"] = new JsonArray()
            };
            case "server.connection.identify":
                if (client is null) throw new BridgeException(400, "Identification requires a WebSocket.");
                client.Name = JsonData.RequiredString(parameters, "client_name");
                return new JsonObject { ["connection_id"] = client.Id };
            case "server.websocket.id":
                return new JsonObject { ["websocket_id"] = client?.Id ?? throw new BridgeException(400, "WebSocket required.") };
            case "printer.info":
                var info = Connected();
                return new JsonObject
                {
                    ["state"] = info.KlippyState, ["state_message"] = info.Message,
                    ["hostname"] = JsonData.String(info.Attributes["hostname"] ?? info.Attributes["host_name"]) ?? "CC2",
                    ["software_version"] = info.Attributes["software_version"]?["ota_version"]?.DeepClone(),
                    ["app"] = "CC2Moonraker"
                };
            case "printer.objects.list":
                return new JsonObject { ["objects"] = new JsonArray(Connected().Objects.Select(item => JsonValue.Create(item.Key)).ToArray()) };
            case "printer.objects.query":
                var snapshot = Connected();
                return new JsonObject
                {
                    ["status"] = JsonData.Filter(snapshot.Objects, Selection(parameters)), ["eventtime"] = snapshot.EventTime
                };
            case "printer.objects.subscribe": return hub.Subscribe(client, Selection(parameters));
            case "printer.gcode.help":
                return new JsonObject(GcodeTranslator.Commands().Select(item =>
                    new KeyValuePair<string, JsonNode?>(item.Key, item.Value?["help"]?.DeepClone())));
            case "printer.gcode.script":
                await gcode.ExecuteAsync(JsonData.RequiredString(parameters, "script"), cancellationToken);
                return JsonValue.Create("ok");
            case "printer.print.start":
                await files.StartAsync(JsonData.RequiredString(parameters, "filename"), cancellationToken);
                return JsonValue.Create("ok");
            case "printer.print.pause": case "printer.print.resume": case "printer.print.cancel":
                await gcode.ExecuteAsync(method switch
                { "printer.print.pause" => "PAUSE", "printer.print.resume" => "RESUME", _ => "CANCEL_PRINT" }, cancellationToken);
                return JsonValue.Create("ok");
            case "printer.emergency_stop": case "printer.restart": case "printer.firmware_restart":
                throw new BridgeException(501, "No verified CC2 equivalent is implemented. Cancel-print is not an emergency stop; nothing was sent.");
            case "server.files.roots":
                return new JsonArray(new JsonObject { ["name"] = "gcodes", ["permissions"] = "rw" });
            case "server.files.list":
                if (JsonData.String(parameters["root"]) is { } root && root != "gcodes")
                    throw new BridgeException(400, "Only the gcodes root is supported.");
                return files.List();
            case "server.files.get_directory":
                return files.DirectoryInfo(JsonData.String(parameters["path"]) ?? "gcodes");
            case "server.files.metadata": case "server.files.metascan":
                return files.Metadata(JsonData.RequiredString(parameters, "filename"));
            case "server.files.post_directory":
                var directory = files.MakeDirectory(JsonData.RequiredString(parameters, "path"));
                hub.Notify("notify_filelist_changed", directory);
                return directory;
            case "server.files.delete_file":
                var deleted = await files.DeleteAsync(JsonData.RequiredString(parameters, "path"), cancellationToken);
                hub.Notify("notify_filelist_changed", deleted);
                return deleted;
            case "server.database.list": return new JsonObject { ["namespaces"] = database.Namespaces() };
            case "server.database.get_item":
                var space = JsonData.RequiredString(parameters, "namespace");
                if (space == "lane_data") return CanvasLanes();
                return database.Get(space, JsonData.String(parameters["key"]));
            case "server.database.post_item":
                if (!parameters.ContainsKey("value")) throw new BridgeException(400, "Database value is required.");
                return database.Write(JsonData.RequiredString(parameters, "namespace"),
                    JsonData.RequiredString(parameters, "key"), parameters["value"]);
            case "server.database.delete_item":
                return database.Write(JsonData.RequiredString(parameters, "namespace"),
                    JsonData.RequiredString(parameters, "key"), null, true);
            case "server.temperature_store": return telemetry.Temperatures();
            case "server.gcode_store":
                if (parameters.ContainsKey("count") && JsonData.Integer(parameters["count"]) is null)
                    throw new BridgeException(400, "count must be an integer.");
                return telemetry.Gcode(JsonData.Integer(parameters["count"]) ?? 1000);
            case "server.webcams.list": return new JsonObject { ["webcams"] = new JsonArray() };
            case "machine.system_info": return SystemInfo();
            case "machine.proc_stats":
                using (var process = Process.GetCurrentProcess())
                    return new JsonObject
                    {
                        ["moonraker_stats"] = new JsonObject
                        {
                            ["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                            ["memory"] = process.WorkingSet64 / 1024, ["mem_units"] = "kB",
                            ["cpu_time"] = process.TotalProcessorTime.TotalSeconds
                        },
                        ["system_uptime"] = Environment.TickCount64 / 1000.0, ["cpu_temp"] = null,
                        ["throttled_state"] = null, ["network"] = new JsonObject(), ["system_cpu_usage"] = new JsonObject()
                    };
            case "access.oneshot_token": return JsonValue.Create(authentication.Oneshot());
            case "bridge.status": return new JsonObject
            {
                ["service"] = "CC2Moonraker", ["version"] = Version, ["frontend"] = "Mainsail v2.19.0",
                ["printer_configured"] = printer.Configured, ["printer_connected"] = state.Snapshot().Connected,
                ["state"] = state.Snapshot().KlippyState, ["message"] = state.Snapshot().Message,
                ["raw_gcode_passthrough"] = false, ["implementation"] = "partial"
            };
            default: throw new BridgeException(404, $"Moonraker method '{method}' is not implemented.");
        }
    }

    private PrinterSnapshot Connected()
    {
        var snapshot = state.Snapshot();
        if (!snapshot.Connected) throw new BridgeException(503, snapshot.Message);
        return snapshot;
    }

    public static JsonObject Selection(JsonObject parameters)
    {
        var selection = JsonData.Object(parameters["objects"], "objects");
        if (selection.Count > 128 || selection.Any(item => item.Key.Length > 128 ||
            item.Value is not null && (item.Value is not JsonArray fields || fields.Count > 128 ||
                fields.Any(field => JsonData.String(field) is null))))
            throw new BridgeException(400, "Invalid printer object selection.");
        return selection;
    }

    private JsonObject ServerInfo()
    {
        var snapshot = state.Snapshot();
        return new JsonObject
        {
            ["klippy_connected"] = snapshot.Connected, ["klippy_state"] = snapshot.KlippyState,
            ["components"] = new JsonArray("database", "file_manager", "klippy_apis", "machine", "data_store", "webcams"),
            ["failed_components"] = new JsonArray(), ["registered_directories"] = new JsonArray("gcodes"),
            ["warnings"] = new JsonArray("CC2Moonraker is a partial compatibility implementation; arbitrary G-code, firmware restart, emergency stop, and printer configuration editing are unsupported."),
            ["websocket_count"] = hub.Count, ["moonraker_version"] = Version,
            ["api_version"] = new JsonArray(1, 4, 0), ["api_version_string"] = "1.4.0",
            ["machine_name"] = JsonData.String(snapshot.Attributes["hostname"] ?? snapshot.Attributes["host_name"]) ?? "CC2Moonraker"
        };
    }

    private JsonObject CanvasLanes()
    {
        var canvas = Connected().Canvas["canvas_list"] as JsonArray;
        if (canvas is null) throw new BridgeException(404, "Canvas inventory is not available.");
        var lanes = new JsonObject();
        foreach (var unit in canvas.OfType<JsonObject>())
        {
            var unitId = JsonData.Integer(unit["canvas_id"]);
            if (unitId is null || JsonData.Integer(unit["connected"]) != 1 || unit["tray_list"] is not JsonArray trays) continue;
            foreach (var tray in trays.OfType<JsonObject>())
            {
                var trayId = JsonData.Integer(tray["tray_id"]);
                if (trayId is null) continue;
                var lane = unitId.Value * 4 + trayId.Value;
                lanes["lane" + lane] = new JsonObject
                {
                    ["lane"] = lane.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["color"] = JsonData.String(tray["filament_color"]),
                    ["material"] = JsonData.Integer(tray["status"]) is > 0 ? JsonData.String(tray["filament_type"]) : "",
                    ["nozzle_temp"] = tray["min_nozzle_temp"]?.DeepClone()
                };
            }
        }
        return new JsonObject { ["namespace"] = "lane_data", ["value"] = lanes };
    }

    private static JsonObject SystemInfo() => new()
    {
        ["system_info"] = new JsonObject
        {
            ["cpu_info"] = new JsonObject
            {
                ["cpu_count"] = Environment.ProcessorCount, ["bits"] = Environment.Is64BitProcess ? "64bit" : "32bit",
                ["processor"] = RuntimeInformation.ProcessArchitecture.ToString(), ["model"] = RuntimeInformation.OSDescription
            },
            ["distribution"] = new JsonObject { ["name"] = RuntimeInformation.OSDescription, ["id"] = "cc2moonraker-host" },
            ["service_state"] = new JsonObject(), ["virtualization"] = new JsonObject { ["virt_type"] = "unknown" },
            ["python"] = new JsonObject(), ["network"] = new JsonObject()
        }
    };
}
