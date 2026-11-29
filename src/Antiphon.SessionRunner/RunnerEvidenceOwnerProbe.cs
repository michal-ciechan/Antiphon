using System.Net.Http.Json;
using System.Text.Json;

namespace Antiphon.SessionRunner;

/// <summary>Rechecks the server census at disposition time. An unavailable or ambiguous owner keeps its evidence.</summary>
internal sealed class RunnerEvidenceOwnerProbe(HttpClient http, PhoneHomeSettings settings)
{
    public async Task<bool> IsTerminalAsync(Guid taskId, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var shortId = taskId.ToString("N")[..8];
            var uri = new Uri(settings.ServerOrigin.TrimEnd('/') + "/api/agent-tasks/" + shortId);
            using var document = await http.GetFromJsonAsync<JsonDocument>(uri, deadline.Token);
            if (document is null || !document.RootElement.TryGetProperty("summary", out var summary)
                || !summary.TryGetProperty("id", out var id) || !id.TryGetGuid(out var actual) || actual != taskId
                || !summary.TryGetProperty("runnerId", out var runner) || runner.GetString() != settings.RunnerId
                || !summary.TryGetProperty("status", out var status) || status.GetString() is not ("Succeeded" or "Failed" or "Canceled"))
                return false;
            return !document.RootElement.TryGetProperty("session", out var session)
                || session.ValueKind == JsonValueKind.Null
                || session.TryGetProperty("status", out var sessionStatus)
                    && sessionStatus.GetString() is "Stopped" or "Failed";
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
