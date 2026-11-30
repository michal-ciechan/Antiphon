namespace Antiphon.Resilience;

/// <summary>Consumes a response inside the admitted attempt, so body reads share its deadline and retry policy.</summary>
public static class AdmittedResponseStream
{
    internal static readonly HttpRequestOptionsKey<Func<HttpResponseMessage, CancellationToken, Task>> Consumer =
        new("Antiphon.Resilience.ResponseStreamConsumer");

    public static async Task<T> ReadAsync<T>(
        HttpClient client, HttpRequestMessage request, Func<Stream, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken) where T : class
    {
        // The primary client is used when resilience is disabled. Keep its timeout over both
        // headers and body even though ResponseHeadersRead ends HttpClient's timer at headers.
        using var deadline = client.Timeout == Timeout.InfiniteTimeSpan
            ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline?.CancelAfter(client.Timeout);
        var token = deadline?.Token ?? cancellationToken;
        T? value = null;
        async Task Consume(HttpResponseMessage response, CancellationToken ct)
        {
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    value = await read(stream, ct).ConfigureAwait(false);
                }
                else
                {
                    await stream.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
                }
            }
            catch (IOException ex)
            {
                // Use the same wrapper as HttpContent's buffered copy. The admission allowlist
                // still decides whether the underlying socket failure is safe to retry.
                var error = ex is HttpIOException http ? http.HttpRequestError : HttpRequestError.Unknown;
                throw new HttpRequestException(error, "Error while reading the response body.", ex);
            }
        }

        request.Options.Set(Consumer, Consume);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (value is null) // Primary client or a disabled admission profile.
            await Consume(response, token).ConfigureAwait(false);
        return value!;
    }
}
