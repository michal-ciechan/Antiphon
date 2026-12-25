using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.ApiKeys;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0166 S2: token_key resolves project-then-global through the real key reader. The global fallback, missing
/// key, env-var and unauthenticated paths run over the in-memory reader in <see cref="TrackerTokenResolverUnitTests"/>.
/// </summary>
[Category("Integration")]
public class TrackerTokenResolverTests
{
    [Test]
    public async Task token_key_resolves_project_key_over_global()
    {
        await using var db = NewDb();
        var project = await AddProjectAsync(db);
        var name = "github-antiphon-sync";
        await AddKeyAsync(db, projectId: null, value: "sk-global", name: name);
        await AddKeyAsync(db, projectId: project.Id, value: "sk-project", name: name);
        var sut = NewResolver(db);
        var config = NewConfig() with { TokenKeyName = name };

        var resolved = await sut.ResolveAsync(config, project.Id, CancellationToken.None);

        resolved.ShouldNotBeNull();
        resolved!.ResolvedToken.ShouldBe("sk-project");
    }

    private static AppDbContext NewDb() => new(TestDbFixture.CreateDbContextOptions());

    private static TrackerTokenResolver NewResolver(AppDbContext db) =>
        new(new ApiKeyEnvironmentReader(db), new FakeApiKeyProtector(), NullLogger<TrackerTokenResolver>.Instance);

    private static IssueTrackerConfig NewConfig() =>
        new(
            TrackerKind.GitHubIssues,
            BaseUrl: "https://api.github.com",
            ProjectKey: null,
            Repository: "acme/app",
            ActiveStates: ["open"],
            ApiKeyEnv: null,
            Jql: null,
            Options: new Dictionary<string, string>());

    private static async Task<string> AddKeyAsync(
        AppDbContext db,
        Guid? projectId,
        string value,
        string? name = null)
    {
        var keyName = name ?? $"tok-{Guid.NewGuid():N}";
        var id = Guid.NewGuid();
        db.ApiKeys.Add(new ApiKey
        {
            Id = id,
            Name = keyName,
            ProjectId = projectId,
            Ciphertext = new FakeApiKeyProtector().Protect(id, value),
            ProtectionVersion = "v1",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        return keyName;
    }

    private static async Task<Project> AddProjectAsync(AppDbContext db)
    {
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"Token Project {Guid.NewGuid():N}",
            GitRepositoryUrl = "https://example.test/repo.git",
            BaseBranch = "main",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project;
    }
}
