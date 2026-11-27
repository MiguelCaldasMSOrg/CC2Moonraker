using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using CC2Moonraker;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration["urls"] ??= "http://127.0.0.1:7125";
var options = builder.Configuration.GetSection("Bridge").Get<BridgeOptions>() ?? new();
options.Validate();
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = options.MaxUploadBytes + 1024 * 1024);
builder.Services.Configure<FormOptions>(form =>
{
    form.MultipartBodyLengthLimit = options.MaxUploadBytes;
    form.ValueLengthLimit = 64 * 1024;
});
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<PrinterState>();
builder.Services.AddSingleton<Cc2Printer>();
builder.Services.AddHostedService(service => service.GetRequiredService<Cc2Printer>());
builder.Services.AddSingleton<BridgeDatabase>();
builder.Services.AddSingleton<BridgeAuthentication>();
builder.Services.AddSingleton<EmbeddedWeb>();
builder.Services.AddSingleton<WebSocketHub>();
builder.Services.AddSingleton<GcodeFiles>();
builder.Services.AddSingleton<GcodeTranslator>();
builder.Services.AddSingleton<TelemetryStore>();
builder.Services.AddHostedService(service => service.GetRequiredService<TelemetryStore>());
builder.Services.AddSingleton<MoonrakerApi>();
builder.Services.Configure<ForwardedHeadersOptions>(forwarded =>
{
    forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    foreach (var address in options.TrustedProxies) forwarded.KnownProxies.Add(System.Net.IPAddress.Parse(address));
});
builder.Services.AddHttpClient("printer", client => client.Timeout = TimeSpan.FromSeconds(60))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false,
        RequestHeaderEncodingSelector = (name, _) => name == "X-File-Name" ? Encoding.UTF8 : null
    });
builder.Services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = 429;
    limiter.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();
app.UseForwardedHeaders();
app.Use(async (context, next) =>
{
    try { await next(context); }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    { app.Logger.LogInformation("Client disconnected before its request finished; printer commands are not retried."); }
    catch (Exception error)
    {
        app.Logger.Log(error is BridgeException ? LogLevel.Information : LogLevel.Error, error,
            "Request {Method} {Path} failed.", context.Request.Method, context.Request.Path);
        if (context.Response.HasStarted) throw;
        context.Response.StatusCode = error switch
        {
            BridgeException bridge => bridge.Status,
            JsonException => 400,
            BadHttpRequestException request => request.StatusCode,
            _ => 500
        };
        await context.Response.WriteAsJsonAsync(new
        {
            error = new
            {
                code = context.Response.StatusCode,
                message = error is BridgeException ? error.Message :
                    error is JsonException ? "Invalid JSON request." : "Request failed; inspect the local bridge log."
            }
        });
    }
});
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? "";
    var api = path.StartsWith("/server/", StringComparison.Ordinal) || path.StartsWith("/printer/", StringComparison.Ordinal) ||
        path.StartsWith("/machine/", StringComparison.Ordinal) || path.StartsWith("/access/", StringComparison.Ordinal) ||
        path is "/websocket" or "/bridge/status";
    if (api)
    {
        BridgeAuthentication.ValidateOrigin(context);
        if (path != "/access/info" && !context.RequestServices.GetRequiredService<BridgeAuthentication>().Authorized(context))
            throw new BridgeException(401, "Unauthorized. Supply X-Api-Key or sign in at /bridge.");
    }
    await next(context);
});
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapGet("/favicon.ico", () => Results.Redirect("/img/icons/favicon-32x32.png"));
app.MapGet("/bridge", () => Results.Stream(EmbeddedWeb.Resource("setup.html"), "text/html; charset=utf-8"));
app.MapPost("/bridge/login", async (HttpContext context, BridgeAuthentication authentication) =>
{
    BridgeAuthentication.ValidateOrigin(context);
    var parameters = await ParametersAsync(context);
    authentication.Login(context, JsonData.String(parameters["api_key"]) ?? "");
    return Results.Ok(new { result = "ok" });
}).RequireRateLimiting("login");
app.MapPost("/bridge/logout", (HttpContext context, BridgeAuthentication authentication) =>
{
    BridgeAuthentication.ValidateOrigin(context);
    authentication.Logout(context);
    return Results.Ok(new { result = "ok" });
});
app.MapGet("/third-party/mainsail-source.zip", () =>
    Results.Stream(EmbeddedWeb.Resource("mainsail-source.zip"), "application/zip", "mainsail-v2.19.0-source.zip"));
app.MapGet("/third-party/licenses", () =>
    Results.Stream(EmbeddedWeb.Resource("THIRD_PARTY_NOTICES"), "text/plain; charset=utf-8"));
app.MapGet("/third-party/unlicense", () =>
    Results.Stream(EmbeddedWeb.Resource("LICENSE"), "text/plain; charset=utf-8"));
app.MapGet("/third-party/mainsail-license", () =>
    Results.Stream(EmbeddedWeb.Resource("Mainsail.LICENSE"), "text/plain; charset=utf-8"));
app.MapGet("/third-party/mqttnet-license", () =>
    Results.Stream(EmbeddedWeb.Resource("MQTTnet.LICENSE"), "text/plain; charset=utf-8"));
app.MapGet("/access/info", (HttpContext context, BridgeAuthentication authentication) => Results.Json(new
{
    result = new { login_required = authentication.Required && !authentication.Authorized(context),
        trusted = authentication.Authorized(context), default_source = "bridge", available_sources = Array.Empty<string>() }
}));
app.MapGet("/websocket", async (HttpContext context, WebSocketHub hub, MoonrakerApi api) =>
{
    if (!context.WebSockets.IsWebSocketRequest) throw new BridgeException(400, "WebSocket upgrade required.");
    await hub.ServeAsync(context, api);
});
app.MapPost("/server/files/upload", async (HttpContext context, GcodeFiles files, WebSocketHub hub) =>
{
    if (!context.Request.HasFormContentType) throw new BridgeException(415, "Multipart upload required.");
    var form = await context.Request.ReadFormAsync(context.RequestAborted);
    var file = form.Files.GetFile("file") ?? throw new BridgeException(400, "The multipart file field is required.");
    if (form.Files.Count != 1) throw new BridgeException(400, "Upload exactly one file.");
    if (form["root"].ToString() is { Length: > 0 } root && root != "gcodes")
        throw new BridgeException(400, "Only the gcodes root is supported.");
    var print = form["print"].ToString();
    if (print is not "" and not "false" and not "true") throw new BridgeException(400, "print must be true or false.");
    var checksum = form["checksum"].ToString();
    var result = await files.UploadAsync(file, form["path"].ToString(),
        checksum.Length == 0 ? null : checksum, print == "true", context.RequestAborted);
    context.Response.Headers.Location = "/server/files/gcodes/" +
        Uri.EscapeDataString(JsonData.RequiredString(JsonData.Object(result["item"], "item"), "path"));
    hub.Notify("notify_filelist_changed", new JsonObject { ["action"] = "create_file", ["item"] = result["item"]!.DeepClone() });
    return Results.Json(result, statusCode: 201);
});
app.MapMethods("/server/files/gcodes/{**filename}", ["GET", "HEAD", "DELETE"],
    async (HttpContext context, string filename, GcodeFiles files, WebSocketHub hub) =>
{
    if (context.Request.Method == "DELETE")
    {
        var deleted = await files.DeleteAsync("gcodes/" + filename, context.RequestAborted);
        hub.Notify("notify_filelist_changed", deleted);
        return Results.Json(new JsonObject { ["result"] = deleted });
    }
    var path = files.LocalPath(filename);
    if (!File.Exists(path)) throw new BridgeException(404, "File not found.");
    return Results.File(path, "text/plain", enableRangeProcessing: true);
});

var routes = new (string Path, string Method, string[] Verbs)[]
{
    ("/server/info", "server.info", ["GET"]), ("/server/config", "server.config", ["GET"]),
    ("/printer/info", "printer.info", ["GET"]), ("/printer/objects/list", "printer.objects.list", ["GET"]),
    ("/printer/objects/query", "printer.objects.query", ["GET", "POST"]),
    ("/printer/gcode/help", "printer.gcode.help", ["GET"]), ("/printer/gcode/script", "printer.gcode.script", ["POST"]),
    ("/printer/print/start", "printer.print.start", ["POST"]), ("/printer/print/pause", "printer.print.pause", ["POST"]),
    ("/printer/print/resume", "printer.print.resume", ["POST"]), ("/printer/print/cancel", "printer.print.cancel", ["POST"]),
    ("/printer/emergency_stop", "printer.emergency_stop", ["POST"]), ("/printer/restart", "printer.restart", ["POST"]),
    ("/printer/firmware_restart", "printer.firmware_restart", ["POST"]),
    ("/server/files/roots", "server.files.roots", ["GET"]), ("/server/files/list", "server.files.list", ["GET"]),
    ("/server/files/directory", "server.files.get_directory", ["GET"]),
    ("/server/files/directory", "server.files.post_directory", ["POST"]),
    ("/server/files/metadata", "server.files.metadata", ["GET"]),
    ("/server/database/list", "server.database.list", ["GET"]),
    ("/server/database/item", "server.database.get_item", ["GET"]),
    ("/server/database/item", "server.database.post_item", ["POST"]),
    ("/server/database/item", "server.database.delete_item", ["DELETE"]),
    ("/server/temperature_store", "server.temperature_store", ["GET"]),
    ("/server/gcode_store", "server.gcode_store", ["GET"]),
    ("/server/webcams/list", "server.webcams.list", ["GET"]),
    ("/machine/system_info", "machine.system_info", ["GET"]), ("/machine/proc_stats", "machine.proc_stats", ["GET"]),
    ("/access/oneshot_token", "access.oneshot_token", ["GET"]), ("/bridge/status", "bridge.status", ["GET"])
};
foreach (var route in routes)
    app.MapMethods(route.Path, route.Verbs, async (HttpContext context, MoonrakerApi api) =>
    {
        var parameters = await ParametersAsync(context);
        if (route.Method == "printer.objects.query" && !parameters.ContainsKey("objects"))
        {
            var selection = new JsonObject();
            foreach (var entry in context.Request.Query.Where(entry => entry.Key != "token"))
                selection[entry.Key] = entry.Value.ToString().Length == 0 ? null :
                    new JsonArray(entry.Value.ToString().Split(',').Select(value => JsonValue.Create(value)).ToArray());
            parameters["objects"] = selection;
        }
        return Results.Json(new JsonObject
        {
            ["result"] = await api.InvokeAsync(route.Method, parameters, null, context.RequestAborted)
        });
    });
app.MapFallback("/{**path}", (HttpContext context, EmbeddedWeb web, BridgeAuthentication authentication) =>
{
    if (context.Request.Path.StartsWithSegments("/server") || context.Request.Path.StartsWithSegments("/printer") ||
        context.Request.Path.StartsWithSegments("/machine") || context.Request.Path.StartsWithSegments("/access") ||
        context.Request.Path.StartsWithSegments("/api") || context.Request.Method is not "GET" and not "HEAD")
        throw new BridgeException(404, "Endpoint not implemented.");
    if (context.Request.Path == "/" && authentication.Required && !authentication.Authorized(context))
        return Results.Redirect("/bridge");
    return web.Serve(context);
});
app.Run();

static async Task<JsonObject> ParametersAsync(HttpContext context)
{
    var parameters = new JsonObject();
    foreach (var item in context.Request.Query.Where(item => item.Key != "token")) parameters[item.Key] = item.Value.ToString();
    if (context.Request.ContentLength == 0 || context.Request.Method is "GET" or "HEAD") return parameters;
    if (context.Request.HasJsonContentType())
    {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        var buffer = new char[4096];
        var body = new StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), context.RequestAborted)) != 0)
        {
            if (body.Length + count > 64 * 1024) throw new BridgeException(413, "API body exceeds 64 KiB.");
            body.Append(buffer, 0, count);
        }
        if (body.Length != 0)
            foreach (var entry in JsonData.ParseObject(body.ToString())) parameters[entry.Key] = entry.Value?.DeepClone();
    }
    else if (context.Request.HasFormContentType)
    {
        foreach (var entry in await context.Request.ReadFormAsync(context.RequestAborted))
            parameters[entry.Key] = entry.Value.ToString();
    }
    else if (context.Request.ContentLength is > 0) throw new BridgeException(415, "JSON or form request required.");
    return parameters;
}
