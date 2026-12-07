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

    /// <summary>
    /// GitHub #158: called once per HTTP call, when it starts: the profile's key, else the provider's own
    /// <paramref name="apiKeyConfigKey"/>, is read now (a changed mounted secret or reloaded configuration is used from the next
    /// call on) and the call keeps it to the end; <paramref name="apiKey"/> (resolved at startup) is the last resort. The key's
    /// fingerprint, never the value, is recorded on the step.
    /// </summary>
    public static Effective For(string providerId, string? apiKey, string? baseUrl, string? apiKeyConfigKey = null)
    {
        if (ReviewCredentialScope.Current is not { } scope)
            return new(apiKey, baseUrl, NoHeaders, null);
        // GitHub #159: a stored credential is checked again now (revoked, expired, provider or base URL outside its scope).
        var effectiveBaseUrl = scope.BaseUrlFor(providerId) ?? baseUrl;
        if (scope.RefusalFor(providerId, effectiveBaseUrl) is { } refusal)
            return new(null, effectiveBaseUrl, scope.HeadersFor(providerId), refusal);
        var credential = scope.For(providerId);
        var key = credential.ApiKey ?? scope.ProviderKey(providerId, apiKeyConfigKey) ?? apiKey;
        scope.Record(key);
        return new(key, credential.BaseUrl ?? baseUrl, scope.HeadersFor(providerId), null);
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
