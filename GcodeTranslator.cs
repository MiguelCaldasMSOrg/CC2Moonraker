using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CC2Moonraker;

internal sealed partial class GcodeTranslator(BridgeOptions options, Cc2Printer printer, GcodeFiles files,
    TelemetryStore telemetry, WebSocketHub hub)
{
    private sealed record Operation(int Method, JsonObject Parameters, string? Filename = null);
    private readonly SemaphoreSlim execution = new(1, 1);

    public static JsonObject Commands() => new()
    {
        ["PAUSE"] = new JsonObject { ["help"] = "Pause the CC2 print." },
        ["RESUME"] = new JsonObject { ["help"] = "Resume the CC2 print." },
        ["CANCEL_PRINT"] = new JsonObject { ["help"] = "Cancel the CC2 print." },
        ["SDCARD_PRINT_FILE"] = new JsonObject { ["help"] = "Transfer and print a bridge-owned G-code file." },
        ["SET_HEATER_TEMPERATURE"] = new JsonObject { ["help"] = "Set a supported heater target." },
        ["SET_FAN_SPEED"] = new JsonObject { ["help"] = "Set a supported fan speed." },
        ["G28"] = new JsonObject { ["help"] = "Home selected axes." },
        ["M104"] = new JsonObject { ["help"] = "Set nozzle temperature without waiting." },
        ["M140"] = new JsonObject { ["help"] = "Set bed temperature without waiting." },
        ["M106"] = new JsonObject { ["help"] = "Set part-cooling PWM." },
        ["M107"] = new JsonObject { ["help"] = "Stop the part-cooling fan." }
    };

    public async Task ExecuteAsync(string script, CancellationToken cancellationToken)
    {
        if (script.Length is 0 or > 64 * 1024) throw new BridgeException(400, "Invalid G-code script length.");
        var commands = script.Split('\n').Select(WithoutComment).Where(line => line.Length != 0).ToArray();
        if (commands.Length is 0 or > 100) throw new BridgeException(400, "A script must contain between 1 and 100 supported commands.");
        var operations = commands.Select(Parse).ToArray();
        await execution.WaitAsync(cancellationToken);
        try
        {
            telemetry.AddGcode(script, "command");
            foreach (var operation in operations)
            {
                if (operation.Filename is not null) await files.StartAsync(operation.Filename, cancellationToken);
                else await printer.RequestAsync(operation.Method, operation.Parameters, cancellationToken);
            }
            const string response = "ok (CC2 command acknowledgment received)";
            telemetry.AddGcode(response, "response");
            hub.Notify("notify_gcode_response", JsonValue.Create(response));
        }
        catch (BridgeException error)
        {
            telemetry.AddGcode("!! " + error.Message, "response");
            hub.Notify("notify_gcode_response", JsonValue.Create("!! " + error.Message));
            throw;
        }
        finally { execution.Release(); }
    }

    private Operation Parse(string line)
    {
        var separator = line.IndexOfAny([' ', '\t', '\r']);
        var command = (separator < 0 ? line : line[..separator]).ToUpperInvariant();
        var tail = separator < 0 ? "" : line[(separator + 1)..].Trim();
        if (command == "G28")
        {
            var axes = tail.Length == 0 ? "xyz" : new string(tail.Where(char.IsLetter).Select(char.ToLowerInvariant).ToArray());
            if (axes.Length == 0 || axes.Any(axis => !"xyz".Contains(axis)) ||
                tail.Any(character => !char.IsWhiteSpace(character) && !"XYZxyz0".Contains(character)))
                throw new BridgeException(400, "G28 accepts only X, Y, and Z axes.");
            return new(1026, new() { ["homed_axes"] = new string(axes.Distinct().ToArray()) });
        }
        var arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var offset = 0;
        foreach (Match match in Parameter().Matches(tail))
        {
            if (!string.IsNullOrWhiteSpace(tail[offset..match.Index])) throw new BridgeException(400, "Invalid G-code arguments.");
            var value = match.Groups[2].Value;
            if (value.StartsWith('"')) value = value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
            if (!arguments.TryAdd(match.Groups[1].Value, value)) throw new BridgeException(400, "Duplicate G-code parameter.");
            offset = match.Index + match.Length;
        }
        if (!string.IsNullOrWhiteSpace(tail[offset..])) throw new BridgeException(400, "Invalid G-code arguments.");
        switch (command)
        {
            case "PAUSE": case "RESUME": case "CANCEL_PRINT":
                Only(arguments);
                return new(command switch { "PAUSE" => 1021, "RESUME" => 1023, _ => 1022 }, new());
            case "SDCARD_PRINT_FILE":
                Only(arguments, "FILENAME");
                if (!arguments.TryGetValue("FILENAME", out var filename) || filename.Length == 0)
                    throw new BridgeException(400, "SDCARD_PRINT_FILE requires FILENAME.");
                return new(0, new(), filename);
            case "SET_HEATER_TEMPERATURE":
                Only(arguments, "HEATER", "TARGET");
                if (!arguments.TryGetValue("HEATER", out var heater)) throw new BridgeException(400, "HEATER is required.");
                return Heater(heater, Value(arguments, "TARGET"));
            case "M104":
                Only(arguments, "S", "T");
                if (arguments.ContainsKey("T") && Value(arguments, "T") != 0)
                    throw new BridgeException(501, "CC2 exposes one nozzle, not independent T1/T2 heaters.");
                return Heater("extruder", Value(arguments, "S"));
            case "M140":
                Only(arguments, "S");
                return Heater("heater_bed", Value(arguments, "S"));
            case "SET_FAN_SPEED":
                Only(arguments, "FAN", "SPEED");
                if (!arguments.TryGetValue("FAN", out var fan) || fan is not "fan" and not "aux_fan" and not "box_fan")
                    throw new BridgeException(501, "Unsupported CC2 fan.");
                var speed = Value(arguments, "SPEED");
                if (speed is < 0 or > 1) throw new BridgeException(400, "SPEED must be between 0 and 1.");
                return new(1030, new() { [fan] = (int)Math.Round(speed * 255) });
            case "M106":
                Only(arguments, "S", "P");
                if (arguments.ContainsKey("P") && Value(arguments, "P") != 0) throw new BridgeException(501, "Only fan P0 is supported.");
                var pwm = arguments.ContainsKey("S") ? Value(arguments, "S") : 255;
                if (pwm is < 0 or > 255) throw new BridgeException(400, "S must be between 0 and 255.");
                return new(1030, new() { ["fan"] = (int)Math.Round(pwm) });
            case "M107":
                Only(arguments);
                return new(1030, new() { ["fan"] = 0 });
            default:
                throw new BridgeException(501, $"G-code '{command}' has no verified CC2 translation. Nothing in this script was sent.");
        }
    }

    private Operation Heater(string heater, double target)
    {
        var maximum = heater switch
        {
            "extruder" => options.MaxNozzleTemperature,
            "heater_bed" => options.MaxBedTemperature,
            _ => throw new BridgeException(501, "Unsupported CC2 heater.")
        };
        if (target < 0 || target > maximum) throw new BridgeException(400, $"Heater target must be between 0 and {maximum}.");
        return new(1028, new() { [heater] = target });
    }

    private static double Value(Dictionary<string, string> arguments, string name) =>
        arguments.TryGetValue(name, out var value) &&
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
            ? number : throw new BridgeException(400, $"Missing or invalid numeric '{name}'.");

    private static void Only(Dictionary<string, string> arguments, params string[] names)
    {
        if (arguments.Keys.Any(key => !names.Contains(key, StringComparer.OrdinalIgnoreCase)))
            throw new BridgeException(501, "A G-code parameter has no supported CC2 translation.");
    }

    private static string WithoutComment(string line)
    {
        var quoted = false;
        for (var index = 0; index < line.Length; index++)
        {
            if (line[index] == '"' && (index == 0 || line[index - 1] != '\\')) quoted = !quoted;
            if (line[index] == ';' && !quoted) return line[..index].Trim();
        }
        if (quoted) throw new BridgeException(400, "Unterminated G-code string.");
        return line.Trim();
    }

    [GeneratedRegex(@"([A-Za-z_]+)(?:=)?(""(?:\\.|[^""])*""|[^\s]+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Parameter();
}
