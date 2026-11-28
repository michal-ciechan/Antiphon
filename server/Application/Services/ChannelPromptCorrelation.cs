using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Persisted channel wire identity, independent of the queue's weaker submission probe and of
/// machine/specialist note identity. A marker identifies transport, never an outbound address.
/// </summary>
internal static class ChannelPromptCorrelation
{
    private const string Prefix = "[antiphon-channel:";
    private const int MarkerLength = 51; // prefix + a complete GUID in N format + ']'
    private const string AttemptDigestPrefix = "channel-frame-v1:";

    public static string Mark(Guid id, string body) => $"{Prefix}{id:N}] {body}";

    public static string? OpeningMarker(string? body)
    {
        if (body is null || body.Length < MarkerLength
            || !body.StartsWith(Prefix, StringComparison.Ordinal)
            || body[MarkerLength - 1] != ']'
            || !Guid.TryParseExact(body.AsSpan(Prefix.Length, 32), "N", out var id))
            return null;
        var marker = body[..MarkerLength];
        return marker == $"{Prefix}{id:N}]" ? marker : null;
    }

    public static string WithoutOuterMarker(string body) =>
        OpeningMarker(body) is { } marker ? body[marker.Length..].TrimStart() : body;

    /// <summary>
    /// The queue writes a marker at the start of a single prompt/spill, or immediately after
    /// the batch context heading. Keep even a clipped marker in that position out of the
    /// machine-note route; a marker quoted later in a task/Check report is just report content.
    /// </summary>
    public static bool HasMarkedTransportFrame(string body)
        => TransportOpening(body).StartsWith(Prefix, StringComparison.Ordinal);

    private static string TransportOpening(string body)
    {
        var opening = body.TrimStart();
        if (opening.StartsWith(ChannelPromptFormat.BatchContextMarker, StringComparison.Ordinal))
            opening = opening[ChannelPromptFormat.BatchContextMarker.Length..].TrimStart();
        return opening;
    }

    private static bool ContainsMarker(string body)
    {
        var start = 0;
        while ((start = body.IndexOf(Prefix, start, StringComparison.Ordinal)) >= 0)
        {
            if (OpeningMarker(body[start..]) is not null)
                return true;
            start += Prefix.Length;
        }
        return false;
    }

    public static bool IsSpillPointer(string body) => OpeningMarker(body) is { } marker
        && Guid.TryParseExact(marker.AsSpan(Prefix.Length, 32), "N", out var id)
        && body.Contains(TypedBodySpill.PointerHeadline, StringComparison.Ordinal)
        && body.Contains(TypedBodySpill.InboxRelativePath(id.ToString("D")), StringComparison.Ordinal);

    public static string RemoveMarkers(string text)
    {
        var start = 0;
        while ((start = text.IndexOf(Prefix, start, StringComparison.Ordinal)) >= 0)
        {
            if (OpeningMarker(text[start..]) is { } marker)
                text = text.Remove(start, marker.Length);
            else
                start += Prefix.Length;
        }
        return text.Trim();
    }

    /// <summary>Only an untouched legacy Pending row can acquire a new wire identity.</summary>
    public static void PrepareFirstAttempt(SessionQueuedMessage row)
    {
        if (row.Origin == QueuedMessageOrigin.Channel && row.Status == QueuedMessageStatus.Pending
            && row.DeliveryAttempts == 0 && row.LastDeliveryStartedAt is null
            && row.LastDeliveryBaselineSequence is null && row.LastDeliveryGeneration is null
            && row.SentAt is null && row.DeliveryVerdict is null
            && row.ChannelReplySettledAt is null && OpeningMarker(row.Body) != $"{Prefix}{row.Id:N}]")
            row.Body = Mark(row.Id, row.Body);
    }

    public static bool MatchesLegacy(SessionQueuedMessage row, TranscriptEntry prompt,
        TimeSpan tolerance, out string reason)
    {
        reason = "wrong-origin";
        if (row.Origin != QueuedMessageOrigin.Channel || OpeningMarker(row.Body) is not null)
            return false;
        if (!HasEligibleAttempt(row, prompt, tolerance, allowLegacySentAt: true, out reason))
            return false;

        // A legacy substring cannot claim a marked receipt, even when its owner is absent.
        reason = "legacy-marked-receipt";
        if (HasMarkedTransportFrame(prompt.Text!) || ContainsMarker(prompt.Text!))
            return false;
        reason = "legacy-content-mismatch";
        var expected = row.Body.ReplaceLineEndings("\n").Trim();
        var actual = prompt.Text!.ReplaceLineEndings("\n").Trim();
        if (!PromptSubmissionMatch.RequiresTextMatch(expected)
            ? !string.Equals(expected, actual, StringComparison.Ordinal)
            : !actual.Contains(expected, StringComparison.Ordinal))
            return false;
        reason = "matched";
        return true;
    }

    public static string ComposeAttemptWire(IReadOnlyList<SessionQueuedMessage> members)
    {
        var first = members[0].Body;
        return IsSpillPointer(first) && members.All(m => m.Body == first) ? first
            : ChannelPromptFormat.FormatBatch(members.Take(members.Count - 1).Select(m => m.Body).ToArray(),
                members[^1].Body);
    }

    // Inline members are committed together before input, with one attempt start, generation
    // and transcript floor. Include canceled and parked members to reconstruct the original frame.
    internal static async Task<IReadOnlyList<SessionQueuedMessage>> ReadAttemptMembersAsync(
        AppDbContext db, SessionQueuedMessage member, CancellationToken ct)
    {
        if (member.LastDeliveryStartedAt is null) return [member];
        var attemptDigest = HasAttemptDigest(member) ? member.ContentDigest : null;
        return await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == member.AgentSessionId && m.Origin == QueuedMessageOrigin.Channel
                && m.ConversationKey == member.ConversationKey && m.DeliveryAttempts > 0
                && m.LastDeliveryStartedAt == member.LastDeliveryStartedAt
                && m.LastDeliveryBaselineSequence == member.LastDeliveryBaselineSequence
                && m.LastDeliveryGeneration == member.LastDeliveryGeneration
                && (attemptDigest == null || m.ContentDigest == attemptDigest))
            .OrderBy(m => m.Sequence).ToListAsync(ct);
    }

    public static bool MatchesCompleteAttempt(IReadOnlyList<SessionQueuedMessage> members,
        string wire, TranscriptEntry prompt, TimeSpan tolerance)
    {
        if (!members.All(row => HasEligibleAttempt(row, prompt, tolerance, allowLegacySentAt: false, out _)
            && !string.IsNullOrWhiteSpace(WithoutOuterMarker(row.Body))))
            return false;

        // Strip terminal escapes and allow Grok's measured newline elision. The entire
        // remaining record must equal the original wire, including every member in order.
        var actual = PromptSubmissionMatch.Normalize(prompt.Text!);
        if (members.Any(HasAttemptDigest))
        {
            var digest = ComposerInput.Digest(actual);
            return members.All(row => HasAttemptDigest(row)
                && (row.ContentDigest!.StartsWith(AttemptDigestPrefix + digest + ":", StringComparison.Ordinal)
                    || row.ContentDigest.EndsWith(":" + digest, StringComparison.Ordinal)));
        }
        return actual == PromptSubmissionMatch.Normalize(wire) || actual == NormalizeElidedWire(wire);
    }

    public static string AttemptDigest(string wire) => AttemptDigestPrefix
        + ComposerInput.Digest(PromptSubmissionMatch.Normalize(wire)) + ":"
        + ComposerInput.Digest(NormalizeElidedWire(wire));

    private static bool HasAttemptDigest(SessionQueuedMessage row) =>
        row.ContentDigest?.StartsWith(AttemptDigestPrefix, StringComparison.Ordinal) == true;

    private static string NormalizeElidedWire(string wire) => PromptSubmissionMatch.Normalize(
        wire.ReplaceLineEndings("\n").Replace("\n", "", StringComparison.Ordinal));

    public static bool MatchesTruncatedPrefix(
        SessionQueuedMessage row, TranscriptEntry prompt, string wire, TimeSpan tolerance)
    {
        if (OpeningMarker(TransportOpening(wire)) is not { } marker
            || !HasEligibleAttempt(row, prompt, tolerance, allowLegacySentAt: false, out _)
            || OpeningMarker(TransportOpening(prompt.Text!)) != marker)
            return false;

        // A complete opening identity plus an exact prefix proves the same wire was clipped.
        // A quote in a different outer frame cannot park the channel attempt.
        var actual = PromptSubmissionMatch.Normalize(prompt.Text!);
        if (HasAttemptDigest(row) && row.ContentDigest != AttemptDigest(wire))
            return false;
        return IsStrictPrefix(actual, PromptSubmissionMatch.Normalize(wire))
            || IsStrictPrefix(actual, NormalizeElidedWire(wire));
    }

    private static bool IsStrictPrefix(string actual, string expected) =>
        actual.Length < expected.Length && expected.StartsWith(actual, StringComparison.Ordinal);

    /// <summary>
    /// Resolve a channel-body quote only when the outer machine delivery has its own complete
    /// receipt and original attempt floor. This is ownership evidence, not the machine route's
    /// separate task-id/header publication rule. Settled machine rows remain evidence on restart.
    /// </summary>
    public static bool MatchesMachineDelivery(SessionQueuedMessage row, TranscriptEntry prompt,
        TimeSpan tolerance)
    {
        if (row.Status != QueuedMessageStatus.Sent
            || row.Origin is not (QueuedMessageOrigin.Delegation or QueuedMessageOrigin.Check
                or QueuedMessageOrigin.System or QueuedMessageOrigin.Scheduled)
            || !HasEligibleAttempt(row, prompt, tolerance, allowLegacySentAt: false, out _)
            || HasMarkedTransportFrame(prompt.Text!)
            || !PromptSubmissionMatch.RequiresTextMatch(row.Body))
            return false;

        var expected = PromptSubmissionMatch.Normalize(row.Body);
        var actual = PromptSubmissionMatch.Normalize(prompt.Text!);
        // Machine batches use the same heading as channel batches. Their first complete member
        // identifies the outer delivery; a machine body quoted later in channel prose does not.
        if (actual.StartsWith(ChannelPromptFormat.BatchContextMarker, StringComparison.Ordinal))
            actual = actual[ChannelPromptFormat.BatchContextMarker.Length..].TrimStart();
        return actual.StartsWith(expected, StringComparison.Ordinal)
            || actual.Replace(" ", "", StringComparison.Ordinal)
                .StartsWith(expected.Replace(" ", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    private static bool HasEligibleAttempt(SessionQueuedMessage row, TranscriptEntry prompt,
        TimeSpan tolerance, bool allowLegacySentAt, out string reason)
    {
        reason = "not-prompt";
        if (prompt.Kind is not (TranscriptKinds.UserPrompt or TranscriptKinds.QueuedUserPrompt))
            return false;
        if (TranscriptKinds.IsLocalCommandRecord(prompt.Kind, prompt.Text)
            || TranscriptKinds.IsCompactionContinuationPrompt(prompt.Kind, prompt.Text))
            return false;
        reason = "wrong-session";
        if (row.AgentSessionId != prompt.AgentSessionId)
            return false;
        reason = "empty-body";
        if (string.IsNullOrWhiteSpace(row.Body) || string.IsNullOrWhiteSpace(prompt.Text))
            return false;
        reason = "no-attempt";
        if (row.DeliveryAttempts <= 0)
            return false;

        reason = "before-generation";
        if (row.LastDeliveryGeneration is { } generation && prompt.Timestamp is { } native
            && native < generation)
            return false;
        reason = "before-attempt";
        if (row.LastDeliveryBaselineSequence is { } floor)
        {
            if (prompt.Sequence <= floor) return false;
        }
        else
        {
            // SentAt is a compatibility floor only for an old unmarked row. Late-confirm can
            // replace it; native time (never ingestion CreatedAt) must use the original attempt.
            var started = row.LastDeliveryStartedAt ?? (allowLegacySentAt ? row.SentAt : null);
            if (started is null || prompt.Timestamp is not { } timestamp
                || timestamp < started.Value - tolerance)
                return false;
        }

        reason = "eligible-attempt";
        return true;
    }

    // Include settled rows: they still own their turn after a process restart. Limit candidates
    // to this session and the attempt window before looking at text, including in machine gate 2.
    internal static async Task<List<SessionQueuedMessage>> MatchChannelRowsAsync(
        AppDbContext db, TranscriptEntry prompt, TimeSpan tolerance, ILogger? logger,
        Guid? pendingCandidateId, CancellationToken ct)
    {
        var latestStart = prompt.Timestamp?.Add(tolerance);
        var rows = await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == prompt.AgentSessionId && m.Origin == QueuedMessageOrigin.Channel
                && (m.Status == QueuedMessageStatus.Sent || m.LastDeliveryStartedAt != null)
                && m.DeliveryAttempts > 0
                && ((m.LastDeliveryBaselineSequence != null && m.LastDeliveryBaselineSequence < prompt.Sequence)
                    || (m.LastDeliveryBaselineSequence == null && latestStart != null
                        && (m.LastDeliveryStartedAt ?? m.SentAt) <= latestStart)))
            .ToListAsync(ct);
        var matches = new List<SessionQueuedMessage>();
        bool CanOwn(SessionQueuedMessage row) => row.Status == QueuedMessageStatus.Sent
            || (row.Status == QueuedMessageStatus.Pending && row.Id == pendingCandidateId);
        foreach (var group in rows.GroupBy(m => (m.ConversationKey, m.LastDeliveryStartedAt,
            m.LastDeliveryBaselineSequence, m.LastDeliveryGeneration,
            AttemptDigest: HasAttemptDigest(m) ? m.ContentDigest : null,
            SingleId: m.LastDeliveryStartedAt is null ? (Guid?)m.Id : null)))
        {
            var members = group.OrderBy(m => m.Sequence).ToArray();
            if (members.Any(row => OpeningMarker(row.Body) is not null)
                && MatchesCompleteAttempt(members, ComposeAttemptWire(members), prompt, tolerance))
                matches.AddRange(members.Where(CanOwn));
        }
        foreach (var row in rows.Where(CanOwn).Where(m => OpeningMarker(m.Body) is null))
        {
            if (MatchesLegacy(row, prompt, tolerance, out var reason))
                matches.Add(row);
            else
                logger?.LogDebug("Channel correlation {MessageId} on session {SessionId}: {Reason}; prompt {Sequence}, floor {Floor}",
                    row.Id, row.AgentSessionId, reason, prompt.Sequence, row.LastDeliveryBaselineSequence);
        }
        // A complete earlier Channel body can occur inside a genuine task/Check report. Its
        // marker and lower floor alone do not give that historical row ownership of this turn.
        // Require the outer machine delivery's own full receipt and attempt evidence. Keep this
        // decision here so main routing, TTL and machine gate 2 cannot disagree about ownership.
        if (matches.Count > 0 && !ChannelPromptCorrelation.HasMarkedTransportFrame(prompt.Text!))
        {
            var machines = await db.SessionQueuedMessages.AsNoTracking()
                .Where(m => m.AgentSessionId == prompt.AgentSessionId
                    && (m.Origin == QueuedMessageOrigin.Delegation || m.Origin == QueuedMessageOrigin.Check
                        || m.Origin == QueuedMessageOrigin.System || m.Origin == QueuedMessageOrigin.Scheduled)
                    && m.Status == QueuedMessageStatus.Sent && m.DeliveryAttempts > 0
                    && ((m.LastDeliveryBaselineSequence != null && m.LastDeliveryBaselineSequence < prompt.Sequence)
                        || (m.LastDeliveryBaselineSequence == null && latestStart != null
                            && m.LastDeliveryStartedAt <= latestStart)))
                .ToListAsync(ct);
            if (machines.Any(m => ChannelPromptCorrelation.MatchesMachineDelivery(m, prompt, tolerance)))
                return [];
        }
        var legacy = matches.Where(m => ChannelPromptCorrelation.OpeningMarker(m.Body) is null).ToList();
        if (legacy.Count > 1 && !legacy.All(m => ChannelPromptCorrelation.SameDeliveredBatch(legacy[0], m)))
        {
            logger?.LogWarning("Ambiguous legacy channel correlation on session {SessionId}, prompt {Sequence}: {Count} rows remain unclaimed",
                prompt.AgentSessionId, prompt.Sequence, legacy.Count);
            matches.RemoveAll(m => legacy.Contains(m));
        }
        return matches;
    }

    public static bool SameDeliveredBatch(SessionQueuedMessage a, SessionQueuedMessage b) =>
        a.AgentSessionId == b.AgentSessionId && a.ConversationKey == b.ConversationKey
        && a.LastDeliveryStartedAt is not null && a.LastDeliveryStartedAt == b.LastDeliveryStartedAt
        && a.LastDeliveryBaselineSequence == b.LastDeliveryBaselineSequence
        && a.LastDeliveryGeneration == b.LastDeliveryGeneration;
}
