using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Shared archive request validation and attachment guards for boards and projects
/// (CARD-0217 S9). Archive is reversible hide, not delete: a live agent, live session or
/// open task is the only reason to refuse. CARD-1729 Phase 9: the attachment reads go through the caller's
/// <see cref="IEntityArchiveStore"/> (callers that hold a context pass a store over it).
/// </summary>
internal static class EntityArchive
{
    public static void Validate(string reason, string? actor)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(reason))
            errors["Reason"] = ["A reason is required."];
        RequireWithinLimit(errors, "Reason", reason?.Trim(), CardService.MaxReasonLength);
        RequireWithinLimit(errors, "ArchivedBy", actor?.Trim(), CardService.MaxActorLength);
        if (errors.Count > 0)
            throw new ValidationException(errors);
    }

    public static async Task EnsureBoardArchiveableAsync(
        IEntityArchiveStore store, Guid boardId, string boardName, CancellationToken ct)
    {
        var agentNames = await store.ListBoardAgentNamesAsync(boardId, ct);
        if (agentNames.Count > 0)
        {
            throw new ConflictException(
                $"Board '{boardName}' has agent(s) attached ({string.Join(", ", agentNames)}); "
                + "detach them before archiving.");
        }

        if (await HasLiveSessionOnBoardAsync(store, boardId, ct))
        {
            throw new ConflictException(
                $"Board '{boardName}' has a live session; stop it before archiving.");
        }

        if (await store.AnyOpenCardTaskOnBoardAsync(boardId, ct))
        {
            throw new ConflictException(
                $"Board '{boardName}' has a non-terminal task; settle or cancel it before archiving.");
        }
    }

    public static async Task EnsureProjectArchiveableAsync(
        IEntityArchiveStore store, Guid projectId, string projectName, CancellationToken ct)
    {
        var agentNames = await store.ListProjectAgentNamesAsync(projectId, ct);
        if (agentNames.Count > 0)
        {
            throw new ConflictException(
                $"Project '{projectName}' has agent(s) attached ({string.Join(", ", agentNames)}); "
                + "detach them before archiving.");
        }

        var boardIds = await store.ListProjectBoardIdsAsync(projectId, ct);
        foreach (var boardId in boardIds)
        {
            if (await HasLiveSessionOnBoardAsync(store, boardId, ct))
            {
                throw new ConflictException(
                    $"Project '{projectName}' has a live session; stop it before archiving.");
            }

            if (await store.AnyOpenCardTaskOnBoardAsync(boardId, ct))
            {
                throw new ConflictException(
                    $"Project '{projectName}' has a non-terminal task; settle or cancel it before archiving.");
            }
        }

        var openOnProject = await store.AnyOpenProjectTaskAsync(projectId, ct);
        if (openOnProject)
        {
            throw new ConflictException(
                $"Project '{projectName}' has a non-terminal task; settle or cancel it before archiving.");
        }
    }

    private static async Task<bool> HasLiveSessionOnBoardAsync(
        IEntityArchiveStore store, Guid boardId, CancellationToken ct)
    {
        var liveOnCards = await store.AnyLiveCardSessionOnBoardAsync(boardId, ct);
        if (liveOnCards)
            return true;

        var persistentIds = await store.ListBoardPersistentSessionIdsAsync(boardId, ct);
        var sessionIds = ParseGuids(persistentIds);
        if (sessionIds.Count == 0)
            return false;

        return await store.AnyLiveSessionAsync(sessionIds, ct);
    }

    private static List<Guid> ParseGuids(IEnumerable<string> values)
    {
        var ids = new List<Guid>();
        foreach (var value in values)
        {
            if (Guid.TryParse(value, out var id))
                ids.Add(id);
        }

        return ids;
    }

    private static void RequireWithinLimit(
        Dictionary<string, string[]> errors, string field, string? value, int limit)
    {
        if (value is null || value.Length <= limit)
            return;

        errors[field] = [$"{field} must be at most {limit:N0} characters; got {value.Length:N0}."];
    }
}
