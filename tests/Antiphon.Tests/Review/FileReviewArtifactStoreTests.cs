using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class FileReviewArtifactStoreTests
{
    [Test]
    public async Task Run_dated_parts_survive_restart_and_expire_individually()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 3, 23, 59, 0, TimeSpan.Zero));
            var settings = Options.Create(new ReviewArtifactSettings { Path = root.FullName, RetentionDays = 1 });
            var store = new FileReviewArtifactStore(settings, clock, NullLogger<FileReviewArtifactStore>.Instance);
            var first = new ReviewArtifactLocation(Guid.NewGuid(), Guid.NewGuid(), 2, clock.GetUtcNow().UtcDateTime,
                clock.GetUtcNow().UtcDateTime, "owner/repo", 110, "review", "security");
            var ct = CancellationToken.None;
            await store.WriteAsync(first with { RunStartedAt = null }, 1, "input", "legacy", ct);
            await store.WriteAsync(first, 2, "input", "first", ct);
            store.Attempts(first, "input").ShouldBe([1, 2]);

            clock.Advance(TimeSpan.FromMinutes(2));
            var retry = first with { StartedAt = clock.GetUtcNow().UtcDateTime };
            await store.WriteAsync(retry, 3, "input", "retry", ct);
            store.Attempts(retry, "input").ShouldBe([2, 3]);
            var expectedPath = Path.Combine(root.FullName, "2026", "12", "03", "_owner_repo", "110",
                first.RunId.ToString("N"), "2", $"_review-_security-{first.ExecutionId:N}", "3-input.txt.gz");
            File.Exists(expectedPath).ShouldBeTrue();
            (await store.ReadAsync(retry with { StartedAt = null }, 2, "input", ct)).ShouldBe("first");
            (await store.ReadAsync(first, 1, "input", ct)).ShouldBe("legacy");

            clock.Advance(TimeSpan.FromMinutes(1439));
            store.Attempts(retry, "input").ShouldBe([3]);
            (await store.ReadAsync(retry, 2, "input", ct)).ShouldBeNull();
            (await store.ReadAsync(retry, 3, "input", ct)).ShouldBe("retry");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
