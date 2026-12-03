using System.Net.Http.Headers;
using System.Net.Mime;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Configuration;

namespace Antiphon.Server.Infrastructure.Review;

internal sealed class HttpReviewExtensionRegistry(IConfiguration configuration, IHttpClientFactory clients) : IReviewExtensionRegistry
{
    internal const string ClientName = "ReviewExtensions";
    internal const int MaxResponseBytes = 16 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public async Task<ReviewExtensionResult> InvokeAsync(string name, ReviewExtensionRequest input, CancellationToken ct)
    {
        var registry = configuration.GetSection("Review:Extensions");
        var entry = registry.GetSection(name);
        if (input.Context.RepositoryKey is not { } repositoryKey || !Contains(entry.GetSection("Repositories"), repositoryKey))
            return new("not-enabled");

        var output = entry["Output"] ?? "json";
        var method = entry["Method"] ?? "GET";
        var post = string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase);
        if (!string.Equals(entry["Kind"], "http", StringComparison.OrdinalIgnoreCase)
            || (!post && !string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
            || output is not ("json" or "text")
            || entry.GetSection("Schema").Exists()
            || !Uri.TryCreate(entry["Url"], UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
            || !Contains(configuration.GetSection("Review:ExtensionAllowedHosts"), uri.IdnHost))
            return new("invalid-configuration");

        if (!int.TryParse(entry["TimeoutSeconds"] ?? "10", out var seconds) || seconds is < 1 or > 30)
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

            if (output == "text")
                return new("ok", JsonSerializer.SerializeToElement(Utf8.GetString(buffer, 0, length)));
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 32 });
            return new("ok", document.RootElement.Clone());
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
}
