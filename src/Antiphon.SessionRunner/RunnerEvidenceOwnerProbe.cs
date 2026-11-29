using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;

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
            var runnerId = Uri.EscapeDataString(settings.RunnerId);
            var uri = new Uri(settings.ServerOrigin.TrimEnd('/') + $"/api/agent-tasks/retention-owner/{shortId}?runnerId={runnerId}");
            var status = await http.GetFromJsonAsync<RunnerRetentionOwnerStatus>(uri, deadline.Token);
            return status is { Terminal: true } && status.TaskId == taskId && status.RunnerId == settings.RunnerId;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new RetentionAuthorityUnavailableException(ex);
        }
    }
}

internal sealed class RetentionAuthorityUnavailableException(Exception cause)
    : Exception("Retention authority is unavailable.", cause);
