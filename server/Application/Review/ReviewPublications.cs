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

    // Claim inside the verdict transaction. A PR command already has an acknowledgement row in the
    // same transaction, so only the API needs a separate delivery. Ignore order, confidence and wording.
    internal async Task<ReviewPollingCommandClaim?> QueueSummaryAsync(ReviewRun run, FixVerifyReport report, string comment,
        bool command, CancellationToken ct)
    {
        var verdicts = report.Verdicts.OrderBy(v => v.Key, StringComparer.Ordinal)
            .Select(v => new { v.Key, v.Verdict, v.Leaning, v.RetainedStatus });
        var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(verdicts)));
        var key = $"{IReviewPollingStore.FixSummaryPrefix}{run.Id:N}:{report.Head}:{digest}";
        var subject = run.Subject;
        var repository = RepositoryKey(run.Id, subject);
        var now = Now();
        if (subject.PrNumber is not { } pr || !await _claims.TryClaimAsync(repository, key, pr, now, ct))
            return null;

        var reply = command ? comment : $"{comment}\n\n{ReviewCommand.AnswerTag(key)}";
        if (!command)
            await _claims.SetReplyAsync(repository, key, reply, ct);
        return new ReviewPollingCommandClaim
        {
            RepositoryKey = repository, CommentId = key, PrNumber = pr, ClaimedAt = now, Reply = reply,
        };
    }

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
        }
        var runs = await _runs.RunsAsync(summaries.Select(s => s.RunId).Distinct().ToList(), ct);
        foreach (var (claim, id, head) in summaries)
        {
            if (runs.TryGetValue(id, out var run) && run.Subject.PrNumber == claim.PrNumber && RepositoryKey(id, run.Subject) == claim.RepositoryKey)
                await DeliverAsync(claim, id, head, run.Subject, reconcile: true, ct);
            else
                _logger.LogWarning("Fix summary no longer matches the repository or pull request of run {RunId}", id);
        }
    }

    internal async Task DeliverAsync(ReviewPollingCommandClaim claim, Guid id, string head, ReviewSubject subject, bool reconcile, CancellationToken ct)
    {
        await using var transaction = await _unit.BeginAsync(ct, joinExisting: false);
        if (!await _claims.TryBeginAcknowledgementAsync(claim.RepositoryKey, claim.CommentId, ReviewPoller.MaxAcknowledgementAttempts, ct))
            return;
        try
        {
            var binding = _router.AuditWrites(_router.Resolve(subject), id, head);
            // The host may have accepted the comment just before a crash lost our local acknowledgement.
            if (!reconcile || !await AlreadyPostedAsync(binding, claim, ct))
                await binding.Host.PostConversationCommentAsync(binding.Target, claim.Reply!, ct);
            await _claims.MarkAcknowledgedAsync(claim.RepositoryKey, claim.CommentId, Now(), onlyPending: true, ct);
        }
        catch (CodeHostException ex)
        {
            _logger.LogWarning("Fix summary on run {RunId} could not be delivered ({Kind}); attempt {Attempt} of {Limit}",
                id, ex.Kind, claim.AckAttempts + 1, ReviewPoller.MaxAcknowledgementAttempts);
        }
        await transaction.CommitAsync(ct);
    }

    private static async Task<bool> AlreadyPostedAsync(CodeHostBinding binding, ReviewPollingCommandClaim claim, CancellationToken ct)
    {
        var host = binding.Host;
        var comments = await host.ListConversationCommentsAsync(binding.Target, claim.ClaimedAt!.Value.AddMinutes(-1), ct);
        var matching = comments.Where(c => c.PrNumber == claim.PrNumber && ReviewCommand.AnsweredIds(c.Body).Contains(claim.CommentId)).ToList();
        if (matching.Count == 0)
            return false;
        var login = await host.GetPostingLoginAsync(binding.Target, ct);
        return matching.Any(c => ReviewThreadSync.IsPostingIdentity(c.AuthorLogin, login));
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
        var login = await binding.Host.GetPostingLoginAsync(binding.Target, ct);
        // A marker rules out resending even if the author disappeared or the posting account changed.
        // The optional write audit can append another marker, so the event marker need not be last.
        var marked = thread.Comments.Skip(1).Where(c => c.Body.Contains(marker, StringComparison.Ordinal)).ToList();
        if (marked.Count > 0)
        {
            // Neither GitHub's missing-author sentinel nor the default bot login proves ownership.
            if (string.IsNullOrWhiteSpace(login) || marked.Any(c => string.IsNullOrWhiteSpace(c.AuthorLogin)
                || ReviewThreadSync.Bare(c.AuthorLogin).Equals("ghost", StringComparison.OrdinalIgnoreCase)
                || !ReviewThreadSync.IsPostingIdentity(c.AuthorLogin, login)))
                throw new CodeHostException(CodeHostFailureKind.Rejected,
                    "Existing reply marker has ambiguous ownership. Refusing to resend or acknowledge the reply.");
            return true;
        }
        if (thread.CommentsIncomplete)
            throw new CodeHostException(CodeHostFailureKind.TooLarge, "Incomplete thread history cannot rule out a previous reply.");
        return false;
    }
}
