namespace Antiphon.Server.Application.Dtos;

/// <summary>
/// POST /api/sessions/{id}/messages/prune (CARD-2878). Without <see cref="Confirm"/> it only counts. With the
/// <c>confirm</c> of a preview, the same other values and a reason it cancels exactly the notes that preview counted.
/// </summary>
public sealed record PruneQueueRequest(
    int? OlderThanHours = null, IReadOnlyList<string>? Include = null, string? Confirm = null, string? Reason = null);

/// <summary>Notes of one kind. <see cref="Ages"/> counts them by age: under 1 day, 1 to 7, 7 to 30, over 30.</summary>
public sealed record QueuePruneKindDto(
    string Kind, int Count, DateTime Oldest, DateTime Newest, IReadOnlyDictionary<string, int> Ages);

/// <summary>
/// What a prune would cancel, or with <see cref="CanceledAt"/> did cancel. No text of any note. <see cref="Kept"/> counts
/// the other waiting messages by why they stay. <see cref="Confirm"/> is null when there is nothing to cancel.
/// </summary>
public sealed record QueuePruneDto(
    Guid SessionId, int OlderThanHours, IReadOnlyList<string> Include, DateTime CreatedBefore,
    int Count, DateTime? Oldest, DateTime? Newest, IReadOnlyList<QueuePruneKindDto> Kinds,
    IReadOnlyDictionary<string, int> Kept, string? Confirm, DateTime? CanceledAt = null, bool AlreadyDone = false);

/// <summary>
/// One canceled message with its text. <see cref="Record"/> says who canceled it and why, when that was written down;
/// <see cref="SourceTaskId"/> is the task it was about.
/// </summary>
public sealed record CanceledNoteDto(
    Guid Id, long Sequence, string Origin, string Body, DateTime CreatedAt, DateTime? CanceledAt, string? Record,
    Guid? SourceTaskId = null);

public sealed record CanceledNotePageDto(
    Guid SessionId, long Since, long NextSince, bool Truncated, IReadOnlyList<CanceledNoteDto> Messages);
