using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace CC2Moonraker;

internal sealed record PrinterSnapshot(bool Connected, string KlippyState, string Message,
    double EventTime, long Version, JsonObject Objects, JsonObject Raw, JsonObject Attributes, JsonObject Canvas);

internal sealed class PrinterState {
  private readonly object sync = new();
  private readonly Stopwatch clock = Stopwatch.StartNew();
  private JsonObject raw = new();
  private JsonObject attributes = new();
  private JsonObject canvas = new();
  private JsonObject? lastPrint;
  private bool connected;
  private string message = "Printer not configured. Set Bridge:PrinterHost and, when required, Bridge:AccessCode.";
  private long version;
  private readonly ConcurrentDictionary<string, string> filenames = new(StringComparer.Ordinal);

  public event Action<PrinterSnapshot>? Changed;

  public void RegisterFilename(string remote, string relative) => filenames[remote] = relative;

  public PrinterSnapshot Snapshot() {
    lock (sync) {
      return CreateSnapshot();
    }
  }

  public void SetConnection(bool value, string description) {
    PrinterSnapshot snapshot;
    lock (sync) {
      connected = value;
      message = description;
      if (!value) {
        raw = new();
        attributes = new();
        canvas = new();
        lastPrint = null;
      }
      version++;
      snapshot = CreateSnapshot();
    }
    Changed?.Invoke(snapshot);
  }

  public void SetAttributes(JsonObject value) {
    PrinterSnapshot snapshot;
    lock (sync) {
      attributes = (JsonObject)value.DeepClone();
      version++;
      snapshot = CreateSnapshot();
    }
    Changed?.Invoke(snapshot);
  }

  public void SetCanvas(JsonObject value) {
    PrinterSnapshot snapshot;
    lock (sync) {
      canvas = (JsonObject)value.DeepClone();
      version++;
      snapshot = CreateSnapshot();
    }
    Changed?.Invoke(snapshot);
  }

  public void Update(JsonObject value, bool full) {
    PrinterSnapshot snapshot;
    lock (sync) {
      if (full) {
        var previousPrint = raw["print_status"] as JsonObject;
        raw = (JsonObject)value.DeepClone();
        if (raw["print_status"] is JsonObject currentPrint &&
            JsonData.String(currentPrint["uuid"]) is { Length: > 0 } job &&
            job == JsonData.String(previousPrint?["uuid"]) &&
            !currentPrint.ContainsKey("total_layer") && previousPrint?.ContainsKey("total_layer") == true) {
          currentPrint["total_layer"] = previousPrint["total_layer"]?.DeepClone();
        }
      } else {
        JsonData.Merge(raw, value);
      }

      if (MapObjects(raw, "ready", message)["print_stats"] is JsonObject print) {
        var printState = JsonData.String(print["state"]);
        if (printState is "printing" or "paused") {
          lastPrint = (JsonObject)print.DeepClone();
        } else if (printState is "complete" or "cancelled" or "error") {
          if (JsonData.String(print["filename"]) is null or "" &&
              JsonData.String(lastPrint?["state"]) is "printing" or "paused") {
            print["filename"] = lastPrint?["filename"]?.DeepClone();
          }

          lastPrint = (JsonObject)print.DeepClone();
        }
      }
      connected = true;
      message = "Connected to CC2.";
      version++;
      snapshot = CreateSnapshot();
    }
    Changed?.Invoke(snapshot);
  }

  private PrinterSnapshot CreateSnapshot() {
    var status = JsonData.Integer(raw["machine_status"]?["status"]);
    var state = !connected ? "disconnected" : status switch {
      0 => "startup",
      14 => "shutdown",
      null => "startup",
      >= 1 and <= 15 => "ready",
      _ => "error"
    };
    var description = state == "shutdown" ? "CC2 reports an emergency stop." : message;
    var mapped = MapObjects(raw, state, description);
    if (mapped["print_stats"] is JsonObject currentPrint &&
        JsonData.String(currentPrint["state"]) == "standby" &&
        lastPrint is { } retained && JsonData.String(retained["state"]) is "complete" or "cancelled" or "error") {
      // CC2 clears idle print fields; Moonraker retains the known job outcome.
      mapped["print_stats"] = retained.DeepClone();
    }
    if (mapped["print_stats"] is JsonObject print &&
        JsonData.String(print["filename"]) is { } remote && filenames.TryGetValue(remote, out var relative)) {
      print["filename"] = relative;
    }

    return new(connected, state, description, clock.Elapsed.TotalSeconds, version,
            mapped, (JsonObject)raw.DeepClone(),
            (JsonObject)attributes.DeepClone(), (JsonObject)canvas.DeepClone());
  }

  private static JsonObject MapObjects(JsonObject source, string klippyState, string description) {
    var objects = new JsonObject {
      ["webhooks"] = new JsonObject { ["state"] = klippyState, ["state_message"] = description },
      ["gcode"] = new JsonObject { ["commands"] = GcodeTranslator.Commands() }
    };
    if (source["machine_status"] is not JsonObject machine) {
      return objects;
    }

    var print = source["print_status"] as JsonObject;
    var sub = JsonData.Integer(machine["sub_status"]);
    var explicitState = JsonData.String(print?["state"]);
    var exceptions = machine["exception_status"] as JsonArray;
    var error = exceptions is { Count: > 0 };
    var printState = explicitState is "standby" or "printing" or "paused" or "complete" or "cancelled" or "error"
        ? explicitState : (JsonData.Integer(machine["status"]), sub) switch {
          (_, _) when error => "error",
          (2, 2502 or 2505) => "paused",
          (2, 2077) => "complete",
          (2, 2504) => "cancelled",
          (2, _) => "printing",
          (14, _) => "error",
          _ => "standby"
        };
    var stats = new JsonObject { ["state"] = printState };
    foreach (var key in new[] { "filename", "print_duration", "total_duration", "filament_used", "message" }) {
      if (print?.ContainsKey(key) == true) {
        stats[key] = print[key]?.DeepClone();
      }
    }

    if (error && !stats.ContainsKey("message")) {
      stats["message"] = "CC2 exception codes: " + string.Join(", ", exceptions!.Select(code => code?.ToJsonString()));
    }

    stats["info"] = new JsonObject {
      ["current_layer"] = print?["current_layer"]?.DeepClone(),
      ["total_layer"] = print?["total_layer"]?.DeepClone()
    };
    objects["print_stats"] = stats;
    var progress = JsonData.Number(print?["progress"] ?? machine["progress"]);
    var virtualSd = new JsonObject { ["is_active"] = printState == "printing" };
    if (progress is not null) {
      virtualSd["progress"] = Math.Clamp(progress.Value / 100, 0, 1);
    }

    objects["virtual_sdcard"] = virtualSd;
    objects["pause_resume"] = new JsonObject { ["is_paused"] = printState == "paused" };
    objects["display_status"] = new JsonObject {
      ["progress"] = virtualSd["progress"]?.DeepClone(),
      ["message"] = stats["message"]?.DeepClone()
    };
    foreach (var name in new[] { "extruder", "heater_bed" }) {
      if (source[name] is JsonObject heater) {
        objects[name] = heater.DeepClone();
      }
    }

    var sensor = source["ztemperature_sensor"] ?? source["chamber"];
    if (sensor is JsonObject) {
      objects["temperature_sensor chamber"] = sensor.DeepClone();
    }

    var heaters = new JsonArray();
    var sensors = new JsonArray();
    foreach (var name in new[] { "extruder", "heater_bed", "temperature_sensor chamber" }) {
      if (objects.ContainsKey(name)) {
        sensors.Add(name);
        if (name is "extruder" or "heater_bed") {
          heaters.Add(name);
        }
      }
    }

    objects["heaters"] = new JsonObject { ["available_heaters"] = heaters, ["available_sensors"] = sensors };
    if (source["fans"] is JsonObject fans) {
      foreach (var (name, value) in fans) {
        if (value is not JsonObject fan) {
          continue;
        }

        var speed = JsonData.Number(fan["speed"]);
        var mappedName = name switch {
          "fan" => "fan",
          "heater_fan" => "heater_fan hotend",
          "controller_fan" => "controller_fan electronics",
          _ => "fan_generic " + name
        };
        var mapped = new JsonObject();
        if (speed is not null) {
          mapped["speed"] = Math.Clamp(speed.Value / 255, 0, 1);
        }

        if (fan.ContainsKey("rpm")) {
          mapped["rpm"] = fan["rpm"]?.DeepClone();
        }

        objects[mappedName] = mapped;
      }
    }

    var toolhead = source["toolhead"] ?? source["tool_head"];
    if (toolhead is JsonObject) {
      objects["toolhead"] = toolhead.DeepClone();
    }

    var move = source["gcode_move_inf"] ?? source["gcode_move"];
    if (move is JsonObject position && new[] { "x", "y", "z" }.All(key => JsonData.Number(position[key]) is not null) &&
        JsonData.Number(position["e"] ?? position["extruder"]) is not null) {
      var coordinates = new JsonArray(position["x"]!.DeepClone(), position["y"]!.DeepClone(),
          position["z"]!.DeepClone(), (position["e"] ?? position["extruder"])!.DeepClone());
      if (objects["toolhead"] is JsonObject mappedToolhead) {
        mappedToolhead["position"] = coordinates.DeepClone();
      }
    }
    if (source["gcode_move"] is JsonObject gcodeMove &&
        gcodeMove["homing_origin"] is JsonArray && gcodeMove["gcode_position"] is JsonArray) {
      objects["gcode_move"] = gcodeMove.DeepClone();
    }

    return objects;
  }
}
