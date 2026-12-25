using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>A repo whose entry leaves <c>infra</c> out of <c>HumanRequiredCategories</c> (GitHub #87).</summary>
    private const string InfraTeamRepo = "acme/infra-team";

    [Test]
    public async Task A_repo_entry_without_infra_lets_the_bot_approve_an_infra_change_and_records_its_policy()
    {
        // GitHub #87: the instance list has infra, so only the repo entry (ReviewDecideSteps.NeedsHumanApprovalAsync reading
        // ForRepo) lets the bot approve this PR.
        const int number = 121;
        var (baseSha, headSha) = ShasFor(number);
        var pr = factory.Host.Open(number, "Tidy the lease names", "dana", baseSha, headSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1).Pick("change_kind", "infra", DecisionQuestionKind.Choice);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();

        var id = await StartAsync(client, InfraTeamRepo, number);
        var run = await WaitForAsync(client, id, "AtGate");

        Node(run, 1, "categorise").GetProperty("outcome").GetString().ShouldBe("infra");
        var needs = Node(run, 1, "needs-human-approval");
        needs.GetProperty("outcome").GetString().ShouldBe("no", needs.GetProperty("summary").GetString());
        needs.GetProperty("summary").GetString()!.ShouldEndWith($"(policy: Review:Policy:Repos:{InfraTeamRepo})");
        OpenGate(run, "MergeGate");
        pr.Read(p => p.Approvals.ToList()).ShouldBe([headSha]);

        await using var reader = factory.Services.CreateAsyncScope();
        var db = reader.ServiceProvider.GetRequiredService<AppDbContext>();
        var runId = Guid.Parse(id);
        var execution = await db.ReviewNodeExecutions.AsNoTracking().SingleAsync(n => n.RunId == runId && n.NodeId == "needs-human-approval");
        var verdict = ReviewWalk.Output<ApprovalVerdict>(execution).ShouldNotBeNull();
        verdict.PolicySource.ShouldBe($"Review:Policy:Repos:{InfraTeamRepo}");
        verdict.Required.ShouldBeFalse();
    }
}
