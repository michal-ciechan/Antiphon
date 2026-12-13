using System.Net.Http.Headers;
using System.Net.Mime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    private static readonly JsonSerializerOptions EvidenceJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 256 });
    private readonly Dictionary<string, IReviewExtensionBackend> _backends =
        (backends ?? []).ToDictionary(backend => backend.Kind, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<ReviewExtensionDescriptor> List(string? repositoryKey) =>
        configuration.GetSection("Review:Extensions").GetChildren()
            .Where(entry => !ReviewPathExtension.IsName(entry.Key))
            .Append(configuration.GetSection($"Review:Extensions:{ReviewPathExtension.Name}"))
            .Where(entry => ValidName(entry.Key))
            .Select(entry =>
            {
                var kind = ResolveKind(entry.Key);
                var builtIn = ReviewPathExtension.IsName(entry.Key);
                var enabled = kind is not null && (repositoryKey is null
                    ? entry.GetSection("Repositories").GetChildren().Any(item => !string.IsNullOrWhiteSpace(item.Value))
                    : Contains(entry.GetSection("Repositories"), repositoryKey));
                return new ReviewExtensionDescriptor(entry.Key, kind ?? entry["Kind"], ReadSchema(builtIn ? ReviewPathExtension.InputSchema : entry["InputSchema"]),
                    ReadSchema(builtIn ? null : entry["Schema"]), enabled, enabled
                        && bool.TryParse(entry["AllowTest"], out var allowTest) && allowTest);
            }).OrderBy(entry => entry.Name, StringComparer.Ordinal).ToList();

    private static JsonElement? ReadSchema(string? json) =>
        json is not null && ReviewExtensionOutputSchema.TryParse(json, out var schema) ? schema : null;

    private static bool ValidName(string name) =>
        name.Length is > 0 and <= 64 && char.IsAsciiLetter(name[0])
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public string? ResolveKind(string name)
    {
        if (!ValidName(name))
            return null;
        if (ReviewPathExtension.IsName(name))
            return "builtin";
        var kind = configuration[$"Review:Extensions:{name}:Kind"];
        if (string.Equals(kind, "http", StringComparison.OrdinalIgnoreCase))
            return "http";
        return kind is not null && _backends.TryGetValue(kind, out var backend) ? backend.Kind : null;
    }

    public Task<ReviewExtensionResult> InvokeAsync(string name, ReviewExtensionRequest input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ValidName(name))
            return Task.FromResult(new ReviewExtensionResult("invalid-configuration"));
        // Repository admission only: an identity grant never admits a call without its repository (CARD-2225 S2).
        if (string.IsNullOrWhiteSpace(input.Context.RepositoryKey)
            || !Contains(configuration.GetSection($"Review:Extensions:{name}:Repositories"), input.Context.RepositoryKey))
            return Task.FromResult(new ReviewExtensionResult("not-enabled"));
        return InvokeAdmittedAsync(name, input, ct);
    }

    public string? IdentityAuthority(string name)
    {
        if (!IdentityGranted(name))
            return null;
        // Every configured value of the entry, so a changed URL, schema, backend or grant never serves an older answer.
        var values = configuration.GetSection($"Review:Extensions:{name}").AsEnumerable(makePathsRelative: true)
            .Where(pair => pair.Value is not null)
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key.ToLowerInvariant()}={pair.Value}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", values.Prepend(name.ToLowerInvariant())))));
    }

    public Task<ReviewExtensionResult> InvokeIdentityAsync(string name, IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ValidName(name))
            return Task.FromResult(new ReviewExtensionResult("invalid-configuration"));
        // Instance-scoped identity admission only: the explicit grant, never repository enablement; the scope carries no
        // repository, pull request or SHAs.
        if (!IdentityGranted(name))
            return Task.FromResult(new ReviewExtensionResult("not-enabled"));
        return InvokeAdmittedAsync(name, new ReviewExtensionRequest(arguments, new(null, null, null, null, 0)), ct);
    }

    private bool IdentityGranted(string name) =>
        ValidName(name) && !ReviewPathExtension.IsName(name) && ResolveKind(name) is not null
        && bool.TryParse(configuration[$"Review:Extensions:{name}:AllowIdentityResolution"], out var granted) && granted;

    /// <summary>The checks and dispatch shared by every admitted call: schemas, size, contract, backend, host and response cap.</summary>
    private async Task<ReviewExtensionResult> InvokeAdmittedAsync(string name, ReviewExtensionRequest input, CancellationToken ct)
    {
        var registry = configuration.GetSection("Review:Extensions");
        var entry = registry.GetSection(name);
        var builtIn = ReviewPathExtension.IsName(name);

        var output = builtIn ? "json" : entry["Output"] ?? "json";
        var schemaJson = builtIn ? null : entry["Schema"];
        if ((!builtIn && entry.GetSection("Schema").GetChildren().Any())
            || !ReviewExtensionOutputSchema.TryParse(schemaJson, out var schema)
            || (!builtIn && entry.GetSection("InputSchema").GetChildren().Any())
            || !ReviewExtensionOutputSchema.TryParse(builtIn ? ReviewPathExtension.InputSchema : entry["InputSchema"], out var inputSchema))
            return new("invalid-configuration");

        var arguments = JsonSerializer.SerializeToElement(input.Arguments);
        if (input.Arguments.Count > 8 || Encoding.UTF8.GetByteCount(arguments.GetRawText()) > MaxResponseBytes)
            return new("request-too-large");
        if (!ReviewExtensionOutputSchema.Matches(inputSchema, arguments))
            return new("input-schema-mismatch");

        var contract = builtIn ? "review" : entry["ResultContract"];
        if (contract is not (null or "review") || (contract == "review" && output != "json"))
            return new("invalid-configuration");
        var kind = ResolveKind(name);
        if (kind is null)
            return new("invalid-configuration");
        if (builtIn)
            return Validate(ReviewPathExtension.Invoke(input.Arguments), schema, contract);
        if (_backends.TryGetValue(kind, out var backend))
        {
            if (output != "json")
                return new("invalid-configuration");
            var backendResult = await backend.InvokeAsync(name, input, ct);
            return Validate(backendResult, schema, contract);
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
                name, uri, post, output, schemaJson, contract, seconds, cacheSeconds,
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
            var result = Validate(new("ok", value), schema, contract);
            if (cacheKey is not null && result.Status == "ok")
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

    private static ReviewExtensionResult Validate(ReviewExtensionResult result, JsonElement schema, string? contract)
    {
        if (result.Status != "ok")
            return result;
        if (result.Value is not { } value || !ReviewExtensionOutputSchema.Matches(schema, value))
            return result with { Status = "schema-mismatch", Value = null };
        if (contract is null)
            return result;
        try
        {
            var evidence = value.Deserialize<ReviewExtensionEvidence>(EvidenceJson);
            if (evidence is null || (evidence.Findings is null && evidence.Decision is null)
                || evidence.Decision is not (null or "approve" or "block" or "needs-human")
                || evidence.Findings is { Length: > 32 }
                || evidence.Findings?.Any(finding => finding is null
                    || finding.Severity is not ("blocker" or "major" or "minor" or "nit")
                    || finding.Line < 1
                    || string.IsNullOrWhiteSpace(finding.Message) || finding.Message.Length > 4000
                    || string.IsNullOrWhiteSpace(finding.RuleId) || finding.RuleId.Length > 128
                    || string.IsNullOrWhiteSpace(finding.File) || finding.File.Length > 1024
                    || finding.File.Any(c => char.IsControl(c) || c is '\\' or ':')
                    || finding.File.Split('/').Any(part => part is "" or "." or "..")) == true)
                return result with { Status = "invalid-output", Value = null };
            return result with { Evidence = evidence };
        }
        catch (JsonException)
        {
            return result with { Status = "invalid-output", Value = null };
        }
    }

    private static bool Contains(IConfigurationSection section, string value) =>
        section.GetChildren().Any(item => string.Equals(item.Value, value, StringComparison.OrdinalIgnoreCase));

    public void Dispose() => _cache.Dispose();
}
