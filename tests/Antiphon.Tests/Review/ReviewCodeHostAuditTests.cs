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
        Task RecordAsync(CodeHostTarget actual, string type, object data)
        {
            actual.ShouldBe(target);
            audits.Add((type, JsonSerializer.SerializeToElement(data)));
            return Task.CompletedTask;
        }

        var offline = new ReviewExecutorApiTests.FakeCodeHost();
        var run = new ReviewRun();
        var accepting = new ReviewAuditedCodeHost(new ReviewDryRunCodeHost(offline, run, () => DateTime.UnixEpoch),
            "recorded-sha", RecordAsync);
        var refusing = new ReviewAuditedCodeHost(offline, "recorded-sha", RecordAsync);
        await accepting.PostReviewAsync(target, new CodeHostReview("review-sha", "hidden body", []), default);
        await accepting.PostConversationCommentAsync(target, "hidden body", default);
        await accepting.AddCommentReactionAsync(target, "123", "eyes", default);
        await accepting.MergeAsync(target, "merge-sha", "rebase", default);
        await Should.ThrowAsync<CodeHostException>(() => refusing.SetCommitStatusAsync(target, "status-sha",
            new CodeHostCommitStatus("antiphon/review", CodeHostStatusState.Success, "status", null), default));

        audits.Select(audit => audit.Type).ShouldBe([
            "review.codehost.review_posted", "review.codehost.comment_posted", "review.codehost.reaction_added",
            "review.codehost.merged", "review.codehost.status_set",
        ]);
        audits[0].Data.GetProperty("sha").GetString().ShouldBe("review-sha");
        audits[1].Data.GetProperty("sha").GetString().ShouldBe("recorded-sha");
        audits[3].Data.GetProperty("result").GetString().ShouldBe("refused");
        audits[4].Data.GetProperty("failureKind").GetString().ShouldBe("Unsupported");
        audits.ShouldAllBe(audit => !audit.Data.GetRawText().Contains("hidden body") &&
            !audit.Data.GetRawText().Contains("Fixture status refused"));
    }
}
