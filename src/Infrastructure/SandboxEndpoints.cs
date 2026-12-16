using System.Globalization;
using System.Text.Json;
using Treasury.Domain;
using XKOVA.SDK;
using XKOVA.SDK.WorkforceBff;

namespace Treasury.Infrastructure;



public static class SandboxEndpoints
{
    internal static bool SameOrigin(string origin, string expected) =>
        !string.IsNullOrEmpty(origin) && origin == expected;

    private const string Guest = "__Host-TreasuryStart";
    public static void AddSandbox(this IServiceCollection services, int port)
    {
        var settings = new StaffSettings(port);
        services.AddSingleton(settings);
        EventEndpoint.Configure(services, settings);
        services.AddSingleton(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 512 * 1024 });
        services.AddSingleton(sp => new Provider(sp.GetRequiredService<HttpClient>(), settings.Trust));
        services.AddSingleton(_ => new XKOVAWorkforceBffClient(settings.Api, settings.Selector));
        services.AddSingleton<StaffIdentity>();
        services.AddSingleton<Product>();
        services.AddSingleton<StaffWork>();
    }

    public static async Task MapSandbox(this WebApplication app)
    {
        var settings = app.Services.GetRequiredService<StaffSettings>();
        var login = app.Services.GetRequiredService<StaffIdentity>();
        var bff = app.Services.GetRequiredService<XKOVAWorkforceBffClient>();
        var payments = app.Services.GetRequiredService<StaffWork>();
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await login.Initialize(startup.Token); }
        catch { throw new InvalidOperationException("Sandbox startup failed. Check application trust, database, grants and registration."); }

        await EventEndpoint.Map(app, startup.Token);
        app.MapGet("/login/return", async (HttpContext context, CancellationToken token) =>
        {
            try { await login.Complete(context, false, payments, token); return Results.Redirect("/"); }
            catch { return Results.Redirect("/?login=failed"); }
        });
        // The cross-site Entra redirect carries the Lax flow cookie but cannot send
        // our Strict session cookie. Submit from this origin before redeeming the code.
        app.MapGet("/action/return", (HttpContext context) =>
        {
            context.Response.Headers["Referrer-Policy"] = "same-origin";
            return Results.Content("""
                <!doctype html><html lang="en"><head><meta charset="utf-8">
                <title>Return to Your Review</title></head><body>
                <form method="post"><button>Return to Your Review</button></form>
                <script src="/action/continue.js" referrerpolicy="no-referrer"></script></body></html>
                """, "text/html");
        });
        app.MapGet("/action/continue.js", () => Results.Text("document.forms[0].requestSubmit()", "text/javascript"));
        app.MapPost("/action/return", async (HttpContext context, CancellationToken token) =>
        {
            if (!SameOrigin(context.Request.Headers.Origin.ToString(), settings.Origin))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            try { await login.Complete(context, true, payments, token); return Results.Redirect("/"); }
            catch { return Results.Redirect("/?action=failed"); }
        });
        app.MapGet("/wallet", (HttpContext context, CancellationToken ct) => Handle(context, null, ct));
        app.MapPost("/wallet", (HttpContext context, Command input, CancellationToken ct) => Handle(context, input, ct));

        async Task<IResult> Handle(HttpContext context, Command? input, CancellationToken ct)
        {
            var headers = context.Request.Headers;
            IResult Error(string message, int status) => Results.Json(new { error = message }, statusCode: status);
            if (headers["X-Wallet"] != "1") return Error("Open the workforce app.", 403);
            try
            {
                var reference = WorkforceBrowserSecurity.ReadWorkforceCookie(headers.Cookie, StaffIdentity.Cookie);
                var guest = WorkforceBrowserSecurity.ReadWorkforceCookie(headers.Cookie, Guest);
                if (input != null && (!SameOrigin(headers.Origin.ToString(), settings.Origin) || !WorkforceBrowserSecurity.VerifyWorkforceCsrfToken(
                    headers["X-CSRF"].ToString(), reference ?? guest ?? "", settings.Csrf))) return Error("Refresh to renew the session.", 403);
                if (input?.Action == "logout" && reference != null)
                {
                    await bff.LogoutSessionAsync(reference, login.Sessions, ct);
                    reference = null;
                }
                if (reference == null)
                {
                    if (input?.Action == "login" && guest != null)
                        return Results.Ok(new { next = await login.Login(context.Response, ct) });
                    if (input != null && input.Action != "logout") return Error("Sign in first.", 401);
                    return SignedOut();
                }
                var resolved = await bff.ResolveSessionAsync(reference, login.Sessions, cancellationToken: ct);
                if (resolved == null) return SignedOut();
                var result = await payments.Run(reference, resolved.Material.Session.StaffId, input, context.Response, ct);
                return Results.Ok(new { view = result.View, next = result.Next, csrf = WorkforceBrowserSecurity.CreateWorkforceCsrfToken(reference, settings.Csrf) });
            }
            catch (WalletError e) { return Error(e.Message, e.Status); }
            catch (XKOVAApiException e)
            {
                if (Guid.TryParseExact(e.CorrelationId, "D", out var correlation))
                    context.Response.Headers["X-Correlation-ID"] = correlation.ToString("D");
                if (e.RetryAfterSeconds is { } seconds)
                    context.Response.Headers.RetryAfter = Math.Ceiling(seconds).ToString(CultureInfo.InvariantCulture);
                if (e.HasErrorCode(XKOVAErrorCodes.ConflictState) && e.Details is { ValueKind: JsonValueKind.Object } details &&
                    details.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String && reason.GetString() == "no_committed_fee_schedule")
                    return Error("Commit a fee schedule in your sandbox workspace before requesting a quote.", 409);
                if (e.IsWalletMonitoringNotReady(out _)) return Error("Wallet monitoring is still starting. Refresh before continuing.", 409);
                if (e.HasErrorCode(XKOVAErrorCodes.HumanAuthorizationInvalid))
                    return Error("Action authorization refused. Check the saved operation before signing again.", 401);
                if (e.HasErrorCode(XKOVAErrorCodes.WorkforceAuthInvalid, XKOVAErrorCodes.WorkforceAuthReplay))
                    return Error("Staff authorization refused. Check the operation and sign in again.", 401);
                if (e.IsHumanAuthorizationRequired(out _)) return Error("The saved action requires fresh authorization.", 409);
                return Error("The sandbox request did not complete. Refresh to check its status.", (int)e.Status is >= 400 and <= 599 ? (int)e.Status : 502);
            }
            catch { return Error("Status unavailable. Refresh the saved operation before trying again.", 503); }

            IResult SignedOut()
            {
                var fresh = XKOVA.SDK.MemberBff.MemberBrowserSecurity.GenerateOperationAttemptId();
                context.Response.Headers.Append("Set-Cookie", WorkforceBrowserSecurity.SerializeClearedWorkforceCookie(StaffIdentity.Cookie));
                context.Response.Headers.Append("Set-Cookie", WorkforceBrowserSecurity.SerializeWorkforceSessionCookie(Guest, fresh, 900));
                return Results.Ok(new { view = (StaffView?)null, csrf = WorkforceBrowserSecurity.CreateWorkforceCsrfToken(fresh, settings.Csrf) });
            }
        }
    }
}
