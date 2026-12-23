using Antiphon.Resilience;

namespace Antiphon.Server.Infrastructure.Resilience;

internal static class ResilienceReadClients
{
    public static HttpClient Select(IHttpClientFactory? factory, HttpClient primary, string name)
    {
        if (factory is null)
            return primary;
        var named = factory.CreateClient(name);
        if (named.Timeout != Timeout.InfiniteTimeSpan)
        {
            named.Dispose();
            return primary;
        }

        if (named.BaseAddress is null && primary.BaseAddress is not null)
            named.BaseAddress = primary.BaseAddress;
        return named;
    }

    // The typed adapter owns the document and supplies its final, privately held bytes.
    public static async Task<HttpResponseMessage> SendBufferedPostAsync(
        IHttpClientFactory? factory, HttpClient primary, string name,
        HttpRequestMessage request, byte[] body, string operation,
        ResilienceBudget budget, bool enabled, CancellationToken ct)
    {
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
        var client = enabled && body.Length <= ResilienceRequest.MaxBufferedBodyBytes
            ? Select(factory, primary, name)
            : primary;
        if (client == primary)
            return await primary.SendAsync(request, ct);

        using (client)
        {
            ResilienceRequest.CopyDefaultHeaders(primary, request);
            ResilienceRequest.Stamp(request, operation, budget);
            return await client.SendAsync(request, ct);
        }
    }

    public static ResilienceBudget StartPostBudget(
        TimeProvider time, ResilienceSettings settings, HttpClient primary, TimeSpan? owner = null)
    {
        var timeout = primary.Timeout;
        if (timeout != Timeout.InfiniteTimeSpan && (owner is null || timeout < owner))
            owner = timeout;
        return ResilienceBudget.Start(time, settings, profile: null, owner);
    }
}
