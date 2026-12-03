using System.Net.Http.Headers;
using System.Net.Mime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace Antiphon.Server.Infrastructure.Review;

internal sealed class HttpReviewExtensionRegistry(IConfiguration configuration, IHttpClientFactory clients,
    IEnumerable<IReviewExtensionBackend>? backends = null) : IReviewExtensionRegistry, IDisposable
{
    internal const string ClientName = "ReviewExtensions";
    internal const int MaxResponseBytes = 16 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 256 });
    private readonly Dictionary<string, IReviewExtensionBackend> _backends =
        (backends ?? []).ToDictionary(backend => backend.Kind, StringComparer.OrdinalIgnoreCase);

    public string? ResolveKind(string name)
    {
        var kind = configuration[$"Review:Extensions:{name}:Kind"];
        if (string.Equals(kind, "http", StringComparison.OrdinalIgnoreCase))
            return "http";
        return kind is not null && _backends.TryGetValue(kind, out var backend) ? backend.Kind : null;
    }

    public async Task<ReviewExtensionResult> InvokeAsync(string name, ReviewExtensionRequest input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var registry = configuration.GetSection("Review:Extensions");
        var entry = registry.GetSection(name);
        if (input.Context.RepositoryKey is not { } repositoryKey || !Contains(entry.GetSection("Repositories"), repositoryKey))
            return new("not-enabled");

        var output = entry["Output"] ?? "json";
        var schemaJson = entry["Schema"];
        if (entry.GetSection("Schema").GetChildren().Any()
            || !ReviewExtensionOutputSchema.TryParse(schemaJson, out var schema))
            return new("invalid-configuration");

        var kind = ResolveKind(name);
        if (kind is null)
            return new("invalid-configuration");
        if (_backends.TryGetValue(kind, out var backend))
        {
            if (output != "json")
                return new("invalid-configuration");
            var backendResult = await backend.InvokeAsync(name, input, ct);
            return backendResult.Status == "ok"
                && (backendResult.Value is not { } backendValue || !ReviewExtensionOutputSchema.Matches(schema, backendValue))
                ? new("schema-mismatch")
                : backendResult;
        }

        var method = entry["Method"] ?? "GET";
        var post = string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase);
        if ((!post && !string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
            || output is not ("json" or "text")
            || !Uri.TryCreate(entry["Url"], UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
            || !Contains(configuration.GetSection("Review:ExtensionAllowedHosts"), uri.IdnHost))
            return new("invalid-configuration");

        if (!int.TryParse(entry["TimeoutSeconds"] ?? "10", out var seconds) || seconds is < 1 or > 30)
            return new("invalid-configuration");
        if (!int.TryParse(entry["CacheSeconds"] ?? "0", out var cacheSeconds) || cacheSeconds is < 0 or > 3600)
            return new("invalid-configuration");

        using var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get, uri);
        if (post)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(input, JsonSerializerOptions.Web);
            if (body.Length > MaxResponseBytes)
                return new("request-too-large");
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(MediaTypeNames.Application.Json);
        }
        else if (input.Arguments.Count > 0)
        {
            return new("arguments-require-post");
        }
        if (entry["Auth:BearerSecret"] is { } secretKey)
        {
            var secret = configuration[secretKey];
            if (string.IsNullOrEmpty(secret) || secret.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '.' or '_' or '~' or '+' or '/' or '=')))
                return new("invalid-credential");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }

        // Include all context sent to the endpoint and isolate cached values across configuration changes.
        string? cacheKey = null;
        if (cacheSeconds > 0)
        {
            var cacheIdentity = new
            {
                name, uri, post, output, schemaJson, seconds, cacheSeconds,
                credential = request.Headers.Authorization?.Parameter,
                input = input with { Arguments = input.Arguments.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal) },
            };
            cacheKey = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(cacheIdentity)));
            if (_cache.TryGetValue(cacheKey, out ReviewExtensionResult? cached) && cached is not null)
                return cached with { CacheHit = true };
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            using var client = clients.CreateClient(ClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (!response.IsSuccessStatusCode)
                return new("http-error");
            if (response.Content.Headers.ContentLength > MaxResponseBytes)
                return new("response-too-large");

            await using var stream = await response.Content.ReadAsStreamAsync(budget.Token);
            var buffer = new byte[MaxResponseBytes + 1];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, budget.Token);
            if (length > MaxResponseBytes)
                return new("response-too-large");

            var value = output == "text"
                ? JsonSerializer.SerializeToElement(Utf8.GetString(buffer, 0, length))
                : JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, length), new JsonSerializerOptions { MaxDepth = 32 });
            if (!ReviewExtensionOutputSchema.Matches(schema, value))
                return new("schema-mismatch");

            var result = new ReviewExtensionResult("ok", value);
            if (cacheKey is not null)
                _cache.Set(cacheKey, result, new MemoryCacheEntryOptions
                {
                    Size = 1,
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(cacheSeconds),
                });
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new("timeout");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new("transport-error");
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
        {
            return new("invalid-output");
        }
    }

    private static bool Contains(IConfigurationSection section, string value) =>
        section.GetChildren().Any(item => string.Equals(item.Value, value, StringComparison.OrdinalIgnoreCase));

    public void Dispose() => _cache.Dispose();
}
