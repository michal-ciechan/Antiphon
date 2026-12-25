using System.Net;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// "Since you were here": the first time there is no earlier visit; a reload is the same visit; coming back later answers when the last
    /// one ended, and keeps that answer while the page stays open. Each person has their own.
    /// </summary>
    [Test]
    public async Task A_visit_answers_when_this_person_last_had_the_review_open()
    {
        const int number = 3441;
        factory.Host.Open(number, "Remember the last visit", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();
        var id = await StartRunAsync(client, number);

        async Task<DateTime?> VisitAsync(string who)
        {
            var visit = await AsAsync(client, HttpMethod.Post, $"/api/review-runs/{id}/visit", who);
            return visit.TryGetProperty("lastOpenedAt", out var at) && at.ValueKind != JsonValueKind.Null ? at.GetDateTime() : null;
        }

        (await VisitAsync("ana")).ShouldBeNull("the first time");
        (await VisitAsync("Ana")).ShouldBeNull("a reload is the same visit, whatever the case of the login");

        // Ana was last seen yesterday.
        var key = $"github:acme/widgets#{number}";
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var yesterday = new DateTime(DateTime.UtcNow.AddDays(-1).Ticks / 10_000_000 * 10_000_000, DateTimeKind.Utc);
        (await db.ReviewPrVisits.Where(v => v.PrKey == key && v.Login == "ana")
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.SeenAt, yesterday))).ShouldBe(1);

        (await VisitAsync("ana")).ShouldBe(yesterday);
        (await VisitAsync("ana")).ShouldBe(yesterday, "still the same visit");
        (await VisitAsync("lee")).ShouldBeNull("another person has their own");

        using var unknown = new HttpRequestMessage(HttpMethod.Post, $"/api/review-runs/{Guid.NewGuid()}/visit");
        unknown.Headers.Add(ReviewViewer.HeaderName, "ana");
        using var missing = await client.SendAsync(unknown);
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Two tabs opening at once write one row and agree.
        async Task<DateTime?> SeenAsync()
        {
            using var own = factory.Services.CreateScope();
            return await own.ServiceProvider.GetRequiredService<IReviewVisitStore>()
                .SeenAsync(key, "bo", DateTime.UtcNow, ReviewService.SameVisit, CancellationToken.None);
        }

        (await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SeenAsync()))).ShouldAllBe(at => at == null);
        (await db.ReviewPrVisits.CountAsync(v => v.PrKey == key)).ShouldBe(3);
    }
}
