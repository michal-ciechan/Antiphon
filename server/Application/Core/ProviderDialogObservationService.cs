using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>Demand-driven, bounded reads. No cached Clear grants input authority.</summary>
public sealed class ProviderDialogObservationService(ISessionRunnerClient runner)
{
    public async Task<ProviderDialogObservation?> ReadAsync(Guid id, CancellationToken ct) =>
        (await ReadScreenAsync(id, ct)).Dialog;

    internal Task<(ProviderDialogObservation? Dialog, string? Screen)> ReadScreenAsync(Guid id, CancellationToken ct) =>
        ReadBoundedAsync<(ProviderDialogObservation?, string?)>(async token =>
        {
            var snapshot = await runner.GetScreenSnapshotAsync(id, token);
            return (snapshot.Dialog, snapshot.RenderedScreen);
        }, ct);

    private const int ReadAttempts = 2;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReadRetryDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// CARD-2488: a read that fails inside the budget is tried once more before it counts as
    /// "snapshot unavailable". A saturated runner read limiter rejects at once, and that is not
    /// evidence of a dialog. The retry shares the one 2 s deadline, so a slow read ends when it
    /// always did.
    /// </summary>
    internal static async Task<T?> ReadBoundedAsync<T>(
        Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ReadBudget);
        for (var attempt = 1; ; attempt++)
        {
            try { return await read(deadline.Token).WaitAsync(deadline.Token); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) when (attempt < ReadAttempts && !deadline.IsCancellationRequested) { }
            catch { return default; }
            try { await Task.Delay(ReadRetryDelay, deadline.Token); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { return default; }
        }
    }

    internal static string? Refusal(ProviderDialogObservation? observation, Guid id, DateTime generation)
    {
        if (observation is null || observation.SessionId != id || observation.RuntimeEpoch == Guid.Empty || !observation.InputHistoryKnown
            || !SessionGeneration.Equal(observation.AcceptedStartedAt, generation))
            return ConditionalInputOutcomes.ObservationUnknown;
        return observation.State switch
        {
            ProviderDialogState.Clear => null,
            ProviderDialogState.Blocked => ConditionalInputOutcomes.ModalBlocked,
            _ => ConditionalInputOutcomes.ObservationUnknown
        };
    }

    internal static RunnerConditionalInputRequest Request(ProviderDialogObservation? observation,
        Guid id, DateTime generation, string input, ClaudeDialogInputIntent intent = ClaudeDialogInputIntent.None)
    {
        var refusal = Refusal(observation, id, generation);
        if (intent == ClaudeDialogInputIntent.None && refusal is not null)
            throw new ProviderDialogInputRefusedException(refusal);
        if (observation is null || observation.SessionId != id || observation.RuntimeEpoch == Guid.Empty
            || !observation.InputHistoryKnown || !SessionGeneration.Equal(observation.AcceptedStartedAt, generation))
            throw new ProviderDialogInputRefusedException(ConditionalInputOutcomes.ObservationUnknown);
        return new(generation, observation.OutputSequence, input, true,
            observation.InputRevision, observation.RuntimeEpoch, intent);
    }

    internal static void RequireWritten(RunnerConditionalInputResult result)
    {
        if (result.Outcome == ConditionalInputOutcomes.Written) return;
        if (result.Outcome == ConditionalInputOutcomes.Unknown)
            throw new IOException("Guarded input acknowledgement unavailable; submission is uncertain.");
        throw new ProviderDialogInputRefusedException(result.Outcome);
    }
}

/// <summary>A definitive refusal before this write's first backend byte.</summary>
public sealed class ProviderDialogInputRefusedException(string reason)
    : ConflictException("Automated Claude input withheld: " + reason, "provider_dialog_" + reason)
{
    public string Reason { get; } = reason;
}
