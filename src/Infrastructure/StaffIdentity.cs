using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XKOVA.SDK;
using XKOVA.SDK.Models;
using XKOVA.SDK.WorkforceBff;
using Treasury.Domain;
using static XKOVA.SDK.WorkforceBff.WorkforceBrowserSecurity;
using static XKOVA.SDK.MemberBff.MemberBrowserSecurity;

namespace Treasury.Infrastructure;

public sealed record WalletMode(bool Sandbox);
public sealed class StaffSettings
{
    public static string Read(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } text &&
        text.Trim() == text && !text.Any(char.IsControl) ? text : throw new InvalidOperationException("Check " + name);
    public string Origin { get; }
    public string Callback => Origin + "/login/return";
    public string ActionCallback => Origin + "/action/return";
    public string Workspace { get; } = Read("XKOVA_WORKSPACE");
    public string Application { get; } = Read("XKOVA_APPLICATION");
    public string Selector { get; } = Read("XKOVA_WORKFORCE_KEY");
    public Trust Trust { get; } = Trust.Entra(Read("ENTRA_TENANT_ID"), Read("ENTRA_CLIENT_ID"), Read("ENTRA_CLIENT_SECRET"));
    public XKOVAClientOptions Api { get; } = new() { BaseUri = new("https://sandbox-api.xkova.com"), ApiKey = Read("XKOVA_API_KEY"), RequestTimeout = TimeSpan.FromSeconds(15) };
    public Vault Vault { get; }
    public byte[] Csrf { get; }
    public StaffSettings(int port)
    {
        if (!Api.ApiKey.StartsWith("xkv_test_", StringComparison.Ordinal)) throw new InvalidOperationException("Sandbox credentials required.");
        Origin = $"https://localhost:{port}";
        var key = Convert.FromBase64String(Read("TREASURY_VAULT_KEY"));
        if (key.Length != 32) throw new InvalidOperationException("Expected a random 256-bit key.");
        byte[] Derive(string purpose) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"treasury/staff/{purpose}/{Workspace}/{Application}"));
        var options = new JsonSerializerOptions();
        options.Converters.Add(new XKOVABigIntegerConverter());
        Vault = new(Read("TREASURY_DATABASE"), Derive("data"), options);
        Csrf = Derive("csrf");
        CryptographicOperations.ZeroMemory(key);
    }
}

public sealed class StaffStore<T>(Vault vault, string name, Func<T, DateTimeOffset> expiry)
    : RecordStore<T>(vault, name, expiry), IWorkforceStore<T> where T : class;
public sealed record StaffBinding(string Issuer, string Client, string? Digest = null);
public sealed record StaffFlow(string Nonce, Assurance Policy, DateTimeOffset Expires, string? Subject = null,
    string? Reference = null, string? Verifier = null, string? WorkKey = null, bool Started = false, string? Proof = null, string? CodeHash = null, bool Submitted = false)
{ public override string ToString() => "Confidential staff flow"; }

/// <summary>Staff sessions and authorization flows occupy separate encrypted namespaces.</summary>
public sealed class StaffIdentity(StaffSettings settings, Provider provider, XKOVAWorkforceBffClient bff)
{
    // Pin the method for both the authorization challenge and the later server-side review.
    internal static bool IsEntraProof(string method) => method == "external_oidc";
    internal static bool MatchesReview(string method, string operation, string digest, string? expectedOperation, string? expectedDigest) =>
        IsEntraProof(method) && operation == expectedOperation && digest == expectedDigest;

    public const string Cookie = "__Host-TreasuryStaff";
    private const string Prefix = "__Host-TreasuryFlow";
    private readonly StaffStore<WorkforceAuthorizationTransaction<StaffBinding>> transactions = new(settings.Vault, "login", t => t.ExpiresAt);
    public StaffStore<StoredWorkforceSession<StaffBinding>> Sessions { get; } = new(settings.Vault, "staff", s => s.ApplicationExpiresAt);
    private readonly RecordStore<StaffFlow> flows = new(settings.Vault, "browser", f => f.Expires);
    public async Task Initialize(CancellationToken token)
    {
        var status = await bff.GetApplicationStatusAsync(token);
        if (status.WorkspaceMode != "sandbox" || status.WorkspaceId != settings.Workspace || status.ApplicationId != settings.Application)
            throw new WalletError("Workforce application mismatch.");
        await provider.VerifyDiscovery(token);
        await settings.Vault.Migrate(token);
        await settings.Vault.PurgeExpired(token);
    }
    private void Validate(string issuer, string client, string endpoint)
    {
        if (settings.Trust.Issuer != issuer || settings.Trust.ClientId != client || settings.Trust.Authorization != endpoint)
            throw new WalletError("Entra registration mismatch.", 403);
    }
    private static void Set(HttpResponse response, string state) => response.Headers.Append("Set-Cookie",
        SerializeWorkforceFlowCookie(WorkforceFlowCookieName(Prefix, state), state));
    public async Task<string> Login(HttpResponse response, CancellationToken ct)
    {
        var start = await bff.BeginAuthorizationAsync(settings.Origin, settings.Callback, transactions, ct);
        Validate(start.Issuer, start.Audience, start.AuthorizationEndpoint);
        var policy = new Assurance(checked((int)start.MaxAuthAgeSeconds), start.RequiredAcrValues.ToArray(), [], false);
        await flows.PutAsync(start.State, new(start.Nonce, policy, DateTimeOffset.Parse(start.ExpiresAt)), ct);
        Set(response, start.State);
        return provider.Start(start.State, start.Nonce, start.CodeChallenge, settings.Callback, policy);
    }
    public async Task<string> BeginAction(HttpResponse response, string reference, StoredWorkforceSession<StaffBinding> session,
        Work work, CancellationToken ct)
    {
        var id = work.Authorization ?? throw new WalletError("Review the saved operation.");
        var material = session.Material;
        var review = await bff.InspectActionAsync(id, material.SessionToken, settings.Origin, ct);
        if (!MatchesReview(review.ProofMethod, review.Operation, review.ReviewDigest, work.Operation, work.ReviewDigest))
            throw new WalletError("Action review changed.");
        var proof = await bff.BeginActionProofAsync(id, material.SessionToken, settings.Origin, ct);
        Validate(proof.Issuer, proof.Audience, proof.AuthorizationEndpoint);
        if (proof.ReviewDigest != work.ReviewDigest || proof.Nonce != id) throw new WalletError("Action challenge mismatch.");
        var policy = new Assurance(checked((int)proof.MaxAuthAgeSeconds), proof.RequiredAcrValues.ToArray(), proof.RequiredAmrValues.ToArray(), true);
        var state = GenerateOperationAttemptId();
        var verifier = GenerateOperationAttemptId();
        var challenge = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        await flows.PutAsync(state, new(proof.Nonce, policy, DateTimeOffset.Parse(proof.ExpiresAt), session.ApplicationData.Digest, reference, verifier, work.Key), ct);
        Set(response, state);
        return provider.Start(state, proof.Nonce, challenge, settings.ActionCallback, policy);
    }

    public Task Complete(HttpContext context, bool action, StaffWork work, CancellationToken token)
    {
        var callback = new Uri((action ? settings.ActionCallback : settings.Callback) + context.Request.QueryString.Value);
        var flow = ReadWorkforceCallbackFlow(context.Request.Headers.Cookie, Prefix, callback) ?? throw new WalletError("Return expired.");
        return flows.RunExclusiveAsync(flow.State, async ct =>
        {
            var row = await flows.GetAsync(flow.State, ct);
            if (row == null || row.Expires <= DateTimeOffset.UtcNow || (row.Reference != null) != action) throw new WalletError("Expired return.");
            if (!action)
            {
                var binding = new StaffBinding(settings.Trust.Issuer, settings.Trust.ClientId);
                var result = await bff.CompleteAuthorizationCallbackAsync(callback.AbsoluteUri, flow.State, transactions, Sessions, binding, async (input, cancel) =>
                {
                    if (input.ExpectedNonce != row.Nonce || input.RedirectUri != settings.Callback || input.Issuer != binding.Issuer || input.Audience != binding.Client)
                        throw new WalletError("Identity provider mismatch.");
                    var proof = await provider.Exchange(input.Code, input.CodeVerifier, input.RedirectUri, input.ExpectedNonce, row.Policy, null, cancel);
                    var identity = await provider.Verify(proof, row.Nonce, row.Policy, cancel);
                    row = row with { Subject = identity.Digest };
                    await flows.ReplaceAsync(flow.State, row, CancellationToken.None);
                    return new(proof);
                }, ct);
                if (row.Subject == null) throw new WalletError("Missing staff binding.");
                await Sessions.RunExclusiveAsync(result.Reference, async inner =>
                {
                    var saved = await Sessions.GetAsync(result.Reference, inner) ?? throw new WalletError("Expired login.");
                    Verify(saved.Material.Session);
                    if (new IdentityProof(saved.Material.Session.ProviderSubject).Digest != row.Subject) throw new WalletError("Staff subject mismatch.", 403);
                    await Sessions.ReplaceAsync(result.Reference, saved with { ApplicationData = binding with { Digest = row.Subject } }, inner);
                    return true;
                }, ct);
                context.Response.Headers.Append("Set-Cookie", SerializeWorkforceSessionCookie(Cookie, result.Reference, 1800));
            }
            else
            {
                var query = context.Request.Query;
                if (query.ContainsKey("error") || query["code"].Count != 1 || string.IsNullOrWhiteSpace(query["code"])) throw new WalletError("Authorization refused.");
                var codeHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(query["code"].ToString())));
                if (row.Submitted || row.CodeHash != null && row.CodeHash != codeHash ||
                    ReadWorkforceCookie(context.Request.Headers.Cookie, Cookie) != row.Reference)
                    throw new WalletError("Proof already submitted or another session returned.");
                var session = await Resolve(row.Reference!, ct);
                if (session.ApplicationData.Digest != row.Subject) throw new WalletError("Fresh proof owner changed.");
                if (row.Proof == null)
                {
                    if (row.Started) throw new WalletError("Restart fresh authorization for this work.");
                    row = row with { Started = true, CodeHash = codeHash };
                    await flows.ReplaceAsync(flow.State, row, ct);
                    var result = await provider.Exchange(query["code"].ToString(), row.Verifier!, settings.ActionCallback, row.Nonce, row.Policy, row.Subject, ct);
                    row = row with { Proof = result };
                    await flows.ReplaceAsync(flow.State, row, CancellationToken.None);
                }
                await flows.ReplaceAsync(flow.State, row with { Submitted = true, Proof = null }, ct);
                var grant = await bff.CompleteActionProofAsync(row.Nonce, session.Material.SessionToken, settings.Origin, row.Nonce, row.Proof, ct);
                await work.Grant(session.Material.Session.StaffId, session.Material.Session.SessionId, row.WorkKey!, row.Nonce, grant, ct);
            }
            await flows.DeleteAsync(flow.State, ct);
            context.Response.Headers.Append("Set-Cookie", SerializeClearedWorkforceCookie(flow.CookieName));
            return true;
        }, token);
    }

    private void Verify(WorkforceSession current)
    {
        if (current.ApplicationId != settings.Application || current.WorkspaceId != settings.Workspace)
            throw new WalletError("Workforce scope changed.", 403);
    }
    public async Task<StoredWorkforceSession<StaffBinding>> Resolve(string reference, CancellationToken token)
    {
        var saved = await bff.ResolveSessionAsync(reference, Sessions, token) ?? throw new WalletError("Sign in again.", 401);
        Verify(saved.Material.Session);
        if (saved.ApplicationData.Digest == null || saved.ApplicationData.Issuer != settings.Trust.Issuer ||
            saved.ApplicationData.Client != settings.Trust.ClientId) throw new WalletError("Staff binding mismatch.", 403);
        return saved;
    }
}
