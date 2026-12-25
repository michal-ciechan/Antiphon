using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Antiphon.Tests.Review;

public abstract class ReviewArtifactStoreContract
{
    protected static FakeTimeProvider CreateClock() =>
        new(new DateTimeOffset(2026, 12, 3, 23, 59, 0, TimeSpan.Zero));

    protected static async Task VerifyAsync(IReviewArtifactStore store, FakeTimeProvider clock)
    {
        var start = clock.GetUtcNow().UtcDateTime;
        var location = new ReviewArtifactLocation(Guid.NewGuid(), Guid.NewGuid(), 2, start, start, "owner/repo", 110, "review", "checks");
        var other = location with { ExecutionId = Guid.NewGuid() };
        var ct = CancellationToken.None;

        store.Enabled.ShouldBeTrue();
        (await store.ReadAsync(location, 1, "input", ct)).ShouldBeNull();
        (await store.ListAsync(location, ct)).ShouldBeEmpty();

        await store.WriteAsync(location, 1, "input", "prompt 🚀", ct);
        await store.WriteAsync(location, 1, ReviewArtifactParts.PromptSpans, "{}", ct);
        await store.WriteAsync(location, 2, "output", "", ct);
        (await store.ReadAsync(location, 1, "input", ct)).ShouldBe("prompt 🚀");
        (await store.ReadAsync(location, 2, "output", ct)).ShouldBe("");
        (await store.ReadAsync(other, 1, "input", ct)).ShouldBeNull();
        (await store.ListAsync(location, ct)).OrderBy(p => p.Attempt).ThenBy(p => p.Part).ShouldBe(
            [new ReviewArtifactPart(1, "input"), new(1, ReviewArtifactParts.PromptSpans), new(2, "output")]);

        clock.Advance(TimeSpan.FromHours(23));
        await store.WriteAsync(location, 1, "input", "replacement", ct);
        await store.DeleteAsync(location, 2, "output", ct);
        await store.DeleteAsync(location, 2, "output", ct);
        clock.Advance(TimeSpan.FromHours(2));
        var retry = location with { StartedAt = clock.GetUtcNow().UtcDateTime };
        (await store.ListAsync(retry, ct)).ShouldBe([new ReviewArtifactPart(1, "input")]);
        (await store.ReadAsync(retry, 1, ReviewArtifactParts.PromptSpans, ct)).ShouldBeNull();
        (await store.DeleteOlderThanAsync(clock.GetUtcNow().AddDays(-1), ct)).ShouldBe(1);
        (await store.ReadAsync(retry, 1, "input", ct)).ShouldBe("replacement");
        await store.DeleteAsync(retry, 1, "input", ct);
        (await store.ListAsync(retry, ct)).ShouldBeEmpty();
    }
}
