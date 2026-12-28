using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class FileReviewArtifactStoreTests : ReviewArtifactStoreContract
{
    [Test]
    public async Task Shared_artifact_store_contract()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var clock = CreateClock();
            var settings = Options.Create(new ReviewArtifactSettings { Path = root.FullName, RetentionDays = 1 });
            await VerifyAsync(new FileReviewArtifactStore(settings, clock, NullLogger<FileReviewArtifactStore>.Instance), clock);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task A_held_folder_lock_is_waited_for()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var clock = CreateClock();
            var settings = Options.Create(new ReviewArtifactSettings { Path = root.FullName, RetentionDays = 1 });
            var store = new FileReviewArtifactStore(settings, clock, NullLogger<FileReviewArtifactStore>.Instance);
            var location = new ReviewArtifactLocation(Guid.NewGuid(), Guid.NewGuid(), 1, clock.GetUtcNow().UtcDateTime,
                clock.GetUtcNow().UtcDateTime, "owner/repo", 110, "review", "security");
            await store.WriteAsync(location, 1, "input", "text", CancellationToken.None);
            var file = Directory.EnumerateFiles(root.FullName, "1-input.txt.gz", SearchOption.AllDirectories).Single();
            Task delete;
            await using (new FileStream(Path.Combine(Path.GetDirectoryName(file)!, ".artifact.lock"),
                             FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                // The call runs up to its first wait, which is the one for the lock.
                delete = store.DeleteAsync(location, 1, "input", CancellationToken.None);
                delete.IsCompleted.ShouldBeFalse(delete.Exception?.ToString());
            }
            await delete;
            File.Exists(file).ShouldBeFalse();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Run_dated_parts_survive_restart_and_expire_individually()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 3, 23, 59, 0, TimeSpan.Zero));
            var settings = Options.Create(new ReviewArtifactSettings { Path = root.FullName, RetentionDays = 1, SweepEnabled = true });
            var store = new FileReviewArtifactStore(settings, clock, NullLogger<FileReviewArtifactStore>.Instance);
            var first = new ReviewArtifactLocation(Guid.NewGuid(), Guid.NewGuid(), 2, clock.GetUtcNow().UtcDateTime,
                clock.GetUtcNow().UtcDateTime, "owner/repo", 110, "review", "security");
            var ct = CancellationToken.None;
            await store.WriteAsync(first with { RunStartedAt = null }, 1, "input", "legacy", ct);
            await store.WriteAsync(first, 2, "input", "first", ct);
            (await store.ListAsync(first, ct)).Select(part => part.Attempt).ShouldBe([1, 2]);

            clock.Advance(TimeSpan.FromMinutes(2));
            var retry = first with { StartedAt = clock.GetUtcNow().UtcDateTime };
            await store.WriteAsync(retry, 3, "input", "retry", ct);
            (await store.ListAsync(retry, ct)).Select(part => part.Attempt).ShouldBe([2, 3]);
            var expectedPath = Path.Combine(root.FullName, "2026", "12", "03", "_owner_repo", "110",
                first.RunId.ToString("N"), "2", $"_review-_security-{first.ExecutionId:N}", "3-input.txt.gz");
            File.Exists(expectedPath).ShouldBeTrue();
            (await store.ReadAsync(retry with { StartedAt = null }, 2, "input", ct)).ShouldBe("first");
            (await store.ReadAsync(first, 1, "input", ct)).ShouldBe("legacy");

            clock.Advance(TimeSpan.FromMinutes(1439));
            (await store.ListAsync(retry, ct)).Select(part => part.Attempt).ShouldBe([3]);
            (await store.ReadAsync(retry, 2, "input", ct)).ShouldBeNull();
            (await store.ReadAsync(retry, 3, "input", ct)).ShouldBe("retry");
            var unmanaged = Path.Combine(root.FullName, "1-input.txt.gz");
            await File.WriteAllTextAsync(unmanaged, "unmanaged", ct);
            File.SetLastWriteTimeUtc(unmanaged, first.StartedAt!.Value);
            (await store.DeleteOlderThanAsync(clock.GetUtcNow().AddDays(-1), ct)).ShouldBe(2);
            Directory.EnumerateFiles(root.FullName, "2-input.txt.gz", SearchOption.AllDirectories).ShouldBeEmpty();
            File.Exists(expectedPath).ShouldBeTrue();
            File.Exists(unmanaged).ShouldBeTrue();
            await store.DeleteAsync(retry, 3, "input", ct);
            File.Exists(expectedPath).ShouldBeFalse();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Hosted_sweeper_runs_with_the_configured_cutoff()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 3, 23, 59, 0, TimeSpan.Zero));
        var store = new ObservedStore();
        using var sweeper = new ReviewArtifactSweeper(store,
            Options.Create(new ReviewArtifactSettings { RetentionDays = 2, SweepEnabled = true }),
            clock, NullLogger<ReviewArtifactSweeper>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sweeper.StartAsync(timeout.Token);
        (await store.Cutoff.Task.WaitAsync(timeout.Token)).ShouldBe(clock.GetUtcNow().AddDays(-2));
        await sweeper.StopAsync(timeout.Token);
    }

    private sealed class ObservedStore : IReviewArtifactStore
    {
        public bool Enabled => true;
        public int MaxBytes => 1024;
        public TaskCompletionSource<DateTimeOffset> Cutoff { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct)
        {
            Cutoff.TrySetResult(cutoff);
            return Task.FromResult(0);
        }

        public Task<IReadOnlyList<ReviewArtifactPart>> ListAsync(ReviewArtifactLocation location, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<string?> ReadAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task WriteAsync(ReviewArtifactLocation location, int attempt, string part, string text, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task DeleteAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
