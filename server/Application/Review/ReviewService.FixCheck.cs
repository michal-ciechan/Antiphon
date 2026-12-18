using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

public sealed partial class ReviewService
{
    /// <summary>Check findings and settle verified disputes, leaving the reviewed head, round and workflow cursor untouched.</summary>
    public async Task<FixVerifyReport> CheckFixesAsync(Guid id, string? steerPrompt, CancellationToken ct)
    {
        var (report, summaries, subject) = await CheckFixesCoreAsync(id, steerPrompt, ct);
        await PublishAsync(id, ct);
        await publications.DeliverAllAsync(summaries, _ => router.AuditWrites(router.Resolve(subject), id, report.Head), explicitReplay: true, ct);
        return report;
    }

    internal Task<(FixVerifyReport Report, IReadOnlyList<ReviewPollingCommandClaim> Summaries, ReviewSubject Subject)> CheckFixesCoreAsync(
        Guid id, string? steerPrompt, CancellationToken ct) => CheckFixesCoreAsync(id, steerPrompt, null, ct);

    internal async Task<(FixVerifyReport Report, IReadOnlyList<ReviewPollingCommandClaim> Summaries, ReviewSubject Subject)> CheckFixesCoreAsync(
        Guid id, string? steerPrompt, string? commandId, CancellationToken ct)
    {
        var run = await store.FindRunAsync(Scope, id, ReviewRunGraph.Walk, tracked: true, ct) ?? throw reads.RunNotFound(id);
        var last = run.Iterations.Where(i => i.HeadSha != null).MaxBy(i => i.Iteration);
        if (run.DryRun || run.Subject.PrNumber is null || last is null || ReviewRunActivityRule.IsTerminal(run.Status)
            || ReviewIntake.Pin(run.Nodes) is not null)
            throw new ConflictException("Check fixes needs an active, live pull request review.", "review_fix_check_not_applicable");
        if (run.Status is ReviewRunStatus.Queued or ReviewRunStatus.Running)
            throw new ConflictException("Wait for the current review to finish before checking fixes.", "review_run_busy");

        var steer = Steer(steerPrompt);
        var workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
        var effective = PolicyFor(run).ForRepo(run.Subject.Repo).Policy;
        if (!effective.FixVerify.Enabled)
            throw new ConflictException("Fix verification is disabled for this repository.", "review_fix_check_disabled");

        var binding = router.Resolve(run.Subject);
        var pr = await ReadIntakeAsync(() => binding.Host.GetPullRequestAsync(binding.Target, ct));
        if (pr.State != CodeHostPullRequestState.Open)
            throw new ConflictException("This pull request is no longer open.", "review_fix_check_not_applicable");

        var started = Now();
        var step = await credentialResolver.ForStepAsync(work, run, ct);
        var credentialScope = step.Scope ?? new ReviewCredentialScope(ReviewCredentialScope.DefaultProfile);
        if (credentialScope.Refusal is { } refusal)
            throw new ConflictException(refusal, "review_fix_check_credential_refused");
        var findings = await work.FindingsWithEventsTrackedAsync(id, ct);
        var disputed = ReviewDisputes.DisputedInputs(findings);
        FixVerifyResult result;
        using (ReviewCredentialScope.Enter(credentialScope))
        {
            result = await ReadIntakeAsync(() => FixCheckAsync(run, last.HeadSha!, pr.HeadSha, pr.BaseSha, findings,
                binding, ReadAsync, started, ct, workflow, steer))
                ?? throw new ConflictException("No fix verifier is available.", "review_fix_check_unavailable");
        }
        var report = result.Report;
        var canPublish = binding.Host.Capabilities.CanPostConversation && AllowsFixSummary(run, workflow, effective);

        // A long model call must not hold the run lock or publish a verdict for a superseded review.
        var current = await ReadIntakeAsync(() => binding.Host.GetPullRequestAsync(binding.Target, ct));
        if (current.State != CodeHostPullRequestState.Open || !Same(current.HeadSha, pr.HeadSha) || !Same(current.BaseSha, pr.BaseSha))
            throw new ConflictException("The pull request changed during the fix check.", "review_fix_check_stale");
        await using var transaction = await unit.BeginAsync(ct);
        await work.LockRunWriteAsync(id, ct);
        var before = (run.UpdatedAt, run.Status);
        await work.ReloadRunAsync(run, ct);
        if (before != (run.UpdatedAt, run.Status))
            throw new ConflictException("The review changed during the fix check.", "review_fix_check_stale");

        var usage = result.Calls.Count == 0 ? null : NodeUsage.From(result.Calls, result.CostUsd);
        var failed = result.Failure is not null && report.Verdicts.All(v => v.Verdict == FixVerifyVerdicts.Unverified);
        run.UpdatedAt = Now();
        run.CostUsd += result.CostUsd;
        work.AddNodeExecution(new ReviewNodeExecution
        {
            Id = Guid.NewGuid(),
            RunId = id,
            NodeId = ReviewNodeExecution.ManualFixCheck,
            Iteration = 0,
            Sequence = run.Nodes.Select(n => n.Sequence).DefaultIfEmpty().Max() + 1,
            Kind = ReviewNodeKind.Decision,
            Status = failed ? ReviewNodeStatus.Failed : ReviewNodeStatus.Succeeded,
            StartedAt = started,
            CompletedAt = run.UpdatedAt,
            Summary = $"Fix check requested by {viewer.Login} at {ReviewIntake.Short(pr.HeadSha)}.\n{report.Describe()}",
            OutputJson = NodeDecisionFields.StoredOutput(ReviewNodeKind.Decision, report, usage),
            CredentialProfile = credentialScope.AttributedProfile,
            CredentialFingerprint = credentialScope.Fingerprints,
            Warnings = step.Warning is { } warning ? [warning] : null,
            Provider = usage?.Provider,
            Model = usage?.Model,
            Transport = usage?.Transport,
            InputTokens = usage?.InputTokens ?? 0,
            OutputTokens = usage?.OutputTokens ?? 0,
            CostUsd = result.CostUsd,
            CostBasis = usage?.CostBasis,
            CostTable = usage?.CostTable,
            CostSource = usage?.CostSource,
        });
        await DropRepeatedBotEventsAsync(ct, report);
        await ReviewDisputes.ReconcileCheckedAsync(run, disputed, () => work, ct);
        // A confirmed fix can leave no findings to check. An authorized request at the
        // same live head can still reconcile the original delivery after this commit.
        var summaries = canPublish
            ? await publications.QueueSummariesAsync(run, report, ReviewFixVerifySteps.SummarySection(report), commandId, ct)
            : [];
        await unit.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        return (report, summaries, run.Subject);

        Task<string?> ReadAsync(string path) => binding.Host.Capabilities.CanReadFiles
            ? binding.Host.ReadFileAsync(binding.Target, pr.HeadSha, path, ct)
            : throw new CodeHostException(CodeHostFailureKind.Unsupported, "The code host reads no files.");
    }

    private static bool AllowsFixSummary(ReviewRun run, WorkflowDefinition workflow, ReviewPolicySettings effective)
    {
        var publish = workflow.Nodes.FirstOrDefault(n => n.Run == ReviewPublishConfiguration.Step);
        if (publish is null)
            return false;
        var pinned = run.TemplateSnapshotJson is { } json
            ? JsonSerializer.Deserialize<ReviewTemplateSnapshot>(json, ReviewWalk.Json)?.Templates.GetValueOrDefault("publish")?.Text : null;
        if ((pinned ?? publish.StringParam(ReviewPublishConfiguration.TemplateField)) is { } template)
            return template.Contains("{{fixCheck}}", StringComparison.Ordinal);
        return !ReviewSummaryLayout.IsOn(effective)
            || ReviewSummaryLayout.For(effective.SummaryLayout, ReviewSummaryTemplateKind.Publish).Sections.Contains("fixCheck");
    }
}
