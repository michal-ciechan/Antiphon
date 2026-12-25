using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="FeatureStatusService"/> over an in-memory <see cref="IFeatureStatusStore"/> (CARD-1729 Phase 9): the
/// service asks once for the project and feature and returns the names as read. Phase9FeatureStatusStoreTests covers the
/// query on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class FeatureStatusServiceUnitTests
{
    [Test]
    public async Task The_feature_status_carries_the_feature_and_the_names_read_for_it()
    {
        var store = new FakeStore { Names = ["Plan", "Code"] };
        var project = Guid.NewGuid();

        var status = await new FeatureStatusService(store).GetFeatureStatusAsync(project, "auth", default);

        status.FeatureName.ShouldBe("auth");
        status.CompletedStages.ShouldBe(["Plan", "Code"]);
        store.Calls.ShouldBe([(project, "auth")]);
    }

    [Test]
    public async Task A_feature_with_no_completed_stage_has_an_empty_list()
    {
        var store = new FakeStore();

        var status = await new FeatureStatusService(store).GetFeatureStatusAsync(Guid.NewGuid(), "none", default);

        status.FeatureName.ShouldBe("none");
        status.CompletedStages.ShouldBeEmpty();
    }

    private sealed class FakeStore : IFeatureStatusStore
    {
        public List<string> Names { get; init; } = [];
        public List<(Guid ProjectId, string Feature)> Calls { get; } = [];

        public Task<List<string>> ListCompletedStageNamesAsync(Guid projectId, string featureName, CancellationToken ct)
        {
            Calls.Add((projectId, featureName));
            return Task.FromResult(Names.ToList());
        }
    }
}
