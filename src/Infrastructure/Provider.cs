using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Treasury.Infrastructure;

public sealed record Trust(string Issuer, string ClientId, string ClientSecret, string Keys, string Authorization, string Token, string TenantId)
{
    public override string ToString() => "Microsoft Entra registration";

    /// <summary>Use the application's directory GUID. A multitenant authority would admit unrelated issuers.</summary>
    public static Trust Entra(string tenant, string clientId, string secret)
    {
        if (!Guid.TryParseExact(tenant, "D", out var directory) || directory == Guid.Empty ||
            !Guid.TryParseExact(clientId, "D", out var client) || client == Guid.Empty) throw new ArgumentException("Use Entra directory and client GUIDs.");
        var authority = $"https://login.microsoftonline.com/{directory:D}";
        return new(authority + "/v2.0", client.ToString("D"), secret, authority + "/discovery/v2.0/keys",
            authority + "/oauth2/v2.0/authorize", authority + "/oauth2/v2.0/token", directory.ToString("D"));
    }
    public void Validate()
    {
        foreach (var endpoint in new[] { Issuer, Keys, Authorization, Token })
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                uri.UserInfo != "" || uri.Fragment != "" || uri.Query != "" || uri.IsLoopback || uri.AbsoluteUri != endpoint && uri.AbsoluteUri != endpoint + "/")
                throw new ArgumentException("Invalid OIDC endpoint.");
        if (new Uri(Keys).Authority != new Uri(Issuer).Authority || new Uri(Token).Authority != new Uri(Authorization).Authority ||
            string.IsNullOrWhiteSpace(ClientId) || string.IsNullOrWhiteSpace(ClientSecret))
            throw new ArgumentException("Invalid OIDC client or origin.");
    }
}

public sealed record Assurance(int MaxAge, string[] Acr, string[] Amr, bool Fresh);
public sealed record IdentityProof(string Subject)
{
    public string Digest => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Subject)));
    public override string ToString() => "Verified provider identity";
}

/// <summary>Confidential authorization-code client for one pinned provider. The SDK owns state and PKCE.</summary>
public sealed class Provider(HttpClient http, Trust trust)
{
    private static InvalidOperationException Refused() => new("Provider identity or assurance could not be verified.");

    public async Task VerifyDiscovery(CancellationToken token)
    {
        trust.Validate();
        var discovery = trust.Issuer.TrimEnd('/') + "/.well-known/openid-configuration";
        var document = new OpenIdConnectConfiguration(await http.GetStringAsync(discovery, token));
        if (document.Issuer != trust.Issuer || document.JwksUri != trust.Keys ||
            document.AuthorizationEndpoint != trust.Authorization || document.TokenEndpoint != trust.Token ||
            !document.IdTokenSigningAlgValuesSupported.Contains("RS256") ||
            !document.ResponseTypesSupported.Contains("code") ||
            document.CodeChallengeMethodsSupported.Count > 0 && !document.CodeChallengeMethodsSupported.Contains("S256"))
            throw Refused();
    }

    public string Start(string state, string nonce, string challenge, string callback, Assurance policy)
    {
        var query = new Dictionary<string, string?>
        {
            ["client_id"] = trust.ClientId,
            ["response_type"] = "code",
            ["scope"] = "openid email profile",
            ["redirect_uri"] = callback,
            ["nonce"] = nonce,
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["max_age"] = policy.MaxAge.ToString(CultureInfo.InvariantCulture)
        };
        if (policy.Acr.Length > 0) query.Add("acr_values", string.Join(' ', policy.Acr));
        if (policy.Fresh) query.Add("prompt", "login");
        return QueryHelpers.AddQueryString(trust.Authorization, query);
    }

    /// <summary>Send a code once. Never retry an ambiguous provider exchange or return a provider token to a page.</summary>
    public async Task<string> Exchange(string code, string verifier, string callback, string nonce,
        Assurance policy, string? expectedSubjectDigest, CancellationToken token)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["client_id"] = trust.ClientId,
            ["client_secret"] = trust.ClientSecret,
            ["redirect_uri"] = callback
        });
        using var response = await http.PostAsync(trust.Token, form, token);
        if (response.StatusCode != System.Net.HttpStatusCode.OK) throw Refused();
        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        var proof = body.RootElement.GetProperty("id_token").GetString() ?? throw Refused();
        var identity = await Verify(proof, nonce, policy, token);
        if (expectedSubjectDigest != null && identity.Digest != expectedSubjectDigest) throw Refused();
        return proof;
    }

    /// <summary>Revalidate even a previously staged token before enrollment. Email is never an identity key.</summary>
    public async Task<IdentityProof> Verify(string proof, string nonce, Assurance policy, CancellationToken token)
    {
        if (proof.Length is 0 or > 32768 || string.IsNullOrWhiteSpace(nonce) || policy.MaxAge < 1) throw Refused();
        var keys = new JsonWebKeySet(await http.GetStringAsync(trust.Keys, token));
        var rules = new TokenValidationParameters
        {
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = keys.GetSigningKeys(),
            ValidateIssuer = true,
            ValidIssuer = trust.Issuer,
            ValidateAudience = true,
            ValidAudience = trust.ClientId,
            IgnoreTrailingSlashWhenValidatingAudience = false,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(5),
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            IncludeTokenOnFailedValidation = false,
            LogValidationExceptions = false
        };
        var result = await new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(proof, rules);
        if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt || jwt.IsEncrypted) throw Refused();
        using var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(jwt.EncodedPayload));
        var data = payload.RootElement;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in data.EnumerateObject())
            if (!seen.Add(field.Name)) throw Refused();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool Recent(string field) => data.TryGetProperty(field, out var entry) && entry.ValueKind == JsonValueKind.Number &&
            entry.TryGetInt64(out var time) && time <= now + 5 && time >= now - policy.MaxAge - 5;
        string? Read(string name) => !data.TryGetProperty(name, out var value) ? null :
            value.ValueKind == JsonValueKind.String ? value.GetString() : throw Refused();
        var subject = Read("sub");
        var party = Read("azp");
        if (Read("ver") != "2.0" || Read("tid") != trust.TenantId) throw Refused();
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 255 || Read("nonce") != nonce ||
            Read("iss") != trust.Issuer || !Recent("iat") || !Recent("auth_time") ||
            Read("token_use") is not (null or "id") ||
            ((party != null || jwt.Audiences.Count() > 1) && party != trust.ClientId)) throw Refused();
        var acr = Read("acr");
        if (acr is { Length: 0 or > 512 } || policy.Acr.Length > 0 && !policy.Acr.Contains(acr)) throw Refused();
        var methods = new HashSet<string>(StringComparer.Ordinal);
        if (data.TryGetProperty("amr", out var amr))
        {
            if (amr.ValueKind != JsonValueKind.Array || amr.GetArrayLength() > 20) throw Refused();
            foreach (var item in amr.EnumerateArray())
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 128 } method ||
                    !methods.Add(method)) throw Refused();
        }
        if (!policy.Amr.All(methods.Contains)) throw Refused();
        return new(subject);
    }
}
