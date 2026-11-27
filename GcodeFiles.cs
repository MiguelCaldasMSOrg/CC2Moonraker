using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CC2Moonraker;

internal sealed partial class GcodeFiles : IDisposable {
  private readonly BridgeOptions options;
  private readonly Cc2Printer printer;
  private readonly PrinterState state;
  private readonly string root;
  private readonly HttpClient http;
  private readonly SemaphoreSlim operation = new(1, 1);
  private sealed record TransferStamp(long SessionId, long Size, DateTime Modified);
  private readonly Dictionary<string, TransferStamp> transferred = new(StringComparer.Ordinal);

  public GcodeFiles(BridgeOptions options, Cc2Printer printer, PrinterState state, IHttpClientFactory factory) {
    this.options = options;
    this.printer = printer;
    this.state = state;
    root = Path.GetFullPath(Path.Combine(options.DataDirectory, "gcodes"));
    Directory.CreateDirectory(root);
    CheckLinks(root);
    http = factory.CreateClient("printer");
    foreach (var file in LocalFiles()) {
      Register(file);
    }
  }

  public string LocalPath(string path) {
    var relative = Normalize(path);
    var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
    if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) {
      throw new BridgeException(400, "File path escapes the gcodes root.");
    }

    CheckLinks(full);
    return full;
  }

  public JsonArray List() => new(LocalFiles().Select(path => (JsonNode)Item(path)).ToArray());

  public JsonObject DirectoryInfo(string path) {
    var relative = RootRelative(path);
    var directory = relative.Length == 0 ? root : LocalPath(relative);
    if (!Directory.Exists(directory)) {
      throw new BridgeException(404, "Directory not found.");
    }

    var disk = new DriveInfo(Path.GetPathRoot(root)!);
    return new JsonObject {
      ["dirs"] = new JsonArray(Directory.EnumerateDirectories(directory).Where(NoLink).Select(value =>
          (JsonNode)new JsonObject {
            ["dirname"] = Path.GetFileName(value),
            ["modified"] = new DateTimeOffset(Directory.GetLastWriteTimeUtc(value)).ToUnixTimeSeconds(),
            ["size"] = 0,
            ["permissions"] = "rw"
          }).ToArray()),
      ["files"] = new JsonArray(Directory.EnumerateFiles(directory).Where(NoLink).Select(value => {
        var item = Item(value);
        item["filename"] = Path.GetFileName(value);
        item.Remove("path");
        return (JsonNode)item;
      }).ToArray()),
      ["disk_usage"] = new JsonObject {
        ["total"] = disk.TotalSize,
        ["used"] = disk.TotalSize - disk.TotalFreeSpace,
        ["free"] = disk.AvailableFreeSpace
      },
      ["root_info"] = new JsonObject { ["name"] = "gcodes", ["permissions"] = "rw" }
    };
  }

  public JsonObject Metadata(string path) {
    var filename = LocalPath(path);
    if (!File.Exists(filename)) {
      throw new BridgeException(404, "G-code file not found.");
    }

    var item = Item(filename);
    item["filename"] = item["path"]!.DeepClone();
    item.Remove("path");
    item["slicer"] = "Unknown";
    return item;
  }

  public async Task<JsonObject> UploadAsync(IFormFile file, string directory, string? checksum,
      bool start, CancellationToken cancellationToken) {
    if (file.Length <= 0 || file.Length > options.MaxUploadBytes) {
      throw new BridgeException(413, "File is empty or exceeds the configured upload limit.");
    }

    var relative = Normalize(directory.Length == 0 ? file.FileName : directory.TrimEnd('/') + "/" + file.FileName);
    RemoteName(relative);
    var destination = LocalPath(relative);
    await operation.WaitAsync(cancellationToken);
    try {
      if (printer.SessionId != 0) {
        await printer.RequestAsync(1002, new(), cancellationToken);
      }

      var snapshot = state.Snapshot();
      if (JsonData.String(snapshot.Objects["print_stats"]?["filename"]) == relative &&
          JsonData.String(snapshot.Objects["print_stats"]?["state"]) is "printing" or "paused") {
        throw new BridgeException(409, "Cannot replace the file being printed.");
      }

      Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
      CheckLinks(destination);
      var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".upload";
      try {
        await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
          await file.CopyToAsync(stream, cancellationToken);
        }

        if (checksum is not null) {
          await using var stream = File.OpenRead(temporary);
          var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
          if (!actual.Equals(checksum, StringComparison.OrdinalIgnoreCase)) {
            throw new BridgeException(422, "Upload SHA-256 checksum mismatch.");
          }
        }
        File.Move(temporary, destination, true);
        Register(destination);
        transferred.Remove(destination);
      } finally {
        if (File.Exists(temporary)) {
          File.Delete(temporary);
        }
      }
      if (printer.SessionId != 0) {
        await EnsureTransferredAsync(destination, relative, cancellationToken);
      }

      if (start) {
        await StartLockedAsync(destination, relative, cancellationToken);
      }

      return new JsonObject {
        ["item"] = Item(destination),
        ["print_started"] = start,
        ["print_queued"] = false,
        ["action"] = "create_file"
      };
    } finally { operation.Release(); }
  }

  public async Task StartAsync(string filename, CancellationToken cancellationToken) {
    var path = LocalPath(filename);
    await operation.WaitAsync(cancellationToken);
    try {
      await StartLockedAsync(path, filename, cancellationToken);
    } finally { operation.Release(); }
  }

  private async Task StartLockedAsync(string path, string filename, CancellationToken cancellationToken) {
    if (!File.Exists(path)) {
      throw new BridgeException(404, "G-code file not found in bridge storage.");
    }

    if (!path.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase)) {
      throw new BridgeException(415, "Printing requires a plain .gcode file. Disable OrcaSlicer's use_3mf option.");
    }

    await printer.RequestAsync(1002, new(), cancellationToken);
    var snapshot = state.Snapshot();
    if (snapshot.KlippyState != "ready" ||
        JsonData.Integer(snapshot.Raw["machine_status"]?["status"]) != 1) {
      throw new BridgeException(409, "CC2 is not idle and ready to start a new print.");
    }

    var tools = await ToolsAsync(path, cancellationToken);
    if (tools.Count > 1 && tools.Any(tool => options.SlotMap.All(slot => slot.Tool != tool))) {
      throw new BridgeException(409, "Multi-material G-code requires an explicit Bridge:SlotMap entry for every tool.");
    }

    var mapping = new JsonArray();
    foreach (var slot in options.SlotMap.Where(slot => tools.Contains(slot.Tool))) {
      var canvases = snapshot.Canvas["canvas_list"] as JsonArray;
      var canvas = canvases?.OfType<JsonObject>().FirstOrDefault(item =>
          JsonData.Integer(item["canvas_id"]) == slot.CanvasId && JsonData.Integer(item["connected"]) == 1);
      var tray = (canvas?["tray_list"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(item =>
          JsonData.Integer(item["tray_id"]) == slot.TrayId && JsonData.Integer(item["status"]) is > 0);
      if (tray is null) {
        throw new BridgeException(409, "A configured Canvas mapping points to an unavailable or empty tray.");
      }

      mapping.Add(new JsonObject { ["t"] = slot.Tool, ["canvas_id"] = slot.CanvasId, ["tray_id"] = slot.TrayId });
    }
    var remote = RemoteName(filename);
    await EnsureTransferredAsync(path, filename, cancellationToken);
    await printer.RequestAsync(1002, new(), cancellationToken);
    if (JsonData.Integer(state.Snapshot().Raw["machine_status"]?["status"]) != 1) {
      throw new BridgeException(409, "CC2 became busy during transfer; no print-start command was sent.");
    }

    if (printer.SessionId != transferred[path].SessionId) {
      throw new BridgeException(503, "CC2 reconnected during print preparation; no print-start command was sent.");
    }

    await printer.RequestAsync(1020, new JsonObject {
      ["storage_media"] = "local",
      ["filename"] = remote,
      ["config"] = new JsonObject { ["slot_map"] = mapping, ["printer_check"] = false, ["delay_video"] = false }
    }, cancellationToken);
  }

  private async Task EnsureTransferredAsync(string path, string filename, CancellationToken cancellationToken) {
    var session = printer.SessionId;
    if (session == 0) {
      throw new BridgeException(503, "CC2 is disconnected.");
    }

    var info = new FileInfo(path);
    if (transferred.TryGetValue(path, out var stamp) && stamp.SessionId == session &&
        stamp.Size == info.Length && stamp.Modified == info.LastWriteTimeUtc) {
      return;
    }

    await TransferAsync(path, RemoteName(filename), cancellationToken);
    if (printer.SessionId != session) {
      throw new BridgeException(503, "CC2 connection changed during transfer; the remote copy was not marked ready.");
    }

    transferred[path] = new(session, info.Length, info.LastWriteTimeUtc);
  }

  public JsonObject MakeDirectory(string path) {
    var relative = RootRelative(path);
    if (relative.Length == 0) {
      throw new BridgeException(400, "A directory name is required.");
    }

    Directory.CreateDirectory(LocalPath(relative));
    return new JsonObject {
      ["item"] = new JsonObject { ["path"] = relative, ["root"] = "gcodes" },
      ["action"] = "create_dir"
    };
  }

  public async Task<JsonObject> DeleteAsync(string path, CancellationToken cancellationToken) {
    var relative = RootRelative(path);
    var filename = LocalPath(relative);
    await operation.WaitAsync(cancellationToken);
    try {
      if (!File.Exists(filename)) {
        throw new BridgeException(404, "File not found.");
      }

      var snapshot = state.Snapshot();
      if (JsonData.String(snapshot.Objects["print_stats"]?["filename"]) == relative &&
          JsonData.String(snapshot.Objects["print_stats"]?["state"]) is "printing" or "paused") {
        throw new BridgeException(409, "Cannot delete the file being printed.");
      }

      File.Delete(filename);
      transferred.Remove(filename);
      return new JsonObject {
        ["item"] = new JsonObject { ["path"] = relative, ["root"] = "gcodes" },
        ["action"] = "delete_file"
      };
    } finally { operation.Release(); }
  }

  private async Task TransferAsync(string path, string remoteName, CancellationToken cancellationToken) {
    try {
      await TransferChunksAsync(path, remoteName, cancellationToken);
    } catch (HttpRequestException error) {
      throw new BridgeException(502, "CC2 file-transfer connection failed; no print-start command was sent.", error);
    } catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested) {
      throw new BridgeException(504, "CC2 file transfer timed out; no print-start command was sent.", error);
    } catch (JsonException error) {
      throw new BridgeException(502, "CC2 returned an invalid file-transfer acknowledgment; no print-start command was sent.", error);
    }
  }

  private async Task TransferChunksAsync(string path, string remoteName, CancellationToken cancellationToken) {
    await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    // CC2 requires MD5 for its transfer protocol, not for authentication.
    var md5 = Convert.ToHexString(await MD5.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
    stream.Position = 0;
    var buffer = new byte[256 * 1024];
    long offset = 0;
    while (offset < stream.Length) {
      var count = await stream.ReadAsync(buffer, cancellationToken);
      if (count == 0) {
        throw new IOException("G-code file ended unexpectedly during upload.");
      }

      using var request = new HttpRequestMessage(HttpMethod.Put,
                new UriBuilder("http", options.PrinterHost, options.PrinterHttpPort, "/upload").Uri);
      request.Content = new ByteArrayContent(buffer, 0, count);
      request.Content.Headers.ContentType = new("application/octet-stream");
      request.Content.Headers.ContentRange = new(offset, offset + count - 1, stream.Length);
      request.Headers.Add("X-File-Name", remoteName);
      request.Headers.Add("X-File-MD5", md5);
      request.Headers.Add("X-Token", options.AccessCode.Length == 0 ? "123456" : options.AccessCode);
      using var response = await http.SendAsync(request, cancellationToken);
      if (!response.IsSuccessStatusCode) {
        throw new BridgeException(502, $"CC2 file transfer failed (HTTP {(int)response.StatusCode}); no print-start command was sent.");
      }

      var body = JsonData.ParseObject(await response.Content.ReadAsStringAsync(cancellationToken));
      if (JsonData.Integer(body["error_code"]) != 0) {
        throw new BridgeException(502, "CC2 rejected a file chunk; no print-start command was sent.");
      }

      offset += count;
    }
  }

  private JsonObject Item(string path) {
    var info = new FileInfo(path);
    return new JsonObject {
      ["path"] = Path.GetRelativePath(root, path).Replace('\\', '/'),
      ["root"] = "gcodes",
      ["modified"] = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds(),
      ["size"] = info.Length,
      ["permissions"] = "rw"
    };
  }

  private IEnumerable<string> LocalFiles() => Directory.EnumerateFiles(root, "*",
      new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
      .Where(path => !path.EndsWith(".upload", StringComparison.Ordinal));

  private void Register(string file) {
    var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
    state.RegisterFilename(RemoteName(relative), relative);
  }

  private static string RemoteName(string relative) {
    var name = relative.Contains('/') ? "cc2m-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(relative)))[..16].ToLowerInvariant() +
        "-" + relative.Split('/')[^1] : relative;
    if (Encoding.UTF8.GetByteCount(name) > 200) {
      throw new BridgeException(400, "Printer filename exceeds 200 UTF-8 bytes.");
    }

    return name;
  }

  private static string RootRelative(string path) => path switch {
    "gcodes" => "",
    _ when path.StartsWith("gcodes/", StringComparison.Ordinal) => Normalize(path[7..]),
    _ => throw new BridgeException(400, "Only the gcodes root is supported.")
  };

  private static string Normalize(string input) {
    if (input.Length is 0 or > 1024 || input.StartsWith('/') || input.StartsWith('\\')) {
      throw new BridgeException(400, "Invalid relative file path.");
    }

    var segments = input.Replace('\\', '/').Split('/');
    foreach (var part in segments) {
      var stem = part.Split('.')[0];
      if (part.Length is 0 or > 200 || part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.') ||
          part.Any(character => character < 32 || "<>:\"|?*".Contains(character)) ||
          ReservedName().IsMatch(stem)) {
        throw new BridgeException(400, "Invalid or nonportable file path.");
      }
    }
    return string.Join('/', segments);
  }

  private void CheckLinks(string path) {
    for (var current = path; current.Length >= root.Length; current = Path.GetDirectoryName(current) ?? "") {
      if ((File.Exists(current) || Directory.Exists(current)) && !NoLink(current)) {
        throw new BridgeException(403, "Symbolic links are not permitted in bridge file storage.");
      }
    }
  }

  private static bool NoLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

  private static async Task<HashSet<int>> ToolsAsync(string path, CancellationToken cancellationToken) {
    var result = new HashSet<int>();
    using var reader = File.OpenText(path);
    while (await reader.ReadLineAsync(cancellationToken) is { } line) {
      var command = ToolCommand().Match(line);
      if (command.Success && int.TryParse(command.Groups[1].Value, NumberStyles.None,
          CultureInfo.InvariantCulture, out var tool)) {
        result.Add(tool);
      }
    }
    if (result.Count == 0) {
      result.Add(0);
    }

    return result;
  }

  [GeneratedRegex(@"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex ReservedName();
  [GeneratedRegex(@"^\s*T(\d+)(?:\s|;|$)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
  private static partial Regex ToolCommand();

  public void Dispose() {
    http.Dispose();
    operation.Dispose();
  }
}
