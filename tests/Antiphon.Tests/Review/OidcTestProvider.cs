using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2188 S3: an in-process OpenID Connect provider for <see cref="ReviewOidcSignInApiTests"/>. It answers discovery,
/// the JWKS and the token endpoint for <see cref="Issuer"/>, signs RS256 id_tokens with one lazily created key (built
/// independently of the production JWT library), records every request and counts token POSTs. Not a test class.
/// </summary>
internal sealed class OidcTestProvider
{
    public const string Issuer = "https://idp.example";
    public const string ClientId = "review-ui";
    public const string AccessToken = "access-token-sentinel";
    private const string KeyId = "s3-fixture";

    private readonly Lazy<RSA> _rsa = new(() => RSA.Create(2048), LazyThreadSafetyMode.ExecutionAndPublication);
    private readonly ConcurrentDictionary<string, Dictionary<string, object>> _codes = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<RecordedRequest> _requests = new();
    private int _tokenPosts;

    public OidcTestProvider() => Handler = new ProviderHandler(this);

    /// <summary>The fake network behind the real client: no socket, no DNS.</summary>
    public HttpMessageHandler Handler { get; }

    public int TokenPosts => Volatile.Read(ref _tokenPosts);

    /// <summary>The last id_token the token endpoint returned, raw.</summary>
    public string? LastIdToken { get; private set; }

    public IReadOnlyList<RecordedRequest> Requests => _requests.ToArray();

    public void Reset()
    {
        _codes.Clear();
        _requests.Clear();
        Interlocked.Exchange(ref _tokenPosts, 0);
        LastIdToken = null;
    }

    /// <summary>
    /// Script the token endpoint for the attempt in <paramref name="authorize"/>: returns a fresh code whose id_token names
    /// <paramref name="subject"/> and carries the attempt's nonce. <paramref name="edit"/> changes claims before signing.
    /// </summary>
    public string Issue(Uri authorize, string subject, string? preferredUsername = null,
        Action<Dictionary<string, object>>? edit = null)
    {
        var query = QueryHelpers.ParseQuery(authorize.Query);
        var now = DateTimeOffset.UtcNow;
        var claims = new Dictionary<string, object>
        {
            ["iss"] = Issuer,
            ["sub"] = subject,
            ["aud"] = ClientId,
            ["nonce"] = query["nonce"].ToString(),
            ["preferred_username"] = preferredUsername ?? subject,
            ["name"] = "Octo Cat",
            ["iat"] = now.AddMinutes(-1).ToUnixTimeSeconds(),
            ["exp"] = now.AddMinutes(5).ToUnixTimeSeconds(),
        };
        edit?.Invoke(claims);
        var code = "code-" + Guid.NewGuid().ToString("N");
        _codes[code] = claims;
        return code;
    }

    private string Sign(Dictionary<string, object> claims)
    {
        var header = new Dictionary<string, string> { ["alg"] = "RS256", ["typ"] = "JWT", ["kid"] = KeyId };
        var input = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(header)) + "." +
                    WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(claims));
        byte[] signature;
        lock (_rsa.Value)
            signature = _rsa.Value.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return input + "." + WebEncoders.Base64UrlEncode(signature);
    }

    private object Jwks()
    {
        RSAParameters p;
        lock (_rsa.Value)
            p = _rsa.Value.ExportParameters(false);
        return new
        {
            keys = new[]
            {
                new { kty = "RSA", kid = KeyId, use = "sig", alg = "RS256", n = WebEncoders.Base64UrlEncode(p.Modulus!), e = WebEncoders.Base64UrlEncode(p.Exponent!) },
            },
        };
    }

    private HttpResponseMessage Answer(Uri uri, string? form)
    {
        switch (uri.AbsolutePath)
        {
            case "/.well-known/openid-configuration":
                return Json(new Dictionary<string, string>
                {
                    ["issuer"] = Issuer,
                    ["authorization_endpoint"] = Issuer + "/authorize",
                    ["token_endpoint"] = Issuer + "/token",
                    ["jwks_uri"] = Issuer + "/keys",
                });
            case "/keys":
                return Json(Jwks());
            case "/token":
                Interlocked.Increment(ref _tokenPosts);
                var fields = QueryHelpers.ParseQuery(form ?? "");
                if (!_codes.TryRemove(fields["code"].ToString(), out var claims))
                    return Json(new { error = "invalid_grant" }, HttpStatusCode.BadRequest);
                var raw = Sign(claims);
                LastIdToken = raw;
                return Json(new { id_token = raw, access_token = AccessToken, token_type = "Bearer", expires_in = 300 });
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    public sealed record RecordedRequest(Uri Uri, string Method, string? Form);

    private sealed class ProviderHandler(OidcTestProvider owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var form = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            owner._requests.Enqueue(new RecordedRequest(uri, request.Method.Method, form));
            var response = uri.Host == new Uri(Issuer).Host
                ? owner.Answer(uri, form)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
            response.RequestMessage = request;
            return response;
        }
    }
}
