using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: the EF <see cref="ApiKeyEnvironmentReader"/> against Postgres: a board's project, the project's
/// JSON columns, and the global plus project-scoped keys a launch names (ordinal names).
/// </summary>
[Category("Integration")]
public sealed class ApiKeyEnvironmentReaderTests
{
    [Test]
    public async Task Reads_board_project_columns_and_referenced_keys()
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        var (board, _) = await Phase9Rows.BoardWithCardAsync(db, "CARD-" + Guid.NewGuid().ToString("N")[..6]);
        var projectId = db.Boards.Single(b => b.Id == board).ProjectId;
        var project = db.Projects.Single(p => p.Id == projectId);
        project.DefaultLaunchEnvJson = """{"A":"1"}""";
        project.ProviderEndpointsJson = """{"x":"y"}""";
        var name = "PHASE9_" + Guid.NewGuid().ToString("N")[..8];
        var now = DateTime.UtcNow;
        ApiKey Key(Guid? scope, string keyName) => new()
        {
            Id = Guid.NewGuid(), Name = keyName, ProjectId = scope, Ciphertext = "c-" + keyName,
            ProtectionVersion = "v1", CreatedAt = now, UpdatedAt = now,
        };
        var global = Key(null, name);
        var scoped = Key(projectId, name);
        db.ApiKeys.AddRange(global, scoped, Key(null, name.ToLowerInvariant()));
        await db.SaveChangesAsync();
        try
        {
            var reader = new ApiKeyEnvironmentReader(db);
            (await reader.ProjectIdForBoardAsync(board, CancellationToken.None)).ShouldBe(projectId);
            (await reader.ProjectIdForBoardAsync(Guid.NewGuid(), CancellationToken.None)).ShouldBeNull();
            (await reader.ProjectDefaultLaunchEnvJsonAsync(projectId, CancellationToken.None)).ShouldNotBeNull().ShouldContain("\"A\"");
            (await reader.ProjectProviderEndpointsJsonAsync(projectId, CancellationToken.None)).ShouldNotBeNull().ShouldContain("\"x\"");
            (await reader.ProjectDefaultLaunchEnvJsonAsync(Guid.NewGuid(), CancellationToken.None)).ShouldBeNull();
            (await reader.KeysAsync(projectId, [name], CancellationToken.None)).Select(k => k.Id)
                .Order().ToArray().ShouldBe(new[] { global.Id, scoped.Id }.Order().ToArray());
            (await reader.KeysAsync(null, [name], CancellationToken.None)).Single().Id.ShouldBe(global.Id);
        }
        finally
        {
            db.ApiKeys.RemoveRange(db.ApiKeys.Where(k => k.Name == name || k.Name == name.ToLowerInvariant()));
            await db.SaveChangesAsync();
        }
    }
}
