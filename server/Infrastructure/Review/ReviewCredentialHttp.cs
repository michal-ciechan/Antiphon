using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>
/// GitHub #157: what an HTTP model provider sends under the current step's credential profile
/// (<see cref="ReviewCredentialScope"/>): the profile's key and base URL in place of the provider's own when it sets them,
/// plus its extra headers and the gateway metadata header. Outside a profile everything is the provider's own, as before.
/// The key is never logged.
/// </summary>
internal static class ReviewCredentialHttp
{
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    public sealed record Effective(string? ApiKey, string? BaseUrl, IReadOnlyDictionary<string, string> Headers, string? Refusal);

    public static Effective For(string providerId, string? apiKey, string? baseUrl)
    {
        if (ReviewCredentialScope.Current is not { } scope)
            return new(apiKey, baseUrl, NoHeaders, null);
        var credential = scope.For(providerId);
        return new(credential.ApiKey ?? apiKey, credential.BaseUrl ?? baseUrl, scope.HeadersFor(providerId), scope.Refusal);
    }

    public static void AddHeaders(HttpRequestMessage message, IReadOnlyDictionary<string, string> headers)
    {
        foreach (var (name, value) in headers)
        {
            message.Headers.Remove(name);
            message.Headers.TryAddWithoutValidation(name, value);
        }
    }
}
