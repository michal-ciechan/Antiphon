using System.Net;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Antiphon.Review.Extensions.Mcp;

public sealed class McpReviewExtensionBackend(IOptionsMonitor<McpReviewExtensionSettings> options) : IReviewExtensionBackend
{
    private const int MaxValueBytes = 16 * 1024;
    private const int MaxWireBytes = 32 * 1024;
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
            || !int.TryParse(tool.TimeoutSeconds ?? "10", out var seconds) || seconds is < 1 or > 30)
            return new("invalid-configuration");

        if (JsonSerializer.SerializeToUtf8Bytes(request.Arguments).Length > MaxValueBytes)
            return new("request-too-large");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(seconds));
        using var bounded = new BoundedTransport(CreateHandler(), budget.Token);
        using var http = new HttpClient(bounded, disposeHandler: false);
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
            var result = await client.CallToolAsync(new CallToolRequestParams
            {
                Name = tool.Tool,
                Arguments = new Dictionary<string, JsonElement>(request.Arguments, StringComparer.Ordinal),
            }, budget.Token);

            if (result.IsError == true)
                return new("tool-error");
            var value = result.StructuredContent ?? JsonSerializer.SerializeToElement(result.Content);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
            return bytes.Length > MaxValueBytes
                ? new("response-too-large")
                : new("ok", JsonSerializer.Deserialize<JsonElement>(bytes, new JsonSerializerOptions { MaxDepth = 32 }));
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
