using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IAgentFilesStore"/> over the context. Each query is the one <c>AgentFilesService</c>
/// ran, over values of the names it captured (<c>FileToolNames</c>, <c>agentId</c>, <c>normalized</c>, <c>sessionId</c>,
/// <c>since</c>), with the anonymous tool-call projection now a record of the same member names, so its SQL is unchanged.
/// </summary>
public sealed class AgentFilesStore(AppDbContext db) : IAgentFilesStore
{
    private static readonly string[] FileToolNames = ["Write", "Edit", "NotebookEdit"];

    public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId, ct);

    public Task<bool> AgentExistsAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AnyAsync(a => a.Id == agentId, ct);

    public Task<Dictionary<string, FileReviewState>> FileMarksAsync(Guid agentId, CancellationToken ct) =>
        db.FileReviewStates.AsNoTracking()
            .Where(r => r.AgentId == agentId)
            .ToDictionaryAsync(r => r.Path, ct);

    public Task<Dictionary<string, FileReviewState>> TrackedFileMarksAsync(Guid agentId, CancellationToken ct) =>
        db.FileReviewStates
            .Where(r => r.AgentId == agentId)
            .ToDictionaryAsync(r => r.Path, ct);

    public void AddFileMark(FileReviewState row) => db.FileReviewStates.Add(row);

    public void RemoveFileMark(FileReviewState row) => db.FileReviewStates.Remove(row);

    public Task<List<SectionReviewDto>> SectionMarksAsync(Guid agentId, string normalized, CancellationToken ct) =>
        db.FileSectionReviews.AsNoTracking()
            .Where(s => s.AgentId == agentId && s.Path == normalized)
            .OrderBy(s => s.SectionKey)
            .Select(s => new SectionReviewDto(s.SectionKey, s.ContentHash, s.UpdatedAt))
            .ToListAsync(ct);

    public Task<Dictionary<string, FileSectionReview>> TrackedSectionMarksAsync(Guid agentId, string normalized, CancellationToken ct) =>
        db.FileSectionReviews
            .Where(s => s.AgentId == agentId && s.Path == normalized)
            .ToDictionaryAsync(s => s.SectionKey, StringComparer.Ordinal, ct);

    public void AddSectionMark(FileSectionReview row) => db.FileSectionReviews.Add(row);

    public void RemoveSectionMark(FileSectionReview row) => db.FileSectionReviews.Remove(row);

    public Task<List<string?>> FileToolInputsAsync(Guid sessionId, DateTime? since, CancellationToken ct) =>
        FileToolCalls(sessionId, since).Select(t => t.ToolInput).ToListAsync(ct);

    public Task<List<AgentFileToolCallRow>> FileToolCallsAsync(Guid sessionId, DateTime? since, CancellationToken ct) =>
        FileToolCalls(sessionId, since)
            .Select(t => new AgentFileToolCallRow { ToolInput = t.ToolInput, CreatedAt = t.CreatedAt })
            .ToListAsync(ct);

    private IQueryable<TranscriptEntry> FileToolCalls(Guid sessionId, DateTime? since)
    {
        var query = db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.ToolCall
                && t.ToolName != null && FileToolNames.Contains(t.ToolName)
                && t.ToolInput != null);
        if (since is not null)
            query = query.Where(t => t.CreatedAt > since.Value);
        return query;
    }
}
