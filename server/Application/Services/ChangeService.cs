using System.Collections.Concurrent;
using System.Text;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #236 (team home phase 2): changes in flight. Links a PR to the agent work that built it, lists a person's changes (PRs
/// they authored and PRs their agents built) with stage and who they wait on, and starts "Send agent to fix": a follow-up on the
/// agent that built the change (or a fresh Code task on the PR branch) with the open findings and failed checks as its brief. The
/// agent pushes to the PR branch, and the review's next round (fix-verify) checks it.
/// </summary>
public sealed class ChangeService(
    IChangeStore store,
    ReviewService reviews,
    AgentTaskService tasks,
    ReviewViewer viewer,
    CodeHostRouter router,
    IOptionsMonitor<ReviewPollingSettings> polling,
    IOptions<ReviewSettings> reviewSettings,
    TimeProvider time,
    ILogger<ChangeService> logger,
    Flows.FlowService flows)
{
    /// <summary>Findings a fix should address: not yet fixed, dismissed, disputed, deferred or outdated.</summary>
    internal static readonly ReviewFindingStatus[] ToFix = [ReviewFindingStatus.Open, ReviewFindingStatus.WillFix, ReviewFindingStatus.Accepted];

    private static readonly AgentTaskStatus[] Running =
        [AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked];

    private const int MaxBriefFindings = 30;
    private const int MaxFindingBody = 1500;

    // Check runs per (repo, head): My changes reads them on every load, so a short cache keeps the code host calls down.
    private static readonly ConcurrentDictionary<(string Repo, string Sha), (DateTime At, CodeHostPullRequestSignals? Signals)> SignalCache = new();
    private static readonly TimeSpan SignalTtl = TimeSpan.FromSeconds(90);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    // ---- links ----

    /// <summary>The link for a PR: the stored one, else the agent work detected on its head branch (stored for next time).</summary>
    public async Task<ChangeLink?> LinkAsync(ReviewHost host, string repo, int? prNumber, string headRef, string? url, CancellationToken ct)
    {
        if (prNumber is not int pr)
            return null;
        var link = await store.FindLinkAsync(repo, pr, ct);
        if (link is not null && (link.AgentTaskId is not null || link.CardId is not null))
            return link;
        var builder = await store.DetectBuilderAsync(headRef, ct);
        if (builder is null)
            return link;
        return await store.UpsertLinkAsync(new ChangeLinkDraft(host, repo, pr, headRef, url, builder.TaskId, builder.CardId, builder.OwnerLogin,
            ChangeLink.SourceDetected), Now, ct);
    }

    /// <summary>
    /// The link sweep: link PRs reviewed in the last <paramref name="days"/> days whose head branch an agent task or card built, so My
    /// changes, Needs me and the task's page find them. Returns how many were linked.
    /// </summary>
    public async Task<int> LinkRecentAsync(int days, CancellationToken ct)
    {
        var linked = 0;
        foreach (var draft in await store.UnlinkedAgentPullRequestsAsync(Now.AddDays(-Math.Max(1, days)), 100, ct))
        {
            if (await LinkAsync(draft.Host, draft.Repo, draft.PrNumber, draft.HeadRef, draft.Url, ct) is { AgentTaskId: not null } or { CardId: not null })
                linked++;
        }

        return linked;
    }

    /// <summary>Record a PR Antiphon opened for a card (the card's latest task and owner).</summary>
    public async Task RecordOpenedAsync(string repo, int prNumber, string headRef, string? url, Guid cardId, CancellationToken ct)
    {
        var builder = await store.DetectBuilderAsync(headRef, ct);
        await store.UpsertLinkAsync(new ChangeLinkDraft(ReviewHost.GitHub, repo, prNumber, headRef, url, builder?.TaskId, cardId,
            builder?.OwnerLogin, ChangeLink.SourceOpened), Now, ct);
    }

    /// <summary>PRs linked to an agent task or a card, with their latest review run.</summary>
    public async Task<List<ChangeLinkDto>> LinksForAsync(Guid? taskId, Guid? cardId, CancellationToken ct)
    {
        if (taskId is null && cardId is null)
            throw new BadRequestException("Give taskId or cardId.");
        var links = await store.LinksAsync(null, taskId, cardId, 50, ct);
        var runs = await store.LatestRunsAsync(links, ct);
        var summaries = (await reviews.RunSummariesAsync(runs.Select(r => r.RunId).ToList(), ct)).ToDictionary(s => s.Id);
        return links.Select(l =>
        {
            var run = runs.FirstOrDefault(r => r.Repo == l.Repo && r.PrNumber == l.PrNumber);
            var summary = run is not null && summaries.TryGetValue(run.RunId, out var s) ? s : null;
            return new ChangeLinkDto(l.Repo, l.PrNumber, l.Url, l.HeadRef, summary?.Id, summary?.Stage, summary?.Status, l.AgentTaskId, l.CardId,
                l.OwnerLogin, l.Source);
        }).ToList();
    }

    // ---- a run's change ----

    public async Task<RunChangeDto> GetRunChangeAsync(Guid runId, CancellationToken ct)
    {
        var run = await RunAsync(runId, ct);
        var subject = run.Subject;
        var link = await LinkAsync(subject.Host, subject.Repo, subject.PrNumber, subject.HeadRef, subject.Url, ct);
        var fixes = await store.FixesAsync(runId, ct);
        var builtBy = await BuiltByAsync(link, ct);
        var fixDtos = await FixDtosAsync(fixes, ct);
        var (canFix, reason) = CanFix(run, run.OpenFindings, fixDtos.LastOrDefault());
        return new RunChangeDto(runId, subject.Repo, subject.PrNumber, subject.HeadRef, builtBy, fixDtos, run.OpenFindings, canFix, reason)
        {
            Strip = await flows.StripForAsync(subject.Repo, subject.PrNumber, null, null, ct),
        };
    }

    private static (bool CanFix, string? Reason) CanFix(ReviewRunSummaryDto run, int openFindings, ChangeFixDto? latest)
    {
        if (run.Subject.PrNumber is null)
            return (false, "Only a pull request can be fixed by an agent (its branch is where the fix is pushed).");
        if (ReviewRunActivityRule.IsTerminal(run.Status))
            return (false, $"The change is {run.Status.ToString().ToLowerInvariant()}.");
        if (latest is { AgentTaskStatus: { } status } && Running.Contains(status))
            return (false, $"A fix is already running ({latest.AgentTaskTitle ?? "agent task"}).");
        return (true, openFindings == 0 ? "No open findings: the fix gets the failed checks, if any." : null);
    }

    // ---- My changes ----

    /// <summary>
    /// The viewer's changes: active runs of PRs they authored, and PRs their agents built (linked to their tasks or cards), with stage,
    /// who each waits on, open findings, failed checks (read from the code host, cached briefly) and the latest fix.
    /// </summary>
    public async Task<MyChangesDto> GetMyChangesAsync(bool includeChecks, CancellationToken ct)
    {
        var me = viewer.Login;
        var authored = (await reviews.ListRunsAsync(null, null, null, null, null, activeOnly: true, ct, author: me)).Items;
        var links = viewer.RepositoryKeys is null ? await store.LinksAsync(me, null, null, 100, ct) : [];
        var linkRuns = await store.LatestRunsAsync(links, ct);
        var authoredIds = authored.Select(r => r.Id).ToHashSet();
        var built = await reviews.RunSummariesAsync(linkRuns.Select(r => r.RunId).Where(id => !authoredIds.Contains(id)).ToList(), ct);
        var summaries = authored.Concat(built.Where(r => !ReviewRunActivityRule.IsTerminal(r.Status))).ToList();
        var fixes = await store.LatestFixesAsync(summaries.Select(s => s.Id).ToList(), ct);
        var fixDtos = (await FixDtosAsync(fixes.Values.ToList(), ct)).ToDictionary(f => f.RunId);

        var items = new List<MyChangeDto>();
        foreach (var run in summaries)
        {
            var subject = run.Subject;
            var link = links.FirstOrDefault(l => l.Repo == subject.Repo && l.PrNumber == subject.PrNumber)
                ?? await LinkAsync(subject.Host, subject.Repo, subject.PrNumber, subject.HeadRef, subject.Url, ct);
            var signals = includeChecks && subject.PrNumber is not null ? await SignalsAsync(subject.Host, subject.Repo, subject.PrNumber,
                subject.BaseRef, subject.HeadRef, subject.HeadSha, ct) : null;
            var failed = FailedChecks(signals);
            var pending = signals?.CheckRuns.Count(c => c.Conclusion is null) ?? 0;
            var latest = fixDtos.GetValueOrDefault(run.Id);
            var (waitingOn, detail) = WaitingOn(run, me, latest, failed.Count, pending);
            items.Add(new MyChangeDto(subject.Repo, subject.PrNumber, subject.Title, subject.Url, run.Id, run.Stage, run.Status, waitingOn, detail,
                run.OpenFindings, run.OpenBlockers, failed, pending,
                string.Equals(subject.AuthorLogin, me, StringComparison.OrdinalIgnoreCase), await BuiltByAsync(link, ct), latest,
                CanFix(run, run.OpenFindings, latest).CanFix && (run.OpenFindings > 0 || failed.Count > 0), run.UpdatedAt)
            {
                Strip = subject.PrNumber is int number ? await flows.StripForAsync(subject.Repo, number, null, null, ct) : null,
            });
        }

        // PRs my agents opened that have no review run yet.
        foreach (var link in links.Where(l => !linkRuns.Any(r => r.Repo == l.Repo && r.PrNumber == l.PrNumber)))
            items.Add(new MyChangeDto(link.Repo, link.PrNumber, $"{link.Repo}#{link.PrNumber}", link.Url, null, null, null, ChangeWaitingOn.Nobody,
                "No review run yet", 0, 0, [], 0, false, await BuiltByAsync(link, ct), null, false, link.UpdatedAt)
            {
                Strip = await flows.StripForAsync(link.Repo, link.PrNumber, link.CardId, null, ct),
            });

        return new MyChangesDto(me, items.OrderBy(i => WaitRank(i.WaitingOn)).ThenByDescending(i => i.UpdatedAt).ToList(), Now);
    }

    private static int WaitRank(string waitingOn) => waitingOn switch
    {
        ChangeWaitingOn.Me => 0,
        ChangeWaitingOn.Agent => 1,
        ChangeWaitingOn.Reviewer => 2,
        ChangeWaitingOn.Review or ChangeWaitingOn.Ci => 3,
        ChangeWaitingOn.Merge => 4,
        _ => 5,
    };

    /// <summary>Who the change waits on, and a short why.</summary>
    internal static (string WaitingOn, string? Detail) WaitingOn(ReviewRunSummaryDto run, string me, ChangeFixDto? latestFix, int failedChecks,
        int pendingChecks)
    {
        if (latestFix is { AgentTaskStatus: { } status } && Running.Contains(status))
            return (ChangeWaitingOn.Agent, $"Fixing: {latestFix.AgentTaskTitle ?? "agent task"} ({status})");
        if (run.OpenGate is { } gate)
        {
            var assignee = gate.AssigneeLogin ?? gate.Assignee;
            if (assignee is not null && string.Equals(assignee, me, StringComparison.OrdinalIgnoreCase))
                return (ChangeWaitingOn.Me, $"{gate.Title}: assigned to you");
            return (ChangeWaitingOn.Reviewer, assignee is null ? $"{gate.Title}: unassigned" : $"{gate.Title}: @{assignee}");
        }

        if (run.Status is ReviewRunStatus.Queued or ReviewRunStatus.Running || run.ActiveExecutions.Count > 0)
            return (ChangeWaitingOn.Review, $"Antiphon is reviewing ({run.Stage})");
        if (run.OpenFindings > 0 || run.Status == ReviewRunStatus.AwaitingFixes || run.WaitingOn == ReviewWaitingOn.Author)
            return (ChangeWaitingOn.Me, run.OpenFindings > 0 ? $"{run.OpenFindings} open finding(s)" : "Waiting for a new push");
        if (failedChecks > 0)
            return (ChangeWaitingOn.Me, $"{failedChecks} failed check(s)");
        if (pendingChecks > 0)
            return (ChangeWaitingOn.Ci, $"{pendingChecks} check(s) running");
        if (run.Status is ReviewRunStatus.Approved or ReviewRunStatus.AwaitingMerge)
            return (ChangeWaitingOn.Merge, "Approved, waiting to merge");
        if (run.WaitingOn == ReviewWaitingOn.Humans)
            return (ChangeWaitingOn.Reviewer, "Waiting for a reviewer");
        return (ChangeWaitingOn.Nobody, null);
    }

    // ---- Send agent to fix ----

    /// <summary>
    /// Start "Send agent to fix" on a run's change. Refused (409) when a fix is already running, the run is finished, it is not a PR, or
    /// there is nothing to fix. A disputed finding is sent only when it is named. <paramref name="startedBy"/> is the person (or <c>auto-fix</c>), <paramref name="automatic"/> marks a
    /// repo rule's start and <paramref name="reason"/> says why (shown on the change).
    /// </summary>
    public async Task<SendToFixResultDto> SendToFixAsync(Guid runId, SendToFixRequest request, string startedBy, bool automatic, string? reason,
        CancellationToken ct)
    {
        var run = await RunAsync(runId, ct);
        var subject = run.Subject;
        if (subject.PrNumber is not int pr)
            throw new ConflictException("Only a pull request can be fixed by an agent: its branch is where the fix is pushed.", "change_fix_not_pr");
        if (ReviewRunActivityRule.IsTerminal(run.Status))
            throw new ConflictException($"The change is {run.Status.ToString().ToLowerInvariant()}; there is nothing to push to.", "change_fix_finished");

        var existing = (await FixDtosAsync(await store.FixesAsync(runId, ct), ct)).LastOrDefault();
        if (existing is { AgentTaskStatus: { } running } && Running.Contains(running))
            return new SendToFixResultDto(existing, AlreadyRunning: true) { Message = $"Already being fixed by {existing.AgentTaskTitle} ({running})." };

        var wanted = request.FindingIds is { Count: > 0 } ids ? ids.ToHashSet() : null;
        var findings = (await reviews.ListFindingsAsync(runId, null, ct)).Items
            .Where(f => wanted is null ? ToFix.Contains(f.Status) : wanted.Contains(f.Id) && (ToFix.Contains(f.Status) || f.Status == ReviewFindingStatus.Disputed))
            .OrderByDescending(f => f.Severity).ThenBy(f => f.FilePath).ThenBy(f => f.LineStart)
            .ToList();
        var failed = request.IncludeChecks ?? findings.Count == 0
            ? FailedChecks(await SignalsAsync(subject.Host, subject.Repo, pr, subject.BaseRef, subject.HeadRef, subject.HeadSha, ct))
            : [];
        if (findings.Count == 0 && failed.Count == 0)
            throw new ConflictException("Nothing to fix: no open findings and no failed checks on the head.", "change_fix_nothing");

        var link = await LinkAsync(subject.Host, subject.Repo, pr, subject.HeadRef, subject.Url, ct);
        var owner = automatic ? link?.OwnerLogin ?? subject.AuthorLogin : startedBy;
        var why = reason ?? (automatic ? "Repo rule" : $"Sent by {startedBy}");
        var fresh = link?.AgentTaskId is null;
        var brief = Brief(run, findings, failed, startedBy, automatic, why, request.Note, reviewSettings.Value.PublicBaseUrl, fresh);
        var title = $"Fix review findings on {subject.Repo}#{pr}";
        return await StartFixAsync(run, link, brief, title, owner, why, findings.Select(f => f.Id).ToList(), failed.ToList(), startedBy, automatic, ct);
    }

    /// <summary>
    /// GitHub #238: sends the building agent (or a fresh one in the project checkout) a brief of its own, such as screen comments, on
    /// the PR's branch. <paramref name="body"/> is what to change; the brief adds where the PR head is and how to push. Recorded as a
    /// fix with no findings, so the run page lists it with the others.
    /// </summary>
    public async Task<SendToFixResultDto> SendBriefAsync(Guid runId, string heading, string body, string title, string startedBy, string reason,
        CancellationToken ct)
    {
        var run = await RunAsync(runId, ct);
        var subject = run.Subject;
        if (subject.PrNumber is not int pr)
            throw new ConflictException("Only a pull request can be changed by an agent: its branch is where the change is pushed.", "change_fix_not_pr");
        if (ReviewRunActivityRule.IsTerminal(run.Status))
            throw new ConflictException($"The change is {run.Status.ToString().ToLowerInvariant()}; there is nothing to push to.", "change_fix_finished");
        var link = await LinkAsync(subject.Host, subject.Repo, pr, subject.HeadRef, subject.Url, ct);
        var text = new StringBuilder();
        text.AppendLine($"{heading}: {subject.Repo}#{pr} \"{subject.Title}\", branch {subject.HeadRef}. Started by {startedBy}.");
        text.AppendLine();
        AppendPushSteps(text, run, link?.AgentTaskId is null, "Make the changes below on the pull request's branch, then push:");
        text.AppendLine();
        text.Append(body.Trim()).AppendLine();
        return await StartFixAsync(run, link, text.ToString(), title, startedBy, reason, [], [], startedBy, false, ct);
    }

    /// <summary>
    /// GitHub #239: after merge there is no branch to push to, so a check that failed on a merged change goes to the building agent
    /// (or a fresh one in the project checkout) as a follow-up: start from the base branch, fix, and open a new pull request that
    /// names the merged one. Recorded as a fix on the merged change's run.
    /// </summary>
    public async Task<SendToFixResultDto> SendFollowUpAsync(Guid runId, string heading, string body, string title, string startedBy, string reason,
        string? mergeSha, CancellationToken ct)
    {
        var run = await RunAsync(runId, ct);
        var subject = run.Subject;
        if (subject.PrNumber is not int pr)
            throw new ConflictException("Only a pull request can be followed up by an agent.", "change_fix_not_pr");
        if (run.Status != ReviewRunStatus.Merged)
            throw new ConflictException("The change is not merged yet: Send agent to fix works on its branch instead.", "change_follow_up_not_merged");
        var link = await LinkAsync(subject.Host, subject.Repo, pr, subject.HeadRef, subject.Url, ct);
        var text = new StringBuilder();
        text.AppendLine($"{heading}: {subject.Repo}#{pr} \"{subject.Title}\" was merged{(mergeSha is { Length: > 0 } ? $" as {Short(mergeSha)}" : "")}. Started by {startedBy}.");
        text.AppendLine();
        text.AppendLine("The pull request is merged, so fix it in a follow-up:");
        text.AppendLine($"1. Start from the base branch: `git fetch origin {subject.BaseRef}` then `git switch -c fix/after-merge-{pr} FETCH_HEAD`.");
        text.AppendLine("2. Make the fix and run the tests that cover it.");
        text.AppendLine($"3. Commit, push the branch and open a pull request against {subject.BaseRef} whose description says it follows up #{pr}. Do not merge.");
        text.AppendLine("If the failure is not caused by this change, change nothing and say why in your reply.");
        text.AppendLine();
        text.Append(body.Trim()).AppendLine();
        return await StartFixAsync(run, link, text.ToString(), title, startedBy, reason, [], [], startedBy, false, ct);
    }

    private async Task<SendToFixResultDto> StartFixAsync(ReviewRunSummaryDto run, ChangeLink? link, string brief, string title, string owner, string why,
        List<Guid> findingIds, List<string> failed, string startedBy, bool automatic, CancellationToken ct)
    {
        var subject = run.Subject;
        var pr = subject.PrNumber!.Value;
        var runId = run.Id;
        // The fix works in exactly one tree, which becomes the caller's own (the inherit root): the building agent's directory, admitted
        // when that task was created, or the checkout of a project the operator added. A person's request carries no delegation token, so
        // without this the directory would also have to sit under Delegation:AllowedRoots. Nothing outside that tree is opened up.
        AgentTaskCreatedDto created;
        string mode;
        if (link?.AgentTaskId is Guid builtBy)
        {
            // The agent's directory, or the task's once the pool swept the agent (the follow-up then starts a fresh delegate there). A task
            // that ran in place is continued in place (Shared): left unset, a retired agent's follow-up would cut a fresh worktree off the
            // default base instead. A Worktree task keeps the default, which continues its committed branch.
            var target = await store.FollowUpAsync(builtBy, ct);
            var directory = target?.Directory ?? string.Empty;
            var caller = new AgentTaskService.Caller(null, null, directory, OwnerLogin: owner);
            created = await tasks.CreateAsync(new CreateAgentTaskRequest(brief, title, Role: AgentTaskRole.Code,
                Workspace: target is { Workspace: not WorkspaceMode.Worktree } ? WorkspaceMode.Shared : null, WorkingDirectory: directory,
                FollowUpOnTask: builtBy.ToString("D")), caller, ct);
            mode = ChangeFix.ModeResumed;
        }
        else
        {
            var repoPath = await store.LocalRepositoryPathAsync(subject.Repo, ct)
                ?? throw new ConflictException($"No agent built {subject.Repo}#{pr} and no project has a local checkout of {subject.Repo}; " +
                    "add the repository as a project so a fresh agent can work on the PR branch.", "change_fix_no_checkout");
            // The PR branch is usually not in the local checkout, so the worktree starts at the default base and the brief has the agent
            // reset it onto the fetched PR head before changing anything.
            var caller = new AgentTaskService.Caller(null, null, repoPath, OwnerLogin: owner);
            created = await tasks.CreateAsync(new CreateAgentTaskRequest(brief, title, Role: AgentTaskRole.Code, Workspace: WorkspaceMode.Worktree,
                WorkingDirectory: repoPath, Card: link?.CardId?.ToString("D")), caller, ct);
            mode = ChangeFix.ModeFresh;
        }

        var fix = new ChangeFix
        {
            Id = Guid.NewGuid(), RunId = runId, Repo = subject.Repo, PrNumber = pr, Round = run.Round, HeadSha = subject.HeadSha,
            FindingIds = findingIds, FailedChecks = failed, StartedBy = startedBy, Automatic = automatic,
            Reason = why.Length > 1000 ? why[..1000] : why, AgentTaskId = created.Id, Mode = mode, CreatedAt = Now,
        };
        await store.AddFixAsync(fix, ct);
        logger.LogInformation("Send agent to fix on {Repo}#{Pr} (run {RunId}): {Findings} findings, {Checks} failed checks, task {TaskId} ({Mode}), by {StartedBy}{Auto}",
            subject.Repo, pr, runId, findingIds.Count, failed.Count, created.Id, mode, startedBy, automatic ? " (automatic)" : "");
        var dto = (await FixDtosAsync([fix], ct)).Single();
        return new SendToFixResultDto(dto, AlreadyRunning: false);
    }

    /// <summary>Where the PR head is, how to push to it, and how the loop closes (a fresh worktree resets onto the fetched head).</summary>
    internal static void AppendPushSteps(StringBuilder text, ReviewRunSummaryDto run, bool fresh, string lead)
    {
        var subject = run.Subject;
        text.AppendLine(lead);
        text.AppendLine(fresh
            ? $"1. Start from the PR head: `git fetch origin {subject.HeadRef}` then `git reset --hard FETCH_HEAD` (this worktree is new; head {Short(subject.HeadSha)})."
            : $"1. Start from the PR head: `git fetch origin {subject.HeadRef}` and bring your branch up to `FETCH_HEAD` (fast-forward or rebase; head {Short(subject.HeadSha)}).");
        text.AppendLine("2. Make the changes and run the tests that cover them.");
        text.AppendLine($"3. Commit, then `git push origin HEAD:{subject.HeadRef}`. Do not open a new pull request and do not merge.");
        text.AppendLine("4. The pushed head starts the review's next round (fix-verify) and a new screens run. If something asked for is wrong, change nothing for it and say why in your reply.");
    }

    /// <summary>The agent's brief: what to fix, where to push, and how the loop closes.</summary>
    internal static string Brief(ReviewRunSummaryDto run, IReadOnlyList<ReviewFindingDto> findings, IReadOnlyList<string> failedChecks,
        string startedBy, bool automatic, string reason, string? note, string? publicBaseUrl, bool fresh)
    {
        var subject = run.Subject;
        var text = new StringBuilder();
        text.AppendLine($"Send agent to fix (GitHub #236): {subject.Repo}#{subject.PrNumber} \"{subject.Title}\", branch {subject.HeadRef}, review round {run.Round}.");
        text.AppendLine(automatic ? $"Started automatically: {reason}." : $"Started by {startedBy}.");
        if (!string.IsNullOrWhiteSpace(note))
            text.AppendLine($"Note from {startedBy}: {note.Trim()}");
        text.AppendLine();
        AppendPushSteps(text, run, fresh, "Fix what the review found and the failing checks listed below, on the pull request's branch, then push:");
        text.AppendLine("Reply with one line per finding: fixed (how) or not fixed (why).");
        if (findings.Count > 0)
        {
            text.AppendLine();
            text.AppendLine($"Open findings ({findings.Count}):");
            var n = 0;
            foreach (var f in findings.Take(MaxBriefFindings))
            {
                n++;
                var where = f.LineStart is int start ? $"{f.FilePath}:{start}{(f.LineEnd is int end && end != start ? $"-{end}" : "")}" : f.FilePath;
                text.AppendLine($"{n}. [{f.Severity}] {where}: {f.Title} (finding {f.Key})");
                var body = f.Body.Trim();
                if (body.Length > 0)
                    text.AppendLine("   " + (body.Length > MaxFindingBody ? body[..MaxFindingBody] + "..." : body).Replace("\n", "\n   "));
                if (!string.IsNullOrWhiteSpace(f.Suggestion))
                    text.AppendLine("   Suggested change:\n   " + f.Suggestion.Trim().Replace("\n", "\n   "));
            }
            if (findings.Count > MaxBriefFindings)
                text.AppendLine($"... and {findings.Count - MaxBriefFindings} more on the run page.");
        }

        if (failedChecks.Count > 0)
        {
            text.AppendLine();
            text.AppendLine($"Failed checks on the head: {string.Join(", ", failedChecks)}. Reproduce each locally (run the same build or test lane), fix the cause, and push.");
        }

        if (!string.IsNullOrWhiteSpace(publicBaseUrl))
            text.AppendLine().AppendLine($"Review run: {publicBaseUrl.TrimEnd('/')}/reviews/{run.Id:D}");
        return text.ToString();
    }

    private static string Short(string sha) => sha.Length > 12 ? sha[..12] : sha;

    // ---- automatic fixing ----

    /// <summary>
    /// One pass of the repo rule (<c>Review:Polling:Repos[].AutoFix</c>): for each run of a configured repo that is waiting for the
    /// author, start a fix for new findings at a configured severity (once per round) or for failed checks named in the rule (once
    /// per head). Returns how many fixes started.
    /// </summary>
    public async Task<int> RunAutoFixPassAsync(CancellationToken ct)
    {
        var started = 0;
        foreach (var repo in polling.CurrentValue.Repos.Where(r => r.AutoFix.Enabled && !string.IsNullOrWhiteSpace(r.Repo)))
        {
            var rule = repo.AutoFix;
            var severities = rule.Severities.Select(s => Enum.TryParse<ReviewSeverity>(s?.Trim(), true, out var v) ? v : (ReviewSeverity?)null)
                .OfType<ReviewSeverity>().ToHashSet();
            var runs = (await reviews.ListRunsAsync([ReviewRunStatus.AwaitingFixes, ReviewRunStatus.Approved, ReviewRunStatus.AwaitingMerge],
                repo.Repo.Trim(), null, null, null, activeOnly: true, ct)).Items;
            foreach (var run in runs)
            {
                try
                {
                    started += await AutoFixRunAsync(repo.Repo.Trim(), rule, severities, run, ct) ? 1 : 0;
                }
                catch (ConflictException ex)
                {
                    logger.LogDebug("Auto-fix skipped run {RunId}: {Message}", run.Id, ex.Message);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Auto-fix failed for run {RunId} on {Repo}", run.Id, repo.Repo);
                }
            }
        }

        return started;
    }

    private async Task<bool> AutoFixRunAsync(string repo, ReviewAutoFixSettings rule, HashSet<ReviewSeverity> severities, ReviewRunSummaryDto run,
        CancellationToken ct)
    {
        var subject = run.Subject;
        if (subject.PrNumber is not int pr)
            return false;
        if (rule.AgentChangesOnly)
        {
            var link = await LinkAsync(subject.Host, subject.Repo, pr, subject.HeadRef, subject.Url, ct);
            if (link is null || (link.AgentTaskId is null && link.CardId is null))
                return false;
        }

        if (severities.Count > 0 && run.Status == ReviewRunStatus.AwaitingFixes && run.OpenFindings > 0
            && !await store.AutomaticFixExistsAsync(run.Id, run.Round, null, ct))
        {
            var fresh = (await reviews.ListFindingsAsync(run.Id, null, ct)).Items
                .Where(f => ToFix.Contains(f.Status) && severities.Contains(f.Severity) && f.RoundRaised == run.Round)
                .ToList();
            if (fresh.Count > 0)
            {
                var levels = string.Join("/", fresh.Select(f => f.Severity).Distinct().OrderByDescending(s => s));
                var why = $"Repo rule Review:Polling:Repos[{repo}].AutoFix: {fresh.Count} new {levels} finding(s) in round {run.Round}";
                var result = await SendToFixAsync(run.Id, new SendToFixRequest(IncludeChecks: false), "auto-fix", automatic: true, why, ct);
                return !result.AlreadyRunning;
            }
        }

        var checkNames = rule.CheckNames.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
        if (checkNames.Count == 0 || await store.AutomaticFixExistsAsync(run.Id, null, subject.HeadSha, ct))
            return false;
        var failed = FailedChecks(await SignalsAsync(subject.Host, subject.Repo, pr, subject.BaseRef, subject.HeadRef, subject.HeadSha, ct))
            .Where(name => checkNames.Any(c => c == "*" || string.Equals(c, name, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (failed.Count == 0)
            return false;
        var reason = $"Repo rule Review:Polling:Repos[{repo}].AutoFix: check(s) {string.Join(", ", failed)} failed on {Short(subject.HeadSha)}";
        // FindingIds [Guid.Empty] matches no finding: this fix is for the checks the rule names, not for open findings.
        var fix = await SendToFixAsync(run.Id, new SendToFixRequest(FindingIds: [Guid.Empty], IncludeChecks: true), "auto-fix", automatic: true, reason, ct);
        return !fix.AlreadyRunning;
    }

    // ---- helpers ----

    /// <summary>The run's summary (the run page polls its change, so not the full detail); 404 when the viewer cannot read it.</summary>
    private async Task<ReviewRunSummaryDto> RunAsync(Guid runId, CancellationToken ct) =>
        (await reviews.RunSummariesAsync([runId], ct)).SingleOrDefault() ?? throw new NotFoundException("Review run", runId);

    private async Task<CodeHostPullRequestSignals?> SignalsAsync(ReviewHost host, string repo, int? pr, string baseRef, string headRef, string headSha,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(headSha))
            return null;
        var key = (repo, headSha);
        if (SignalCache.TryGetValue(key, out var cached) && Now - cached.At < SignalTtl)
            return cached.Signals;
        CodeHostPullRequestSignals? signals = null;
        try
        {
            var binding = router.Resolve(host, repo, pr, baseRef, headRef);
            signals = await binding.Host.GetPullRequestSignalsAsync(binding.Target, headSha, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Check runs for {Repo}@{Sha} could not be read", repo, headSha);
        }

        if (SignalCache.Count > 2000)
            SignalCache.Clear();
        SignalCache[key] = (Now, signals);
        return signals;
    }

    internal static List<string> FailedChecks(CodeHostPullRequestSignals? signals) =>
        signals?.CheckRuns
            .Where(c => c.Conclusion is "failure" or "timed_out" or "cancelled" or "action_required" or "startup_failure")
            .Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];

    private async Task<ChangeBuiltByDto?> BuiltByAsync(ChangeLink? link, CancellationToken ct)
    {
        if (link is null || (link.AgentTaskId is null && link.CardId is null && link.OwnerLogin is null))
            return null;
        var taskInfo = link.AgentTaskId is Guid t ? (await store.TasksAsync([t], ct)).GetValueOrDefault(t) : default;
        var cardId = link.CardId ?? (taskInfo.Title is null ? null : taskInfo.CardId);
        var card = cardId is Guid c ? (await store.CardsAsync([c], ct)).GetValueOrDefault(c) : default;
        return new ChangeBuiltByDto(link.AgentTaskId, taskInfo.Title, taskInfo.Title is null ? null : taskInfo.Status, cardId, card.Identifier, card.Title,
            card.Identifier is null ? null : card.BoardId, link.OwnerLogin, link.Source);
    }

    private async Task<List<ChangeFixDto>> FixDtosAsync(IReadOnlyCollection<ChangeFix> fixes, CancellationToken ct)
    {
        var taskInfo = await store.TasksAsync(fixes.Select(f => f.AgentTaskId).OfType<Guid>().Distinct().ToList(), ct);
        return fixes.OrderBy(f => f.CreatedAt).Select(f =>
        {
            var known = f.AgentTaskId is Guid id && taskInfo.TryGetValue(id, out var info) ? info : default;
            return new ChangeFixDto(f.Id, f.RunId, f.Round, f.HeadSha, f.FindingIds, f.FailedChecks, f.StartedBy, f.Automatic, f.Reason, f.AgentTaskId,
                known.Title, known.Title is null ? null : known.Status, f.Mode, f.CreatedAt);
        }).ToList();
    }
}
