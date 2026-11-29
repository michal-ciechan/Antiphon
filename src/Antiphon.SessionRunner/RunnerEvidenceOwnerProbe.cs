using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>Rechecks the server census at disposition time. An unavailable or ambiguous owner keeps its evidence.</summary>
internal sealed class RunnerEvidenceOwnerProbe(HttpClient http, PhoneHomeSettings settings)
{
    internal async Task<TempSweepAuthorityStatus> CheckExecutionAsync(TempSweepAuthorityCheck check, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var runnerId = Uri.EscapeDataString(settings.RunnerId);
            var uri = new Uri(settings.ServerOrigin.TrimEnd('/') + $"/api/session-runners/{runnerId}/temp-sweep-authority");
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(check) };
            var secret = await File.ReadAllTextAsync(settings.SecretPath, deadline.Token);
            request.Headers.TryAddWithoutValidation(PhoneHomeProtocol.SecretHeader, secret.Trim());
            using var response = await http.SendAsync(request, deadline.Token);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<TempSweepAuthorityStatus>(deadline.Token)
                ?? throw new JsonException("Missing temp sweep authority response.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or UnauthorizedAccessException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new RetentionAuthorityUnavailableException(ex);
        }
    }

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

internal sealed class RetentionAuthorityUnavailableException(Exception? cause = null)
    : Exception("Retention authority is unavailable.", cause);
