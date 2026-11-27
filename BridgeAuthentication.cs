using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace CC2Moonraker;

internal sealed class BridgeAuthentication(BridgeOptions options)
{
    private const string CookieName = "cc2moonraker_session";
    private readonly ConcurrentDictionary<string, DateTimeOffset> sessions = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> oneshots = new();

    public bool Required => options.ApiKey.Length != 0;

    public bool Authorized(HttpContext context)
    {
        if (context.Items.TryGetValue("cc2.authorized", out var cached)) return cached is true;
        var authorized = !Required ? IsLocal(context.Connection.RemoteIpAddress) :
            Matches(context.Request.Headers["X-Api-Key"].ToString());
        if (!authorized && context.Request.Cookies.TryGetValue(CookieName, out var session))
            authorized = sessions.TryGetValue(session, out var expires) && expires > DateTimeOffset.UtcNow;
        if (!authorized && context.Request.Query.TryGetValue("token", out var token))
            authorized = oneshots.TryRemove(token.ToString(), out var expires) && expires > DateTimeOffset.UtcNow;
        context.Items["cc2.authorized"] = authorized;
        return authorized;
    }

    public void Login(HttpContext context, string key)
    {
        if (Required ? !Matches(key) : !IsLocal(context.Connection.RemoteIpAddress))
            throw new BridgeException(401, "Invalid bridge API key.");
        Prune(sessions);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var expires = DateTimeOffset.UtcNow.AddHours(8);
        sessions[token] = expires;
        context.Response.Cookies.Append(CookieName, token, new CookieOptions
        {
            HttpOnly = true, Secure = context.Request.IsHttps, SameSite = SameSiteMode.Strict,
            Path = "/", Expires = expires
        });
    }

    public void Logout(HttpContext context)
    {
        if (context.Request.Cookies.TryGetValue(CookieName, out var token)) sessions.TryRemove(token, out _);
        context.Response.Cookies.Delete(CookieName);
    }

    public string Oneshot()
    {
        Prune(oneshots);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        oneshots[token] = DateTimeOffset.UtcNow.AddSeconds(5);
        return token;
    }

    public static void ValidateOrigin(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length == 0) return;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            !uri.Authority.Equals(context.Request.Host.Value, StringComparison.OrdinalIgnoreCase) ||
            !uri.Scheme.Equals(context.Request.Scheme, StringComparison.OrdinalIgnoreCase))
            throw new BridgeException(403, "Cross-origin API requests are not permitted.");
    }

    private bool Matches(string key) => key.Length <= 512 && key.Length != 0 &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(options.ApiKey));

    private static bool IsLocal(IPAddress? address) => address is not null &&
        IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    private static void Prune(ConcurrentDictionary<string, DateTimeOffset> tokens)
    {
        foreach (var (key, expires) in tokens)
            if (expires <= DateTimeOffset.UtcNow) tokens.TryRemove(key, out _);
    }
}
