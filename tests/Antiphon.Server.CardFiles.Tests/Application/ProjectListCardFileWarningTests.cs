using System.Reflection;
using System.Runtime.ExceptionServices;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Composition;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Domain.Entities;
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

    /// <summary>Passes every call to the real object unless the hook answers it.</summary>
    public class Intercept<T> : DispatchProxy where T : class
    {
        private T _target = null!;
        private Func<MethodInfo, object?[]?, object?>? _hook;

        public static T Wrap(T target, Func<MethodInfo, object?[]?, object?> hook)
        {
            var proxy = Create<T, Intercept<T>>();
            var self = (Intercept<T>)(object)proxy;
            self._target = target;
            self._hook = hook;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (_hook!(method!, args) is { } answered) return answered;
            try { return method!.Invoke(_target, args); }
            catch (TargetInvocationException ex) { ExceptionDispatchInfo.Capture(ex.InnerException!).Throw(); throw; }
        }
    }

    // Git as the list sees it: the repository probe can be made to time out (Unavailable) and board inspection to fail, and
    // probes are counted per repository.
    private sealed class FlakyGit
    {
        public volatile bool ProbeTimesOut;
        public volatile bool InspectionFails;
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Probes = new(StringComparer.OrdinalIgnoreCase);

        public CardTaskFileService Service(CardFilePrivacyWorld world, AppDbContext db, CardFileBoardLookup lookup)
        {
            var git = Intercept<IGitWorkspace>.Wrap(new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance), (method, args) =>
            {
                if (method.Name != nameof(IGitWorkspace.InspectRepositoryAsync)) return null;
                Probes.AddOrUpdate(Path.GetFullPath((string)args![0]!), 1, (_, n) => n + 1);
                return ProbeTimesOut ? Task.FromResult(RepositoryInspection.Unavailable) : null;
            });
            var repository = Intercept<ICardFileRepository>.Wrap(
                new CardFileRepository(new GitProcessGate(), Options.Create(new GitSettings()), NullLogger<CardFileRepository>.Instance),
                (method, _) => method.Name == nameof(ICardFileRepository.InspectAsync) && InspectionFails
                    ? Task.FromException<CardFileRepositoryState>(new TimeoutException("git status timed out"))
                    : null);
            return new CardTaskFileService(new CardTaskFileStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), world.Gate, git,
                NullLogger<CardTaskFileService>.Instance, repository,
                Options.Create(new CardFileSyncSettings { Enabled = true, IntervalSeconds = 0 }), boardLookup: lookup);
        }

        public int ProbesOf(CardFilePrivacyWorld world) => Probes.GetValueOrDefault(Path.GetFullPath(world.Repo.Path));
    }

    private static ProjectCardFileWarningCache Cache(CardFilePrivacyWorld world, FlakyGit git, CardFileBoardLookup lookup, TimeProvider time) =>
        new(Options.Create(new ProjectsSettings()), time, async (id, ct) =>
        {
            await using var db = world.Db();
            return await git.Service(world, db, lookup).ProjectWarningsAsync(id, false, ct);
        }, boardLookup: lookup);

    private static async Task<string[]> ListedAsync(CardFilePrivacyWorld world, FlakyGit git, CardFileBoardLookup lookup,
        ProjectCardFileWarningCache cache, Guid? projectId = null)
    {
        await using var db = world.Db();
        var listed = await Service(db, git.Service(world, db, lookup), cache).GetAllAsync(default);
        return listed.Single(p => p.Id == (projectId ?? world.ProjectId)).CardFileWarnings;
    }

    private static async Task SettleAsync(ProjectCardFileWarningCache cache)
    {
        foreach (var refresh in cache.Refreshes) await refresh;
    }

    // A private card file staged in the index and gone from the working tree: card_file_staged_private_residue.
    private static async Task StagePrivateResidueAsync(CardFilePrivacyWorld world)
    {
        Directory.CreateDirectory(world.DirectoryPath);
        const string path = "docs/cards/board/old[1].md";
        await File.WriteAllTextAsync(Path.Combine(world.Repo.Path, path), "C2928_STAGED_PRIVATE");
        await world.Repo.GitAsync("--literal-pathspecs", "add", "--", path);
        File.Delete(Path.Combine(world.Repo.Path, path));
    }

    [Test]
    public async Task A_timed_out_repository_probe_keeps_the_known_staged_private_warning()
    {
        // Review round 2, F3a: the first probe timing out used to read as "no repository" and replace the residue warning.
        await using var world = new CardFilePrivacyWorld();
        await world.InitializeAsync(false);
        await StagePrivateResidueAsync(world);
        var git = new FlakyGit();
        var lookup = new CardFileBoardLookup();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var cache = Cache(world, git, lookup, time);

        var first = await ListedAsync(world, git, lookup, cache);
        first.ShouldContain("card_file_staged_private_residue");

        git.ProbeTimesOut = true;
        time.Advance(TimeSpan.FromSeconds(31));
        (await ListedAsync(world, git, lookup, cache)).ShouldBe(first);
        await SettleAsync(cache);
        // Exactly the complete answer plus the flag: before the fix the timed-out probe answered card_files_ignore_missing alone,
        // and that replaced the answer, residue warning included.
        var incomplete = await ListedAsync(world, git, lookup, cache);
        incomplete.ShouldBe(first.Append("status_unavailable").Order(StringComparer.Ordinal).ToArray());
        incomplete.ShouldContain("card_file_staged_private_residue");

        // Past the maximum age the list waits for a check; it times out again and the warning is still shown.
        time.Advance(TimeSpan.FromSeconds(600));
        (await ListedAsync(world, git, lookup, cache)).ShouldBe(incomplete);

        // Once Git answers, the complete answer replaces the flag and equals the old list.
        git.ProbeTimesOut = false;
        time.Advance(TimeSpan.FromSeconds(601));
        var complete = await ListedAsync(world, git, lookup, cache);
        complete.ShouldBe(first);
        complete.ShouldBe(await OldListAsync(world));
    }

    [Test]
    public async Task Only_a_write_on_the_project_drops_its_answer()
    {
        // Review round 2, F3b: every BoardChanged event (a comment on another project) used to drop every project's answer.
        await using var a = new CardFilePrivacyWorld();
        await a.InitializeAsync(false);
        await StagePrivateResidueAsync(a);
        await using var b = new CardFilePrivacyWorld();
        await b.InitializeAsync();
        var git = new FlakyGit();
        var lookup = new CardFileBoardLookup();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var cache = Cache(a, git, lookup, time);

        (await ListedAsync(a, git, lookup, cache)).ShouldContain("card_file_staged_private_residue");
        var probesA = git.ProbesOf(a);
        var probesB = git.ProbesOf(b);
        probesA.ShouldBeGreaterThan(0);
        probesB.ShouldBeGreaterThan(0);

        // A comment on project B publishes BoardChanged, which invalidates the shared board lookup and nothing more.
        lookup.Invalidate();
        (await ListedAsync(a, git, lookup, cache)).ShouldContain("card_file_staged_private_residue");
        git.ProbesOf(a).ShouldBe(probesA);
        git.ProbesOf(b).ShouldBe(probesB);

        // A card-visibility write on B's board drops B's answer only.
        await using (var db = b.Db())
            git.Service(b, db, lookup).InvalidateCardVisibility(b.BoardId);
        await ListedAsync(a, git, lookup, cache);
        git.ProbesOf(a).ShouldBe(probesA);
        git.ProbesOf(b).ShouldBe(probesB + 1);

        // A board added to project A changes A's inputs: A is worked out again, B is not.
        await using (var db = a.Db())
        {
            db.Boards.Add(new Board { Id = Guid.NewGuid(), ProjectId = a.ProjectId, Name = "Second", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            git.Service(a, db, lookup).InvalidateBoardLookups();
        }
        (await ListedAsync(a, git, lookup, cache)).ShouldBe(await OldListAsync(a));
        git.ProbesOf(a).ShouldBe(probesA + 1);
        git.ProbesOf(b).ShouldBe(probesB + 1);
    }

    [Test]
    public async Task A_warning_an_incomplete_check_found_outlives_the_older_answers_age()
    {
        // Review round 2, F3c: a warning first found by a partial check took the older answer's age and was dropped with it.
        await using var world = new CardFilePrivacyWorld();
        await world.InitializeAsync();
        var git = new FlakyGit();
        var lookup = new CardFileBoardLookup();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var cache = Cache(world, git, lookup, time);

        var first = await ListedAsync(world, git, lookup, cache);
        first.ShouldNotContain("card_files_ignore_missing");

        // The ignore block goes; the board's Git inspection fails, so the check is partial but finds the missing block.
        await File.WriteAllTextAsync(Path.Combine(world.Repo.Path, ".gitignore"), "# nothing\n");
        git.InspectionFails = true;
        time.Advance(TimeSpan.FromSeconds(31));
        await ListedAsync(world, git, lookup, cache);
        await SettleAsync(cache);
        var partial = await ListedAsync(world, git, lookup, cache);
        partial.ShouldContain("card_files_ignore_missing");
        partial.ShouldContain("status_unavailable");

        // Past the first answer's maximum age the list waits for a check that now cannot even probe the repository; the
        // warning the partial check found is still shown.
        git.ProbeTimesOut = true;
        time.Advance(TimeSpan.FromSeconds(580));
        var later = await ListedAsync(world, git, lookup, cache);
        later.ShouldContain("card_files_ignore_missing");
        later.ShouldContain("status_unavailable");

        // A complete check replaces it.
        git.ProbeTimesOut = false;
        git.InspectionFails = false;
        time.Advance(TimeSpan.FromSeconds(601));
        var complete = await ListedAsync(world, git, lookup, cache);
        complete.ShouldNotContain("status_unavailable");
        complete.ShouldBe(await OldListAsync(world));
    }
}
