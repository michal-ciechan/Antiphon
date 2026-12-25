using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the queue, session, transcript and land-notification reads behind
/// <c>RemoteSpillCourier</c> (durable spill recovery and the frozen Completion batch). Tracked queue rows are saved
/// through the caller's <see cref="IUnitOfWork"/>.
/// </summary>
public interface IRemoteSpillCourierStore
{
    /// <summary>The session's queue row with this id, tracked; null when none.</summary>
    Task<SessionQueuedMessage?> FindQueuedMessageAsync(Guid messageId, Guid sessionId, CancellationToken ct);

    /// <summary>The queue rows with these ids, tracked.</summary>
    Task<List<SessionQueuedMessage>> ListQueuedMessagesAsync(Guid[] messageIds, CancellationToken ct);

    /// <summary>The session's runner cwd (untracked); null when the session or the cwd is missing.</summary>
    Task<string?> ReadRunnerCwdAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The text of every UserPrompt row of the session that has one.</summary>
    Task<List<string>> ListUserPromptTextsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The land notification's frozen Completion delivery JSON; null when none.</summary>
    Task<string?> ReadCompletionDeliveryJsonAsync(Guid? notificationId, CancellationToken ct);

    /// <summary>The source land notification of each existing queue row among <paramref name="messageIds"/>.</summary>
    Task<List<SpillMemberSource>> ListMemberSourcesAsync(IReadOnlyList<Guid> messageIds, CancellationToken ct);

    /// <summary>The frozen Completion delivery JSON of each existing notification among <paramref name="notificationIds"/>.</summary>
    Task<List<SpillNoteDelivery>> ListCompletionDeliveriesAsync(List<Guid> notificationIds, CancellationToken ct);
}

public sealed record SpillMemberSource(Guid Id, Guid? SourceLandNotificationId);

public sealed record SpillNoteDelivery(Guid Id, string? CompletionDeliveryJson);
