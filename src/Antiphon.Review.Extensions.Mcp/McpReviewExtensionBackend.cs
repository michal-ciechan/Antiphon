using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Antiphon.Review.Extensions.Mcp;

public sealed class McpReviewExtensionBackend(IOptionsMonitor<McpReviewExtensionSettings> options,
    IConfiguration? configuration = null) : IReviewExtensionBackend
{
    private const int MaxValueBytes = 16 * 1024;
    private const int MaxWireBytes = 32 * 1024;
    private readonly Dictionary<string, (DateTimeOffset Expires, object Value)> _cache = new(StringComparer.Ordinal);
    internal Func<HttpMessageHandler> CreateHandler { private get; init; } = () => new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
    };

    public string Kind => "mcp";

    public async Task<ReviewExtensionResult> InvokeAsync(string name, ReviewExtensionRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var settings = options.CurrentValue;
        if (!settings.Extensions.TryGetValue(name, out var tool)
            || tool.Server is not { } server || !settings.McpServers.TryGetValue(server, out var address)
            || !Uri.TryCreate(address, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps
            || !endpoint.IsDefaultPort || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0
            || !settings.McpAllowedHosts.Contains(endpoint.IdnHost, StringComparer.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(tool.Tool) || tool.Tool.Length > 256
            || settings.McpToolListCacheSeconds is < 0 or > 3600
            || !int.TryParse(tool.CacheSeconds ?? "0", out var cacheSeconds) || cacheSeconds is < 0 or > 3600
            || !int.TryParse(tool.TimeoutSeconds ?? "10", out var seconds) || seconds is < 1 or > 30)
            return new("invalid-configuration");

        var arguments = request.Arguments.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (JsonSerializer.SerializeToUtf8Bytes(arguments).Length > MaxValueBytes)
            return new("request-too-large");

        string? credential = null;
        if (settings.McpBearerSecrets.TryGetValue(server, out var secretKey))
        {
            credential = configuration?[secretKey];
            if (string.IsNullOrEmpty(credential) || credential.Any(c =>
                !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.' or '_' or '~' or '+' or '/' or '=')))
                return new("invalid-credential");
        }
        var serverKey = Hash(new { server, endpoint, credential, settings.McpToolListCacheSeconds });
        var resultKey = tool.Idempotent && cacheSeconds > 0
            ? Hash(new { serverKey, name, tool.Tool, cacheSeconds, arguments, request.Context })
            : null;
        if (resultKey is not null && Read<ReviewExtensionResult>(resultKey) is { } cached)
            return cached with { CacheHit = true };

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(seconds));
        using var bounded = new BoundedTransport(CreateHandler(), budget.Token);
        using var http = new HttpClient(bounded, disposeHandler: false);
        if (credential is not null)
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = endpoint,
            TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false,
            ConnectionTimeout = TimeSpan.FromSeconds(seconds),
        }, http);

        try
        {
            await using var client = await McpClient.CreateAsync(transport,
                new McpClientOptions { ProtocolVersion = "2025-11-25" }, cancellationToken: budget.Token);
            if (settings.McpToolListCacheSeconds > 0)
            {
                var tools = Read<HashSet<string>>(serverKey);
                if (tools is null)
                {
                    var page = await client.ListToolsAsync(new ListToolsRequestParams(), budget.Token);
                    tools = page.Tools.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
                    for (var pages = 1; page.NextCursor is { } cursor; pages++)
                    {
                        if (pages >= 8)
                            return new("tool-list-too-large");
                        page = await client.ListToolsAsync(new ListToolsRequestParams { Cursor = cursor }, budget.Token);
                        tools.UnionWith(page.Tools.Select(item => item.Name));
                    }
                    Write(serverKey, tools, settings.McpToolListCacheSeconds);
                }
                if (!tools.Contains(tool.Tool))
                    return new("tool-unavailable");
            }
            var result = await client.CallToolAsync(new CallToolRequestParams
            {
                Name = tool.Tool,
                Arguments = arguments,
            }, budget.Token);

            if (result.IsError == true)
                return new("tool-error");
            var value = result.StructuredContent ?? JsonSerializer.SerializeToElement(result.Content);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
            if (bytes.Length > MaxValueBytes)
                return new("response-too-large");
            var response = new ReviewExtensionResult("ok", JsonSerializer.Deserialize<JsonElement>(bytes,
                new JsonSerializerOptions { MaxDepth = 32 }));
            if (resultKey is not null)
                Write(resultKey, response, cacheSeconds);
            return response;
        }
        catch (Exception ex) when (ex is OperationCanceledException or McpException or HttpRequestException
            or IOException or JsonException)
        {
            ct.ThrowIfCancellationRequested();
            if (bounded.RejectedSize)
                return new("response-too-large");
            if (budget.IsCancellationRequested || ex is OperationCanceledException)
                return new("timeout");
            return new(ex is JsonException ? "invalid-output" : "transport-error");
        }
    }

    private static string Hash<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private T? Read<T>(string key) where T : class
    {
        lock (_cache)
            return _cache.TryGetValue(key, out var entry) && entry.Expires > DateTimeOffset.UtcNow
                ? (T)entry.Value : null;
    }

    private void Write(string key, object value, int seconds)
    {
        lock (_cache)
        {
            if (_cache.Count >= 256)
                _cache.Remove(_cache.MinBy(entry => entry.Value.Expires).Key);
            _cache[key] = (DateTimeOffset.UtcNow.AddSeconds(seconds), value);
        }
    }

    private sealed class BoundedTransport(HttpMessageHandler inner, CancellationToken budget) : DelegatingHandler(inner)
    {
        public bool RejectedSize { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget);
            var response = await base.SendAsync(request, linked.Token);
            try
            {
                // Bound the wire body before the SDK decodes JSON or events. Standalone GET streams are disabled.
                if (response.Content.Headers.ContentLength > MaxWireBytes)
                    throw Oversized();
                await using var stream = await response.Content.ReadAsStreamAsync(linked.Token);
                var bytes = new byte[MaxWireBytes + 1];
                var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, linked.Token);
                if (length > MaxWireBytes)
                    throw Oversized();

                var original = response.Content;
                var buffered = new ByteArrayContent(bytes, 0, length);
                foreach (var header in original.Headers)
                    buffered.Headers.TryAddWithoutValidation(header.Key, header.Value);
                response.Content = buffered;
                original.Dispose();
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        private HttpRequestException Oversized()
        {
            RejectedSize = true;
            return new HttpRequestException("MCP response exceeded the configured size limit.");
        }
    }
}
