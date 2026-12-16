using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-1729 Phase 9: the review grant rules of <see cref="ReviewReadScope"/> and the summary read over the in-memory
/// review store: which runs a signed-in viewer's repository grants reach, reviewer task id resolution, workflow
/// revision visibility, the viewer and task-credential context pack reads, and a scoped summary page. The EF
/// queries behind the same port are covered by ReviewStoreTests in the Persistence tests.
/// </summary>
[Category("Unit")]
public sealed class ReviewReadScopeTests
{
    private const string Granted = "https://github.example/api/v3/|1";
    private const string Other = "https://github.example/api/v3/|2";

    private static readonly ReviewViewer Outsider = new("outsider", null, [], new HashSet<string>(StringComparer.Ordinal) { Granted });

    [Test]
    public void Instance_scope_without_github_sign_in_or_grants()
    {
        var store = new InMemoryReviewStore();
        Reads(store, gitHub: false).ScopeFor(Outsider).IsInstance.ShouldBeTrue();
        Reads(store).ScopeFor(new ReviewViewer("admin", null, [])).IsInstance.ShouldBeTrue();
        Reads(store).ScopeFor(Outsider).RepositoryKeys.ShouldBe([Granted]);
    }

    [Test]
    public async Task Grants_limit_the_runs_a_viewer_can_reach()
    {
        var store = new InMemoryReviewStore();
        var granted = AddRun(store, Granted);
        var other = AddRun(store, Other);
        var local = AddRun(store, null, ReviewHost.Local);
        var reads = Reads(store);

        await reads.RequireRunAsync(granted.Id, Outsider, CancellationToken.None);
        await Should.ThrowAsync<MaskedNotFoundException>(() => reads.RequireRunAsync(other.Id, Outsider, CancellationToken.None));
        await Should.ThrowAsync<MaskedNotFoundException>(() => reads.RequireRunAsync(local.Id, Outsider, CancellationToken.None));
        await Reads(store, gitHub: false).RequireRunAsync(other.Id, Outsider, CancellationToken.None);
        (await store.ListRunsAsync(reads.ScopeFor(Outsider), new ReviewRunFilter(), CancellationToken.None))
            .Select(r => r.Id).ShouldBe([granted.Id]);
    }

    [Test]
    public async Task Reviewer_task_ids_resolve_by_full_id_or_unique_prefix_in_scope()
    {
        var store = new InMemoryReviewStore();
        var granted = AddRun(store, Granted);
        var other = AddRun(store, Other);
        var mine = Guid.Parse("abcdef01-0000-0000-0000-000000000001");
        var shared = Guid.Parse("12345678-0000-0000-0000-000000000002");
        var twin = Guid.Parse("12345678-0000-0000-0000-000000000003");
        var hidden = Guid.Parse("fedcba98-0000-0000-0000-000000000004");
        store.Tasks.AddRange(Task(mine, granted.Id), Task(shared, granted.Id), Task(twin, granted.Id), Task(hidden, other.Id));
        var reads = Reads(store);

        (await reads.ResolveReviewerTaskIdAsync(mine.ToString(), Outsider, CancellationToken.None)).ShouldBe(mine);
        (await reads.ResolveReviewerTaskIdAsync("ABCDEF01", Outsider, CancellationToken.None)).ShouldBe(mine);
        await Should.ThrowAsync<MaskedNotFoundException>(() => reads.ResolveReviewerTaskIdAsync("12345678", Outsider, CancellationToken.None));
        await Should.ThrowAsync<MaskedNotFoundException>(() => reads.ResolveReviewerTaskIdAsync(hidden.ToString(), Outsider, CancellationToken.None));
        await Should.ThrowAsync<MaskedNotFoundException>(() => reads.ResolveReviewerTaskIdAsync("not-an-id", Outsider, CancellationToken.None));
    }

    [Test]
    public async Task Revisions_are_visible_when_pinned_in_scope_instance_wide_or_on_a_granted_repository()
    {
        var store = new InMemoryReviewStore();
        var pinned = Revision(store, null, null);
        var instance = Revision(store, ReviewWorkflowScope.Instance, null);
        var repository = Revision(store, ReviewWorkflowScope.Repository, Granted);
        var elsewhere = Revision(store, ReviewWorkflowScope.Repository, Other);
        var unpinned = Revision(store, null, null);
        AddRun(store, Granted).WorkflowRevisionId = pinned.Id;
        AddRun(store, Other).WorkflowRevisionId = unpinned.Id;
        var reads = Reads(store);

        foreach (var visible in new[] { pinned, instance, repository })
            (await reads.GetRevisionAsync(visible.Id, Outsider, CancellationToken.None)).Id.ShouldBe(visible.Id);
        foreach (var hidden in new[] { elsewhere, unpinned })
            await Should.ThrowAsync<MaskedNotFoundException>(() => reads.GetRevisionAsync(hidden.Id, Outsider, CancellationToken.None));
        (await Reads(store, gitHub: false).GetRevisionAsync(elsewhere.Id, Outsider, CancellationToken.None)).Id.ShouldBe(elsewhere.Id);
    }

    [Test]
    public async Task Context_packs_follow_the_viewer_grants_or_the_task_credential_binding()
    {
        var store = new InMemoryReviewStore();
        var run = AddRun(store, Other);
        run.Iterations.Add(new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1 });
        var node = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Kind = ReviewNodeKind.Agent, Status = ReviewNodeStatus.Running,
            ItemKey = "group-a",
        };
        run.Nodes.Add(node);
        store.Packs.Add(new ReviewContextPack { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, GroupKey = "group-a", Content = "pack" });
        var session = new AgentSession { Id = Guid.NewGuid(), Status = SessionStatus.Running };
        store.Sessions.Add(session);
        var task = Task(Guid.NewGuid(), run.Id);
        task.ReviewerNodeId = node.Id;
        task.ReviewerAttempt = 1;
        task.Status = AgentTaskStatus.Working;
        task.AgentSessionId = session.Id;
        task.TokenHash = AgentTaskService.HashToken("task-token");
        store.Tasks.Add(task);
        var reads = Reads(store);

        (await reads.GetContextPackAsync(Outsider, run.Id, 1, "group-a", null, CancellationToken.None)).ShouldBeNull();
        (await Reads(store, gitHub: false).GetContextPackAsync(Outsider, run.Id, 1, "group-a", null, CancellationToken.None)).ShouldBe("pack");
        var taskViewer = new ReviewViewer("task", null, []);
        (await reads.GetContextPackAsync(taskViewer, run.Id, 1, "group-a", "task-token", CancellationToken.None)).ShouldBe("pack");
        (await reads.GetContextPackAsync(taskViewer, run.Id, 1, "group-b", "task-token", CancellationToken.None)).ShouldBeNull();
        (await reads.GetContextPackAsync(taskViewer, run.Id, 1, "group-a", "other-token", CancellationToken.None)).ShouldBeNull();

        session.Status = SessionStatus.Stopped;
        (await reads.GetContextPackAsync(taskViewer, run.Id, 1, "group-a", "task-token", CancellationToken.None)).ShouldBeNull();
    }

    [Test]
    public async Task Summary_pages_are_read_through_the_viewer_scope()
    {
        var store = new InMemoryReviewStore();
        var granted = AddRun(store, Granted);
        var other = AddRun(store, Other);
        var summary = "café \U0001F600 line\r\nnext";
        var visible = new ReviewNodeExecution { Id = Guid.NewGuid(), RunId = granted.Id, Summary = summary };
        var hidden = new ReviewNodeExecution { Id = Guid.NewGuid(), RunId = other.Id, Summary = summary };
        granted.Nodes.Add(visible);
        other.Nodes.Add(hidden);
        var service = new ReviewExecutionSummaryReadService(store, Reads(store), Outsider);

        var first = await service.ReadPageAsync(granted.Id, visible.Id, 0, 8, CancellationToken.None);
        first.Text.ShouldBe("café ");
        var second = await service.ReadPageAsync(granted.Id, visible.Id, first.NextOffset!.Value, 8, CancellationToken.None);
        second.Text.ShouldBe("\U0001F600 lin");
        await Should.ThrowAsync<MaskedNotFoundException>(() => service.ReadPageAsync(other.Id, hidden.Id, 0, 8, CancellationToken.None));
    }

    private static ReviewReadScope Reads(IReviewStore store, bool gitHub = true) => new(store,
        Options.Create(new ReviewSettings { Auth = { Mode = gitHub ? ReviewAuthModes.GitHub : ReviewAuthModes.None } }),
        new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings())));

    private static ReviewRun AddRun(InMemoryReviewStore store, string? repositoryKey, ReviewHost host = ReviewHost.GitHub)
    {
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = host, Repo = "octo/repo", ProviderRepositoryKey = repositoryKey, Title = "change",
            AuthorLogin = "octocat",
        };
        var run = new ReviewRun { Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Running };
        store.Runs.Add(run);
        return run;
    }

    private static AgentTask Task(Guid id, Guid runId) => new() { Id = id, ReviewerRunId = runId, Goal = "review" };

    private static ReviewWorkflowRevision Revision(InMemoryReviewStore store, ReviewWorkflowScope? scope, string? repositoryKey)
    {
        var revision = new ReviewWorkflowRevision { Id = Guid.NewGuid(), Name = "wf", Scope = scope, RepositoryKey = repositoryKey };
        store.Revisions.Add(revision);
        return revision;
    }
}
