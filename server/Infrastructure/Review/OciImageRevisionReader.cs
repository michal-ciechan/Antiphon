using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>
/// CARD-2418 (D-7, D-10): reads <c>org.opencontainers.image.revision</c> from an allowlisted <c>https</c> OCI registry. One
/// <c>GET /v2/{repository}/manifests/{tag}</c>; a revision annotation on the manifest answers, otherwise one
/// <c>GET /v2/{repository}/blobs/{config digest}</c> whose <c>config.Labels</c> may carry it. No layer is read. Each request has
/// <see cref="TimeoutSeconds"/> and one attempt; each body is capped at <see cref="MaxBodyBytes"/>. A redirect may stay on the registry
/// host once; anywhere else is a failure. The host's token (<c>Review:Oci:Registries:{host}:Token</c>, anonymous when unset) is sent only
/// to that host. A <c>401</c> whose bearer realm is on the same host may exchange it once for a pull token; a realm elsewhere is a
/// failure. A failure names only its kind or the HTTP status: never the token, a header, a response body or the request URL.
/// </summary>
public sealed partial class OciImageRevisionReader : IImageRevisionReader
{
    public const int TimeoutSeconds = 10;

    public const int MaxBodyBytes = 1024 * 1024;

    public const string RevisionLabel = "org.opencontainers.image.revision";

    /// <summary>Longest pull token accepted from a token exchange.</summary>
    private const int MaxTokenChars = 16 * 1024;

    private static readonly string[] ManifestMediaTypes =
    [
        "application/vnd.oci.image.manifest.v1+json",
        "application/vnd.docker.distribution.manifest.v2+json",
        "application/vnd.oci.image.index.v1+json",
        "application/vnd.docker.distribution.manifest.list.v2+json",
    ];

    private static readonly string[] ConfigMediaTypes =
        ["application/vnd.oci.image.config.v1+json", "application/vnd.docker.container.image.v1+json", "application/octet-stream"];

    private static readonly string[] TokenMediaTypes = ["application/json"];

    private readonly HttpClient _http;
    private readonly ReviewOciSettings _settings;

    public OciImageRevisionReader(HttpClient http, IOptions<ReviewOciSettings> settings)
    {
        _http = http;
        _http.Timeout = TimeSpan.FromSeconds(TimeoutSeconds);
        _settings = settings.Value;
    }

    public async Task<ImageRevision> ReadRevisionAsync(string registry, string repository, string tag, CancellationToken ct)
    {
        if (AllowedRoot(registry) is not { } root)
            return ImageRevision.NotAllowed;
        if (!IsRepository(repository) || !TagPattern().IsMatch(tag ?? ""))
            return ImageRevision.Failed("the image repository or tag is not a valid reference");

        var session = new Session(root, repository, Token(root.Host));
        try
        {
            var manifestBody = await GetAsync(session, new Uri(root, $"v2/{repository}/manifests/{tag}"), ManifestMediaTypes, true, ct);
            using var manifest = ParseObject(manifestBody, "manifest");
            if (Revision(manifest.RootElement, "annotations") is { } annotated)
                return ImageRevision.Found(annotated);
            if (!manifest.RootElement.TryGetProperty("config", out var config) || config.ValueKind != JsonValueKind.Object)
                return ImageRevision.Missing;
            var digest = config.TryGetProperty("digest", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (digest is null || !DigestPattern().IsMatch(digest))
                throw new RegistryFailure("the manifest's config digest is not a sha256 digest");

            var blob = await GetAsync(session, new Uri(root, $"v2/{repository}/blobs/{digest}"), ConfigMediaTypes, true, ct);
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(blob)), digest["sha256:".Length..], StringComparison.Ordinal))
                throw new RegistryFailure("the config blob does not match its digest");
            using var configDocument = ParseObject(blob, "config blob");
            return configDocument.RootElement.TryGetProperty("config", out var image) && image.ValueKind == JsonValueKind.Object
                && Revision(image, "Labels") is { } labelled
                ? ImageRevision.Found(labelled)
                : ImageRevision.Missing;
        }
        catch (RegistryFailure failure)
        {
            return ImageRevision.Failed(failure.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ImageRevision.Failed($"no response within {TimeoutSeconds} s");
        }
        catch (HttpRequestException)
        {
            // Its message can carry the host and path.
            return ImageRevision.Failed("the registry could not be reached");
        }
        catch (IOException)
        {
            // A connection closed mid-body (HttpIOException) is not an HttpRequestException: the body is read from the raw stream, so
            // nothing wraps it. Its message is not used either.
            return ImageRevision.Failed("the registry connection ended early");
        }
    }

    /// <summary>
    /// One GET with the session's bearer token: at most one redirect on the registry host and, with <paramref name="mayExchange"/>, one
    /// token exchange on a <c>401</c>. Returns the body of a success, at most <see cref="MaxBodyBytes"/>.
    /// </summary>
    private async Task<byte[]> GetAsync(Session session, Uri uri, string[] accept, bool mayExchange, CancellationToken ct)
    {
        var redirected = false;
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            foreach (var mediaType in accept)
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Antiphon-Review", "1.0"));
            if (session.Bearer is { Length: > 0 } bearer)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (response.RequestMessage?.RequestUri is { } answered && !SameHost(answered, session.Root))
                throw new RegistryFailure("the registry answered from another host");
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400)
            {
                var location = response.Headers.Location;
                var next = location is null ? null : location.IsAbsoluteUri ? location : new Uri(uri, location);
                if (next is null || !SameHost(next, session.Root))
                    throw new RegistryFailure("the registry redirected off its host");
                if (redirected)
                    throw new RegistryFailure("the registry redirected more than once");
                (uri, redirected) = (next, true);
                continue;
            }

            if (status == 401 && mayExchange && Challenge(response) is { } challenge)
            {
                mayExchange = false;
                session.Bearer = await ExchangeAsync(session, challenge.Realm, challenge.Service, ct);
                continue;
            }

            if (!response.IsSuccessStatusCode)
                throw new RegistryFailure($"HTTP {status}");
            return await ReadCappedAsync(response, budget.Token);
        }
    }

    /// <summary>The bearer token exchange on the registry's own host: one GET of the realm, sending the configured token when there is one.</summary>
    private async Task<string> ExchangeAsync(Session session, string realm, string? service, CancellationToken ct)
    {
        if (!Uri.TryCreate(realm, UriKind.Absolute, out var realmUri) || realmUri.UserInfo.Length > 0 || !SameHost(realmUri, session.Root))
            throw new RegistryFailure("the token realm is not on the registry host");
        var query = (service is null ? "" : $"service={Uri.EscapeDataString(service)}&")
            + $"scope={Uri.EscapeDataString($"repository:{session.Repository}:pull")}";
        var builder = new UriBuilder(realmUri) { Query = realmUri.Query.Length > 1 ? $"{realmUri.Query[1..]}&{query}" : query };
        var body = await GetAsync(session, builder.Uri, TokenMediaTypes, false, ct);
        using var document = ParseObject(body, "token response");
        foreach (var name in new[] { "token", "access_token" })
        {
            if (document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                && value.GetString() is { Length: > 0 and <= MaxTokenChars } token && token.All(c => c is > ' ' and < '\u007f'))
                return token;
        }

        throw new RegistryFailure("the token exchange returned no token");
    }

    private static async Task<byte[]> ReadCappedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > MaxBodyBytes)
            throw new RegistryFailure("the response is over 1 MiB");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
                throw new RegistryFailure("the response is over 1 MiB");
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static JsonDocument ParseObject(byte[] body, string what)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException)
        {
            throw new RegistryFailure($"the registry returned a {what} that is not JSON");
        }

        if (document.RootElement.ValueKind == JsonValueKind.Object)
            return document;
        document.Dispose();
        throw new RegistryFailure($"the registry returned a {what} that is not a JSON object");
    }

    /// <summary>The revision label under <paramref name="map"/> when it is a full lowercase commit SHA; any other value is no label.</summary>
    private static string? Revision(JsonElement owner, string map) =>
        owner.TryGetProperty(map, out var labels) && labels.ValueKind == JsonValueKind.Object
        && labels.TryGetProperty(RevisionLabel, out var value) && value.ValueKind == JsonValueKind.String
        && value.GetString() is { } sha && ShaPattern().IsMatch(sha)
            ? sha
            : null;

    /// <summary>The <c>Bearer realm="…"</c> challenge of a <c>401</c>, with its <c>service</c>; null for any other scheme.</summary>
    private static (string Realm, string? Service)? Challenge(HttpResponseMessage response)
    {
        foreach (var challenge in response.Headers.WwwAuthenticate)
        {
            if (!string.Equals(challenge.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) || challenge.Parameter is not { } parameter)
                continue;
            string? realm = null, service = null;
            foreach (Match pair in ChallengeParameter().Matches(parameter))
            {
                var name = pair.Groups["name"].Value;
                if (string.Equals(name, "realm", StringComparison.OrdinalIgnoreCase))
                    realm = pair.Groups["value"].Value;
                else if (string.Equals(name, "service", StringComparison.OrdinalIgnoreCase))
                    service = pair.Groups["value"].Value;
            }

            if (realm is not null)
                return (realm, service is { Length: > 0 and <= 255 } ? service : null);
        }

        return null;
    }

    /// <summary>The registry's root (<c>https://{authority}/</c>) when <paramref name="registry"/> is an <c>https</c> URI without user info whose host is allowlisted.</summary>
    private Uri? AllowedRoot(string? registry)
    {
        if (string.IsNullOrWhiteSpace(registry) || !Uri.TryCreate(registry.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || uri.Host.Length == 0)
            return null;
        if (!_settings.AllowHosts.Any(host => string.Equals(host?.Trim(), uri.Host, StringComparison.OrdinalIgnoreCase)))
            return null;
        return new Uri($"https://{uri.Authority}/");
    }

    private string? Token(string host)
    {
        foreach (var (name, registry) in _settings.Registries)
        {
            if (string.Equals(name.Trim(), host, StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrWhiteSpace(registry?.Token) ? null : registry.Token.Trim();
        }

        return null;
    }

    private static bool SameHost(Uri uri, Uri root) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0
        && string.Equals(uri.Host, root.Host, StringComparison.OrdinalIgnoreCase) && uri.Port == root.Port;

    /// <summary>An OCI repository name: lowercase path components joined by <c>/</c>, at most 255 characters.</summary>
    private static bool IsRepository(string? repository) =>
        repository is { Length: > 0 and <= 255 } && RepositoryPattern().IsMatch(repository);

    [GeneratedRegex(@"^[a-z0-9]+(?:(?:\.|_|__|-+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:\.|_|__|-+)[a-z0-9]+)*)*$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex RepositoryPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9._-]{0,127}$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DigestPattern();

    [GeneratedRegex(@"^[0-9a-f]{40}$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ShaPattern();

    [GeneratedRegex(@"(?<name>[A-Za-z_]+)=""(?<value>[^""]*)""", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ChallengeParameter();

    private sealed class Session(Uri root, string repository, string? bearer)
    {
        public Uri Root { get; } = root;

        public string Repository { get; } = repository;

        public string? Bearer { get; set; } = bearer;
    }

    /// <summary>A failed read; its message is the safe failure text.</summary>
    private sealed class RegistryFailure(string message) : Exception(message);
}
