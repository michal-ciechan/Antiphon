using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// Uses the same durable claims as PR command replies. A summary belongs to a run, a full head SHA and
/// a set of verdicts. A thread reply belongs to a finding event, independently of its later resolution.
/// </summary>
public sealed class ReviewPublications
{
    private readonly IReviewPollingStore _claims;
    private readonly IReviewFindingSyncStore _runs;
    private readonly IUnitOfWork _unit;
    private readonly CodeHostRouter _router;
    private readonly TimeProvider _time;
    private readonly ILogger<ReviewPublications> _logger;

    internal ReviewPublications(IReviewPollingStore claims, IReviewFindingSyncStore runs, IUnitOfWork unit,
        CodeHostRouter router, TimeProvider time, ILogger<ReviewPublications> logger) =>
        (_claims, _runs, _unit, _router, _time, _logger) = (claims, runs, unit, router, time, logger);

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    internal static string RepositoryKey(Guid id, ReviewSubject subject) => subject.ProviderRepositoryKey ?? $"run:{id:N}";

    // The verdict key deduplicates across both entry points. For commands the existing comment
    // claim owns delivery, including after a poller restart. Keep both identities in its stored reply.
    internal async Task<ReviewPollingCommandClaim?> QueueSummaryAsync(ReviewRun run, FixVerifyReport report, string comment,
        string? commandId, CancellationToken ct)
    {
        var verdicts = report.Verdicts.OrderBy(v => v.Key, StringComparer.Ordinal)
            .Select(v => new { v.Key, v.Verdict, v.Leaning, v.RetainedStatus });
        var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(verdicts)));
        var key = $"{IReviewPollingStore.FixSummaryPrefix}{run.Id:N}:{report.Head}:{digest}";
        var subject = run.Subject;
        var repository = RepositoryKey(run.Id, subject);
        var now = Now();
        if (subject.PrNumber is not { } pr)
            return null;
        var verdictTag = ReviewCommand.AnswerTag(key);
        if (!await _claims.TryClaimAsync(repository, key, pr, now, ct))
            return await _claims.UndeliveredSummaryAsync(repository, pr, key, verdictTag, ct);

        var deliveryId = commandId ?? key;
        var commandTag = commandId is null ? "" : ReviewCommand.AnswerTag(commandId) + "\n";
        var reply = $"{comment}\n\n{commandTag}{verdictTag}";
        await _claims.SetReplyAsync(repository, deliveryId, reply, ct);
        return new ReviewPollingCommandClaim
        {
            RepositoryKey = repository, CommentId = deliveryId, PrNumber = pr, ClaimedAt = now, Reply = reply,
        };
    }

    // Pending command rows predate the verdict tag. Their only discriminator is the stored heading.
    internal static bool IsCommandSummary(ReviewPollingCommandClaim claim) =>
        ReviewCommand.AnsweredIds(claim.Reply!).LastOrDefault()?.StartsWith(IReviewPollingStore.FixSummaryPrefix, StringComparison.Ordinal) == true
        || claim.Reply!.StartsWith("**Fix check**\n- ", StringComparison.Ordinal);

    internal async Task RecoverAsync(CancellationToken ct)
    {
        var pending = await _claims.PendingFixSummariesAsync(ReviewPoller.MaxAcknowledgementAttempts, ReviewPoller.MaxAcknowledgementsPerPass, ct);
        if (pending.Count == 0)
            return;

        var summaries = new List<(ReviewPollingCommandClaim Claim, Guid RunId, string Head)>();
        foreach (var claim in pending)
        {
            if (claim.CommentId.Split(':') is [_, var run, var head, _] && Guid.TryParseExact(run, "N", out var id))
                summaries.Add((claim, id, head));
            else
                await DeliverAsync(claim, MissingTarget, ct);
        }
        var runs = await _runs.RunsAsync(summaries.Select(s => s.RunId).Distinct().ToList(), ct);
        foreach (var (claim, id, head) in summaries)
        {
            if (runs.TryGetValue(id, out var run) && run.Subject.PrNumber == claim.PrNumber && RepositoryKey(id, run.Subject) == claim.RepositoryKey)
                await DeliverAsync(claim, id, head, run.Subject, ct);
            else
                await DeliverAsync(claim, MissingTarget, ct);
        }

        static CodeHostBinding MissingTarget() =>
            throw new CodeHostException(CodeHostFailureKind.Rejected, "Missing or mismatched fix summary target.");
    }

    internal Task DeliverAsync(ReviewPollingCommandClaim claim, Guid id, string head, ReviewSubject subject, CancellationToken ct) =>
        DeliverAsync(claim, () => _router.AuditWrites(_router.Resolve(subject), id, head), ct);

    internal async Task DeliverAsync(ReviewPollingCommandClaim claim, Func<CodeHostBinding> resolve, CancellationToken ct)
    {
        await using var transaction = await _unit.BeginAsync(ct, joinExisting: false);
        // Background selectors only return claims below the limit. An explicit replay grants
        // one more attempt against the observed count, without resetting the automatic budget.
        var limit = Math.Max(ReviewPoller.MaxAcknowledgementAttempts, claim.AckAttempts + 1);
        if (!await _claims.TryBeginAcknowledgementAsync(claim.RepositoryKey, claim.CommentId, limit, ct))
            return;
        CodeHostBinding binding;
        Marker marker;
        try
        {
            binding = resolve();
            if (binding.Target.Repository?.Key != claim.RepositoryKey || binding.Target.PrNumber != claim.PrNumber)
                throw new CodeHostException(CodeHostFailureKind.Rejected, "Fix summary target does not match its claim.");
            // Another sender can win after commit, even before the original sender reaches this lock.
            var comments = await binding.Host.ListPullRequestCommentsAsync(binding.Target, ct);
            marker = await FindSummaryAsync(binding, claim, comments, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var failures = await _claims.RecordSummaryReadFailureAsync(claim.RepositoryKey, claim.CommentId, Now(), ct);
            await transaction.CommitAsync(ct);
            _logger.LogWarning("Fix summary reconciliation for {CommentId} on {RepositoryKey} PR {PrNumber} {State} after {Count} read failures ({Kind})",
                claim.CommentId, claim.RepositoryKey, claim.PrNumber,
                failures >= IReviewPollingStore.MaxSummaryReadFailures ? "exhausted automatic reads" : "deferred",
                failures, ex is CodeHostException host ? host.Kind.ToString() : ex.GetType().Name);
            return;
        }

        if (marker == Marker.Ambiguous)
            _logger.LogWarning("Fix summary marker for {CommentId} has ambiguous ownership. Leaving delivery unacknowledged.", claim.CommentId);
        else
        {
            try
            {
                if (marker == Marker.Missing)
                    await binding.Host.PostConversationCommentAsync(binding.Target, claim.Reply!, ct);
                await _claims.MarkAcknowledgedAsync(claim.RepositoryKey, claim.CommentId, Now(), onlyPending: true, ct);
                await transaction.CommitAsync(ct);
                return;
            }
            catch (CodeHostException ex)
            {
                _logger.LogWarning("Fix summary post for {CommentId} failed ({Kind})", claim.CommentId, ex.Kind);
            }
        }

        var attempts = await _claims.AcknowledgementAttemptsAsync(claim.RepositoryKey, claim.CommentId, ct);
        await transaction.CommitAsync(ct);
        if (attempts >= ReviewPoller.MaxAcknowledgementAttempts)
            _logger.LogWarning("Fix summary {CommentId} for {RepositoryKey} PR {PrNumber} exhausted automatic delivery after {Attempts} attempts. "
                + "Request the same fix check to reconcile and retry once.", claim.CommentId, claim.RepositoryKey, claim.PrNumber, attempts);
    }

    // A steer or another reply may quote either tag. That blocks resending, but only the
    // complete stored delivery (including every original tag) can earn the receipt.
    private static Task<Marker> FindSummaryAsync(CodeHostBinding binding, ReviewPollingCommandClaim claim,
        IReadOnlyList<CodeHostConversationComment> comments, CancellationToken ct)
    {
        var expected = claim.Reply!;
        var deliveryTag = ReviewCommand.AnswerTag(claim.CommentId);
        var last = ReviewCommand.AnsweredIds(expected).LastOrDefault();
        var verdictTag = last?.StartsWith(IReviewPollingStore.FixSummaryPrefix, StringComparison.Ordinal) == true
            ? ReviewCommand.AnswerTag(last) : null;
        var matches = comments.Where(c => c.PrNumber == claim.PrNumber
            && (c.Body.Contains(deliveryTag, StringComparison.Ordinal)
                || verdictTag is not null && c.Body.Contains(verdictTag, StringComparison.Ordinal))).ToList();
        if (matches.Any(c => !MatchesSummary(c.Body, expected)))
            return Task.FromResult(Marker.Ambiguous);
        return VerifyAuthorsAsync(binding, matches.Select(c => c.AuthorLogin).ToList(), ct);
    }

    private static bool MatchesSummary(string body, string expected)
    {
        if (body == expected)
            return true;
        // CodeHostWriteIntent.MarkBody may append exactly one audit marker.
        const string prefix = "\n\n<!-- antiphon-write:";
        const string end = " -->";
        return body.Length == expected.Length + prefix.Length + 32 + end.Length
            && body.StartsWith(expected, StringComparison.Ordinal)
            && body.AsSpan(expected.Length).StartsWith(prefix, StringComparison.Ordinal)
            && Guid.TryParseExact(body.AsSpan(expected.Length + prefix.Length, 32), "N", out _)
            && body.EndsWith(end, StringComparison.Ordinal);
    }

    internal static async Task PostThreadReplyAsync(CodeHostBinding binding, string parent, string body, string key, bool reconcile,
        CancellationToken ct)
    {
        var marker = $"<!-- antiphon-{key} -->";
        if (!reconcile || !await AlreadyRepliedAsync(binding, parent, marker, ct))
            await binding.Host.ReplyToThreadAsync(binding.Target, parent, $"{body}\n\n{marker}", ct);
    }

    private static async Task<bool> AlreadyRepliedAsync(CodeHostBinding binding, string parent, string marker, CancellationToken ct)
    {
        var threads = await binding.Host.ListReviewThreadsAsync(binding.Target, ct);
        var thread = threads.FirstOrDefault(t => t.Comments.FirstOrDefault()?.CommentId == parent)
            ?? throw new CodeHostException(CodeHostFailureKind.Unavailable, "Could not locate the thread to reconcile a pending reply.");
        var authors = thread.Comments.Skip(1).Where(c => c.Body.Contains(marker, StringComparison.Ordinal))
            .Select(c => c.AuthorLogin).ToList();
        var found = await VerifyAuthorsAsync(binding, authors, ct);
        return found switch
        {
            Marker.Verified => true,
            Marker.Ambiguous => throw new CodeHostException(CodeHostFailureKind.Rejected,
                "Existing reply marker has ambiguous ownership. Refusing to resend or acknowledge the reply."),
            _ when thread.CommentsIncomplete => throw new CodeHostException(CodeHostFailureKind.TooLarge,
                "Incomplete thread history cannot rule out a previous reply."),
            _ => false,
        };
    }

    private enum Marker { Missing, Verified, Ambiguous }

    // Any marker blocks a resend. Acknowledgement needs verified ownership of every match.
    private static async Task<Marker> VerifyAuthorsAsync(CodeHostBinding binding, IReadOnlyList<string> authors, CancellationToken ct)
    {
        if (authors.Count == 0)
            return Marker.Missing;
        var login = await binding.Host.GetPostingLoginAsync(binding.Target, ct);
        // Neither GitHub's missing-author sentinel nor the default bot login proves ownership.
        if (string.IsNullOrWhiteSpace(login) || authors.Any(author => string.IsNullOrWhiteSpace(author)
            || ReviewThreadSync.Bare(author).Equals("ghost", StringComparison.OrdinalIgnoreCase)
            || !ReviewThreadSync.IsPostingIdentity(author, login)))
            return Marker.Ambiguous;
        return Marker.Verified;
    }
}
