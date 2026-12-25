using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="CardSiblingInspectionService"/> over an in-memory <see cref="ICardSiblingInspectionStore"/> (CARD-1729
/// Phase 9): the configured default reads the project's base branch only when the task has a project, and falls back to
/// the git default; a task without a card or repository proceeds without any read. The git-backed inspection stays in
/// DispatchSiblingInspectionTests on PostgreSQL; Phase9CardSiblingInspectionStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class CardSiblingInspectionServiceUnitTests
{
    [Test]
    public async Task The_configured_default_reads_the_project_only_when_the_task_has_one()
    {
        var store = new FakeStore { BaseBranch = "develop" };
        var service = Service(store, defaultBranch: "trunk");
        using var inspection = service.Begin("/repo", default);

        (await service.ConfiguredDefaultAsync(new AgentTask { Id = Guid.NewGuid() }, inspection, default)).ShouldBe("trunk");
        store.Calls.ShouldBeEmpty();
        var projectId = Guid.NewGuid();
        (await service.ConfiguredDefaultAsync(new AgentTask { Id = Guid.NewGuid(), ProjectId = projectId }, inspection, default))
            .ShouldBe("develop");
        store.Calls.ShouldBe([$"project:{projectId}"]);
        store.BaseBranch = null;
        (await service.ConfiguredDefaultAsync(new AgentTask { Id = Guid.NewGuid(), ProjectId = projectId }, inspection, default))
            .ShouldBe("trunk");
    }

    [Test]
    public async Task A_task_without_a_card_or_repository_proceeds_without_a_read()
    {
        var store = new FakeStore();
        var service = Service(store, defaultBranch: "master");

        (await service.InspectAsync(new AgentTask { Id = Guid.NewGuid(), RepoPath = Path.GetTempPath() }, default))
            .ShouldBeSameAs(SiblingBaseGuard.Proceed);
        (await service.InspectAsync(new AgentTask { Id = Guid.NewGuid(), CardId = Guid.NewGuid() }, default))
            .ShouldBeSameAs(SiblingBaseGuard.Proceed);
        store.Calls.ShouldBeEmpty();
    }

    private static CardSiblingInspectionService Service(FakeStore store, string defaultBranch) => new(store, null!,
        Options.Create(new GitSettings { DefaultBranch = defaultBranch }), TimeProvider.System, new GitProcessGate());

    private sealed class FakeStore : ICardSiblingInspectionStore
    {
        public string? BaseBranch { get; set; }
        public List<string> Calls { get; } = [];
        public ICardSiblingInventoryStore Inventory => throw new InvalidOperationException("no inventory read expected");

        public Task<string?> FindProjectBaseBranchAsync(Guid projectId, CancellationToken ct)
        {
            Calls.Add($"project:{projectId}");
            return Task.FromResult(BaseBranch);
        }

        public Task<string?> FindCardIdentifierAsync(Guid? cardId, CancellationToken ct)
        {
            Calls.Add($"card:{cardId}");
            return Task.FromResult<string?>(null);
        }
    }
}
