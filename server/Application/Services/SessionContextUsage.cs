using System.Globalization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// The rows <see cref="SessionContextUsage.Compute"/> needs — a projection of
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

/// <summary>Result of <see cref="SessionContextUsage.Compute"/>.</summary>
/// <param name="Fullness">
/// Tokens used / ceiling. Null when <paramref name="State"/> is not
/// <see cref="ContextFullnessState.Known"/> (or the ceiling is non-positive).
/// </param>
/// <param name="TokensUsed">Sum of the winning usage row, even when <paramref name="Fullness"/> is unknown.</param>
/// <param name="CeilingTokens">Resolved ceiling (override or default).</param>
/// <param name="ModelId">Model used for the ceiling (row, then fallback, then null).</param>
/// <param name="State">Why fullness is a number or null (CARD-0178).</param>
public sealed record SessionContextUsageResult(
    double? Fullness,
    int? TokensUsed,
    int CeilingTokens,
    string? ModelId,
    ContextFullnessState State);

/// <summary>A captured observation for diagnostics. The ceiling and its source are resolved at capture.</summary>
public sealed record SessionContextDiagnostic(
    AgentKind Provider,
    ContextFullnessState? State = null,
    string? UnavailableReason = null,
    DateTime? UsageAt = null,
    double? Fullness = null,
    int? CeilingTokens = null,
    ContextWindowCeilingSource CeilingSource = ContextWindowCeilingSource.None,
    string? ModelId = null,
    bool Historical = false);

internal sealed record ContextDiagnosticSession(
    Guid Id,
    AgentKind Provider,
    string? EffectiveModelId,
    SessionStatus Status,
    DateTime StartedAt,
    DateTime? LaunchResumedAt,
    DateTime? EndedAt);

/// <summary>
/// Live context fullness from the newest usage-bearing transcript row (CARD-0082). Pure
/// computation — no cache, no persisted column. The session DTO recomputes this on read.
/// </summary>
public static class SessionContextUsage
{
    private const int DiagnosticRowLimit = 4096;
    private static readonly TimeSpan DiagnosticReadTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Claude's own auto-compact fires around ~92%. A computed fullness below this on an
    /// <c>(auto)</c> CompactBoundary means our configured ceiling is too big.
    /// </summary>
    public const double AutoCompactHeadroomThreshold = 0.80;

    /// <summary>Local-command name that wipes the conversation (invalidates stored usage).</summary>
    public const string ClearCommandName = "/clear";

    // Match the leading command tag and trimmed name that TryReadLocalCommandName accepts.
    // Spell out .NET whitespace so SQL and the calculator agree independently of database locale.
    private const string CommandWhitespace = "[\t-\r \u0085\u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000]";
    private const string ClearCommandPattern =
        "^" + CommandWhitespace + "*" + TranscriptKinds.LocalCommandPrefix
        + CommandWhitespace + "*" + ClearCommandName + CommandWhitespace + "*</command-name>";

    public static SessionContextUsageResult Compute(
        IReadOnlyList<TranscriptContextRow> rows,
        string? fallbackModelId,
        ContextWindowSettings settings,
        ILogger? logger = null,
        ContextWindowUsageContract? contract = null,
        CancellationToken ct = default) =>
        Compute(rows, fallbackModelId, settings, logger, contract, out _, out _, ct: ct);

    private static SessionContextUsageResult Compute(
        IReadOnlyList<TranscriptContextRow> rows,
        string? fallbackModelId,
        ContextWindowSettings settings,
        ILogger? logger,
        ContextWindowUsageContract? contract,
        out DateTime? usageAt,
        out ContextWindowCeilingSource ceilingSource,
        bool automaticCompactionOnly = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var accounting = contract?.UsageAccounting ?? ProviderUsageAccounting.AdditiveCache;
        var occupancy = rows.Where(r =>
        {
            ct.ThrowIfCancellationRequested();
            return IsOccupancyBearing(r, accounting, automaticCompactionOnly);
        });
        var usage = accounting == ProviderUsageAccounting.TurnSumInclusiveCache
            ? occupancy
                .OrderByDescending(r => r.Timestamp ?? DateTime.MinValue)
                .ThenByDescending(r => r.Sequence)
                .FirstOrDefault()
            : occupancy
                .OrderByDescending(r => r.Sequence)
                .FirstOrDefault();

        usageAt = usage?.Timestamp;
        var modelId = FirstNonEmpty(usage?.Model, fallbackModelId);
        var (ceiling, source) = ResolveCeiling(modelId, settings, contract);
        ceilingSource = source;
        if (usage is null)
            return new SessionContextUsageResult(
                null, null, ceiling, modelId, ContextFullnessState.NoUsageYet);

        var tokens = TokensOf(usage, accounting);

        if (contract is { State: AgentTuiCapabilityState.Degraded,
            CeilingSource: ContextWindowCeilingSource.SelfReported })
        {
            logger?.LogDebug(
                "Context fullness suppressed for a {State}/{Ceiling} contract: {Reason}",
                contract.State, contract.CeilingSource, contract.Reason);
            return new SessionContextUsageResult(
                null, ToInt(tokens), ceiling, modelId, ContextFullnessState.Suppressed);
        }

        var fullness = ceiling > 0 ? tokens / (double)ceiling : (double?)null;

        if (fullness is > 1.0)
        {
            logger?.LogWarning(
                "Context fullness {Fullness:P1} exceeds 100% for model '{Model}' with ceiling {Ceiling} tokens",
                fullness.Value, modelId ?? "(none)", ceiling);
        }

        var later = rows.Where(r =>
        {
            ct.ThrowIfCancellationRequested();
            return IsLaterThan(r, usage, accounting);
        }).ToList();
        var laterAutoBoundary = later.FirstOrDefault(r =>
        {
            ct.ThrowIfCancellationRequested();
            return IsAutoCompactBoundary(r);
        });
        if (laterAutoBoundary is not null && fullness is < AutoCompactHeadroomThreshold)
        {
            // Claude semantics: an (auto) boundary after a usage row whose computed fullness is
            // well under 80% means our configured ceiling is too big. A Grok usage-bearing
            // boundary would have won occupancy selection, so this arm only fires on the
            // defensive missing-tokens_after case — acceptable log noise.
            logger?.LogWarning(
                "An (auto) CompactBoundary was recorded on a session computed at {Fullness:P1} fullness (model '{Model}', ceiling {Ceiling} tokens); the configured ceiling may be too high",
                fullness.Value, modelId ?? "(none)", ceiling);
        }

        var newestInvalidator = NewestInvalidator(later, accounting, ct);
        if (newestInvalidator is not null)
        {
            var state = IsClearCommand(newestInvalidator)
                ? ContextFullnessState.Cleared
                : ContextFullnessState.Compacted;
            return new SessionContextUsageResult(null, ToInt(tokens), ceiling, modelId, state);
        }

        return new SessionContextUsageResult(
            fullness, ToInt(tokens), ceiling, modelId, ContextFullnessState.Known);
    }

    internal static async Task<SessionContextDiagnostic> LoadDiagnosticAsync(
        AppDbContext db, ContextDiagnosticSession session, ContextWindowSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var contract = ProviderContractCatalog.Find(session.Provider)?.ContextWindowUsage;
        if (contract is null || contract.State == AgentTuiCapabilityState.Unknown)
            return new(session.Provider, UnavailableReason: "provider contract unknown");
        if (contract.State == AgentTuiCapabilityState.Degraded)
            return new(session.Provider, ContextFullnessState.Suppressed);
        if (contract.State != AgentTuiCapabilityState.Supported
            || contract.CeilingSource == ContextWindowCeilingSource.None)
            return new(session.Provider, UnavailableReason: "provider contract unsupported");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(DiagnosticReadTimeout);
        var unavailable = new SessionContextDiagnostic(session.Provider, UnavailableReason: "lookup unavailable");
        List<TranscriptContextRow> rows;
        try
        {
            var usesTurnSums = contract.UsageAccounting == ProviderUsageAccounting.TurnSumInclusiveCache;
            // Validate the bound generation in the same statement as the read. A matching session
            // with no eligible history yields an empty list. A changed or missing session yields no row.
            var observed = await db.AgentSessions.AsNoTracking().TagWith("Context fullness diagnostic")
                .Where(s => s.Id == session.Id && s.StartedAt == session.StartedAt
                    && s.LaunchResumedAt == session.LaunchResumedAt && s.EndedAt == session.EndedAt
                    && s.Status == session.Status && s.AgentKind == session.Provider
                    && s.EffectiveModelId == session.EffectiveModelId)
                .Select(_ => new
                {
                    Rows = db.TranscriptEntries.AsNoTracking()
                        .Where(t => t.AgentSessionId == session.Id && (
                            (t.InputTokens != null && (!usesTurnSums || t.ModelCalls == 1)
                                && (t.IsApiError != true
                                    || (t.Kind != TranscriptKinds.AssistantText && t.Kind != TranscriptKinds.TurnEnd)))
                            || t.Kind == TranscriptKinds.CompactBoundary
                            || (t.Kind == TranscriptKinds.UserPrompt && t.Text != null
                                && Regex.IsMatch(t.Text, ClearCommandPattern))))
                        .OrderByDescending(t => t.Sequence)
                        .Take(DiagnosticRowLimit + 1)
                        .Select(t => new TranscriptContextRow(
                            t.Sequence, t.Kind,
                            t.Kind == TranscriptKinds.CompactBoundary || t.Kind == TranscriptKinds.UserPrompt
                                ? t.Text : null,
                            t.InputTokens, t.OutputTokens, t.CacheReadTokens, t.CacheCreationTokens,
                            t.Model, t.IsApiError, t.ModelCalls, t.Timestamp))
                        .ToList(),
                }).SingleOrDefaultAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (observed is null || observed.Rows.Count > DiagnosticRowLimit)
                return unavailable;
            rows = observed.Rows;
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            return unavailable;
        }

        var usage = Compute(rows, session.EffectiveModelId, settings, null, contract,
            out var usageAt, out var ceilingSource, automaticCompactionOnly: true);
        var launch = session.LaunchResumedAt is { } resumed && resumed > session.StartedAt
            ? resumed : session.StartedAt;
        var historical = session.EndedAt is not null || session.Status is SessionStatus.Stopped or SessionStatus.Failed
            || (usageAt is { } at && at < launch);
        return new(session.Provider, usage.State, UsageAt: usageAt, Fullness: usage.Fullness,
            CeilingTokens: usage.CeilingTokens, CeilingSource: ceilingSource, ModelId: usage.ModelId,
            Historical: historical);
    }

    internal static string FormatDiagnostic(SessionContextDiagnostic diagnostic)
    {
        if (diagnostic.Fullness is not { } fullness || diagnostic.CeilingTokens is not { } ceiling)
        {
            var reason = diagnostic.State switch
            {
                ContextFullnessState.NoUsageYet => "no usage yet",
                ContextFullnessState.Compacted => "compacted",
                ContextFullnessState.Cleared => "cleared",
                ContextFullnessState.Suppressed => "suppressed",
                _ => diagnostic.UnavailableReason ?? "lookup unavailable",
            };
            return $"context unavailable ({reason})";
        }

        var ceilingSource = diagnostic.CeilingSource == ContextWindowCeilingSource.SelfReported
            ? "provider-reported" : "configured";
        var capture = diagnostic.Historical ? " at capture" : "";
        var age = diagnostic.Historical ? "historical " : "";
        var observation = diagnostic.UsageAt is { } at
            ? $"{age}transcript usage at {at.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture)}"
            : $"{age}transcript usage time unavailable; age unverified";
        return FormattableString.Invariant($"{fullness * 100:F1}% ({ceilingSource} ceiling {ceiling} tokens{capture}; {observation})");
    }

    /// <summary>
    /// One indexed-friendly query per batch of sessions: usage-bearing rows plus the CompactBoundary
    /// / local-command wrappers that can invalidate them. Returns session id → (fullness, state).
    /// </summary>
    public static async Task<IReadOnlyDictionary<Guid, (double? Fullness, ContextFullnessState State)>> LoadFullnessAsync(
        AppDbContext db,
        IReadOnlyCollection<(Guid SessionId, string? EffectiveModelId, AgentKind Kind)> sessions,
        ContextWindowSettings settings,
        ILogger? logger,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(settings);

        if (sessions.Count == 0)
            return new Dictionary<Guid, (double? Fullness, ContextFullnessState State)>();

        var ids = sessions.Select(s => s.SessionId).Distinct().ToList();
        var fallbacks = sessions
            .GroupBy(s => s.SessionId)
            .ToDictionary(g => g.Key, g => g.First());

        var rows = await db.TranscriptEntries
            .AsNoTracking()
            .Where(t => ids.Contains(t.AgentSessionId) && (
                t.InputTokens != null
                || t.Kind == TranscriptKinds.CompactBoundary
                || (t.Kind == TranscriptKinds.UserPrompt
                    && t.Text != null
                    && t.Text.Contains(TranscriptKinds.LocalCommandPrefix))))
            .Select(t => new
            {
                t.AgentSessionId,
                t.Sequence,
                t.Kind,
                t.Text,
                t.InputTokens,
                t.OutputTokens,
                t.CacheReadTokens,
                t.CacheCreationTokens,
                t.Model,
                t.IsApiError,
                t.ModelCalls,
                t.Timestamp,
            })
            .ToListAsync(ct);

        var rowsBySession = new Dictionary<Guid, List<TranscriptContextRow>>(ids.Count);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (!rowsBySession.TryGetValue(row.AgentSessionId, out var sessionRows))
                rowsBySession.Add(row.AgentSessionId, sessionRows = []);
            sessionRows.Add(new TranscriptContextRow(
                row.Sequence, row.Kind, row.Text,
                row.InputTokens, row.OutputTokens, row.CacheReadTokens, row.CacheCreationTokens,
                row.Model, row.IsApiError, row.ModelCalls, row.Timestamp));
        }

        var result = new Dictionary<Guid, (double? Fullness, ContextFullnessState State)>(ids.Count);
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            var meta = fallbacks.GetValueOrDefault(id);
            var contract = meta == default
                ? null
                : ProviderContractCatalog.For(meta.Kind).ContextWindowUsage;
            var computed = Compute(
                rowsBySession.GetValueOrDefault(id) ?? [], meta.EffectiveModelId, settings, logger, contract, ct);
            result[id] = (computed.Fullness, computed.State);
        }

        return result;
    }

    public static async Task<IReadOnlyList<AgentSessionSummaryDto>> AttachAsync(
        AppDbContext db,
        IReadOnlyList<AgentSessionSummaryDto> sessions,
        ContextWindowSettings settings,
        ILogger? logger,
        CancellationToken ct)
    {
        if (sessions.Count == 0)
            return sessions;

        var usage = await LoadFullnessAsync(
            db,
            sessions.Select(s => (s.Id, s.EffectiveModelId, s.AgentKind)).ToList(),
            settings,
            logger,
            ct);

        return sessions
            .Select(s =>
            {
                if (!usage.TryGetValue(s.Id, out var snapshot))
                    return s;
                return s with
                {
                    ContextFullness = snapshot.Fullness,
                    ContextFullnessState = snapshot.State,
                };
            })
            .ToList();
    }

    public static async Task<CardDto> AttachToCardAsync(
        AppDbContext db,
        CardDto card,
        ContextWindowSettings settings,
        ILogger? logger,
        CancellationToken ct)
    {
        var sessions = await AttachAsync(db, card.Sessions, settings, logger, ct);
        return card with { Sessions = sessions };
    }

    public static async Task<BoardDetailDto> AttachToBoardAsync(
        AppDbContext db,
        BoardDetailDto board,
        ContextWindowSettings settings,
        ILogger? logger,
        CancellationToken ct)
    {
        var all = board.Columns.SelectMany(c => c.Cards).SelectMany(card => card.Sessions).ToList();
        if (all.Count == 0)
            return board;

        var usage = await LoadFullnessAsync(
            db,
            all.Select(s => (s.Id, s.EffectiveModelId, s.AgentKind)).Distinct().ToList(),
            settings,
            logger,
            ct);

        return board with
        {
            Columns = board.Columns.Select(col => col with
            {
                Cards = col.Cards.Select(card => card with
                {
                    Sessions = card.Sessions
                        .Select(s =>
                        {
                            if (!usage.TryGetValue(s.Id, out var snapshot))
                                return s;
                            return s with
                            {
                                ContextFullness = snapshot.Fullness,
                                ContextFullnessState = snapshot.State,
                            };
                        })
                        .ToList(),
                }).ToList(),
            }).ToList(),
        };
    }

    private static bool IsUsageBearing(TranscriptContextRow row) =>
        row.InputTokens is not null
        && !TranscriptKinds.IsApiErrorStub(row.Kind, row.IsApiError);

    private static bool IsOccupancyBearing(
        TranscriptContextRow row, ProviderUsageAccounting accounting, bool automaticCompactionOnly)
    {
        if (accounting != ProviderUsageAccounting.TurnSumInclusiveCache)
            return IsUsageBearing(row);

        if (row.Kind == TranscriptKinds.CompactBoundary)
            return row.InputTokens is not null && (!automaticCompactionOnly || IsAutoCompactBoundary(row));

        return row.InputTokens is not null
            && row.ModelCalls == 1
            && !TranscriptKinds.IsApiErrorStub(row.Kind, row.IsApiError);
    }

    private static bool IsLaterThan(
        TranscriptContextRow row,
        TranscriptContextRow usage,
        ProviderUsageAccounting accounting)
    {
        if (accounting != ProviderUsageAccounting.TurnSumInclusiveCache)
            return row.Sequence > usage.Sequence;

        var rowTs = row.Timestamp ?? DateTime.MinValue;
        var usageTs = usage.Timestamp ?? DateTime.MinValue;
        if (rowTs != usageTs)
            return rowTs > usageTs;
        return row.Sequence > usage.Sequence;
    }

    private static (int Tokens, ContextWindowCeilingSource Source) ResolveCeiling(
        string? modelId, ContextWindowSettings settings, ContextWindowUsageContract? contract)
    {
        if (settings.ResolveOverrideOrNull(modelId) is { } configured)
            return (configured, ContextWindowCeilingSource.Configured);
        if (contract?.SelfReportedCeilingTokens is { } reported)
            return (reported, ContextWindowCeilingSource.SelfReported);
        return (settings.DefaultContextTokens > 0 ? settings.DefaultContextTokens : 200_000,
            ContextWindowCeilingSource.Configured);
    }

    private static bool IsInvalidator(TranscriptContextRow row) =>
        row.Kind == TranscriptKinds.CompactBoundary
        || IsClearCommand(row);

    private static bool IsClearCommand(TranscriptContextRow row) =>
        string.Equals(
            TranscriptKinds.TryReadLocalCommandName(row.Kind, row.Text),
            ClearCommandName,
            StringComparison.Ordinal);

    private static TranscriptContextRow? NewestInvalidator(
        List<TranscriptContextRow> later, ProviderUsageAccounting accounting, CancellationToken ct)
    {
        var invalidators = later.Where(r =>
        {
            ct.ThrowIfCancellationRequested();
            return IsInvalidator(r);
        });
        return accounting == ProviderUsageAccounting.TurnSumInclusiveCache
            ? invalidators
                .OrderByDescending(r => r.Timestamp ?? DateTime.MinValue)
                .ThenByDescending(r => r.Sequence)
                .FirstOrDefault()
            : invalidators
                .OrderByDescending(r => r.Sequence)
                .FirstOrDefault();
    }

    private static bool IsAutoCompactBoundary(TranscriptContextRow row) =>
        row.Kind == TranscriptKinds.CompactBoundary
        && row.Text is not null
        && row.Text.Contains("(auto)", StringComparison.Ordinal);

    private static long TokensOf(TranscriptContextRow row, ProviderUsageAccounting accounting) =>
        accounting == ProviderUsageAccounting.TurnSumInclusiveCache
            ? row.InputTokens ?? 0
            : (long)(row.InputTokens ?? 0)
                + (row.CacheReadTokens ?? 0)
                + (row.CacheCreationTokens ?? 0)
                + (row.OutputTokens ?? 0);

    private static int? ToInt(long tokens) =>
        tokens > int.MaxValue ? int.MaxValue : (int)tokens;

    private static string? FirstNonEmpty(string? preferred, string? fallback) =>
        !string.IsNullOrWhiteSpace(preferred) ? preferred : fallback;
}
