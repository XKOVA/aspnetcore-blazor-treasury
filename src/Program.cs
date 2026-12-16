using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Treasury.Components;
using Treasury.Infrastructure;
using Microsoft.AspNetCore.DataProtection;

// Preview has no live dependencies. Unknown modes fail closed.
var sandbox = Environment.GetEnvironmentVariable("TREASURY_MODE") switch
{
    null or "preview" => false,
    "sandbox" => true,
    _ => throw new InvalidOperationException("Unsupported wallet mode.")
};
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseStaticWebAssets();
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
var port = int.Parse(Environment.GetEnvironmentVariable("TREASURY_PORT") ?? "7445");
if (port is < 1024 or > 65535) throw new InvalidOperationException("Invalid wallet port.");
using var key = RSA.Create(2048);
var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var san = new SubjectAlternativeNameBuilder();
san.AddDnsName("localhost");
san.AddIpAddress(IPAddress.Loopback);
request.CertificateExtensions.Add(san.Build());
using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
using var imported = OperatingSystem.IsWindows()
    ? X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.UserKeySet)
    : null;
builder.WebHost.ConfigureKestrel(server =>
{
    server.Limits.MaxRequestBodySize = 16384;
    server.Listen(IPAddress.Loopback, port, endpoint => endpoint.UseHttps(imported ?? generated));
});
builder.Services.AddSingleton(new WalletMode(sandbox));
if (sandbox) builder.Services.AddSandbox(port);
var app = builder.Build();
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers.CacheControl = "no-store";
    headers.XContentTypeOptions = "nosniff";
    headers["Referrer-Policy"] = "no-referrer";
    headers.ContentSecurityPolicy = "default-src 'self'; style-src 'self' 'unsafe-inline'; object-src 'none'; base-uri 'self'; frame-ancestors 'none'; form-action 'self'";
    var host = context.Request.Host;
    if ((sandbox && host.Host != "localhost") || !context.Request.IsHttps || host.Host is not ("localhost" or "127.0.0.1") || host.Port != port ||
       (context.WebSockets.IsWebSocketRequest && context.Request.Headers.Origin.ToString() != "https://" + host.Value))
    {
        context.Response.StatusCode = 403;
        return;
    }
    await next();
});
app.UseAntiforgery();
if (sandbox) await app.MapSandbox();
else app.MapPreview();
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
Console.WriteLine($"Treasury {(sandbox ? "sandbox" : "preview")} • https://localhost:{port}");
await app.RunAsync();
