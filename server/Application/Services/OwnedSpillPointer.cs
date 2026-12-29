using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2871. The queue types a body over the terminal's limit as a pointer to an inbox file and stores that pointer as
/// the row's body (<see cref="TypedBodySpill"/>). A receipt that knows only the original body asks here whether the
/// row's pointer stands for it; then the expected prompt is <see cref="SessionQueuedMessage.Body"/>.
/// </summary>
internal static class OwnedSpillPointer
{
    /// <summary>The row's body is a pointer to the inbox file of exactly this row.</summary>
    internal static bool Is(SessionQueuedMessage row) =>
        row.Body.Contains(TypedBodySpill.PointerHeadline, StringComparison.Ordinal)
        && row.Body.Contains(TypedBodySpill.InboxRelativePath(row.Id.ToString("D")), StringComparison.Ordinal);

    /// <summary>
    /// Whether the row's own pointer leads to <paramref name="body"/>. The text held on the row decides while it is
    /// there. The queue drops it with the complete UserPrompt; from then on the file in the session's folder decides.
    /// A runner's folder cannot be read from here. For such a session the queue's own release is the evidence: the
    /// runner writes the file in the same request that types the pointer and types nothing when the write fails. The
    /// row must then still carry <paramref name="digest"/>, the content digest the source gave it.
    /// </summary>
    internal static async Task<bool> LeadsToAsync(
        SessionQueuedMessage row, string body, string? digest, AgentSession? session, CancellationToken ct)
    {
        if (!Is(row)) return false;
        if (row.RemoteSpillBody is { } held) return held == body;
        if (session is null || session.Id != row.AgentSessionId) return false;
        var stem = row.Id.ToString("D");
        if (!string.IsNullOrWhiteSpace(session.RunnerCwd))
            return digest is not null && row.ContentDigest == digest
                && row.RemoteSpillRelativePath == TypedBodySpill.InboxRelativePath(stem)
                && row.DeliveryVerdict is DeliveryVerdict.Delivered or DeliveryVerdict.LateConfirmed;
        if (string.IsNullOrWhiteSpace(session.Cwd)) return false;
        try
        {
            return await File.ReadAllTextAsync(TypedBodySpill.InboxAbsolutePath(session.Cwd, stem), ct) == body;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
