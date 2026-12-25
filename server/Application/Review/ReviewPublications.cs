using System.Runtime.ExceptionServices;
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
    internal async Task<IReadOnlyList<ReviewPollingCommandClaim>> QueueSummariesAsync(ReviewRun run, FixVerifyReport report, string? comment,
        string? commandId, CancellationToken ct)
    {
        if (run.Subject.PrNumber is not { } pr)
            return [];
        var repository = RepositoryKey(run.Id, run.Subject);
        var prefix = $"{IReviewPollingStore.FixSummaryPrefix}{run.Id:N}:{report.Head}:";
        if (comment is not null)
        {
            var verdicts = report.Verdicts.OrderBy(v => v.Key, StringComparer.Ordinal)
                .Select(v => new { v.Key, v.Verdict, v.Leaning, v.RetainedStatus });
            var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(verdicts)));
            var key = prefix + digest;
            if (await _claims.TryClaimAsync(repository, key, pr, Now(), ct))
            {
                var commandTag = commandId is null ? "" : ReviewCommand.AnswerTag(commandId) + "\n";
                var reply = $"{comment}\n\n{commandTag}{ReviewCommand.AnswerTag(key)}";
                await _claims.SetReplyAsync(repository, commandId ?? key, reply, ct);
            }
        }

        // The same snapshot includes a newly queued delivery, a repeated verdict and previously
        // exhausted deliveries, even when a confirmed fix left no more findings to verify.
        return PendingSummaries(await _claims.SummaryClaimsAsync(repository, pr, ct), prefix);
    }

    // A verdict key either owns its HTTP reply or was committed with one command reply.
    // Match all tagged commands first. Only a single remaining key and single remaining
    // command on the entire PR establish a legacy pair, even after a head or run change.
    internal static IReadOnlyList<ReviewPollingCommandClaim> PendingSummaries(List<ReviewPollingCommandClaim> claims, string prefix)
    {
        var keys = claims.Where(c => c.CommentId.StartsWith(IReviewPollingStore.FixSummaryPrefix, StringComparison.Ordinal)).ToList();
        var unpaired = keys.Where(c => c.Reply is null).Select(c => c.CommentId).ToHashSet(StringComparer.Ordinal);
        var deliveries = keys.Where(c => c.Reply is not null).ToDictionary(c => c.CommentId, StringComparer.Ordinal);
        var legacy = new List<ReviewPollingCommandClaim>();
        var ambiguous = false;
        foreach (var command in claims.Where(c => !c.CommentId.StartsWith(IReviewPollingStore.FixSummaryPrefix, StringComparison.Ordinal)))
        {
            var tag = ReviewCommand.AnswerTag(command.CommentId);
            var reply = command.Reply!;
            if (reply.EndsWith("\n\n" + tag, StringComparison.Ordinal))
                legacy.Add(command);
            else if (VerdictKey(reply) is { } key && reply.EndsWith($"\n\n{tag}\n{ReviewCommand.AnswerTag(key)}", StringComparison.Ordinal))
            {
                if (unpaired.Remove(key))
                    deliveries.Add(key, command);
                else
                {
                    // No unique association for this key. Other tagged deliveries remain independent.
                    deliveries.Remove(key);
                    ambiguous = true;
                }
            }
            else
                ambiguous = true;
        }
        if (!ambiguous && legacy.Count == 1 && unpaired.Count == 1)
            deliveries.Add(unpaired.Single(), legacy.Single());

        return deliveries.Where(d => d.Value.AcknowledgedAt is null && d.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(d => d.Value).OrderBy(c => c.ClaimedAt).ThenBy(c => c.CommentId, StringComparer.Ordinal).ToList();
    }

    private static string? VerdictKey(string reply)
    {
        // Only the final stored line identifies the verdict. A citation in the body
        // may itself contain quoted or incomplete tags.
        var last = ReviewCommand.AnsweredIds(reply[(reply.LastIndexOf('\n') + 1)..]).LastOrDefault();
        return last?.StartsWith(IReviewPollingStore.FixSummaryPrefix, StringComparison.Ordinal) == true ? last : null;
    }

    internal async Task RecoverAsync(CancellationToken ct)
    {
        var pending = await _claims.PendingFixSummariesAsync(ReviewPoller.MaxAcknowledgementAttempts, ReviewPoller.MaxAcknowledgementsPerPass, ct);
        if (pending.Count == 0)
            return;

        var targets = new Dictionary<ReviewPollingCommandClaim, (Guid RunId, string Head)>();
        foreach (var claim in pending)
        {
            if (claim.CommentId.Split(':') is [_, var run, var head, _] && Guid.TryParseExact(run, "N", out var id))
                targets.Add(claim, (id, head));
        }
        var runs = await _runs.RunsAsync(targets.Values.Select(s => s.RunId).Distinct().ToList(), ct);
        await DeliverAllAsync(pending, claim =>
        {
            if (targets.TryGetValue(claim, out var target) && runs.TryGetValue(target.RunId, out var run)
                && run.Subject.PrNumber == claim.PrNumber && RepositoryKey(target.RunId, run.Subject) == claim.RepositoryKey)
                return _router.AuditWrites(_router.Resolve(run.Subject), target.RunId, target.Head);
            throw new CodeHostException(CodeHostFailureKind.Rejected, "Missing or mismatched fix summary target.");
        }, explicitReplay: false, ct);
    }

    // Each attempt owns its transaction. Preserve unexpected interruptions for the caller,
    // but only after giving the remaining deliveries their turn. Cancellation stops the pass.
    internal async Task DeliverAllAsync(IReadOnlyList<ReviewPollingCommandClaim> claims,
        Func<ReviewPollingCommandClaim, CodeHostBinding> resolve, bool explicitReplay, CancellationToken ct)
    {
        ExceptionDispatchInfo? failure = null;
        foreach (var claim in claims)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await DeliverAsync(claim, resolve, explicitReplay, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("Fix summary {CommentId} interrupted ({Kind})", claim.CommentId, ex.GetType().Name);
                failure ??= ExceptionDispatchInfo.Capture(ex);
            }
        }
        failure?.Throw();
    }

    private async Task DeliverAsync(ReviewPollingCommandClaim claim, Func<ReviewPollingCommandClaim, CodeHostBinding> resolve,
        bool explicitReplay, CancellationToken ct)
    {
        await using var transaction = await _unit.BeginAsync(ct, joinExisting: false);
        var limit = ReviewPoller.MaxAcknowledgementAttempts;
        if (explicitReplay)
            limit = Math.Max(limit, claim.AckAttempts + 1);
        if (!await _claims.TryBeginAcknowledgementAsync(claim.RepositoryKey, claim.CommentId, limit, ct))
            return;
        // A waiting UPDATE's snapshot predates the other sender's commit on the separate counter.
        // Read it under the delivery lock in a fresh statement. Returning rolls back the tentative attempt.
        if (!explicitReplay && await _claims.SummaryReadsExhaustedAsync(claim.RepositoryKey, claim.CommentId, ct))
            return;
        CodeHostBinding binding;
        Marker marker;
        try
        {
            binding = resolve(claim);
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
        {
            _logger.LogWarning("Fix summary marker for {CommentId} has ambiguous ownership. Leaving delivery unacknowledged.", claim.CommentId);
            await CommitFailedAttemptAsync();
            return;
        }

        if (marker == Marker.Missing)
        {
            try
            {
                await binding.Host.PostConversationCommentAsync(binding.Target, claim.Reply!, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Acceptance is unknown. Count this send, leaving the next attempt to check history.
                await CommitFailedAttemptAsync();
                if (ex is not CodeHostException host)
                    throw;
                _logger.LogWarning("Fix summary post for {CommentId} failed ({Kind})", claim.CommentId, host.Kind);
                return;
            }
        }

        await _claims.MarkAcknowledgedAsync(claim.RepositoryKey, claim.CommentId, Now(), onlyPending: true, ct);
        await transaction.CommitAsync(ct);

        async Task CommitFailedAttemptAsync()
        {
            var attempts = await _claims.AcknowledgementAttemptsAsync(claim.RepositoryKey, claim.CommentId, ct);
            await transaction.CommitAsync(ct);
            if (attempts >= ReviewPoller.MaxAcknowledgementAttempts)
                _logger.LogWarning("Fix summary {CommentId} for {RepositoryKey} PR {PrNumber} exhausted automatic delivery after {Attempts} attempts. "
                    + "Request the same fix check to reconcile and retry once.", claim.CommentId, claim.RepositoryKey, claim.PrNumber, attempts);
        }
    }

    // A steer or another reply may quote either tag. That blocks resending, but only the
    // complete stored delivery (including every original tag) can earn the receipt.
    private static Task<Marker> FindSummaryAsync(CodeHostBinding binding, ReviewPollingCommandClaim claim,
        IReadOnlyList<CodeHostConversationComment> comments, CancellationToken ct)
    {
        var expected = claim.Reply!;
        var deliveryTag = ReviewCommand.AnswerTag(claim.CommentId);
        var verdictTag = VerdictKey(expected) is { } key ? ReviewCommand.AnswerTag(key) : null;
        var matches = comments.Where(c => c.PrNumber == claim.PrNumber
            && (c.Body.Contains(deliveryTag, StringComparison.Ordinal)
                || verdictTag is not null && c.Body.Contains(verdictTag, StringComparison.Ordinal))).ToList();
        if (matches.Any(c => !MatchesStoredReply(c.Body, expected)))
            return Task.FromResult(Marker.Ambiguous);
        // REST returns the account login. The app and the account named by its bare slug are distinct.
        return VerifyAuthorsAsync(binding, matches.Select(c => c.AuthorLogin).ToList(), StringComparer.OrdinalIgnoreCase.Equals, ct);
    }

    internal static bool MatchesStoredReply(string body, string expected)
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
        // Only GraphQL thread authors may identify the app by its bare slug.
        var found = await VerifyAuthorsAsync(binding, authors, ReviewThreadSync.IsPostingIdentity, ct);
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
    private static async Task<Marker> VerifyAuthorsAsync(CodeHostBinding binding, IReadOnlyList<string> authors,
        Func<string, string, bool> matchesLogin, CancellationToken ct)
    {
        if (authors.Count == 0)
            return Marker.Missing;
        var login = await binding.Host.GetPostingLoginAsync(binding.Target, ct);
        // Neither GitHub's missing-author sentinel nor the default bot login proves ownership.
        if (string.IsNullOrWhiteSpace(login) || authors.Any(author => string.IsNullOrWhiteSpace(author)
            || matchesLogin(author, "ghost") || !matchesLogin(author, login)))
            return Marker.Ambiguous;
        return Marker.Verified;
    }
}
