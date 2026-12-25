using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    /// <summary>
    /// GitHub #354: an opened event handled after its PR merged keeps the Opened event and says the PR merged before review, when the
    /// rules would have started one; a PR that would not have started (a draft) stays a plain ignore.
    /// </summary>
    [Test]
    public async Task An_opened_event_handled_after_the_merge_records_merged_before_review_and_starts_nothing()
    {
        const int merged = 8541, closed = 8542, draft = 8543;
        const string repo = "late-org/widgets";
        var identity = new CodeHostRepositoryIdentity(DefaultIdentity.Issuer, merged);
        var originalIdentity = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity!(target);
        factory.Host.ContainsPullRequest = (target, number) => target.Repo == repo && number is merged or closed or draft;
        factory.Host.Open(merged, "Merged fast", "dana", BaseSha, HeadSha, Files, Diff).Merge();
        factory.Host.Open(closed, "Closed fast", "dana", BaseSha, HeadSha, Files, Diff).Close();
        factory.Host.Open(draft, "Draft merged", "dana", BaseSha, HeadSha, Files, Diff).Merge();
        using var client = factory.CreateClient();
        var services = factory.Services;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var clock = new FakeTimeProvider(new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12)));
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()),
            clock, NullLogger<ReviewTriggerSnapshot>.Instance);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
        var dispatcher = new ReviewTriggerDispatcher(new ReviewTriggerActions(poller, snapshot,
            services.GetRequiredService<IOptions<ReviewCodeHostSettings>>()), services.GetRequiredService<ReviewTriggerHealth>(),
            NullLogger<ReviewTriggerDispatcher>.Instance);
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var row = new ReviewTriggerRepository(ReviewHost.GitHub, identity.Key, repo, "late-org", true, "ops", clock.GetUtcNow());
        try
        {
            await store.SetEnrollmentAsync(row, default);
            var sent = clock.GetUtcNow().AddMinutes(-55);
            await SendOpened(merged, false, sent);
            await SendOpened(closed, false, null);
            await SendOpened(draft, true, sent);
            (await RunsByPrInRepoAsync(client, repo, merged, closed, draft)).ShouldBeEmpty();

            var late = (await store.DecisionsAsync(ReviewRunScope.Instance, identity.Key, merged, null, 10, default)).ShouldHaveSingleItem();
            (late.Event, late.Result).ShouldBe(("Opened", "Ignore"));
            late.Reason.ShouldBe("Merged before review: 55 min after the event; it would have started a review");
            ReviewLateEvents.IsLate(late.Reason).ShouldBeTrue();

            var gone = (await store.DecisionsAsync(ReviewRunScope.Instance, identity.Key, closed, null, 10, default)).ShouldHaveSingleItem();
            (gone.Event, gone.Reason).ShouldBe(("Opened", "Closed before review: the PR closed before this Opened event was handled; it would have started a review"));

            var plain = (await store.DecisionsAsync(ReviewRunScope.Instance, identity.Key, draft, null, 10, default)).ShouldHaveSingleItem();
            plain.Result.ShouldBe("Ignore");
            ReviewLateEvents.IsLate(plain.Reason).ShouldBeFalse(plain.Reason);
        }
        finally
        {
            factory.Host.RepositoryIdentity = originalIdentity;
            factory.Host.ContainsPullRequest = null;
            await store.SetEnrollmentAsync(row with { Enrolled = false }, default);
        }

        async Task SendOpened(int number, bool isDraft, DateTimeOffset? producedAt)
        {
            var evt = new ReviewWebhookEvent("pull_request", "opened", JsonSerializer.SerializeToElement(new
            {
                number, repository = new { id = identity.Id, full_name = repo },
                pull_request = new { draft = isDraft, labels = Array.Empty<object>(), user = new { login = "dana" },
                    @base = new { @ref = "main" }, head = new { sha = HeadSha } },
            }), Guid.NewGuid().ToString(), false, producedAt);
            await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt);
        }
    }
}
