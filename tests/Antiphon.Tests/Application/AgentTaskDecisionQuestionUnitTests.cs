using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.AgentTaskDecisionQuestionIntegrationTests;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class AgentTaskDecisionQuestionUnitTests
{
    [Test]
    public Task Same_request_id_with_changed_content_conflicts_and_no_new_event() => Same_request_id_with_changed_content_conflicts_and_no_new_eventCase();

    internal static async Task Same_request_id_with_changed_content_conflicts_and_no_new_eventCase()
    {
        using var workspace = new DecisionTempWorkspace();
        var fixture = new InMemoryDecisionQuestionFixture(workspace.Path);
        var taskId = fixture.SeedTask.Id;
        var request = Sample();
        var caller = fixture.Caller;
        var service = fixture.CreateService();
        await service.CheckAsync(taskId, request, caller, CancellationToken.None);
        await Should.ThrowAsync<ConflictException>(() => service.CheckAsync(taskId,
            request with { ProposedAction = "Change the backup target." }, caller, CancellationToken.None));
        var denied = request with { RequestId = Guid.NewGuid(), Impact = InternalDecisionImpact.Data };
        (await service.CheckAsync(taskId, denied, caller, CancellationToken.None))
            .Disposition.ShouldBe(InternalDecisionDisposition.NeedsHuman);
        var changedDenial = await Should.ThrowAsync<ConflictException>(() => service.CheckAsync(taskId,
            denied with { ProposedAction = "Change retention too." }, caller, CancellationToken.None));
        changedDenial.Code.ShouldBe("decision_question_changed");
        fixture.Questions.Snapshot().Count.ShouldBe(2);
        fixture.Events.Snapshot().Count.ShouldBe(2);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public Task Legacy_auto_continue_fields_are_orthogonal(bool autoContinue, bool stampUsed) => Legacy_auto_continue_fields_are_orthogonalCase(autoContinue, stampUsed);

    internal static async Task Legacy_auto_continue_fields_are_orthogonalCase(bool autoContinue, bool stampUsed)
    {
        using var workspace = new DecisionTempWorkspace();
        var fixture = new InMemoryDecisionQuestionFixture(workspace.Path);
        var taskId = fixture.SeedTask.Id;
        DateTime? usedAt = stampUsed
            ? new DateTime(2026, 9, 1, 12, 34, 56, DateTimeKind.Utc)
            : null;
        fixture.SeedTask.StandingAuthority = "May continue after an explicit reply.";
        fixture.SeedTask.AutoContinueOnWait = autoContinue;
        fixture.SeedTask.AutoContinuedAt = usedAt;
        fixture.Tasks.Update(fixture.SeedTask);

        Task<InternalDecisionQuestionResponse> CheckAsync(InternalDecisionQuestionRequest request) =>
            fixture.CreateService().CheckAsync(taskId, request, fixture.Caller, CancellationToken.None);

        void AssertLegacyFields()
        {
            var task = fixture.Tasks.Snapshot().Single();
            task.AutoContinueOnWait.ShouldBe(autoContinue);
            (task.AutoContinuedAt?.ToBinary()).ShouldBe(usedAt?.ToBinary());
        }

        var first = Sample();
        var firstResponse = await CheckAsync(first);
        firstResponse.Disposition.ShouldBe(InternalDecisionDisposition.Continue);
        AssertLegacyFields();

        (await CheckAsync(Sample())).Disposition.ShouldBe(InternalDecisionDisposition.Continue);
        AssertLegacyFields();

        (await CheckAsync(Sample() with { Impact = InternalDecisionImpact.Data }))
            .Disposition.ShouldBe(InternalDecisionDisposition.NeedsHuman);
        AssertLegacyFields();

        (await CheckAsync(first)).ShouldBe(firstResponse);
        AssertLegacyFields();
        fixture.Questions.Snapshot().Count.ShouldBe(3);
        fixture.Events.Snapshot().Count(e => e.Type == AgentTaskEventType.DecisionQuestion).ShouldBe(3);
    }

    [Test]
    public Task Question_time_uses_the_stored_snapshot_not_a_repository_policy_file() =>
        Question_time_uses_the_stored_snapshot_not_a_repository_policy_fileCase();

    internal static async Task Question_time_uses_the_stored_snapshot_not_a_repository_policy_fileCase()
    {
        using var workspace = new DecisionTempWorkspace();
        var fixture = new InMemoryDecisionQuestionFixture(workspace.Path);
        var taskId = fixture.SeedTask.Id;
        var expanded = InternalDecisionPolicy.Normalize(InternalDecisionFixtures.Sample(
                categories: [InternalDecisionCategory.ShellTransport], paths: ["tests/new-helper.cs"]),
            AgentTaskRole.Code, WorkspaceMode.Worktree,
            InternalDecisionFixtures.ManualGrantor(), InternalDecisionFixtures.GrantedAt)!;
        File.WriteAllText(Path.Combine(workspace.Path, "internal-decision-policy.json"),
            InternalDecisionPolicy.Serialize(expanded));
        var originalHash = fixture.SeedTask.InternalDecisionPolicyHash;
        var result = await fixture.CreateService().CheckAsync(taskId,
            Sample() with { Paths = ["tests/new-helper.cs"] }, fixture.Caller, CancellationToken.None);
        result.Disposition.ShouldBe(InternalDecisionDisposition.NeedsHuman);
        result.Reason.ShouldBe("path_not_granted");
        fixture.Tasks.Snapshot().Single().InternalDecisionPolicyHash.ShouldBe(originalHash);
    }

    [Test]
    public Task Repository_link_retargeted_after_task_creation_cannot_escape_the_grant() => Repository_link_retargeted_after_task_creation_cannot_escape_the_grantCase();

    internal static async Task Repository_link_retargeted_after_task_creation_cannot_escape_the_grantCase()
    {
        using var workspace = new DecisionTempWorkspace();
        using var outside = new DecisionTempWorkspace();
        Directory.CreateDirectory(Path.Combine(outside.Path, "scripts"));
        File.WriteAllText(Path.Combine(outside.Path, "scripts", "deploy-gym-stat.ps1"), "outside");
        var fixture = new InMemoryDecisionQuestionFixture(workspace.Path);
        var taskId = fixture.SeedTask.Id;
        using var link = DirectoryLink.TryCreate(Path.Combine(workspace.Path, "scripts"),
            Path.Combine(outside.Path, "scripts"));
        link.ShouldNotBeNull("question-time containment requires a native directory link or junction");
        var result = await fixture.CreateService().CheckAsync(taskId, Sample(), fixture.Caller,
            CancellationToken.None);
        result.Disposition.ShouldBe(InternalDecisionDisposition.NeedsHuman);
        result.Reason.ShouldBe("path_not_granted");
        fixture.Questions.Snapshot().Single()
            .Disposition.ShouldBe(InternalDecisionDisposition.NeedsHuman);
    }
}
