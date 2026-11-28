using System.IO.Compression;
using System.Reflection;
using Microsoft.AspNetCore.StaticFiles;

namespace CC2Moonraker;

internal sealed class EmbeddedWeb {
  private sealed record Asset(byte[] Bytes, string ContentType);
  private readonly Dictionary<string, Asset> assets = new(StringComparer.Ordinal);

  public EmbeddedWeb() {
    FileExtensionContentTypeProvider types = new FileExtensionContentTypeProvider();
    using Stream stream = Resource("mainsail.zip");
    using ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Read);
    foreach (ZipArchiveEntry entry in archive.Entries) {
      if (entry.Name.Length == 0) {
        continue;
      }

      using Stream input = entry.Open();
      using MemoryStream output = new MemoryStream();
      input.CopyTo(output);
      types.TryGetContentType(entry.FullName, out string? contentType);
      assets.Add("/" + entry.FullName, new(output.ToArray(), contentType ?? "application/octet-stream"));
    }
  }

  public IResult Serve(HttpContext context) {
    string path = context.Request.Path.Value ?? "/";
    if (path == "/") {
      path = "/index.html";
    }

    if (!assets.TryGetValue(path, out Asset? asset)) {
      if (Path.HasExtension(path)) {
        return Results.NotFound();
      }

      asset = assets["/index.html"];
    }
    context.Response.Headers.CacheControl = path is "/index.html" or "/config.json" or "/sw.js" ? "no-store" : "public, max-age=3600";
    return Results.Bytes(asset.Bytes, asset.ContentType);
  }

  public static Stream Resource(string name) => Assembly.GetExecutingAssembly().GetManifestResourceStream("CC2Moonraker." + name) ?? throw new InvalidOperationException($"Embedded resource '{name}' is missing.");
}
