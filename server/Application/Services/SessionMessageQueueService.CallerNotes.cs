using Antiphon.Server.Application.Dtos;

namespace Antiphon.Server.Application.Services;

public sealed partial class SessionMessageQueueService
{
    public const int CallerNotePageDefault = 10;
    public static readonly TimeSpan CallerNoteLease = TimeSpan.FromMinutes(2);

    /// <summary>CARD-2719 skeleton.</summary>
    public Task<CallerNotePageDto> CollectCallerNotesAsync(Guid sessionId, int limit, CancellationToken ct) =>
        Task.FromResult(new CallerNotePageDto(sessionId, [], 0, null, null));

    /// <summary>CARD-2719 skeleton.</summary>
    public Task<CallerNoteAckDto> AcknowledgeCallerNotesAsync(Guid sessionId, IReadOnlyList<Guid> ids, CancellationToken ct) =>
        Task.FromResult(new CallerNoteAckDto([], ids));

    /// <summary>CARD-2719 skeleton.</summary>
    public Task<string?> ReadNotesWithheldAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<string?>(null);
}
