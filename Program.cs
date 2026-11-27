var builder = WebApplication.CreateBuilder(args);
builder.Configuration["urls"] ??= "http://127.0.0.1:7125";

var app = builder.Build();

app.MapGet("/", () => Results.Ok(new
{
    service = "CC2Moonraker",
    purpose = "An externally hosted Moonraker-compatible interface for CC2.",
    bridgeImplemented = false
}));

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.Run();
