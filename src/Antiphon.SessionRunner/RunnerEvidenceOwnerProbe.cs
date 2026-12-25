using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>Rechecks the server census at disposition time. An unavailable or ambiguous owner keeps its evidence.</summary>
internal sealed class RunnerEvidenceOwnerProbe(HttpClient http, PhoneHomeSettings settings)
{
    internal async Task RequireReleaseAsync(SlotReleaseAuthorityCheck check, CancellationToken ct)
    {
        var reply = await PostAsync("workspace-slots/release-authority", check, async (content, token) =>
            await content.ReadFromJsonAsync<SlotReleaseAuthority>(token)
                ?? throw new JsonException("Missing release authority."), ct);
        if (reply.RequestId != check.RequestId || check.RequestId == Guid.Empty || reply.Permitted && reply.Reason != null)
            throw new RetentionAuthorityUnavailableException();
        if (!reply.Permitted)
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget,
                TerminalSlotRelease.RefusalCode(reply.Reason), 409);
    }

    internal Task<TempSweepAuthorityStatus> CheckExecutionAsync(TempSweepAuthorityCheck check, CancellationToken ct) =>
        PostAsync("temp-sweep-authority", check, async (content, token) =>
            await content.ReadFromJsonAsync<TempSweepAuthorityStatus>(token)
                ?? throw new JsonException("Missing temp sweep authority response."), ct);

    internal Task ReconcileAsync(TempSweepDisposition disposition, CancellationToken ct) =>
        PostAsync("temp-sweep-disposition", disposition, static (_, _) => Task.FromResult(true), ct);

    private async Task<T> PostAsync<T>(string operation, object payload,
        Func<HttpContent, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var runnerId = Uri.EscapeDataString(settings.RunnerId);
            var uri = new Uri(settings.ServerOrigin.TrimEnd('/') + $"/api/session-runners/{runnerId}/{operation}");
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(payload) };
            var secret = await File.ReadAllTextAsync(settings.SecretPath, deadline.Token);
            request.Headers.TryAddWithoutValidation(PhoneHomeProtocol.SecretHeader, secret.Trim());
            using var response = await http.SendAsync(request, deadline.Token);
            response.EnsureSuccessStatusCode();
            return await read(response.Content, deadline.Token);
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
