using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>The lane's store: <see cref="HerdrLaunchContextStore"/>'s reads and the placement row lock on one context.</summary>
public sealed class HerdrLaneStore(AppDbContext db) : IHerdrLaneStore
{
    private readonly HerdrLaunchContextStore _launchContext = new(db);

    public Task<Project?> FindCardProjectAsync(Guid cardId, CancellationToken ct) =>
        _launchContext.FindCardProjectAsync(cardId, ct);

    public Task<Project?> FindBoardProjectAsync(Guid boardId, CancellationToken ct) =>
        _launchContext.FindBoardProjectAsync(boardId, ct);

    public Task<Project?> FindProjectAsync(Guid projectId, CancellationToken ct) =>
        _launchContext.FindProjectAsync(projectId, ct);

    public Task<Agent?> LoadForPlacementEditAsync(Guid agentId, CancellationToken ct) =>
        HerdrPlacementLock.LoadAsync(db, agentId, ct);
}
