using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #183: what a producer asks for. <see cref="DedupeKey"/> makes it one ask per request (opening the same key again
/// returns the existing ask). <see cref="Recipients"/> carry why each person was chosen. <see cref="Data"/> is what the kind's
/// handler needs to apply an answer (the gate, the card and grill session, the reply session), kept as JSON on the ask.
/// </summary>
public sealed record OpenAskRequest(
    string Kind,
    string SubjectKind,
    string SubjectId,
    string? SubjectLink,
    string Title,
    string Body,
    IReadOnlyList<AskActionDto> Actions,
    IReadOnlyList<AskRecipientDto> Recipients,
    string DedupeKey,
    string CreatedBy,
    bool AllowsPrompt = true,
    IReadOnlyDictionary<string, string?>? Data = null,
    TimeSpan? ExpiresIn = null);

/// <summary>
/// GitHub #183: the one port producers (review gates, card questions, agents) open and close asks through. Producers never talk to
/// channels: an ask's changes go out as <c>ask.*</c> outbox events, and the inbox lists it for its recipients.
/// </summary>
public interface IAskService
{
    /// <summary>Opens the ask, or returns the one already opened under the same dedupe key.</summary>
    Task<Ask> OpenAsync(OpenAskRequest request, CancellationToken ct);

    /// <summary>
    /// Closes an open ask whose subject was settled elsewhere (decided on the gate's own page, superseded): answered by
    /// <paramref name="answeredBy"/> when given, else cancelled. No-op when it is not open.
    /// </summary>
    Task CloseAsync(Guid askId, string? answeredBy, string? answerActionId, string reason, CancellationToken ct);
}
