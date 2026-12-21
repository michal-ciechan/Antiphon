using Antiphon.Server.Application.Review.Execution;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #355: a state template render past its deadline is retried with a longer one before its step fails.</summary>
[Category("Unit")]
public sealed class ReviewStateTemplateRetryTests
{
    [Test]
    public void Deadlines_double_per_attempt_and_at_least_one_attempt_runs()
    {
        ReviewStateTemplate.RenderDeadlines(10, 2).ShouldBe([TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)]);
        ReviewStateTemplate.RenderDeadlines(5, 3).ShouldBe([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)]);
        ReviewStateTemplate.RenderDeadlines(10, 0).ShouldBe([TimeSpan.FromSeconds(10)]);
    }

    [Test]
    public async Task A_timed_out_render_is_retried_and_succeeds_when_the_retry_is_fast()
    {
        var seen = new List<TimeSpan>();
        var result = await ReviewStateTemplate.RetryRenderAsync(ReviewStateTemplate.RenderDeadlines(10, 2), budget =>
        {
            seen.Add(budget);
            return seen.Count == 1 ? Task.FromException<string?>(new TimeoutException("slow")) : Task.FromResult<string?>("rendered");
        });
        result.ShouldBe("rendered");
        seen.ShouldBe([TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)]);
    }

    [Test]
    public async Task The_last_timeout_fails_and_other_errors_are_not_retried()
    {
        var attempts = 0;
        await Should.ThrowAsync<TimeoutException>(() => ReviewStateTemplate.RetryRenderAsync<string?>(ReviewStateTemplate.RenderDeadlines(1, 3), _ =>
        {
            attempts++;
            throw new TimeoutException("still slow");
        }));
        attempts.ShouldBe(3);

        attempts = 0;
        await Should.ThrowAsync<InvalidOperationException>(() => ReviewStateTemplate.RetryRenderAsync<string?>(ReviewStateTemplate.RenderDeadlines(1, 3), _ =>
        {
            attempts++;
            throw new InvalidOperationException("bad template");
        }));
        attempts.ShouldBe(1);
    }
}
