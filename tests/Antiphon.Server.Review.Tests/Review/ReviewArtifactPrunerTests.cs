using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #134: the run-aware artifact pruner over the file store, in a temporary directory per test. Every deletion
/// these tests cause is inside that directory.
/// </summary>
[Category("Unit")]
public sealed class ReviewArtifactPrunerTests
{
    private static readonly DateTimeOffset Then = new(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Retention_deletes_finished_and_rowless_runs_and_keeps_open_runs_whatever_their_age()
    {
        using var h = new PrunerHarness(Then);
        var closedOld = await h.WriteRunAsync(ReviewRunStatus.Closed, Then.AddDays(1), "other/repo");
        var failedOld = await h.WriteRunAsync(ReviewRunStatus.Failed, Then.AddDays(1));
        var openOld = await h.WriteRunAsync(ReviewRunStatus.Running, Then.AddDays(1));
        var rowless = Guid.NewGuid();
        await h.Store.WriteAsync(new ReviewArtifactLocation(rowless, Guid.NewGuid(), 1, Then.UtcDateTime), 1, "input", "legacy", default);
        h.Clock.SetUtcNow(Now);
        var closedRecent = await h.WriteRunAsync(ReviewRunStatus.Closed, Now.AddDays(-1));

        var preview = await h.Pruner.PruneAsync(dryRun: true, default);
        preview.Supported.ShouldBeTrue();
        preview.DryRun.ShouldBeTrue();
        preview.RunsScanned.ShouldBe(5);
        preview.OpenRunsKept.ShouldBe(1);
        preview.RunsDeleted.ShouldBe(0);
        preview.Runs.Select(run => run.RunId).ShouldBe([closedOld, failedOld, rowless], ignoreOrder: true);
        preview.Runs.ShouldAllBe(run => run.Reason == ReviewArtifactPruner.Retention);
        preview.Runs.Single(run => run.RunId == rowless).Basis.ShouldBe(ReviewArtifactPruner.DatedPath);
        preview.Runs.Single(run => run.RunId == closedOld).Basis.ShouldBe(ReviewArtifactPruner.RunFinished);
        preview.TotalBytesAfter.ShouldBeLessThan(preview.TotalBytesBefore);
        h.RunFiles(closedOld).ShouldNotBeEmpty("a dry run deletes nothing");
        h.Pruner.LastResult.ShouldBeNull("a dry run is not the last prune");

        var result = await h.Pruner.PruneAsync(dryRun: false, default);
        result.RunsDeleted.ShouldBe(3);
        result.Failures.ShouldBe(0);
        result.FilesDeleted.ShouldBe(5);
        result.BytesFreed.ShouldBeGreaterThan(0);
        result.TotalBytesAfter.ShouldBe(result.TotalBytesBefore - result.BytesFreed);
        h.Pruner.LastResult.ShouldBe(result);
        h.RunFiles(closedOld).ShouldBeEmpty();
        h.RunFiles(failedOld).ShouldBeEmpty();
        h.RunFiles(rowless).ShouldBeEmpty();
        h.RunFiles(openOld).Count.ShouldBe(2, "an open run is never pruned, whatever its age");
        h.RunFiles(closedRecent).Count.ShouldBe(2);
        // Now-empty dated parents go; ones still holding another run stay.
        Directory.Exists(Path.Combine(h.Root, "2026", "09", "01", "_other_repo")).ShouldBeFalse();
        Directory.Exists(Path.Combine(h.Root, "2026", "09", "01", "_acme_widgets", "local")).ShouldBeTrue();
        Directory.Exists(h.Root).ShouldBeTrue();
    }

    [Test]
    public async Task Size_cap_deletes_the_oldest_finished_runs_first_and_leaves_open_and_just_finished_runs()
    {
        using var h = new PrunerHarness(Now.AddDays(-12));
        var open = await h.WriteRunAsync(ReviewRunStatus.AwaitingFixes, Now.AddDays(-11));
        h.Clock.SetUtcNow(Now.AddDays(-10));
        var tenDays = await h.WriteRunAsync(ReviewRunStatus.Merged, Now.AddDays(-10));
        h.Clock.SetUtcNow(Now.AddDays(-5));
        var fiveDays = await h.WriteRunAsync(ReviewRunStatus.Closed, Now.AddDays(-5));
        h.Clock.SetUtcNow(Now.AddDays(-2));
        var twoDays = await h.WriteRunAsync(ReviewRunStatus.Closed, Now.AddDays(-2));
        h.Clock.SetUtcNow(Now);
        var justFinished = await h.WriteRunAsync(ReviewRunStatus.Closed, Now.AddMinutes(-10));

        var inventory = await h.Store.InventoryAsync(default);
        inventory.Runs.Count.ShouldBe(5);
        var oldest = inventory.Runs.Single(run => run.RunId == tenDays).Bytes;
        h.Settings.MaxTotalBytes = inventory.TotalBytes - oldest;
        var one = await h.Pruner.PruneAsync(dryRun: true, default);
        one.Runs.Select(run => (run.RunId, run.Reason)).ShouldBe([(tenDays, ReviewArtifactPruner.Cap)]);

        h.Settings.MaxTotalBytes = 1;
        var all = await h.Pruner.PruneAsync(dryRun: true, default);
        all.Runs.Select(run => run.RunId).ShouldBe([tenDays, fiveDays, twoDays], "oldest finished first; open and just-finished runs stay");
        all.OpenRunsKept.ShouldBe(1);

        var result = await h.Pruner.PruneAsync(dryRun: false, default);
        result.RunsDeleted.ShouldBe(3);
        h.RunFiles(open).Count.ShouldBe(2);
        h.RunFiles(justFinished).Count.ShouldBe(2);
        h.RunFiles(tenDays).ShouldBeEmpty();
    }

    [Test]
    public async Task Only_run_directories_in_the_dated_layout_are_listed_or_deleted()
    {
        using var h = new PrunerHarness(Then);
        var run = await h.WriteRunAsync(ReviewRunStatus.Closed, Then.AddDays(1));
        var runDirectory = h.RunDirectory(run);
        var stray = Path.Combine(runDirectory, "notes");
        Directory.CreateDirectory(stray);
        await File.WriteAllTextAsync(Path.Combine(stray, "keep.txt"), "not an artifact folder");
        var unmanaged = new[]
        {
            Path.Combine(h.Root, "notes", Guid.NewGuid().ToString("N")),
            Path.Combine(h.Root, "2026", "13", "45", Guid.NewGuid().ToString("N")),
            Path.Combine(h.Root, "2026", "09", "01", Guid.NewGuid().ToString("N").ToUpperInvariant()),
            Path.Combine(h.Root, "2026", "09", "01", "not-a-run"),
        };
        foreach (var directory in unmanaged)
        {
            Directory.CreateDirectory(Path.Combine(directory, "1", Guid.NewGuid().ToString("N")));
            await File.WriteAllTextAsync(Path.Combine(directory, "1-input.txt.gz"), "unmanaged");
        }
        h.Clock.SetUtcNow(Now);

        (await h.Store.InventoryAsync(default)).Runs.Select(usage => usage.RunId).ShouldBe([run]);
        var result = await h.Pruner.PruneAsync(dryRun: false, default);
        result.Runs.Select(pruned => pruned.RunId).ShouldBe([run]);
        result.Runs[0].Kept.ShouldBe(1, "the unexpected folder in the run directory is left");
        h.RunFiles(run).ShouldBe([Path.Combine(stray, "keep.txt")]);
        Directory.Exists(runDirectory).ShouldBeTrue("a run directory that is not empty stays");
        foreach (var directory in unmanaged)
            File.Exists(Path.Combine(directory, "1-input.txt.gz")).ShouldBeTrue(directory);

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(h.Root));
        FileReviewArtifactStore.IsPrunableRunDirectory(root, runDirectory, run).ShouldBeTrue();
        FileReviewArtifactStore.IsPrunableRunDirectory(root, runDirectory, Guid.NewGuid()).ShouldBeFalse("another run's id");
        FileReviewArtifactStore.IsPrunableRunDirectory(root, root, run).ShouldBeFalse("the root itself");
        FileReviewArtifactStore.IsPrunableRunDirectory(root, Path.Combine(root, "2026", "09", "01"), run).ShouldBeFalse("a dated parent");
        var escaped = Path.Combine(root, "..", Path.GetFileName(root) + "-outside", "2026", "09", "01", run.ToString("N"));
        FileReviewArtifactStore.IsPrunableRunDirectory(root, escaped, run).ShouldBeFalse("outside the root");
        FileReviewArtifactStore.IsStrictlyUnder(root, root + "-sibling").ShouldBeFalse("a sibling sharing the root's prefix");
        FileReviewArtifactStore.IsStrictlyUnder(root, Path.Combine(root, "2026", "..", "..", "x")).ShouldBeFalse();
        FileReviewArtifactStore.IsStrictlyUnder(root, Path.Combine(root, "2026")).ShouldBeTrue();
    }

    [Test]
    public async Task A_run_that_cannot_be_deleted_is_reported_and_the_sweep_goes_on()
    {
        using var h = new PrunerHarness(Then);
        var locked = await h.WriteRunAsync(ReviewRunStatus.Closed, Then.AddDays(1));
        var other = await h.WriteRunAsync(ReviewRunStatus.Closed, Then.AddDays(1));
        h.Clock.SetUtcNow(Now);
        var execution = Directory.GetDirectories(Path.Combine(h.RunDirectory(locked), "1")).Single();
        ReviewArtifactPruneResultDto result;
        // The store takes each execution folder's lock before deleting; holding it makes that run fail.
        await using (new FileStream(Path.Combine(execution, ".artifact.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            result = await h.Pruner.PruneAsync(dryRun: false, default);

        result.Failures.ShouldBe(1);
        result.RunsDeleted.ShouldBe(1);
        result.Runs.Single(run => run.RunId == locked).Error.ShouldNotBeNull();
        h.RunFiles(other).ShouldBeEmpty();
        h.RunFiles(locked).Count(file => file.EndsWith(".txt.gz", StringComparison.Ordinal)).ShouldBe(2);
    }

    [Test]
    public async Task Hosted_pruner_runs_at_start_when_enabled_and_not_when_disabled()
    {
        using (var off = new PrunerHarness(Then, settings => settings.Prune.Enabled = false))
        {
            var kept = await off.WriteRunAsync(ReviewRunStatus.Closed, Then.AddDays(1));
            off.Clock.SetUtcNow(Now);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await off.Pruner.StartAsync(timeout.Token);
            await off.Pruner.ExecuteTask!.WaitAsync(timeout.Token);
            off.Pruner.LastResult.ShouldBeNull();
            off.RunFiles(kept).Count.ShouldBe(2);
            await off.Pruner.StopAsync(timeout.Token);
        }

        using var on = new PrunerHarness(Then);
        var pruned = await on.WriteRunAsync(ReviewRunStatus.Closed, Then.AddDays(1));
        on.Clock.SetUtcNow(Now);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            await on.Pruner.StartAsync(timeout.Token);
            while (on.Pruner.LastResult is null)
                await Task.Delay(20, timeout.Token);
            on.Pruner.LastResult.RunsDeleted.ShouldBe(1);
            on.RunFiles(pruned).ShouldBeEmpty();
            await on.Pruner.StopAsync(timeout.Token);
        }
    }

    [Test]
    public async Task Status_reports_size_files_oldest_date_free_space_and_low_space()
    {
        using var h = new PrunerHarness(Then, settings => settings.LowSpaceFreeBytes = long.MaxValue);
        await h.WriteRunAsync(ReviewRunStatus.Closed, Then.AddDays(1));
        h.Clock.SetUtcNow(Now);
        await h.WriteRunAsync(ReviewRunStatus.Running, Now);

        var status = await h.Pruner.StatusAsync(default);
        status.Store.ShouldBe("File");
        status.Enabled.ShouldBeTrue();
        status.PruneSupported.ShouldBeTrue();
        status.PruneEnabled.ShouldBeTrue();
        status.PruneInterval.ShouldBe("01:00:00");
        status.RunCount.ShouldBe(2);
        status.FileCount.ShouldBe(4);
        status.TotalBytes.ShouldBeGreaterThan(0);
        status.OldestDate.ShouldBe(new DateOnly(2026, 9, 1));
        status.FreeBytes.ShouldNotBeNull(string.Join('\n', h.StoreLog.Warnings));
        status.LowSpace.ShouldBeTrue("free space is under a threshold of long.MaxValue");
        status.LastPrune.ShouldBeNull();

        var off = new ReviewArtifactPruner(new FileReviewArtifactStore(Options.Create(new ReviewArtifactSettings()), h.Clock,
                NullLogger<FileReviewArtifactStore>.Instance), h.Scopes, Options.Create(new ReviewArtifactSettings()),
            Options.Create(new ReviewSettings()), h.Clock, NullLogger<ReviewArtifactPruner>.Instance);
        var capture = await off.StatusAsync(default);
        capture.Enabled.ShouldBeFalse();
        capture.PruneSupported.ShouldBeFalse();
        capture.Detail.ShouldNotBeNull();
        var nothing = await off.PruneAsync(dryRun: false, default);
        nothing.Supported.ShouldBeFalse();
        nothing.Runs.ShouldBeEmpty();
        off.Dispose();
    }

    [Test]
    public void Settings_validation_refuses_a_bad_interval_cap_or_threshold_and_prune_follows_the_path()
    {
        var validator = new ReviewArtifactSettingsValidator();
        validator.Validate(null, new ReviewArtifactSettings()).Succeeded.ShouldBeTrue();
        foreach (var interval in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(30), TimeSpan.FromDays(8), TimeSpan.FromHours(-1) })
        {
            var failed = validator.Validate(null, new ReviewArtifactSettings { Prune = new() { Interval = interval } });
            failed.Failed.ShouldBeTrue(interval.ToString());
            failed.FailureMessage.ShouldContain("Review:Artifacts:Prune:Interval");
        }
        validator.Validate(null, new ReviewArtifactSettings { Prune = new() { Interval = TimeSpan.FromMinutes(1) } }).Succeeded.ShouldBeTrue();
        validator.Validate(null, new ReviewArtifactSettings { MaxTotalBytes = -1 }).FailureMessage.ShouldContain("Review:Artifacts:MaxTotalBytes");
        validator.Validate(null, new ReviewArtifactSettings { LowSpaceFreeBytes = -1 }).FailureMessage.ShouldContain("Review:Artifacts:LowSpaceFreeBytes");

        new ReviewArtifactSettings().PruneEnabled.ShouldBeFalse("no path, no file capture to prune");
        new ReviewArtifactSettings { Path = "/data/artifacts" }.PruneEnabled.ShouldBeTrue("on by default with a path");
        new ReviewArtifactSettings { Path = "/data/artifacts", Prune = new() { Enabled = false } }.PruneEnabled.ShouldBeFalse();
        new ReviewArtifactSettings { Prune = new() { Enabled = true } }.PruneEnabled.ShouldBeTrue();
    }

    /// <summary>A temporary file store, an in-memory run table and a pruner over both.</summary>
    internal sealed class PrunerHarness : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("review-artifact-prune-");
        private readonly ServiceProvider _services;
        private readonly InMemoryReviewStore _reviews = new();

        public PrunerHarness(DateTimeOffset start, Action<ReviewArtifactSettings>? configure = null)
        {
            Clock = new FakeTimeProvider(start);
            Settings = new ReviewArtifactSettings { Path = _root.FullName, RetentionDays = 30 };
            configure?.Invoke(Settings);
            var options = Options.Create(Settings);
            Store = new FileReviewArtifactStore(options, Clock, new LoggerFactory([StoreLog]).CreateLogger<FileReviewArtifactStore>());
            _services = new ServiceCollection().AddScoped<IReviewStore>(_ => _reviews).BuildServiceProvider();
            Pruner = new ReviewArtifactPruner(Store, Scopes, options, Options.Create(new ReviewSettings()), Clock,
                NullLogger<ReviewArtifactPruner>.Instance);
        }

        /// <summary>What the store could not do and why (GitHub #377: free space was once unknown and nothing said why).</summary>
        public ReviewTestLog StoreLog { get; } = new();

        public FakeTimeProvider Clock { get; }
        public ReviewArtifactSettings Settings { get; }
        public FileReviewArtifactStore Store { get; }
        public ReviewArtifactPruner Pruner { get; }
        public string Root => _root.FullName;
        public IServiceScopeFactory Scopes => _services.GetRequiredService<IServiceScopeFactory>();

        /// <summary>A run row with <paramref name="status"/> last updated at <paramref name="updatedAt"/>, and two parts written now.</summary>
        public async Task<Guid> WriteRunAsync(ReviewRunStatus status, DateTimeOffset updatedAt, string repo = "acme/widgets")
        {
            var started = Clock.GetUtcNow().UtcDateTime;
            var run = new ReviewRun
            {
                Id = Guid.NewGuid(), Status = status, Stage = ReviewStage.Done, StartedAt = started, UpdatedAt = updatedAt.UtcDateTime,
                Subject = new ReviewSubject { Host = ReviewHost.Local, Repo = repo, CreatedAt = started },
            };
            _reviews.Runs.Add(run);
            var location = new ReviewArtifactLocation(run.Id, Guid.NewGuid(), 1, started, started, repo, null, "review", "security");
            await Store.WriteAsync(location, 1, "input", "brief " + run.Id, default);
            await Store.WriteAsync(location, 1, "output", "answer " + run.Id, default);
            return run.Id;
        }

        /// <summary>The run's directory: the only one with its id under the root.</summary>
        public string RunDirectory(Guid runId) =>
            Directory.EnumerateDirectories(Root, runId.ToString("N"), SearchOption.AllDirectories).Single();

        /// <summary>Every file left under the run's directories (the folder lock excluded).</summary>
        public IReadOnlyList<string> RunFiles(Guid runId) =>
            Directory.EnumerateDirectories(Root, runId.ToString("N"), SearchOption.AllDirectories)
                .SelectMany(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                .Where(file => Path.GetFileName(file) != ".artifact.lock")
                .ToList();

        public void Dispose()
        {
            Pruner.Dispose();
            _services.Dispose();
            // Only this test's own temporary directory.
            _root.Delete(recursive: true);
        }
    }
}
