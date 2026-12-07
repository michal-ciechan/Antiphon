using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>A file tool call's input and time, as the Files surface reads it (the anonymous projection's member names).</summary>
public sealed record AgentFileToolCallRow
{
    public string? ToolInput { get; init; }
    public DateTime CreatedAt { get; init; }
}

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>AgentFilesService</c> reads and writes for the agent Files review surface. The mark
/// reads used to upsert are tracked (the service changes, adds and removes rows and saves through the unit of work); every other
/// read is untracked. Each read takes its values under the names the service captured (<c>agentId</c>, <c>normalized</c>,
/// <c>sessionId</c>, <c>since</c>), so the SQL and its parameter names are unchanged.
/// </summary>
public interface IAgentFilesStore
{
    /// <summary>The agent, untracked, or null.</summary>
    Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct);

    /// <summary>Whether the agent exists.</summary>
    Task<bool> AgentExistsAsync(Guid agentId, CancellationToken ct);

    /// <summary>The agent's file marks by path, untracked.</summary>
    Task<Dictionary<string, FileReviewState>> FileMarksAsync(Guid agentId, CancellationToken ct);

    /// <summary>The agent's file marks by path, tracked.</summary>
    Task<Dictionary<string, FileReviewState>> TrackedFileMarksAsync(Guid agentId, CancellationToken ct);

    void AddFileMark(FileReviewState row);

    void RemoveFileMark(FileReviewState row);

    /// <summary>The section marks of the agent's file <paramref name="normalized"/>, by section key.</summary>
    Task<List<SectionReviewDto>> SectionMarksAsync(Guid agentId, string normalized, CancellationToken ct);

    /// <summary>The section marks of the agent's file <paramref name="normalized"/>, tracked, by section key (ordinal).</summary>
    Task<Dictionary<string, FileSectionReview>> TrackedSectionMarksAsync(Guid agentId, string normalized, CancellationToken ct);

    void AddSectionMark(FileSectionReview row);

    void RemoveSectionMark(FileSectionReview row);

    /// <summary>The inputs of the session's file tool calls (Write, Edit, NotebookEdit), after <paramref name="since"/> when set.</summary>
    Task<List<string?>> FileToolInputsAsync(Guid sessionId, DateTime? since, CancellationToken ct);

    /// <summary>The session's file tool calls with their times, after <paramref name="since"/> when set.</summary>
    Task<List<AgentFileToolCallRow>> FileToolCallsAsync(Guid sessionId, DateTime? since, CancellationToken ct);
}
