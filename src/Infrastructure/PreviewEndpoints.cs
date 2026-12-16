using Microsoft.Extensions.Caching.Memory;
using System.Security.Cryptography;
using Treasury.Domain;
using XKOVA.SDK.MemberBff;

namespace Treasury.Infrastructure;

public static class PreviewEndpoints
{
    private const string Cookie = "__Host-TreasuryPreview";
    public static void MapPreview(this WebApplication app)
    {
        var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 500 });
        app.Lifetime.ApplicationStopped.Register(cache.Dispose);
        var secret = RandomNumberGenerator.GetBytes(32);
        app.MapGet("/wallet", (HttpContext context) =>
        {
            if (context.Request.Headers["X-Wallet"] != "1") return Results.StatusCode(403);
            var reference = MemberBrowserSecurity.ReadMemberSessionReference(context.Request.Headers.Cookie, Cookie);
            if (reference is null || !cache.TryGetValue<PreviewSession>(reference, out var session) || session is null)
            {
                reference = MemberBrowserSecurity.GenerateOperationAttemptId();
                session = new PreviewSession(TimeProvider.System);
                cache.Set(reference, session, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30) });
                context.Response.Headers.Append("Set-Cookie", MemberBrowserSecurity.SerializeMemberSessionCookie(Cookie, reference, 1800));
            }
            return Results.Ok(new { view = session.Read(), csrf = MemberBrowserSecurity.CreateMemberCsrfToken(reference, secret) });
        });
        app.MapPost("/wallet", (HttpContext context, Command input) =>
        {
            var reference = MemberBrowserSecurity.ReadMemberSessionReference(context.Request.Headers.Cookie, Cookie);
            if (reference is null || !cache.TryGetValue<PreviewSession>(reference, out var session) || session is null)
                return Results.Json(new { error = "Preview expired. Refresh to start again." }, statusCode: 401);
            if (context.Request.Headers["X-Wallet"] != "1" ||
               context.Request.Headers.Origin.ToString() != "https://" + context.Request.Host.Value ||
               !MemberBrowserSecurity.VerifyMemberCsrfToken(context.Request.Headers["X-CSRF"].ToString(), reference, secret))
                return Results.Json(new { error = "Refresh to renew your browser session." }, statusCode: 403);
            try { return Results.Ok(new { view = session.Apply(input), csrf = MemberBrowserSecurity.CreateMemberCsrfToken(reference, secret) }); }
            catch (WalletError e) { return Results.Json(new { error = e.Message }, statusCode: e.Status); }
        });
    }
}
