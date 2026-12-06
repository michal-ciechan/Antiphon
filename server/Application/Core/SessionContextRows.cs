using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// The rows <c>SessionContextUsage.Compute</c> needs — a projection of
/// <c>TranscriptEntry</c>, not the entity, so the calculation stays a pure function.
/// </summary>
public sealed record TranscriptContextRow(
    long Sequence,
    string Kind,
    string? Text,
    int? InputTokens,
    int? OutputTokens,
    int? CacheReadTokens,
    int? CacheCreationTokens,
    string? Model,
    bool? IsApiError = null,
    int? ModelCalls = null,
    DateTime? Timestamp = null);

/// <summary>The session generation a context diagnostic is bound to; the read validates it in the same statement.</summary>
public sealed record ContextDiagnosticSession(
    Guid Id,
    AgentKind Provider,
    string? EffectiveModelId,
    SessionStatus Status,
    DateTime StartedAt,
    DateTime? LaunchResumedAt,
    DateTime? EndedAt);

/// <summary>
/// The constants the context usage reads put into their SQL as literals (CARD-1729 Phase 9 moved them here from
/// <c>SessionContextUsage</c> so its store in Persistence reads the same text).
/// </summary>
public static class SessionContextQueries
{
    /// <summary>The diagnostic reads at most this many rows (plus one, to see that the limit was passed).</summary>
    public const int DiagnosticRowLimit = 4096;

    /// <summary>Local-command name that wipes the conversation (invalidates stored usage).</summary>
    public const string ClearCommandName = "/clear";

    // Match the leading command tag and trimmed name that TryReadLocalCommandName accepts.
    // Spell out .NET whitespace so SQL and the calculator agree independently of database locale.
    private const string CommandWhitespace = "[\t-\r \u0085\u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000]";

    public const string ClearCommandPattern =
        "^" + CommandWhitespace + "*" + TranscriptKinds.LocalCommandPrefix
        + CommandWhitespace + "*" + ClearCommandName + CommandWhitespace + "*</command-name>";
}
