using System.Globalization;
using System.Text;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Composes the two pieces of text that make delegation work: the CONTRACT handed to a delegate
/// (what to do, and how to report), and the NOTE the parent receives when it finishes.
///
/// Pure and static — every rule here is a behaviour worth pinning, and none of it needs a database.
/// </summary>
public static class DelegationReportFormatter
{
    /// <summary>Marker the reply sink matches on. Prompt-TEXT matching would misroute a human's turn.</summary>
    public static string TaskMarker(Guid taskId) => $"[antiphon-task:{Short(taskId)}]";

    public static string Short(Guid id) => DelegationReportIdentity.Short(id);

    /// <summary>
    /// Closing line of a finished report (CARD-0159). Distinct from <see cref="TaskMarker"/>: that
    /// one correlates the PROMPT and is scrubbed from bodies typed into other sessions; this one
    /// is read from <c>AssistantText</c> — the transcript, not the pty — so CARD-0027 clipping
    /// cannot eat it.
    /// </summary>
    public static string ReportToken(Guid taskId, string verdict) =>
        $"[antiphon-report:{Short(taskId)} {verdict.Trim().ToLowerInvariant()}]";

    public static string ReportToken(string shortId, string verdict) =>
        $"[antiphon-report:{shortId} {verdict.Trim().ToLowerInvariant()}]";

    /// <summary>The 8-char id inside a <c>[antiphon-task:…]</c> marker, or null when none is present.</summary>
    public static string? TryReadTaskMarkerId(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        const string prefix = "[antiphon-task:";
        var start = text.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0)
            return null;
        start += prefix.Length;
        if (start + 8 > text.Length || text[start + 8] != ']')
            return null;
        return text.Substring(start, 8);
    }

    /// <summary>
    /// Reads the closing verdict line <c>[antiphon-report:&lt;id&gt; done|blocked|failed]</c> from
    /// the last non-empty line of <paramref name="text"/>. A token naming a DIFFERENT task id is
    /// not a verdict (a sub-orchestrator quoting its own delegate). On a match,
    /// <paramref name="body"/> is the text with that line stripped.
    /// </summary>
    /// <summary>
    /// True when <paramref name="text"/> carries this task's closing report token (CARD-0288).
    /// Identity, not a prose heuristic: the row must mention this task's prefix AND the last
    /// non-empty line must be a valid verdict for it.
    /// </summary>
    public static bool TryFindReportToken(Guid taskId, string? text, out string verdict)
    {
        verdict = string.Empty;
        if (string.IsNullOrEmpty(text))
            return false;
        if (text.IndexOf($"[antiphon-report:{Short(taskId)}", StringComparison.OrdinalIgnoreCase) < 0)
            return false;
        return TryReadReportVerdict(taskId, text, out verdict, out _);
    }

    public static bool TryReadReportVerdict(
        Guid taskId, string? text, out string verdict, out string body)
    {
        verdict = string.Empty;
        body = text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var normalized = text.ReplaceLineEndings("\n");
        var lines = normalized.Split('\n');
        var last = -1;
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            if (lines[i].Trim().Length > 0)
            {
                last = i;
                break;
            }
        }
        if (last < 0)
            return false;

        var line = lines[last].Trim();
        const string prefix = "[antiphon-report:";
        if (!line.StartsWith(prefix, StringComparison.Ordinal)
            || !line.EndsWith(']')
            || line.Length < prefix.Length + 8 + 3)
        {
            return false;
        }

        var inner = line[prefix.Length..^1];
        var space = inner.IndexOf(' ');
        if (space != 8)
            return false;

        var id = inner[..8];
        if (!id.Equals(Short(taskId), StringComparison.OrdinalIgnoreCase))
            return false;

        var word = inner[(space + 1)..].Trim();
        if (!word.Equals("done", StringComparison.OrdinalIgnoreCase)
            && !word.Equals("blocked", StringComparison.OrdinalIgnoreCase)
            && !word.Equals("failed", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        verdict = word.ToLowerInvariant();
        var kept = new StringBuilder();
        for (var i = 0; i < last; i++)
        {
            if (kept.Length > 0)
                kept.Append('\n');
            kept.Append(lines[i]);
        }
        body = kept.ToString().TrimEnd();
        return true;
    }

    /// <summary>
    /// Folded into the marked brief when a reuse lands on a kind that does not implement a typed
    /// <c>/compact</c> as housekeeping (CARD-0117). Marked, correlated, costs no extra turn.
    /// </summary>
    internal const string UnrelatedWorkRefocusLine =
        "This session previously worked on UNRELATED work — ignore that context; everything you need is in this brief.";

    internal const string SharedWriteCommitLine =
        "When finished: git add the files you changed, commit with the real outcome in the message, and push, before your final report.";

    internal const string DoNotCommitLine =
        "Do NOT commit or push. Leave your changes in the working tree for the caller to review, and name every file you changed in your report.";

    /// <summary>
    /// CARD-2583 D-2: the one publication contract of a land resolver child
    /// (<see cref="AgentTaskService.IsLandResolverChild"/>), whose goal ends with its own push step.
    /// </summary>
    internal const string LandResolverPublishLine =
        "This is a land conflict-resolution seat. When your goal's steps succeed, commit the resolution and push it exactly "
        + "as the goal's push step names; a staged or uncommitted resolution is not done. If you cannot commit and push it, "
        + "report blocked or failed with the reason, never done.";

    /// <summary>
    /// CARD-2619 D-1/D-2: a land resolver child's goal push step overrides git-common's generic branch rules. Emitted
    /// only beside <see cref="LandResolverPublishLine"/>, so no other task shape is told it may widen those rules.
    /// </summary>
    internal const string LandResolverGitOverrideLine =
        "For this task only, the goal's branch and push steps override the generic git rules in delegate-basics and git-common: "
        + "start the branch the goal names, rebase when it says rebase, and push exactly the ref and lease it names "
        + "(a plain fast-forward of the target, or --force-with-lease on the owner branch), although those rules say use only "
        + "the assigned branch, push HEAD:refs/heads/<branch>, never create branches, never rebase or force-push, and do not "
        + "push under CommitOnSettle Never. This override comes from the server, not a stage rule. Every other git-common rule "
        + "still applies, and you never force-push the target.";

    internal static bool RequiresMergePreflight(AgentTask task) =>
        task.Role == AgentTaskRole.Merge && task.Workspace != WorkspaceMode.ReadOnly && task.SourceLandingOperationId is null;

    /// <summary>
    /// The full brief: marker, metadata, the caller's goal verbatim, then the reporting contract.
    /// Composed SERVER-SIDE so a calling agent cannot forget it and every delegate gets the same one.
    /// </summary>
    /// <param name="replyInlineMaxChars">
    /// The report ceiling QUOTED TO THE DELEGATE, which must be the one its report will actually be
    /// measured against — that depends on the pseudoconsole serving the pty (CARD-0037), so the
    /// caller passes the resolved value. Null keeps <see cref="DelegationSettings.ReplyInlineMaxChars"/>,
    /// the conservative inbox-conhost number.
    /// </param>
    /// <param name="refocus">
    /// When true, a one-line "ignore the previous unrelated work" note is inserted right after the
    /// marker header (CARD-0117 D2). Used for pool reuse onto a kind whose <c>RefocusCompact</c>
    /// axis is not Supported — never a second unmarked prompt, never in
    /// <see cref="BuildBriefPointer"/> (the pointer stays one transport chunk; the spill file is
    /// built from this method, so the line rides along for free).
    /// </param>
    public static string BuildBrief(
        AgentTask task, DelegationSettings settings, int? replyInlineMaxChars = null, bool refocus = false,
        string? parkedSourceSha = null, string? parkedFullRef = null, Guid? parkedTranscriptSessionId = null)
    {
        var sb = new StringBuilder();
        sb.Append(TaskMarker(task.Id))
          .Append(" role=").Append(task.Role)
          .Append(" tier=").Append(task.ModelLevel)
          .Append(" workspace=").Append(task.Workspace);
        if (!string.IsNullOrWhiteSpace(task.Scope))
            sb.Append(" areas=").Append(task.Scope);
        sb.AppendLine().AppendLine();

        if (refocus)
            sb.AppendLine(UnrelatedWorkRefocusLine).AppendLine();

        sb.AppendLine(task.Goal.Trim()).AppendLine();
        if (task.SourceLandingOperationId is Guid operationId)
        {
            sb.AppendLine($"SourceLanding: {operationId:D}; immutable landed commit: {task.SourceLandingSha}.");
            sb.AppendLine("This is a verification-only snapshot: never commit, push, land, deploy, or repair its source. Use local inherited execution only; no external executor with snapshot access.");
            sb.AppendLine("Keep MSBUILDDISABLENODEREUSE=1 and UseSharedCompilation=false. Await every command; restore source and index before settlement. Process custody comes only from the runner.");
            if (task.VerificationCreationJson is not null)
            {
                var creation = System.Text.Json.JsonSerializer.Deserialize<global::Antiphon.SessionRunner.Contracts.VerificationCreationCoordinates>(task.VerificationCreationJson)!;
                sb.AppendLine($"Persistent evidence root: {Path.Combine(creation.CommonGitDirectory, "antiphon", "verification", operationId.ToString("N"), task.Id.ToString("N"))}");
                sb.AppendLine($"Creation identity: {creation.CreationId:D}. Write restoration.json there using the verification restoration contract in docs/testing-and-build.md.");
            }
            sb.AppendLine();
        }

        if (task.RepairSourceTaskId is Guid repairOwnerId)
        {
            var baseline = TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson);
            sb.AppendLine($"Repair owner: {repairOwnerId:D} ({Short(repairOwnerId)}).");
            if (baseline?.RepairSource is { } repair)
            {
                sb.AppendLine($"Source full ref: {repair.FullRef}.");
                sb.AppendLine($"Source baseline SHA: {repair.LocalSha}.");
            }
            if (!string.IsNullOrWhiteSpace(task.WorktreePath))
                sb.AppendLine($"Assigned checkout: {task.WorktreePath}.");
            if (!string.IsNullOrWhiteSpace(task.WorktreeBranch))
                sb.AppendLine($"Assigned branch: {task.WorktreeBranch}.");
            sb.AppendLine(task.MergeTargetRef is { } target
                ? $"integration: requested into {target}"
                : "integration: not requested");
            sb.AppendLine();
        }

        // CARD-1610 S4a: only a declared ceiling adds a line, so default briefs stay byte-identical.
        if (task.RequestedCeilingMinutes is { } declaredCeiling)
            sb.AppendLine($"Declared ceiling: {declaredCeiling} minutes (reason: {task.RequestedCeilingReason}). "
                + "At it the task is held Working for a decision; nothing is killed.").AppendLine();

        var mayLand = task.MayPushMaster == true;
        var runnerBranch = RemoteWorkspaceService.IsEligible(task) && task.CommitOnSettle != CommitOnSettlePolicy.Never
            && !string.IsNullOrWhiteSpace(task.RemoteWorktreePath)
            && !string.IsNullOrWhiteSpace(task.WorktreeBranch);
        const string masterClaim = "If you pushed master, put the pushed master SHA into this line instead; send only one line.";
        if (runnerBranch)
        {
            sb.AppendLine(task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
                ? $"Assigned checkout: runner mirror {task.RemoteWorktreePath}; desktop source is ref-only on {task.WorktreeBranch}."
                : $"Assigned checkout: runner mirror {task.RemoteWorktreePath}; desktop checkout {task.WorktreePath}.");
            sb.AppendLine($"Assigned branch: {task.WorktreeBranch}.");
            sb.AppendLine("--- runner branch contract ---");
            sb.AppendLine(task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
                ? $"You work in the runner mirror {task.RemoteWorktreePath} on branch {task.WorktreeBranch}; no desktop checkout exists."
                : $"You work in the runner mirror {task.RemoteWorktreePath} on branch {task.WorktreeBranch}; "
                    + $"the desktop checkout {task.WorktreePath} is not reachable from here.");
            sb.AppendLine((mayLand ? "Commit each slice on this branch and push with "
                : "Commit on this branch only and push after every slice with ")
                + $"`git push origin HEAD:refs/heads/{task.WorktreeBranch}`.");
            // Self-contained: a recovered session may predate git-common (CARD-1213 review dd8ce0cf F1).
            sb.AppendLine($"The branch is fast-forward-only from {task.WorktreeBaseSha}: never rebase, amend or reset "
                + (mayLand ? "a pushed commit, and never force-push "
                    : "a pushed commit, and never force-push; landing rebases onto the target itself ")
                + "(git-common, when your instructions carry it, has the remaining git rules).");
            sb.AppendLine("If your brief asks you to rebase this branch, report blocked and say so.");
            sb.AppendLine($"Before your final message run `git ls-remote origin refs/heads/{task.WorktreeBranch}` "
                + $"and include the line `[antiphon-progress:{task.Id:D} commit=<that sha>]`.");
            if (mayLand) sb.AppendLine(masterClaim);
            sb.AppendLine("Work left unpushed is invisible to the caller and is destroyed when the mirror is retired.").AppendLine();
        }

        // CARD-2140 S3b-1 (c): a desktop slot is reused once this task is released, and its work reaches follow-ups and
        // land only through origin, so the task pushes before it reports.
        if (WindowsSlotCheckout.IsDirectSlot(task) && task.CommitOnSettle != CommitOnSettlePolicy.Never
            && !string.IsNullOrWhiteSpace(task.WorktreeBranch))
        {
            sb.AppendLine($"Assigned checkout: desktop workspace slot {task.WorktreePath}.");
            sb.AppendLine($"Assigned branch: {task.WorktreeBranch}.");
            sb.AppendLine("--- desktop slot branch contract ---");
            sb.AppendLine($"You work in the desktop workspace slot {task.WorktreePath} on branch {task.WorktreeBranch}. "
                + "Another task reuses this slot after yours is released.");
            sb.AppendLine((mayLand ? "Commit your work on this branch and push it before you report, with "
                : "Commit on this branch only and push it before you report, with ")
                + $"`git push origin HEAD:refs/heads/{task.WorktreeBranch}`.");
            sb.AppendLine("Work left unpushed keeps the slot's directory out of use until an operator releases it, "
                + "and follow-ups and land never see it.").AppendLine();
        }

        if (RemoteWorkspaceService.BindsCheckpointWorktree(task))
        {
            if (task.CommitOnSettle == CommitOnSettlePolicy.Never)
                sb.AppendLine($"Assigned checkout: runner mirror {task.RemoteWorktreePath}.");
            sb.AppendLine("Run checkpoints only in the assigned checkout. Scratch in ignored .antiphon/<name>/ is for files only. "
                + "Keep out of tracked .antiphon/review/. "
                + (mayLand ? "Only the detached landing checkout may also be built. Use build-slot there."
                    : "Never build a second checkout here or in temp. "
                        + "For another base inspect Git objects read-only or request a separate verification task.")).AppendLine();
        }

        if (mayLand)
        {
            sb.AppendLine(InstructionFragments.MasterLanding)
                .AppendLine("If the push is refused, repeat fetch, rebase and push, at most three times, then report blocked. "
                    + "Remove the landing checkout afterwards.").AppendLine();
            if (!runnerBranch)
                sb.AppendLine($"Report your task branch tip with `[antiphon-progress:{task.Id:D} commit=<full-40-or-64-hex-sha>]`.")
                    .AppendLine(masterClaim).AppendLine();
        }

        if (task.WorktreeBaseSource == WorktreeBaseSource.CardCurrent
            && task.WorktreeBaseTaskId is Guid sourceTaskId)
        {
            sb.AppendLine($"Worktree source: task {Short(sourceTaskId)} on {task.WorktreeBaseBranch} "
                + $"at {task.WorktreeBaseSha}; this task has its own branch. "
                + (mayLand ? "Landing target: master." : $"Landing target: {task.MergeTargetRef ?? "master"} (explicit land).")).AppendLine();
        }

        if (BuildHandoff(task) is { } handoff)
            sb.AppendLine(handoff).AppendLine();

        if (!string.IsNullOrWhiteSpace(parkedSourceSha) && !string.IsNullOrWhiteSpace(parkedFullRef))
        {
            sb.Append("Parked source SHA: ").Append(parkedSourceSha)
                .Append("; full ref: ").Append(parkedFullRef).AppendLine(".");
            sb.AppendLine(FullReportPointer(task, task.ResultFilePath));
            if (parkedTranscriptSessionId is Guid transcriptSession)
                sb.Append("Prior transcript: GET /api/sessions/").Append(transcriptSession)
                    .AppendLine("/transcript?since=0");
        }

        if (task.ReleasedSeatAnswerId is not null && task.ReleasedSeatAnswerTargetAttempt == task.Attempt
            && task.ReleasedSeatAnswer is { } answer)
        {
            sb.AppendLine("The previous seat was released; this answer continues the task in a new attempt.");
            sb.AppendLine($"Accepted answer: {task.ReleasedSeatAnswerId:D}; target attempt: {task.Attempt}.");
            sb.AppendLine($"Source release: {task.ReleasedSeatAnswerReleaseId:D}; question: {task.ReleasedSeatAnswerRoundId:D}.");
            sb.AppendLine("--- accepted answer ---");
            sb.AppendLine(answer).AppendLine();
        }

        if (VerificationProfileBlock(task) is { } profile)
            sb.AppendLine(profile).AppendLine();

        if (RequiresMergePreflight(task))
            sb.AppendLine("In the Antiphon repository only, run `scripts/antiphon qualification-invariant-preflight --merge --expected-source-sha <full-HEAD>` "
                + "once on the final committed tree before publication, after index regeneration. "
                + "Verify all seven cases in TestLaneCategoryGuardTests, TestFixtureCleanupGuardTests, DerivedImpactIndexInvariantTests "
                + "and PlanCheckpointClassSelectionGuardTests (Plan_checkpoint_rows_select_declared_test_classes_or_are_retired) "
                + "at that SHA per docs/orchestration-loop.md (Merge verification is short). Stop on a new failure or missing proof. "
                + "A changed candidate needs fresh proof. Follow the existing push restrictions.").AppendLine();

        // CARD-0644 D-9. Only an explicit Shared task is told to commit. A Worktree task keeps the
        // separate landing contract and is not instructed to commit and push when it finishes.
        if (task.SourceLandingOperationId is not null)
            sb.AppendLine("Before reporting blocked, retain the snapshot and follow its restoration and custody protocol; do not commit or push.").AppendLine();
        else if (task.Workspace == WorkspaceMode.ReadOnly)
            sb.AppendLine("Do NOT modify any files. This is a read-only task — report findings only.").AppendLine();
        else if (task.Workspace == WorkspaceMode.Shared && task.Role == AgentTaskRole.Commit
            && task.ParentTaskId is not null && task.CommitOnSettle == CommitOnSettlePolicy.Never)
            sb.AppendLine("Automatic commit-on-settle is disabled for this child to prevent recursion. "
                + "You are explicitly authorized to commit the assigned paths through scripts/antiphon task-commit. "
                + "Do NOT push. Report a gate refusal verbatim.").AppendLine();
        else if (task.Workspace == WorkspaceMode.Shared && task.Role == AgentTaskRole.Merge)
            sb.AppendLine("This is a conflict-resolution seat. Follow the push instructions in the goal for its named branch and remote lease. Never push a landing target by hand when the server owns its Land operation.").AppendLine();
        else if (AgentTaskService.IsLandResolverChild(task))
        {
            sb.AppendLine(LandResolverPublishLine).AppendLine();
            sb.AppendLine(LandResolverGitOverrideLine).AppendLine();
        }
        else if (task.CommitOnSettle == CommitOnSettlePolicy.Never)
            sb.AppendLine(DoNotCommitLine).AppendLine();
        else if (task.Workspace == WorkspaceMode.Shared
            && task.Role is AgentTaskRole.Plan or AgentTaskRole.Docs or AgentTaskRole.Code)
        {
            sb.AppendLine(SharedWriteCommitLine).AppendLine();
        }

        if (task.SourceLandingOperationId is null && task.Workspace != WorkspaceMode.ReadOnly
            && task.CommitOnSettle != CommitOnSettlePolicy.Never
            && task.Role is AgentTaskRole.Plan or AgentTaskRole.Docs or AgentTaskRole.Code)
            sb.AppendLine("Before reporting blocked, commit all assigned source changes, including non-ignored untracked files, in a truthful WIP commit and push the explicitly authorized task ref. "
                + "Keep generated ignored evidence ignored. If ownership, publication authority, or the commit gate is uncertain, report that publication hold; never push a shared target without authorization. "
                + "Parking will not autosave your changes or launch a Commit delegate.").AppendLine();

        var inlineMax = replyInlineMaxChars ?? settings.ReplyInlineMaxChars;
        if (!string.IsNullOrWhiteSpace(task.StandingAuthority))
            sb.AppendLine(BlockedNote.StandingAuthorityBlock(task.StandingAuthority.Trim())).AppendLine();
        // CARD-0302 / CARD-0352: specialist briefs must not offer `blocked` as this seat's
        // status. The generic done|blocked|failed paragraph is the wrong vocabulary.
        sb.Append(task.Role switch
        {
            AgentTaskRole.Check => CheckReportingContract(task.Id, inlineMax),
            AgentTaskRole.Distill => DistillReportingContract(task.Id, inlineMax),
            AgentTaskRole.Diagnose => DiagnoseReportingContract(task.Id, inlineMax),
            _ => ReportingContract(task.Id, task.Kind, inlineMax, task.Role, task.Stage, mayLand),
        });
        return sb.ToString().ReplaceLineEndings("\n");
    }

    public const string VerificationProfileHeading = "--- verification profile ---";

    /// <summary>
    /// CARD-0544 D-8. The commissioned ordinary-verification profile, rendered into every brief —
    /// fresh, warm/refocus and spilled — because a warm agent keeps its launch-time bundle. It
    /// defers to nothing in the bundles: the task profile is the authority for this task's scope.
    /// Null for historical and non-Code/Review tasks.
    /// </summary>
    internal static string? VerificationProfileBlock(AgentTask task)
    {
        if (task.VerificationProfileVersion is not int version || task.VerificationRound is not { } round)
            return null;
        var sb = new StringBuilder();
        sb.AppendLine(VerificationProfileHeading);
        if (round == VerificationRound.Final)
        {
            sb.AppendLine($"round: Final (profile v{version})");
            sb.AppendLine("ordinary scope: the plan's closed checkpoint rows, the touched and named classes, the batched guards (policy sweep, mechanical contract, TaskPlatformGuidanceTests, layering rows), evidence-diff, merge-tree, and the red/green plus mutant evidence; every ordinary V-n/R-n and required manual acceptance in the plan. The whole Unit lane is owned by the nightly backstop and the rc qualification run, not by per-task Final; a failure there gets a Debug task under the rc run-group repair loop.");
            if (task.Role == AgentTaskRole.Review)
                sb.AppendLine("independence: rerun that complete scope yourself, including every row an earlier Interim round deferred; an Interim pass never discharges it.");
            sb.AppendLine("final-review: none pending from this task");
        }
        else
        {
            var admission = VerificationAdmission.TryRead(task.VerificationAdmissionJson);
            sb.AppendLine($"round: Interim (profile v{version}); this round can never approve a land");
            sb.AppendLine($"subject (original landing owner): {task.VerificationSubjectTaskId:D}");
            sb.AppendLine($"baseline outcome: {task.VerificationBaselineOutcomeId:D} at reviewed SHA {admission?.BaselineReviewedSha ?? "unknown"}");
            if (admission?.Selection is { } selection)
                sb.AppendLine($"selection: {selection.ArtifactPath}@{selection.ArtifactCommitSha} section \"{selection.Section}\"");
            sb.AppendLine("ordinary scope: cumulative new/changed cases since the baseline (earlier repair cases included) + tests for every unresolved finding + the named adjacent smoke in the selection + required targeted manual checks. Build, fresh nonzero execution evidence and investigation of any new red still apply.");
            sb.AppendLine("reporting: list executed IDs and counts separately from deferred-to-final IDs/classes; never mark deferred ordinary work passed.");
            sb.AppendLine("final-review: PENDING - a Final Review of the original owner must rerun the full ordinary scope before land.");
        }
        if (task.Role == AgentTaskRole.Review)
            sb.AppendLine($"review evidence: add `{ReviewEvidence.ScopeKey}: Full|Interim|None` once; Full only when the complete required selection actually executed. The commissioned round caps it.");
        sb.Append("PCs: every PC stays pending for method-scoped SourceLanding Mutation; neither this round nor nightly green discharges one.");
        return sb.ToString();
    }

    /// <summary>
    /// What the previous attempt found, carried into this one. Without it an escalation just pays a
    /// higher tier to rediscover the same dead end — which is the whole failure mode escalation is
    /// supposed to fix. Null on a first attempt, or when the last one left nothing to hand over.
    /// </summary>
    internal static string? BuildHandoff(AgentTask task)
    {
        if (task.Attempt <= 1)
            return null;

        var carried = !string.IsNullOrWhiteSpace(task.Result) ? task.Result!.Trim()
            : !string.IsNullOrWhiteSpace(task.FailureReason) ? task.FailureReason!.Trim()
            : null;
        if (carried is null)
            return null;

        // Enough to orient the next attempt; the full text stays on the task row either way.
        const int max = 4_000;
        if (carried.Length > max)
            carried = carried[..max] + $"\n[... clipped — full text: /api/agent-tasks/{task.Id} ...]";

        var tier = task.EscalatedFrom is { } from
            ? $"at {ModelLevelAliases.For(task.AgentKind, from)}, "
                + $"escalated to {ModelLevelAliases.For(task.AgentKind, task.ModelLevel)}"
            : $"at {ModelLevelAliases.For(task.AgentKind, task.ModelLevel)}";

        return $"""
            --- previous attempt ---
            Attempt {task.Attempt - 1} ran {tier} and did not settle this. Do not start cold — this is
            what it reported:

            {carried}
            """;
    }

    /// <summary>
    /// CARD-0146 S2. The <c>--- next stage ---</c> block spec. Interpolated into
    /// <see cref="ReportingContract"/> only when <see cref="AgentTaskRoles.IsStage"/>;
    /// pinned at ≤ 700 characters.
    /// </summary>
    public static string ProgressClaimContract(Guid taskId) =>
        $"""
        To claim alternate-source or remote-only progress, include this exact line before the `--- next stage ---` block:
        `[antiphon-progress:{taskId:D} commit=<full-40-or-64-hex-sha>]`
        Direct commits on this task's own worktree still count without it. Conflicting or malformed claims confer no credit.
        """;

    public const string StageHandoffContract = """
        Close with this block immediately above the report token (required for this stage role; a missing block still settles as next=unmarked):

        --- next stage ---
        next: <investigate|plan|test-design|code|mutation|review|land|decide|none>
        handoff: <one physical line, at most 400 characters — the sentence the next brief is built from>
        artifact: <optional repo-relative docs/**/*.md path>

        Aliases: design→plan, build|execute→code, verify→review, merge|cleanup→land, testdesign|test design→test-design. next: decide means the artifact exists under stated defaults; use blocked + asks: when you cannot produce it without an answer.
        """;

    /// <summary>
    /// CARD-1472 D-1. Appended to every Reply that reopens a Blocked task. The reopened turn is a
    /// new model turn whose completion settles the task again, so the child is told in the same
    /// message that only a complete final report with the exact task-specific closing line
    /// counts: an acknowledgement or the bare token is not a report and cannot replace the one
    /// the harness retained. "Accepted, stop" is still a model turn, not a server-side acceptance.
    /// </summary>
    public static string BlockedReplyContract(Guid taskId, OrchestrationStage? stage) =>
        $"""
        --- how to report back ---
        This reply reopens task {Short(taskId)}. When this turn completes, send your COMPLETE final report
        again: the outcome, the files, the counts and the `--- next stage ---` block, exactly as the
        original contract asked, even if you are only acknowledging or nothing changed. An acknowledgement,
        a summary of the earlier report, or the closing line alone is not a report: the harness keeps the
        report it already has and cannot settle this task on a bare token.
        {(stage is { } s ? FindingContract(taskId, s) + "\n" : string.Empty)}End your final message with one line, on its own: `{ReportToken(taskId, "done")}` if the work
        is complete, `{ReportToken(taskId, "blocked")}` if you need a decision or an answer to continue,
        `{ReportToken(taskId, "failed")}` if you could not do it. Nothing after it.
        """.ReplaceLineEndings("\n");

    /// <summary>
    /// CARD-0272. The self-report finding line for an <see cref="OrchestrationStage"/> pass.
    /// Distinct from <see cref="StageHandoffContract"/> (CARD-0146 pipeline next-stage).
    /// </summary>
    public static string FindingContract(Guid taskId, OrchestrationStage stage) =>
        $"""
        This task is a **{stage}** pass. On the line before the report marker, write
        `{FindingToken(taskId, "found")} <one line: what you found or changed>` if you found a defect,
        resolved a conflict, or changed a file because of what this pass found; write
        `{FindingToken(taskId, "clean")}` if it ran clean. Running tests or reading code is not a
        finding; a change you had to make is.
        """.ReplaceLineEndings("\n");

    public static string FindingToken(Guid taskId, string verdict) =>
        $"[antiphon-finding:{Short(taskId)} {verdict.Trim().ToLowerInvariant()}]";

    /// <summary>
    /// CARD-1486. Empty text or only this task's finding/progress closing lines adds no report
    /// body. A finding's inline detail is still a closing line; another task's marker is not.
    /// </summary>
    public static bool IsClosingLinesOnly(Guid taskId, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return true;

        foreach (var raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || TryReadFindingLine(taskId, line, out _, out _))
                continue;
            if (TaskCompletionProgressService.ParseClaim(taskId, line).Sha is not null)
                continue;
            return false;
        }
        return true;
    }

    /// <summary>
    /// Reads <c>[antiphon-finding:&lt;id&gt; found|clean]</c> from anywhere in the last 20 lines
    /// (CARD-0272). A token naming a different task is ignored. When both markers are present,
    /// the last one in that window wins. False means Unreported — never a guess.
    /// </summary>
    public static bool TryReadFindingLine(
        Guid taskId, string? text, out StageOutcomeKind outcome, out string detail)
    {
        outcome = StageOutcomeKind.Unreported;
        detail = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var prefix = $"[antiphon-finding:{Short(taskId)} ";
        var normalized = text.ReplaceLineEndings("\n");
        var lines = normalized.Split('\n');
        var start = Math.Max(0, lines.Length - 20);
        for (var i = lines.Length - 1; i >= start; i--)
        {
            var line = lines[i].Trim();
            if (line.Length == 0)
                continue;
            if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var rest = line[prefix.Length..];
            var close = rest.IndexOf(']');
            if (close < 0)
                continue;

            var word = rest[..close].Trim();
            var tail = rest[(close + 1)..].Trim();
            if (word.Equals("found", StringComparison.OrdinalIgnoreCase))
            {
                outcome = StageOutcomeKind.Found;
                detail = tail;
                return true;
            }

            if (word.Equals("clean", StringComparison.OrdinalIgnoreCase))
            {
                outcome = StageOutcomeKind.Clean;
                detail = tail;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// How to report back. The delegate's final message IS the report, so this is the highest-leverage
    /// text in the system — and the spill rule is the primary size mechanism, because the delegate is
    /// the only party that knows which 20 000 characters mattered.
    ///
    /// It CLOSES with the task marker, which is also the brief's opening token. That repetition is
    /// load-bearing, not tidiness: correlation reads the marker out of the delivered prompt, so a
    /// single copy at the head makes settlement depend on the head surviving the pty — and it does
    /// not always. Aligning what was queued against what four delegates actually recorded
    /// (2026-08-11) put the cut at byte 1024n-2 with only the FINAL chunk surviving: a 1 420-char
    /// brief arrived as its last 380 characters, marker gone. Those tasks then ran to completion and
    /// sat Dispatched forever, because every turn-end failed the marker gate. The tail survived in
    /// all seven deliveries measured across both mangling shapes, so a marker at each end
    /// correlates whichever fragment lands.
    /// </summary>
    public static string ReportingContract(
        Guid taskId, AgentTaskKind kind, int inlineMaxChars, AgentTaskRole role = AgentTaskRole.Custom,
        OrchestrationStage? stage = null, bool mayPushMaster = false)
    {
        var rollup = kind == AgentTaskKind.Orchestrator
            ? """

              You ran your own delegates. Your report covers your whole subtree: what was
              accomplished, what each delegate concluded that the caller still needs, and what is
              unresolved. Do not paste your delegates' reports — you read them so the caller
              doesn't have to.
              """
            : string.Empty;
        var stageBlock = AgentTaskRoles.IsStage(role)
            ? "\n" + StageHandoffContract + "\n"
            : string.Empty;
        var findingBlock = stage is { } s
            ? "\n" + FindingContract(taskId, s) + "\n"
            : string.Empty;
        var progressBlock = role == AgentTaskRole.Code && !mayPushMaster
            ? "\n" + ProgressClaimContract(taskId) + "\n"
            : string.Empty;

        return $"""
            --- how to report back ---
            Your final message is the entire report the caller receives. Nothing else from this
            session is forwarded, and the caller cannot see your screen. If a file is your
            deliverable, give its absolute path; an `[[attach:]]` marker here reaches only your
            caller as text — it is never sent to any chat.

            Lead with the outcome in one line: what you did or found, and whether it worked.
            Then only what the caller needs in order to act — files changed, commands to rerun,
            decisions that are theirs to make, what is blocking you.

            No preamble, no restating the task, no narrating the steps you took, no sign-off.
            If you ran tests or builds, give counts and the failures, not the passing output.
            If you could not finish, say that in the first line and say exactly what stopped you.
            {rollup}
            If your report would run past {inlineMaxChars:N0} characters, write the full detail to
            .antiphon/task-{Short(taskId)}.md and make your final message a summary that points
            at that path.
            {progressBlock}{stageBlock}
            End your final message with one line, on its own: `{ReportToken(taskId, "done")}` if the work
            is complete, `{ReportToken(taskId, "blocked")}` if you need a decision or an answer to continue,
            `{ReportToken(taskId, "failed")}` if you could not do it. Nothing after it. Without that line the
            harness cannot tell your report from a status update and will ask you once.
            {findingBlock}
            {TaskMarker(taskId)}
            """;
    }

    /// <summary>
    /// CARD-0339 contract v5: a Check-role closer. The reading is one physical line; the
    /// report token is a separate protocol line. <c>done</c> means this interpretation is
    /// finished (including LOOKS STUCK); <c>failed</c> only if there is no reading. Never
    /// <c>blocked</c> — that token would settle the Check row itself as waiting on a human.
    /// </summary>
    public static string CheckReportingContract(Guid taskId, int inlineMaxChars)
    {
        return $"""
            --- how to report back ---
            Your final message is the entire reading the caller receives. Nothing else from this
            session is forwarded.

            Return exactly one physical line, at most 240 characters: start with On track, Needs
            attention, Unclear, or Settled at capture, then one evidence-backed clause and an
            optional short action cue. No bullets, line breaks, evidence list, recap, or
            explanation that an overrun is fine. Do not repeat elapsed, expected, session status,
            working state, or last activity. No preamble, no sign-off.

            If your report would run past {inlineMaxChars:N0} characters, write the full detail to
            .antiphon/task-{Short(taskId)}.md and make your final message a summary that points
            at that path.

            End your final message with one line, on its own: `{ReportToken(taskId, "done")}` when
            you produced a reading. That token means this interpretation is finished, not that
            the checked task is complete. End with `{ReportToken(taskId, "failed")}` only if you
            could not produce a reading. Never emit a `blocked` report token. LOOKS STUCK / "needs
            a human" is the reading, filed on the checked task. This Check task does not ask the
            operator a question. Nothing after the closing line.

            {TaskMarker(taskId)}
            """;
    }

    /// <summary>
    /// CARD-0330: a Distill-role closer. Bullets only; <c>done</c> after the last bullet;
    /// <c>failed</c> if nothing usable; never <c>blocked</c>.
    /// </summary>
    public static string DistillReportingContract(Guid taskId, int inlineMaxChars)
    {
        return $"""
            --- how to report back ---
            Your final message is the entire distillation the caller receives. Nothing else from this
            session is forwarded.

            Keep the signal in at most 12 bullets, one fact each. No heading, no preamble, no
            sign-off. Copy every identifier and number. A blocked or failed report stays blocked
            or failed in your first bullet. If the report has a `--- next stage ---` block, copy
            `next:` and `handoff:` verbatim.

            If your report would run past {inlineMaxChars:N0} characters, write the full detail to
            .antiphon/task-{Short(taskId)}.md and make your final message a summary that points
            at that path.

            End your final message with one line, on its own: `{ReportToken(taskId, "done")}` when
            you produced a distillation. End with `{ReportToken(taskId, "failed")}` only if you
            could not produce one. Never emit a `blocked` report token. This Distill task does not
            ask the operator a question. Nothing after the closing line.

            {TaskMarker(taskId)}
            """;
    }

    /// <summary>
    /// CARD-0352: a Diagnose-role closer. One physical line in the request's grammar; <c>done</c>
    /// after that line; <c>failed</c> if no answer is possible; never <c>blocked</c>.
    /// </summary>
    public static string DiagnoseReportingContract(Guid taskId, int inlineMaxChars)
    {
        return $"""
            --- how to report back ---
            Your final message is the entire answer the caller receives. Nothing else from this
            session is forwarded.

            Answer with exactly one physical line in the request's grammar, then the closing line.
            No preamble, no bullets, no explanation, no sign-off, no second option.

            If your report would run past {inlineMaxChars:N0} characters, write the full detail to
            .antiphon/task-{Short(taskId)}.md and make your final message a summary that points
            at that path.

            End your final message with one line, on its own: `{ReportToken(taskId, "done")}` when
            you produced an answer. End with `{ReportToken(taskId, "failed")}` only if you could
            not produce one. Never emit a `blocked` report token. This Diagnose task does not
            ask the operator a question. Nothing after the closing line.

            {TaskMarker(taskId)}
            """;
    }

    /// <summary>
    /// The system prompt appended to every sub-orchestrator launch.
    ///
    /// <para>A FORWARD to bundle <c>orchestrator</c> since CARD-0058: the text moved verbatim to
    /// <c>server/Bundles/orchestrator.md</c>, where editing it is a PR that reaches every future
    /// launch, and the launch path composes it through <c>InstructionBundleComposer</c> alongside
    /// <c>delegate-basics</c>. The name stays because it is what this text IS to the rest of the
    /// codebase, and because a test that reads it can pin that the moved bundle still carries it.</para>
    /// </summary>
    public static string OrchestratorContract =>
        InstructionBundles.TextOf(InstructionBundles.Orchestrator);

    public sealed record Note(string Body, bool Excerpted, string Header);

    /// <summary>
    /// CARD-0731: the note retains the enqueue times even after settlement retires the queue rows.
    /// </summary>
    public static string? UnreadRefinementWarning(IReadOnlyList<DateTime> queuedAt)
    {
        if (queuedAt.Count == 0) return null;
        var times = string.Join(", ", queuedAt.Select(t => t.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)));
        return (queuedAt.Count == 1
                ? $"A refinement sent at {times} was not read before this task settled"
                : $"{queuedAt.Count} refinements sent at {times} were not read before this task settled")
            + ". Check the corrections before dispatching next=.";
    }

    /// <summary>
    /// The completion note delivered to the parent. A header line carrying who/tier/duration/cost
    /// (and what happened to the branch, for a Worktree task), then the delegate's report — WHOLE
    /// when it fits, because the report is the deliverable and clipping it just forces a second
    /// call to read what was already paid for.
    /// </summary>
    /// <param name="replyInlineMaxChars">
    /// The ceiling the report is measured against. Depends on the pseudoconsole that will carry the
    /// note (CARD-0037); null keeps the conservative inbox-conhost number.
    /// </param>
    /// <param name="warning">
    /// A caveat about the report itself, placed between the header and the report so the caller
    /// reads it FIRST — currently "this may be preamble, not the verdict" when the turn-ending
    /// response never wrote its own text (CARD-0046 slice 3). Deliberately outside
    /// <see cref="FitReport"/>: the ceiling and the excerpt arithmetic are about the report, and a
    /// warning that could itself be excerpted away would be worthless.
    /// </param>
    /// <param name="overlappingRunning">
    /// Short ids of tasks that were still running when this one settled and whose areas it touched
    /// (CARD-0063 S3). This is the WHOLE of the card's merge-ordering deliverable: the operator
    /// merges by hand, so being told which live task shares this one's ground is what lets them
    /// pick an order in which the second rebase is trivial. No queue, no lock.
    /// </param>
    /// <summary>CARD-0337 S2: header bit plus absolute paths to emit as <c>[[attach:]]</c> lines.</summary>
    public sealed record DeliverableNote(string HeaderBit, IReadOnlyList<string> AttachPaths);

    public static Note BuildCompletionNote(
        AgentTask task, DelegationSettings settings, string report, string? workspaceNote = null,
        int? replyInlineMaxChars = null, string? warning = null, string? overlappingRunning = null,
        string? drift = null, string? reportEvidence = null, string? git = null,
        DeliverableNote? deliverable = null, string? next = null, LandCompletionFacts? land = null,
        ReviewEvidenceFacts? reviewEvidence = null, string? sessionLiveness = null, string? verification = null)
    {
        var header = new StringBuilder();
        header.Append('[').Append("task ").Append(Short(task.Id)).Append(' ')
              .Append(StatusWord(task.Status)).Append(']');

        var bits = new List<string>();
        var missed = TaskProgressJson.UndeliveredRefinements(task.CompletionProgressEvidenceJson, task.Attempt);
        if (missed is { Count: > 0 })
        {
            bits.Add($"refines={missed.Count} undelivered" + (string.IsNullOrWhiteSpace(next) ? " (stale-brief)" : ""));
            var unread = UnreadRefinementWarning(missed);
            warning = string.IsNullOrWhiteSpace(warning) ? unread : unread + "\n\n" + warning.Trim();
        }
        if (!string.IsNullOrWhiteSpace(sessionLiveness))
            bits.Add($"session={sessionLiveness.Trim()}");
        if (task.Status == AgentTaskStatus.Failed && task.FailureCode == AgentTaskFailureCode.CyberPolicyLoop)
            bits.Add("failure=cyber_policy_loop");
        if (task.Workspace == WorkspaceMode.Worktree)
            bits.Add($"delegate={task.Status.ToString().ToLowerInvariant()}; publication={land?.Publication ?? "Unconfirmed"}; cleanup={land?.Cleanup ?? "NotStarted"}; land={land?.Land ?? (task.LandRequestedAt is not null ? "Pending" : "NotRequested")}; receipt={land?.Receipt ?? "Unverified"}");
        if (!string.IsNullOrWhiteSpace(task.Title)) bits.Add(task.Title.Trim());
        bits.Add(ModelLevelAliases.For(task.AgentKind, task.ModelLevel));
        if (task.DispatchedAt is { } started && task.CompletedAt is { } finished)
        {
            if (task.RepliedAt is { } replied && replied > started)
            {
                bits.Add($"{FormatDuration(finished - replied)} since reply");
                bits.Add($"{FormatDuration(finished - started)} since dispatch");
            }
            else
            {
                bits.Add(FormatDuration(finished - started));
            }
        }
        if (task.CostUsd > 0) bits.Add($"${task.CostUsd:0.000}");
        if (!string.IsNullOrWhiteSpace(workspaceNote)) bits.Add(workspaceNote.Trim());
        if (!string.IsNullOrWhiteSpace(overlappingRunning))
            bits.Add($"overlapping-running={overlappingRunning.Trim()}");
        // CARD-0063 S4: what this task actually touched outside what it declared. A fact for the
        // caller, never a verdict on the work.
        if (!string.IsNullOrWhiteSpace(drift))
            bits.Add($"drift={drift.Trim()}");
        if (!string.IsNullOrWhiteSpace(reportEvidence))
            bits.Add($"report={reportEvidence.Trim()}");
        if (!string.IsNullOrWhiteSpace(git))
            bits.Add($"git={git.Trim()}");
        if (deliverable is not null)
            bits.Add($"deliverable={deliverable.HeaderBit}");
        if (!string.IsNullOrWhiteSpace(next))
            bits.Add($"next={next.Trim()}" + (missed is { Count: > 0 } ? " (stale-brief)" : ""));
        // CARD-0544: commissioned round, completed scope and the Final obligation ride every rendering.
        if (!string.IsNullOrWhiteSpace(verification))
            bits.Add(verification.Trim());
        if (reviewEvidence is not null)
            bits.Add($"review-evidence={reviewEvidence.Id:N}; subject={reviewEvidence.SubjectTaskId:N}; reviewed-sha={reviewEvidence.ReviewedSourceSha}");
        if (bits.Count > 0) header.Append(' ').Append(string.Join(" · ", bits));

        var (body, excerpted) = FitReport(report ?? string.Empty, task, settings, replyInlineMaxChars);
        if (deliverable is { AttachPaths.Count: > 0 })
            body = body + "\n\n" + FormatDeliverableBlock(deliverable.AttachPaths);
        var normalizedHeader = header.ToString().ReplaceLineEndings("\n");
        if (!string.IsNullOrWhiteSpace(warning))
            normalizedHeader = $"{normalizedHeader}\n\n{warning.Trim()}".ReplaceLineEndings("\n");
        return new Note($"{normalizedHeader}\n\n{body}".ReplaceLineEndings("\n"), excerpted, normalizedHeader);
    }

    /// <summary>
    /// Trailing attach block. Outside <see cref="FitReport"/> so excerpting can never remove it.
    /// </summary>
    public static string FormatDeliverableBlock(IReadOnlyList<string> attachPaths)
    {
        var sb = new StringBuilder();
        sb.AppendLine("--- deliverable ---");
        sb.AppendLine("To send these to your chat, copy the marker lines below into your reply as they are:");
        foreach (var path in attachPaths)
            sb.Append("[[attach: ").Append(path).AppendLine("]]");
        return sb.ToString().TrimEnd().ReplaceLineEndings("\n");
    }

    /// <summary>Caller supplies a verified path (or null); this formatter performs no file I/O.</summary>
    public static string FullReportPointer(AgentTask task, string? usablePath) =>
        !string.IsNullOrWhiteSpace(usablePath)
            ? $"Full report: {usablePath}"
            : $"Full report: GET /api/agent-tasks/{task.Id}  (scripts/antiphon delegate status {Short(task.Id)})";

    public static string BuildDistilledNoteBody(string header, string distilled, AgentTask task, string? usablePath,
        IReadOnlyList<string> attachments)
    {
        var body = $"{header}\n\n{distilled.Trim()}\n\n{OutputDistillation.PointerLine(task, usablePath)}";
        if (attachments.Count > 0) body += "\n\n" + FormatDeliverableBlock(attachments);
        return body.ReplaceLineEndings("\n");
    }

    /// <summary>
    /// The short, lossless replacement for a completion report whose parent session already read
    /// that exact report through a status poll. The supplied header is preserved verbatim so a
    /// caller-facing warning cannot be lost at flush time.
    /// </summary>
    public static string BuildPolledNoteBody(string noteHeader, AgentTask task, int reportChars, DateTime polledAt) =>
        $"{noteHeader}\n\n" +
        $"Report withheld — you already read it: this task's result was returned to your status poll at {polledAt:O} ({reportChars:N0} chars).\n" +
        $"Re-read it with: scripts/antiphon delegate status {Short(task.Id)}";

    /// <summary>
    /// Head + tail excerpt when a report exceeds the ceiling — never a plain truncation. A hard cut
    /// at the limit severs the conclusion, and the conclusion is the part the caller needed.
    ///
    /// Both cuts snap to a whitespace boundary. A mid-word seam is what made the 2026-08-10 live
    /// miss so hard to see: "...cherry-pick co" welded onto "== a667cbcc, worktree list..." reads
    /// as prose damage, not as a boundary, so nobody can tell an excerpt from a corruption.
    /// </summary>
    public static (string Body, bool Excerpted) FitReport(
        string report, AgentTask task, DelegationSettings settings, int? replyInlineMaxChars = null)
    {
        var ceiling = replyInlineMaxChars ?? settings.ReplyInlineMaxChars;
        var trimmed = report.Trim();
        if (trimmed.Length <= ceiling)
            return (trimmed, false);

        var head = Math.Max(0, settings.ReplyExcerptHeadChars);
        var tail = Math.Max(0, settings.ReplyExcerptTailChars);
        // Degenerate config (head+tail >= the original) must not produce something LONGER than the
        // input by adding the elision banner — fall back to a head-only cut.
        if (head + tail >= trimmed.Length)
            return (trimmed[..Math.Min(trimmed.Length, ceiling)], true);

        var headEnd = SnapBack(trimmed, head);
        var tailStart = SnapForward(trimmed, trimmed.Length - tail);
        var omitted = tailStart - headEnd;
        var pointer = FullReportPointer(task, task.ResultFilePath);

        return ($"""
            {trimmed[..headEnd].TrimEnd()}

            [... THIS REPORT IS AN EXCERPT: {omitted:N0} of {trimmed.Length:N0} characters are
            missing from the middle. Do not treat what you see as the whole report — {pointer} ...]

            {trimmed[tailStart..].TrimStart()}
            """, true);
    }

    /// <summary>Nearest whitespace at or before <paramref name="index"/>, so a cut never lands mid-word.</summary>
    private static int SnapBack(string text, int index)
    {
        // Bounded search: on text with no whitespace for a long stretch (a base64 blob, a minified
        // line) there is no word boundary to find and the exact cut is the honest answer.
        var floor = Math.Max(0, index - WordSnapWindow);
        for (var i = Math.Min(index, text.Length); i > floor; i--)
        {
            if (char.IsWhiteSpace(text[i - 1]))
                return i;
        }
        return index;
    }

    /// <summary>Nearest whitespace at or after <paramref name="index"/>, so a resume never lands mid-word.</summary>
    private static int SnapForward(string text, int index)
    {
        var ceiling = Math.Min(text.Length, index + WordSnapWindow);
        for (var i = Math.Max(0, index); i < ceiling; i++)
        {
            if (char.IsWhiteSpace(text[i]))
                return i + 1;
        }
        return index;
    }

    private const int WordSnapWindow = 200;

    /// <summary>
    /// A pointer for a brief too long to type intact. A null <paramref name="spillPath"/>
    /// selects the original API goal, which omits server-added instructions.
    /// </summary>
    /// <param name="agentKind">
    /// Whose composer this will be typed into (CARD-0084 S1; default-deny since CARD-0099 S2). A
    /// kind whose composer is not trusted to keep our newlines
    /// (<see cref="PtyDeliveryCeilings.RequiresJoinSafeDelivery"/> — measured for Grok, assumed for
    /// every other non-Claude kind) gets the same words rendered as ONE line, with the spill path
    /// quoted — see <see cref="FlattenForJoiningComposer"/>. Default
    /// <see cref="AgentKind.ClaudeCode"/>, so every existing caller renders byte-identically.
    /// </param>
    public static string BuildBriefPointer(
        AgentTask task, DelegationSettings settings, string? spillPath, int fullLength,
        AgentKind agentKind = AgentKind.ClaudeCode, int? maxWireBytes = null,
        string? boundSpillPath = null)
    {
        var joins = PtyDeliveryCeilings.RequiresJoinSafeDelivery(agentKind);
        var where = string.IsNullOrWhiteSpace(spillPath)
            ? $"GET {settings.ApiBaseUrl.TrimEnd('/')}/api/agent-tasks/{task.Id} and read the \"goal\" field"
            : joins ? $"'{spillPath}'" : spillPath;

        var sb = new StringBuilder();
        sb.Append(TaskMarker(task.Id))
          .Append(" role=").Append(task.Role)
          .Append(" tier=").Append(task.ModelLevel)
          .Append(" workspace=").Append(task.Workspace);
        if (!string.IsNullOrWhiteSpace(task.Scope))
            sb.Append(" areas=").Append(task.Scope);
        // CARD-0544: the pointer names the commissioned round; the full profile is in the spilled brief.
        if (task.VerificationProfileVersion is not null && task.VerificationRound is { } pointerRound)
            sb.Append(" verification=").Append(pointerRound)
              .Append(pointerRound == VerificationRound.Interim ? $" baseline={task.VerificationBaselineOutcomeId:N} final-review=pending" : "");
        sb.AppendLine().AppendLine();

        sb.AppendLine($"""
            {task.Title.Trim()}

            {TaskMarker(task.Id)} YOUR BRIEF IS NOT IN THIS MESSAGE. It is {fullLength:N0} characters — too long to type
            into a terminal without the transport dropping part of it, so it was written out
            instead. Read it in full before you do anything else:

                {where}

            Everything you need is there. Do not start from this summary.
            """).AppendLine();

        if (task.Workspace == WorkspaceMode.ReadOnly)
            sb.AppendLine("Do NOT modify any files. This is a read-only task — report findings only.").AppendLine();

        // Deliberately NOT the full ReportingContract: it is the largest part of this message, and
        // a pointer that grows past one 1024-byte transport chunk can lose its own head — the exact
        // failure it exists to prevent. The complete contract is in the spilled brief the delegate
        // is told to read first, so repeating it here buys nothing and risks the whole message.
        // The closing marker stays, because correlation must survive even if the head is lost.
        // CARD-0302 / CARD-0330 / CARD-0352: specialists still must not see a `blocked` token on
        // the pointer path.
        if (task.Role == AgentTaskRole.Check)
        {
            sb.AppendLine($"""
                --- how to report back ---
                The Check reporting contract is in the brief above — read it there.
                Close with `{ReportToken(task.Id, "done")}` after a verdict word. That token
                finishes this interpretation, not the checked task. Use `{ReportToken(task.Id, "failed")}`
                only if there is no reading. Never emit a `blocked` report token.
                """).AppendLine();
        }
        else if (task.Role == AgentTaskRole.Distill)
        {
            sb.AppendLine($"""
                --- how to report back ---
                The Distill reporting contract is in the brief above — read it there.
                Close with `{ReportToken(task.Id, "done")}` after the bullets. Use
                `{ReportToken(task.Id, "failed")}` only if nothing usable came back. Never emit a `blocked` report token.
                """).AppendLine();
        }
        else if (task.Role == AgentTaskRole.Diagnose)
        {
            sb.AppendLine($"""
                --- how to report back ---
                The Diagnose reporting contract is in the brief above — read it there.
                Close with `{ReportToken(task.Id, "done")}` after the one-line answer. Use
                `{ReportToken(task.Id, "failed")}` only if there is no answer. Never emit a `blocked` report token.
                """).AppendLine();
        }
        else
        {
            var extra = "";
            if (AgentTaskRoles.IsStage(task.Role))
                extra += "\nClose with the `--- next stage ---` block above the token.";
            if (task.Stage is not null)
                extra += "\nOn the line before the report token, write the `[antiphon-finding:…]` found or clean marker.";
            sb.AppendLine($"""
                --- how to report back ---
                The full reporting contract is in the brief above — read it there.
                Your final message is the entire report the caller receives.{extra}
                """).AppendLine();
        }

        sb.Append(TaskMarker(task.Id));
        // Persist the same LF bytes the PTY submits, including on Windows. Otherwise the
        // queue retains CRLF while the complete native UserPrompt contains LF (CARD-1565).
        var canonicalPointer = sb.ToString().ReplaceLineEndings("\n");
        var pointer = joins ? FlattenForJoiningComposer(canonicalPointer) : canonicalPointer;
        // The queue replaces a staged runner path with its message-owned inbox path before
        // delivery. Measure the bytes that will actually be typed, not the shorter staged path.
        string Bound(string text) => boundSpillPath is null || string.IsNullOrWhiteSpace(spillPath)
            ? text : text.Replace(spillPath, boundSpillPath, StringComparison.Ordinal);
        if (maxWireBytes is null || Encoding.UTF8.GetByteCount(Bound(pointer)) <= maxWireBytes.Value)
            return pointer;

        // A runner brief has already been staged in its session cwd. Keep the typed pointer
        // inside one measured write even when the title or scope makes the explanatory form long.
        // The file carries the complete title, scope, instructions, and reporting contract.
        var compact = $"{TaskMarker(task.Id)} role={task.Role} tier={task.ModelLevel} workspace={task.Workspace}\n"
            + $"Read the complete task brief at {where} before doing anything. Follow its reporting contract.\n"
            + TaskMarker(task.Id);
        compact = joins ? FlattenForJoiningComposer(compact) : compact;
        if (Encoding.UTF8.GetByteCount(Bound(compact)) > maxWireBytes.Value)
            throw new InvalidOperationException("The runner brief pointer exceeds its single-write ceiling.");
        return compact;
    }

    /// <summary>
    /// The same words, rendered for a composer that will DROP every newline and join the lines with
    /// no separator (CARD-0084 S1; measured for grok 1.0.5). We do the join ourselves, with a single
    /// space, so the separator is one we chose: the alternative is
    /// <c>…task-7f3a2b91-brief.mdEverything you need is there</c>, where a path — or a command, or a
    /// test filter — has silently grown the next line's first word.
    ///
    /// <para>Blank lines collapse and leading indentation goes, because after the join neither
    /// exists anyway. What survives is exactly what has to: the <c>[antiphon-task:id]</c> markers
    /// (bracketed, so they are unambiguous with a space either side of them and are the ONE thing
    /// correlation depends on), the quoted spill path, and the closing marker LAST — the fragment
    /// measured to survive every pty loss.</para>
    ///
    /// <para>Only pointer text goes through here, never a brief or a refinement body: those spill to
    /// a file for this kind (<see cref="PtyDeliveryCeilings.ForAgentKind"/>) precisely because
    /// flattening a 6 KB brief would destroy the structure this preserves in a pointer.</para>
    /// </summary>
    internal static string FlattenForJoiningComposer(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;
            if (sb.Length > 0)
                sb.Append(' ');
            sb.Append(trimmed);
        }

        return sb.ToString();
    }

    /// <summary>
    /// A mid-flight refinement to a RUNNING delegate (CARD-0062). Two constraints shape the wording.
    /// The marker must ride it, because the delegate's next finished turn correlates back to the
    /// task through the prompt it answered — a refinement without it would make that turn read as a
    /// human's, raising the uncorrelated-report incident. And the delegate must be told NOT to end
    /// its turn just to acknowledge: a turn end after a marked prompt IS settlement, so a bare
    /// "noted, adjusting" turn would settle the task with the acknowledgment as its report. The
    /// acknowledgment the caller needs — did this arrive before or after the relevant decision —
    /// goes at the head of the eventual report instead, where ordering is on the record.
    /// Marker at BOTH ends for the same reason briefs carry it twice: the tail is the only fragment
    /// that survived every measured pty loss (2026-08-11).
    /// </summary>
    public static string BuildRefinement(AgentTask task, string message)
    {
        var marker = TaskMarker(task.Id);
        return $"""
            {marker} REFINEMENT

            Your caller refined this task while you are working. Your brief stands except as amended
            below. Fold it in and continue — do NOT end your turn just to acknowledge it, because
            ending a turn is read as your report. When you do report, open with one line saying this
            refinement arrived and how it affected the work.

            {message.Trim()}

            {marker}
            """.ReplaceLineEndings("\n");
    }

    /// <summary>
    /// A refinement too long to type intact — same shape as <see cref="BuildBriefPointer"/>, and
    /// like it the pointer never grows a body of its own. <paramref name="spillPath"/> null falls
    /// back to the task's event timeline via the API, where the refinement's head is on record.
    /// </summary>
    /// <param name="agentKind">See <see cref="BuildBriefPointer"/> — the same join-safe rendering.</param>
    public static string BuildRefinementPointer(
        AgentTask task, DelegationSettings settings, string? spillPath, int fullLength,
        AgentKind agentKind = AgentKind.ClaudeCode)
    {
        var joins = PtyDeliveryCeilings.RequiresJoinSafeDelivery(agentKind);
        var marker = TaskMarker(task.Id);
        var where = string.IsNullOrWhiteSpace(spillPath)
            ? $"GET {settings.ApiBaseUrl.TrimEnd('/')}/api/agent-tasks/{task.Id} and read the newest \"Refined\" event"
            : joins ? $"'{spillPath}'" : spillPath;

        var pointer = $"""
            {marker} REFINEMENT

            Your caller refined this task while you are working, but the refinement is
            {fullLength:N0} characters — too long to type into a terminal without the transport
            dropping part of it. Read it in full before continuing:

                {where}

            Your brief stands except as amended there. Fold it in and continue — do NOT end your
            turn just to acknowledge it. When you report, open with one line saying the refinement
            arrived and how it affected the work.

            {marker}
            """.ReplaceLineEndings("\n");

        return joins ? FlattenForJoiningComposer(pointer) : pointer;
    }

    /// <summary>A bounded pointer to one immutable task input and its exact recovery route.</summary>
    public static string BuildTaskInputPointer(
        AgentTask task, Guid eventId, string? spillPath, int fullLength,
        AgentKind agentKind, int maxWireBytes, bool reply = false,
        string? boundSpillPath = null)
    {
        var marker = TaskMarker(task.Id);
        var route = AgentTaskInputService.Route(task.Id, eventId);
        var api = $"$ANTIPHON_API{route}";
        var command = $"curl -fsS -H \"X-Antiphon-Task-Token: $ANTIPHON_TASK_TOKEN\" \"{api}\"";
        var location = spillPath is null
            ? $"Read the exact input with: {command}"
            : $"Read '{spillPath}'. If that file is unavailable, read the exact input with: {command}";
        var kind = reply ? "REPLY" : "REFINEMENT";
        var verbose = $"{marker} {kind}\n\nTask: {task.Title}\nYour caller sent {fullLength:N0} characters. {location}\nApply the input and continue working. Do not end your turn just to acknowledge it.\n\n{marker}";
        var compact = $"{marker} {kind} Input {eventId:D}: {location} Apply it and continue; do not end merely to acknowledge. {marker}";
        var joins = PtyDeliveryCeilings.RequiresJoinSafeDelivery(agentKind);
        var candidate = joins ? FlattenForJoiningComposer(verbose) : verbose;
        if (System.Text.Encoding.UTF8.GetByteCount(
                boundSpillPath is null ? candidate : candidate.Replace(spillPath!, boundSpillPath, StringComparison.Ordinal))
            > maxWireBytes)
            candidate = joins ? FlattenForJoiningComposer(compact) : compact;
        if (System.Text.Encoding.UTF8.GetByteCount(
                boundSpillPath is null ? candidate : candidate.Replace(spillPath!, boundSpillPath, StringComparison.Ordinal))
            > maxWireBytes)
            throw new InvalidOperationException("Task input pointer exceeds the session write ceiling.");
        return candidate;
    }

    private static string StatusWord(AgentTaskStatus status) => status switch
    {
        AgentTaskStatus.Succeeded => "done",
        AgentTaskStatus.Failed => "failed",
        AgentTaskStatus.Blocked => "blocked",
        AgentTaskStatus.Canceled => "canceled",
        _ => status.ToString().ToLowerInvariant(),
    };

    private static string FormatDuration(TimeSpan span) =>
        span.TotalMinutes < 1 ? $"{(int)span.TotalSeconds}s"
        : span.TotalHours < 1 ? $"{(int)span.TotalMinutes}m{span.Seconds:00}"
        : $"{(int)span.TotalHours}h{span.Minutes:00}m";
}
