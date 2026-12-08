using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Learn;

/// <summary>GitHub #204: <c>POST /api/review-learn/backfill</c>: the replies of one repo (or every repo), recorded since a time (or ever).</summary>
public sealed record ReviewLearnBackfillRequest(string? Repo = null, DateTime? Since = null);

/// <summary>
/// GitHub #204: what one backfill did: the replies without a learn signal it read (at most <see cref="ReviewLearnBackfillService.MaxReplies"/>),
/// how many it classified now (the rest kept the reading #190 already stamped on them), the signals it recorded, how many are left for the
/// next call, and why a reply gave none.
/// </summary>
public sealed record ReviewLearnBackfillDto(int Replies, int Classified, int Signals, int Remaining, IReadOnlyList<string> Problems);

/// <summary>
/// GitHub #204: classifies the replies on Antiphon's own findings that have no learn signal yet: replies recorded before #190 (or before the
/// instance was upgraded), which a thread sync never classifies again because it skips comments already recorded as finding events. Each
/// reply is classified as a thread sync would (#190: the fast path, else one batched decision call per run under the run's
/// <c>Review:Policy:ReplyIntent</c>, else the regexes), its event is stamped with the reading, and a learn signal is recorded, so earlier
/// corrections feed the next learn pass (#191). A reply #190 already stamped keeps its reading (no model call). Replies on other reviewers'
/// threads are not learn input. Idempotent: a reply with a signal is never read again. Statuses are not changed (the import applied them).
/// </summary>
public sealed class ReviewLearnBackfillService(
    AppDbContext db,
    ReviewReadScope reads,
    ReviewViewer viewer,
    IOptions<ReviewPolicySettings> policy,
    TimeProvider time,
    DecisionChain? decisions = null,
    CompletionChain? completions = null)
{
    /// <summary>The most replies one call reads (oldest first); <see cref="ReviewLearnBackfillDto.Remaining"/> says how many wait for the next.</summary>
    public const int MaxReplies = 200;

    public async Task<ReviewLearnBackfillDto> BackfillAsync(ReviewLearnBackfillRequest request, CancellationToken ct)
    {
        if (!ReviewPolicyService.IsPolicyAdmin(reads, viewer))
            throw new ForbiddenException("A learn signal backfill classifies replies across runs; it needs a review policy administrator.",
                "review_learn_forbidden");
        var repo = string.IsNullOrWhiteSpace(request.Repo) ? null : request.Repo.Trim();
        var since = request.Since is { } at ? at.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : at.ToUniversalTime() : (DateTime?)null;

        // Imported replies carry their code-host comment's marker; on another reviewer's thread (an external finding) they are not learn input.
        var marker = ReviewThreadSync.Marker("");
        var markerPrefix = marker[..^1];
        var query = db.ReviewFindingEvents.Where(e => e.Text != null && e.Text.Contains(markerPrefix)
            && !db.ReviewLearnSignals.Any(s => s.FindingEventId == e.Id)
            && db.ReviewFindings.Any(f => f.Id == e.FindingId && !f.Flags.Contains(ReviewThreadSync.ExternalFlag)
                && (repo == null || db.ReviewRuns.Any(r => r.Id == f.RunId && r.Subject.Repo == repo))));
        if (since is { } from)
            query = query.Where(e => e.CreatedAt >= from);
        var total = await query.CountAsync(ct);
        var events = await query.OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).Take(MaxReplies).ToListAsync(ct);
        var problems = new List<string>();
        if (events.Count == 0)
            return new ReviewLearnBackfillDto(0, 0, 0, 0, problems);

        var findingIds = events.Select(e => e.FindingId).Distinct().ToList();
        var findings = await db.ReviewFindings.AsNoTracking().Where(f => findingIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, ct);
        var runIds = findings.Values.Select(f => f.RunId).Distinct().ToList();
        var runs = await db.ReviewRuns.AsNoTracking().Include(r => r.Subject).Where(r => runIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        var now = time.GetUtcNow().UtcDateTime;
        int classifiedNow = 0, signals = 0;
        foreach (var group in events.Where(e => findings.ContainsKey(e.FindingId)).GroupBy(e => findings[e.FindingId].RunId))
        {
            if (!runs.TryGetValue(group.Key, out var run))
            {
                problems.Add($"Run {group.Key} is gone; its {group.Count()} replies were not classified.");
                continue;
            }

            var pending = new List<(ReviewFindingEvent Event, ReviewPendingReply Reply)>();
            foreach (var evt in group)
            {
                if (ReviewThreadSync.CommentIdOf(evt.Text) is not { } commentId)
                {
                    problems.Add($"Event {evt.Id}: no code-host comment id in its text; not classified.");
                    continue;
                }

                var comment = new CodeHostThreadComment(commentId, evt.ActorLogin, ReviewThreadSync.ReplyBody(evt.Text!, commentId), evt.CreatedAt, null);
                pending.Add((evt, new ReviewPendingReply(findings[evt.FindingId], comment)));
            }

            // GitHub #190's reading of the run's repo (its layered policy, else the instance's); a reply already stamped keeps its reading.
            var settings = (ReviewPolicyLayering.LayeredPolicyOf(run.EffectivePolicy) ?? policy.Value).ForRepo(run.Subject.Repo).Policy.ReplyIntent
                ?? new ReviewReplyIntentSettings();
            var ask = pending.Where(p => p.Event.Intent is null).Select(p => p.Reply).ToList();
            var classified = ask.Count == 0 ? new Dictionary<string, ReviewReplyClassification>()
                : await ReviewReplyIntents.ClassifyAsync(ask, settings, decisions, completions, ct);
            foreach (var (evt, reply) in pending)
            {
                ReviewReplyClassification classification;
                if (evt.Intent is { } outcome)
                    classification = new ReviewReplyClassification(outcome, evt.StandingInstruction, evt.IntentConfidence, evt.Instruction, evt.InstructionScope,
                        evt.InstructionPath, evt.IntentSource ?? ReviewReplyIntents.RegexClassifier);
                else
                {
                    classification = classified.GetValueOrDefault(reply.Comment.CommentId)
                        ?? ReviewReplyIntents.FromRegex(reply.Comment.Body, ReviewReplyIntents.FallbackClassifier);
                    ReviewReplyIntents.Stamp(evt, classification);
                    classifiedNow++;
                }

                db.ReviewLearnSignals.Add(ReviewReplyIntents.Signal(run, reply.Finding, evt, reply.Comment, classification, now));
                signals++;
            }
        }

        await db.SaveChangesAsync(ct);
        return new ReviewLearnBackfillDto(events.Count, classifiedNow, signals, Math.Max(0, total - events.Count), problems);
    }
}
