using System.Collections.Concurrent;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #352: replies to PR comments that mention the bot.</summary>
public sealed partial class ReviewPoller
{
    private readonly ConcurrentDictionary<(string Repo, int Pr), Queue<DateTimeOffset>> _mentionReplies = new();

    /// <summary>Whether a mention gets a templated reply (<c>Review:Replies:Mentions:Enabled</c>, default on).</summary>
    private bool MentionReplies => mentionReplies?.Value.Enabled ?? true;

    /// <summary>Takes one reply from the PR's hourly allowance; false once it is spent.</summary>
    private bool TakeMentionReply(string repositoryKey, int pr)
    {
        var limit = mentionReplies?.Value.MaxRepliesPerPrPerHour ?? 5;
        if (limit <= 0)
            return true;
        var now = time.GetUtcNow();
        var sent = _mentionReplies.GetOrAdd((repositoryKey, pr), _ => new Queue<DateTimeOffset>());
        lock (sent)
        {
            while (sent.Count > 0 && now - sent.Peek() >= TimeSpan.FromHours(1))
                sent.Dequeue();
            if (sent.Count >= limit)
                return false;
            sent.Enqueue(now);
            return true;
        }
    }

    private string? RunUrl(Guid runId)
    {
        using var scope = scopes.CreateScope();
        return ReviewRunUrl.Create(scope.ServiceProvider.GetService<IOptions<ReviewSettings>>()?.Value.PublicBaseUrl, runId);
    }

    /// <summary>The reply to a mention that asks about the latest run: its state, the open findings above the bar, or one finding.</summary>
    private async Task<string> MentionStateReplyAsync(IReviewPollingStore store, Guid runId, ReviewMentionIntent intent, string actor, CancellationToken ct)
    {
        var (run, findings) = await WithClaimedServiceAsync(store, actor, async service =>
            (await service.GetRunAsync(runId, ct), await service.ListFindingsAsync(runId, null, ct)), ct);
        var open = findings.Items.Where(f => ReviewRoundsPolicy.OpenStatuses.Contains(f.Status)).ToArray();
        var facts = MentionFacts(run, open, RunUrl(runId));
        ReviewMentionFinding? finding = null;
        if (intent.FindingKey is { } key && open.FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase)) is { } match)
            finding = Finding(match, withBody: true);
        return ReviewMentionReplies.State(intent, facts, options.Value.Prefix, finding);
    }

    internal static ReviewMentionFacts MentionFacts(ReviewRunSummaryDto run, IReadOnlyList<ReviewFindingDto> open, string? runUrl)
    {
        var gate = run.OpenGate;
        var waiting = gate is null ? [] : gate.AddressedTo.Count > 0 ? gate.AddressedTo
            : gate.AssigneeLogin is { } assignee ? [assignee] : gate.TeamKey is { } team ? [team] : (IReadOnlyList<string>)[];
        var checks = run.CurrentChecks;
        return new ReviewMentionFacts
        {
            Status = run.Status,
            Round = run.Round,
            RunUrl = runUrl,
            GateTitle = gate?.Title,
            GateReasons = gate?.ReasonDetails.Select(r => r.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToArray() ?? [],
            GateWaitingOn = waiting,
            ChecksState = checks is { Unknown: true } ? null : checks?.State,
            ChecksSummary = checks?.Summary,
            BehindCommits = run.BehindHeadSha is null ? null : run.BehindCommits ?? 1,
            PausedBy = run.Paused?.By,
            PauseReason = run.Paused?.Reason,
            QueueAhead = run.Queue?.Ahead,
            FailureReason = run.FailureReason,
            Blockers = open.Where(AboveBar).OrderByDescending(f => f.Severity).ThenBy(f => f.Key, StringComparer.Ordinal)
                .Select(f => Finding(f, withBody: false)).ToArray(),
        };
    }

    private static bool AboveBar(ReviewFindingDto finding) =>
        finding.Placement is not ("belowBar" or ReviewPlacementNames.BelowBar) && !finding.Flags.Contains(ReviewRoundsPolicy.WorthAdviceFlag);

    private static ReviewMentionFinding Finding(ReviewFindingDto f, bool withBody) =>
        new(f.Key, f.Severity.ToString(), f.Title, f.LineStart is { } line ? $"{f.FilePath}:{line}" : f.FilePath, f.ExternalThreadUrl,
            withBody ? f.Body : null);
}
