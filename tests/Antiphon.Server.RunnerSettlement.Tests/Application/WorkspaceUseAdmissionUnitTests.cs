using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1729 Phase 9: the workspace-use fence's live-owner decisions over the in-memory owner census.
/// The status filters stay in the store and are proven against PostgreSQL by
/// <c>Phase9WorkspaceUseAdmissionStoreTests</c>; the journal is never reached by these reads.
/// </summary>
[Category("Unit")]
public sealed class WorkspaceUseAdmissionUnitTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "c1729-admission-unit");

    [Test]
    public async Task Live_task_consumer_matches_overlapping_paths_or_the_same_branch_but_never_the_retiring_task()
    {
        var store = new InMemoryWorkspaceUseAdmissionStore();
        var admission = new WorkspaceUseAdmission(null!, store);
        var path = Path.Combine(Root, "wt");
        var retiring = Guid.NewGuid();
        store.LiveTasks.Add(new LiveTaskWorkspace(retiring, path, path, "refs/heads/feature"));
        (await admission.HasLiveTaskConsumerAsync(path, "feature", retiring, default)).ShouldBeFalse("retiring-excluded");

        store.LiveTasks.Add(new LiveTaskWorkspace(Guid.NewGuid(), null, Path.Combine(path, "nested"), "other"));
        (await admission.HasLiveTaskConsumerAsync(path, "feature", retiring, default))
            .ShouldBeTrue("working-directory-fallback-overlaps");

        store.LiveTasks.RemoveAt(1);
        store.LiveTasks.Add(new LiveTaskWorkspace(Guid.NewGuid(), Path.Combine(Root, "elsewhere"),
            Path.Combine(Root, "elsewhere"), "refs/heads/FEATURE"));
        (await admission.HasLiveTaskConsumerAsync(path, "refs/heads/feature", retiring, default))
            .ShouldBeTrue("branch-matches-without-prefix-and-case");
        (await admission.HasLiveTaskConsumerAsync(path, "unrelated", retiring, default)).ShouldBeFalse("disjoint");
    }

    [Test]
    public async Task Live_session_owner_ignores_blank_paths_and_matches_nested_ones()
    {
        var store = new InMemoryWorkspaceUseAdmissionStore();
        var admission = new WorkspaceUseAdmission(null!, store);
        var path = Path.Combine(Root, "owned");
        store.OwnerPaths.AddRange(["", "  ", Path.Combine(Root, "other")]);
        (await admission.HasLiveSessionOwnerAsync(path, default)).ShouldBeFalse();

        store.OwnerPaths.Add(Path.Combine(path, "child"));
        (await admission.HasLiveSessionOwnerAsync(path, default)).ShouldBeTrue();
    }
}
