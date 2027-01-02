using System.Net;
using System.Net.Http.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

/// <summary>Single-attempt observation reads. Interactive runner commands keep their existing client.</summary>
public sealed class DesktopRunnerHostPollClient : IRunnerHostPollClient, IDisposable
{
    private const int MaxHistoryBodyBytes = 1024 * 1024;
    private readonly HttpClient _http;

    public DesktopRunnerHostPollClient(IHttpClientFactory factory, IOptions<SessionRunnerSettings> settings)
    {
        _http = factory.CreateClient(nameof(SessionRunnerHttpClient));
        _http.BaseAddress = new Uri(settings.Value.BaseUrl.TrimEnd('/') + "/");
    }

    public Task<RunnerHostPollResult<RunnerHostStatsDto>> PollHostStatsAsync(CancellationToken ct) =>
        ReadAsync<RunnerHostStatsDto>("host-stats", maxBodyBytes: null, ct);

    internal Task<RunnerHostPollResult<RunnerSessionDto[]>> ReadSessionsAsync(CancellationToken ct) =>
        ReadAsync<RunnerSessionDto[]>("sessions", maxBodyBytes: null, ct);

    internal Task<RunnerHostPollResult<RunnerCapabilitiesDto>> ReadCapabilitiesAsync(CancellationToken ct) =>
        ReadAsync<RunnerCapabilitiesDto>("capabilities", maxBodyBytes: null, ct);

    public Task<RunnerHostPollResult<HostLoadHistoryPage>> PollHostHistoryAsync(string? after, CancellationToken ct)
    {
        var query = "host-stats/history?limit=120" + (after is null ? "" : "&after=" + Uri.EscapeDataString(after));
        return ReadAsync<HostLoadHistoryPage>(query, MaxHistoryBodyBytes, ct);
    }

    private async Task<RunnerHostPollResult<T>> ReadAsync<T>(string path, int? maxBodyBytes, CancellationToken ct) where T : class
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex) when (!ct.IsCancellationRequested && ex.HttpRequestError == HttpRequestError.ConnectionError)
        {
            // HttpClient throws on a physical connect failure. Don't rethrow it into the poll loop.
            return new(RunnerHostPollStatus.Offline);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && ex.InnerException is TimeoutException)
        {
            return new(RunnerHostPollStatus.TimedOut);
        }

        using (response)
        {
            switch (response.StatusCode)
            {
                case HttpStatusCode.NotFound:
                    return new(RunnerHostPollStatus.Unsupported);
                case HttpStatusCode.BadGateway:
                case HttpStatusCode.ServiceUnavailable:
                    return new(RunnerHostPollStatus.Offline);
                case HttpStatusCode.RequestTimeout:
                case HttpStatusCode.GatewayTimeout:
                    return new(RunnerHostPollStatus.TimedOut);
            }
            response.EnsureSuccessStatusCode();
            if (maxBodyBytes is int limit)
                await response.Content.LoadIntoBufferAsync(limit, ct);
            return new(RunnerHostPollStatus.Received, await response.Content.ReadFromJsonAsync<T>(ct));
        }
    }

    public void Dispose() => _http.Dispose();
}
