using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>Bounded discovery, authorization-code exchange and validation for one configured issuer.</summary>
public sealed class OidcSignInClient : IOidcSignIn, IDisposable
{
    public const int MaxClaimLength = 183;
    internal const int MaxJwksKeys = 8;
    internal const int MaxDocumentBytes = 262144;
    public static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MinimumRefreshInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan AutomaticRefreshInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private readonly HttpClient _http;
    private readonly ReviewAuthSettings _auth;
    private readonly string? _secret;
    private readonly string? _publicBaseUrl;
    private readonly TimeProvider _time;
    private readonly ReviewIdentityMapper _mapper;
    private readonly JsonWebTokenHandler _validator = new() { MapInboundClaims = false, MaximumTokenSizeInBytes = MaxDocumentBytes };
    private readonly SemaphoreSlim _metadataLock = new(1, 1);
    private Metadata? _metadata;
    private long? _lastMetadataAttempt;
    private string _metadataFailure = "idp-unreachable";

    public OidcSignInClient(ReviewAuthSettings auth, string? secret, string? publicBaseUrl, ReviewIdentityMapper mapper)
        : this(auth, secret, publicBaseUrl, mapper, TimeProvider.System, new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            MaxResponseDrainSize = 0,
            ConnectCallback = OidcEgressHandler.ConnectAllowedAsync,
        }, new DnsOidcAddressResolver()) { }

    /// <summary>CARD-2188 S2: every request resolves its host again and dials only answers <see cref="OidcEgressPolicy"/> allows.</summary>
    internal OidcSignInClient(ReviewAuthSettings auth, string? secret, string? publicBaseUrl, ReviewIdentityMapper mapper,
        TimeProvider time, HttpMessageHandler inner, IOidcAddressResolver resolver)
        : this(auth, secret, publicBaseUrl, mapper, time, new OidcEgressHandler(resolver, inner)) { }

    internal OidcSignInClient(ReviewAuthSettings auth, string? secret, string? publicBaseUrl, ReviewIdentityMapper mapper,
        TimeProvider time, HttpMessageHandler handler)
    {
        _auth = new ReviewAuthSettings
        {
            Authority = auth.Authority,
            ClientId = auth.ClientId,
            LoginClaim = auth.LoginClaim,
            EmailClaim = auth.EmailClaim,
            DisplayNameClaim = auth.DisplayNameClaim,
            Scopes = auth.Scopes?.ToList()!,
        };
        _secret = secret;
        _publicBaseUrl = publicBaseUrl;
        _mapper = mapper;
        _time = time;
        // One deadline covers the request and streaming body; HttpClient's timer ends at the headers.
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<OidcAuthorizeResult> BuildAuthorizeAsync(string requestOrigin, string localReturnPath, CancellationToken ct)
    {
        var redirect = OidcConfigurationProblem.CallbackUri(_publicBaseUrl, requestOrigin);
        if (OidcConfigurationProblem.Check(_auth, _secret, _publicBaseUrl, requestOrigin, redirect) is { } problem)
            return new(null, null, problem);

        try
        {
            var metadata = await GetMetadataAsync(ct);
            ct.ThrowIfCancellationRequested();
            var verifier = RandomValue();
            var attempt = new OidcSignInAttempt(RandomValue(), RandomValue(), verifier, Challenge(verifier), redirect!, localReturnPath);
            var query = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["response_type"] = "code",
                ["client_id"] = _auth.ClientId,
                ["redirect_uri"] = attempt.RedirectUri,
                ["scope"] = string.Join(' ', _auth.Scopes.Prepend("openid").Distinct(StringComparer.Ordinal)),
                ["state"] = attempt.State,
                ["nonce"] = attempt.Nonce,
                ["code_challenge"] = attempt.CodeChallenge,
                ["code_challenge_method"] = "S256",
            };
            var advertisedQuery = QueryHelpers.ParseQuery(metadata.Authorization.Query);
            if (advertisedQuery.Keys.Any(query.ContainsKey) ||
                advertisedQuery.ContainsKey("client_secret") || advertisedQuery.ContainsKey("code_verifier"))
                return new(null, null, "configuration");
            return new(new Uri(QueryHelpers.AddQueryString(metadata.Authorization.AbsoluteUri, query)), attempt, null);
        }
        catch (OidcFailure ex)
        {
            return new(null, null, ex.Reason);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(null, null, "cancelled");
        }
    }

    public async Task<OidcSignInResult> CompleteAsync(OidcSignInAttempt attempt, string requestOrigin,
        string? code, string? state, string? error, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(error))
            return Fail("cancelled");
        if (!Matches(attempt.State, state))
            return Fail("state-mismatch");
        if (string.IsNullOrWhiteSpace(code))
            return Fail("cancelled");
        if (string.IsNullOrEmpty(attempt.CodeVerifier) || !Matches(attempt.CodeChallenge, Challenge(attempt.CodeVerifier)))
            return Fail("pkce-mismatch");
        if (OidcConfigurationProblem.Check(_auth, _secret, _publicBaseUrl, requestOrigin, attempt.RedirectUri) is { } problem)
            return Fail(problem);

        try
        {
            var metadata = await GetMetadataAsync(ct);
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = attempt.RedirectUri,
                ["client_id"] = _auth.ClientId!,
                ["client_secret"] = _secret!,
                ["code_verifier"] = attempt.CodeVerifier,
            });
            var response = await FetchAsync(metadata.Token, form, "idp-unreachable", ct);
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !HasUniqueNames(root) || root.TryGetProperty("error", out _) ||
                ReadString(root, "id_token") is not { Length: > 0 } raw)
                return Fail("idp-unreachable");
            return await ValidateAsync(raw, attempt, metadata, ct);
        }
        catch (OidcFailure ex)
        {
            return Fail(ex.Reason);
        }
        catch (JsonException)
        {
            return Fail("idp-unreachable");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Fail("cancelled");
        }
    }

    private async Task<OidcSignInResult> ValidateAsync(string raw, OidcSignInAttempt attempt, Metadata metadata, CancellationToken ct)
    {
        JsonWebToken token;
        try
        {
            if (raw.Count(c => c == '.') != 2)
                return Fail("signature-invalid");
            token = new JsonWebToken(raw);
            using var header = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(token.EncodedHeader));
            if (!HasUniqueNames(header.RootElement) || header.RootElement.TryGetProperty("crit", out _) ||
                !IsAllowedAlgorithm(token.Alg))
                return Fail("signature-invalid");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or JsonException or SecurityTokenException)
        {
            return Fail("signature-invalid");
        }

        var key = SelectKey(metadata.Keys, token.Kid);
        if (key is null && !string.IsNullOrEmpty(token.Kid) &&
            !metadata.Keys.Any(k => string.Equals(k.Kid, token.Kid, StringComparison.Ordinal)))
        {
            metadata = await RefreshKeysAsync(metadata, ct);
            key = SelectKey(metadata.Keys, token.Kid);
        }
        if (key is null)
            return Fail("signature-invalid");

        var validation = await _validator.ValidateTokenAsync(token, new TokenValidationParameters
        {
            RequireSignedTokens = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = key,
            AlgorithmValidator = (algorithm, signingKey, _, _) => IsAllowedAlgorithm(algorithm) &&
                signingKey is JsonWebKey jwk && KeyAllowsAlgorithm(jwk, algorithm),
            ValidateIssuer = true,
            ValidIssuer = metadata.Issuer,
            RequireAudience = true,
            ValidateAudience = true,
            IgnoreTrailingSlashWhenValidatingAudience = false,
            ValidAudience = _auth.ClientId,
            RequireExpirationTime = true,
            ValidateLifetime = true,
            ClockSkew = ClockSkew,
            LogTokenId = false,
            IncludeTokenOnFailedValidation = false,
        });
        if (!validation.IsValid)
            return Fail(validation.Exception switch
            {
                SecurityTokenInvalidIssuerException => "issuer-mismatch",
                SecurityTokenInvalidAudienceException => "audience-mismatch",
                SecurityTokenExpiredException or SecurityTokenNotYetValidException or
                    SecurityTokenNoExpirationException or SecurityTokenInvalidLifetimeException => "lifetime",
                _ => "signature-invalid",
            });

        ct.ThrowIfCancellationRequested();
        using var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(token.EncodedPayload));
        var claims = payload.RootElement;
        if (!HasUniqueNames(claims))
            return Fail("signature-invalid");
        if (!HasAudience(claims, _auth.ClientId!))
            return Fail("audience-mismatch");
        if (!Matches(attempt.Nonce, ReadString(claims, "nonce")))
            return Fail("nonce-mismatch");

        var rawLogin = ReadString(claims, _auth.LoginClaim);
        var rawSubject = ReadString(claims, "sub");
        if (rawLogin is null || rawSubject is null)
            return Fail("claim-missing");
        var login = BoundedClaim(rawLogin);
        var subject = BoundedClaim(rawSubject);
        if (login is null || subject is null)
            return Fail("claim-bounds");
        ReviewMappedLogin mapped;
        try
        {
            mapped = _mapper.Map(login, "github");
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
        {
            return Fail("configuration");
        }

        var match = ReviewViewerIdentityService.LoginPattern.Match(mapped.Login);
        if (!match.Success || match.Length != mapped.Login.Length)
            return Fail("login-invalid");

        return new(true, null, mapped.Login, mapped.Source, subject,
            BoundedClaim(ReadString(claims, _auth.DisplayNameClaim)), BoundedClaim(ReadString(claims, _auth.EmailClaim)),
            metadata.Issuer, OidcSessionAction.Replace);
    }

    private static bool IsAllowedAlgorithm(string? algorithm) => algorithm is "RS256" or "PS256" or "ES256";

    private static bool KeyAllowsAlgorithm(JsonWebKey key, string algorithm) =>
        (string.IsNullOrEmpty(key.Alg) || string.Equals(key.Alg, algorithm, StringComparison.Ordinal)) &&
        (algorithm == "ES256" ? key.Kty == "EC" && key.Crv == "P-256" : key.Kty == "RSA");

    private static JsonWebKey? SelectKey(IEnumerable<JsonWebKey> keys, string? kid)
    {
        var candidates = keys.Where(k => string.IsNullOrEmpty(kid) || string.Equals(k.Kid, kid, StringComparison.Ordinal))
            .Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static bool HasAudience(JsonElement claims, string clientId)
    {
        if (!claims.TryGetProperty("aud", out var audience))
            return false;
        if (audience.ValueKind == JsonValueKind.String)
            return audience.GetString() == clientId &&
                (!claims.TryGetProperty("azp", out _) || ReadString(claims, "azp") == clientId);
        if (audience.ValueKind != JsonValueKind.Array || ReadString(claims, "azp") != clientId)
            return false;
        return audience.EnumerateArray().Any(a => a.ValueKind == JsonValueKind.String && a.GetString() == clientId) &&
            audience.EnumerateArray().All(a => a.ValueKind == JsonValueKind.String);
    }

    private async Task<Metadata> GetMetadataAsync(CancellationToken ct)
    {
        await _metadataLock.WaitAsync(ct);
        try
        {
            if (_metadata is { } cached && _time.GetElapsedTime(cached.Fetched) < AutomaticRefreshInterval)
                return cached;
            if (_lastMetadataAttempt is { } last && _time.GetElapsedTime(last) < MinimumRefreshInterval)
                throw new OidcFailure(_metadataFailure);

            _metadata = null;
            _lastMetadataAttempt = _time.GetTimestamp();
            try
            {
                _metadata = await DiscoverAsync(ct);
                return _metadata;
            }
            catch (OidcFailure ex)
            {
                if (ex.Reason == "cancelled")
                    _lastMetadataAttempt = null;
                else
                    _metadataFailure = ex.Reason;
                throw;
            }
        }
        finally
        {
            _metadataLock.Release();
        }
    }

    private async Task<Metadata> DiscoverAsync(CancellationToken ct)
    {
        var authority = OidcConfigurationProblem.WithoutTrailingSlash(_auth.Authority!);
        var discoveryUri = new Uri(authority + "/.well-known/openid-configuration");
        var text = await FetchAsync(discoveryUri, null, "discovery-bounds", ct);
        var discovery = ParseProviderJson(text, OpenIdConnectConfiguration.Create);

        if (string.IsNullOrEmpty(discovery.Issuer) ||
            !string.Equals(authority, OidcConfigurationProblem.WithoutTrailingSlash(discovery.Issuer), StringComparison.Ordinal))
            throw new OidcFailure("issuer-mismatch");
        if (!OidcConfigurationProblem.TryProviderUri(discovery.AuthorizationEndpoint, out var authorize) ||
            !OidcConfigurationProblem.TryProviderUri(discovery.TokenEndpoint, out var token) ||
            !OidcConfigurationProblem.TryProviderUri(discovery.JwksUri, out var jwks) ||
            (discoveryUri.Scheme == Uri.UriSchemeHttps &&
             (authorize.Scheme != Uri.UriSchemeHttps || token.Scheme != Uri.UriSchemeHttps || jwks.Scheme != Uri.UriSchemeHttps)))
            throw new OidcFailure("configuration");

        var keys = await FetchKeysAsync(jwks, ct);
        return new(discovery.Issuer, authorize, token, jwks, keys, _time.GetTimestamp());
    }

    private async Task<Metadata> RefreshKeysAsync(Metadata observed, CancellationToken ct)
    {
        await _metadataLock.WaitAsync(ct);
        try
        {
            if (!ReferenceEquals(_metadata, observed))
                return _metadata ?? throw new OidcFailure(_metadataFailure);
            try
            {
                _metadata = observed with { Keys = await FetchKeysAsync(observed.Jwks, ct) };
                return _metadata;
            }
            catch (OidcFailure ex)
            {
                if (ex.Reason != "cancelled")
                {
                    _metadata = null;
                    _lastMetadataAttempt = _time.GetTimestamp();
                    _metadataFailure = ex.Reason;
                }
                throw;
            }
        }
        finally
        {
            _metadataLock.Release();
        }
    }

    private async Task<JsonWebKey[]> FetchKeysAsync(Uri jwks, CancellationToken ct)
    {
        var text = await FetchAsync(jwks, null, "jwks-bounds", ct);
        var set = ParseProviderJson(text, JsonWebKeySet.Create);
        if (set.Keys.Count > MaxJwksKeys)
            throw new OidcFailure("jwks-bounds");

        return set.Keys.Where(key => key.Kty is "RSA" or "EC" &&
            (string.IsNullOrEmpty(key.Use) || key.Use == "sig") &&
            (key.KeyOps.Count == 0 || key.KeyOps.Contains("verify"))).ToArray();
    }

    private static T ParseProviderJson<T>(string json, Func<string, T> parse)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !HasUniqueNames(document.RootElement))
                throw new OidcFailure("idp-unreachable");
            return parse(json);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or JsonException or SecurityTokenException)
        {
            throw new OidcFailure("idp-unreachable");
        }
    }

    private async Task<string> FetchAsync(Uri uri, HttpContent? form, string tooLarge, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(HttpTimeout, _time);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        using var request = new HttpRequestMessage(form is null ? HttpMethod.Get : HttpMethod.Post, uri) { Content = form };
        request.Headers.Accept.ParseAdd("application/json");
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if ((int)response.StatusCode is >= 300 and < 400 ||
                (response.RequestMessage?.RequestUri is { } destination && destination != uri))
                throw new OidcFailure("redirect-refused");
            if (!response.IsSuccessStatusCode)
                throw new OidcFailure("idp-unreachable");
            if (response.Content.Headers.ContentLength is > MaxDocumentBytes)
                throw new OidcFailure(tooLarge);

            await using var stream = await response.Content.ReadAsStreamAsync(budget.Token);
            var buffer = ArrayPool<byte>.Shared.Rent(MaxDocumentBytes + 1);
            try
            {
                var length = 0;
                while (length <= MaxDocumentBytes)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(length, MaxDocumentBytes + 1 - length), budget.Token);
                    if (read == 0)
                        return Utf8.GetString(buffer, 0, length);
                    length += read;
                }
                throw new OidcFailure(tooLarge);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }
        catch (OidcEgressRefusedException)
        {
            throw new OidcFailure(OidcEgressPolicy.Refused);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or DecoderFallbackException or OperationCanceledException)
        {
            throw new OidcFailure(ct.IsCancellationRequested ? "cancelled" : "idp-unreachable");
        }
    }

    private static bool HasUniqueNames(JsonElement value)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.ValueKind == JsonValueKind.Object && value.EnumerateObject().All(property => names.Add(property.Name));
    }

    private static string? ReadString(JsonElement json, string? name) =>
        name is not null && json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? BoundedClaim(string? value)
    {
        var trimmed = value?.Trim();
        return trimmed is { Length: > 0 and <= MaxClaimLength } && !value!.Any(char.IsControl) ? trimmed : null;
    }

    private static string RandomValue() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    private static string Challenge(string verifier) => WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)));

    private static bool Matches(string? expected, string? supplied) =>
        !string.IsNullOrEmpty(expected) && !string.IsNullOrEmpty(supplied) &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(supplied));

    private static OidcSignInResult Fail(string reason) => new(false, reason);

    public void Dispose()
    {
        _http.Dispose();
        _metadataLock.Dispose();
    }

    private sealed record Metadata(string Issuer, Uri Authorization, Uri Token, Uri Jwks, JsonWebKey[] Keys, long Fetched);

    // Provider text and credential-bearing exceptions never cross this boundary.
    private sealed class OidcFailure(string reason) : Exception(reason)
    {
        public string Reason { get; } = reason;
    }
}

/// <summary>
/// CARD-2188 S2, D-7: resolves each request's host again, refuses the whole answer set before any send when
/// <see cref="OidcEgressPolicy.Allow"/> refuses one answer, and hands the allowed answers to the connect callback.
/// </summary>
internal sealed class OidcEgressHandler(IOidcAddressResolver resolver, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    internal static readonly HttpRequestOptionsKey<IPAddress[]> AllowedAddresses = new("Antiphon.Review.Oidc.AllowedAddresses");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var host = request.RequestUri is { IsAbsoluteUri: true } uri ? uri.DnsSafeHost : null;
        if (string.IsNullOrEmpty(host))
            throw new OidcEgressRefusedException();
        IPAddress[] answers;
        try
        {
            answers = await resolver.ResolveAsync(host, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Resolver text never crosses this boundary.
            throw new HttpRequestException("idp-unreachable");
        }
        if (!OidcEgressPolicy.Allow(host, answers))
            throw new OidcEgressRefusedException();
        request.Options.Set(AllowedAddresses, answers.ToArray());
        return await base.SendAsync(request, cancellationToken);
    }

    /// <summary>The production connect: only the addresses this handler just allowed for the request, never a fresh lookup.</summary>
    internal static async ValueTask<Stream> ConnectAllowedAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        if (!context.InitialRequestMessage.Options.TryGetValue(AllowedAddresses, out var allowed) || allowed is not { Length: > 0 })
            throw new OidcEgressRefusedException();
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>The production name resolver for <see cref="OidcEgressHandler"/>: a fresh system lookup per request.</summary>
public sealed class DnsOidcAddressResolver : IOidcAddressResolver
{
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Dns.GetHostAddressesAsync(host, ct);
}

internal sealed class OidcEgressRefusedException() : HttpRequestException(OidcEgressPolicy.Refused);
