using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewCodeHostAuditTests
{
    [Test]
    public async Task Writes_keep_the_target_and_result_without_copying_bodies_or_host_errors()
    {
        var target = new CodeHostTarget("github", ReviewHost.GitHub, "test/repo", 5, null, null, null);
        var audits = new List<(string Type, JsonElement Data)>();
        Task BeginAsync(CodeHostWriteIntent intent, CancellationToken ct)
        {
            intent.Repo.ShouldBe(target.Repo);
            audits.Add((CodeHostWriteIntent.EventType, JsonSerializer.SerializeToElement(intent)));
            return Task.CompletedTask;
        }

        Task RecordAsync(CodeHostWriteIntent intent, object data)
        {
            audits.Add((intent.OutcomeType, JsonSerializer.SerializeToElement(data)));
            return Task.CompletedTask;
        }

        var offline = new ReviewExecutorApiTests.FakeCodeHost();
        var run = new ReviewRun();
        var accepting = new ReviewAuditedCodeHost(new ReviewDryRunCodeHost(offline, run, () => DateTime.UnixEpoch),
            "recorded-sha", BeginAsync, RecordAsync);
        var refusing = new ReviewAuditedCodeHost(offline, "recorded-sha", BeginAsync, RecordAsync);
        await accepting.PostReviewAsync(target, new CodeHostReview("review-sha", "hidden body", []), default);
        await accepting.PostConversationCommentAsync(target, "hidden body", default);
        await accepting.AddCommentReactionAsync(target, "123", "eyes", default);
        await accepting.MergeAsync(target, "merge-sha", "rebase", default);
        await Should.ThrowAsync<CodeHostException>(() => refusing.SetCommitStatusAsync(target, "status-sha",
            new CodeHostCommitStatus("antiphon/review", CodeHostStatusState.Success, "status", null), default));

        var outcomes = audits.Where(audit => audit.Type != CodeHostWriteIntent.EventType).ToArray();
        audits.Count.ShouldBe(outcomes.Length * 2);
        audits.Where((_, index) => index % 2 == 0).ShouldAllBe(audit => audit.Type == CodeHostWriteIntent.EventType);
        outcomes.Select(audit => audit.Type).ShouldBe([
            "review.codehost.review_posted", "review.codehost.comment_posted", "review.codehost.reaction_added",
            "review.codehost.merged", "review.codehost.status_set",
        ]);
        outcomes[0].Data.GetProperty("sha").GetString().ShouldBe("review-sha");
        outcomes[1].Data.GetProperty("sha").GetString().ShouldBe("recorded-sha");
        outcomes[3].Data.GetProperty("result").GetString().ShouldBe("refused");
        outcomes[4].Data.GetProperty("failureKind").GetString().ShouldBe("Unsupported");
        audits.ShouldAllBe(audit => !audit.Data.GetRawText().Contains("hidden body") &&
            !audit.Data.GetRawText().Contains("Fixture status refused"));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Missing_receipt_is_reconciled_after_the_host_call_without_resending(bool hostHasEvidence)
    {
        var target = new CodeHostTarget("github", ReviewHost.GitHub, "test/repo", 5);
        var host = new ReviewExecutorApiTests.FakeCodeHost { AcceptConversationWrites = true };
        CodeHostWriteIntent? committed = null;
        var audited = new ReviewAuditedCodeHost(host, "head", (intent, _) =>
        {
            host.PostedConversationBodies.ShouldBeEmpty();
            committed = intent;
            return Task.CompletedTask;
        }, (_, _) => throw new IOException("Outcome transaction interrupted"));

        await Should.ThrowAsync<IOException>(() => audited.PostConversationCommentAsync(target, "private body", default));
        host.PostedConversationBodies.ShouldHaveSingleItem().ShouldContain(committed!.Marker);
        if (!hostHasEvidence)
            host.PostedConversationBodies.Clear();

        JsonElement outcome = default;
        await ReviewCodeHostWriteReconciler.ReconcileAsync(new PendingCodeHostWrite(Guid.NewGuid(), committed!),
            (intent, ct) => host.FindWriteAsync(target, intent, ct),
            (data, _) => { outcome = JsonSerializer.SerializeToElement(data); return Task.CompletedTask; }, default);

        outcome.GetProperty("result").GetString().ShouldBe(hostHasEvidence ? "ok" : "unknown");
        outcome.GetProperty("reconciled").GetBoolean().ShouldBeTrue();
        host.PostedConversationBodies.Count.ShouldBe(hostHasEvidence ? 1 : 0);
        outcome.GetRawText().ShouldNotContain("private body");
    }
}
