using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Composition;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2928: the project list serves remembered card-file warnings from a real repository and a real database, and gives the
/// same warnings as the old list once its answer is refreshed or dropped.
/// </summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public class ProjectListCardFileWarningTests
{
    private static ProjectService Service(AppDbContext db, CardTaskFileService files, ProjectCardFileWarningCache? cache) =>
        new(new ProjectStore(db), new ProjectRuntimeStore(db), new EfUnitOfWork(db), null!, Options.Create(new GithubSettings()),
            NullLogger<ProjectService>.Instance, cardFiles: files, cardFileWarnings: cache);

    private static async Task<string[]> ListedAsync(CardFilePrivacyWorld world, ProjectCardFileWarningCache? cache)
    {
        await using var db = world.Db();
        var files = world.Service(db);
        var listed = await Service(db, files, cache).GetAllAsync(default);
        return listed.Single(p => p.Id == world.ProjectId).CardFileWarnings;
    }

    private static async Task<string[]> OldListAsync(CardFilePrivacyWorld world) => await ListedAsync(world, cache: null);

    [Test]
    public async Task The_list_remembers_then_refreshes_and_matches_the_old_list()
    {
        await using var world = new CardFilePrivacyWorld();
        await world.InitializeAsync();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var cache = new ProjectCardFileWarningCache(Options.Create(new ProjectsSettings()), time, async (id, ct) =>
        {
            await using var db = world.Db();
            return await world.Service(db).ProjectWarningsAsync(id, false, ct);
        });

        var first = await ListedAsync(world, cache);
        first.ShouldBe(await OldListAsync(world));
        first.ShouldNotContain("card_files_ignore_missing");

        // The ignore block goes away outside Antiphon (no write through the server).
        await File.WriteAllTextAsync(Path.Combine(world.Repo.Path, ".gitignore"), "# nothing\n");
        (await OldListAsync(world)).ShouldContain("card_files_ignore_missing");

        // Inside the fresh window the remembered answer is served.
        (await ListedAsync(world, cache)).ShouldBe(first);

        // Past it, the old answer is served once more while the background check runs; then the new answer equals the old list.
        time.Advance(TimeSpan.FromSeconds(31));
        (await ListedAsync(world, cache)).ShouldBe(first);
        foreach (var refresh in cache.Refreshes) await refresh;
        var refreshed = await ListedAsync(world, cache);
        refreshed.ShouldContain("card_files_ignore_missing");
        refreshed.ShouldBe(await OldListAsync(world));
    }

    [Test]
    public async Task A_board_or_project_write_drops_the_remembered_answer_at_once()
    {
        await using var world = new CardFilePrivacyWorld();
        await world.InitializeAsync();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var lookup = new CardFileBoardLookup();
        using var cache = new ProjectCardFileWarningCache(Options.Create(new ProjectsSettings()), time, refresh: null, boardLookup: lookup);
        await using var db = world.Db();
        var files = new CardTaskFileService(new CardTaskFileStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), world.Gate,
            new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance), NullLogger<CardTaskFileService>.Instance,
            new CardFileRepository(new GitProcessGate(), Options.Create(new GitSettings()), NullLogger<CardFileRepository>.Instance),
            Options.Create(new CardFileSyncSettings { Enabled = true, IntervalSeconds = 0 }), boardLookup: lookup);
        var service = Service(db, files, cache);

        var first = (await service.GetAllAsync(default)).Single(p => p.Id == world.ProjectId).CardFileWarnings;
        first.ShouldNotContain("card_files_ignore_missing");
        await File.WriteAllTextAsync(Path.Combine(world.Repo.Path, ".gitignore"), "# nothing\n");

        // Every project, board and card-visibility write calls this after saving; it invalidates the shared board lookup.
        files.InvalidateBoardLookups();

        var after = (await service.GetAllAsync(default)).Single(p => p.Id == world.ProjectId).CardFileWarnings;
        after.ShouldContain("card_files_ignore_missing");
        after.ShouldBe(await OldListAsync(world));
    }
}
