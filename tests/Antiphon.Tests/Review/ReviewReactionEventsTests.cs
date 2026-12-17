using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #335: a reaction seen or removed on a finding's comment is a <c>review.finding.reacted</c> event. No database.</summary>
[Category("Unit")]
public sealed class ReviewReactionEventsTests
{
    private static readonly DateTime T0 = new(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);

    [Test]
    public void A_reaction_seen_or_removed_is_on_the_event_stream_and_an_unchanged_read_is_not()
    {
        var settings = new ReviewReactionSettings();
        string Read(string? json, params (string Login, string Content)[] reactions) => ReviewReactions.Write(ReviewReactions.Apply(json,
            reactions.Select(r => new CodeHostReaction(r.Login, r.Content, T0)).ToList(), "antiphon[bot]", settings, T0.AddMinutes(1)).Reactions);
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = Guid.NewGuid(), Key = "F1", CheckId = "SEED-0004", ExternalCommentId = "c1",
            ExternalThreadUrl = "https://github.example/acme/widgets/pull/42#discussion_r1",
        };

        JsonElement? Reacted(string? from, string to)
        {
            using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql().Options);
            finding.ReactionsJson = from;
            db.Attach(finding);
            finding.ReactionsJson = to;
            new ReviewOutboxCapture().Capture(db);
            var row = db.ReviewOutboxEvents.Local.SingleOrDefault(e => e.Type == "review.finding.reacted");
            if (row is null)
                return null;
            row.RunId.ShouldBe(finding.RunId);
            using var doc = JsonDocument.Parse(row.Data);
            return doc.RootElement.Clone();
        }

        var first = Read(null, ("dana", "-1"), ("lee", "rocket"), ("antiphon[bot]", "eyes"));
        var seen = Reacted(null, first).ShouldNotBeNull();
        (seen.GetProperty("positive").GetInt32(), seen.GetProperty("negative").GetInt32()).ShouldBe((1, 1));
        seen.GetProperty("added").EnumerateArray().Select(a => (a.GetProperty("login").GetString(), a.GetProperty("meaning").GetString()))
            .ShouldBe([("dana", "negative"), ("lee", "positive")]);
        seen.GetProperty("removed").GetArrayLength().ShouldBe(0);
        (seen.GetProperty("key").GetString(), seen.GetProperty("checkId").GetString(), seen.GetProperty("externalCommentId").GetString())
            .ShouldBe(("F1", "SEED-0004", "c1"));

        var second = Read(first, ("lee", "rocket"), ("antiphon[bot]", "eyes"));
        var removed = Reacted(first, second).ShouldNotBeNull();
        (removed.GetProperty("positive").GetInt32(), removed.GetProperty("negative").GetInt32()).ShouldBe((1, 0));
        removed.GetProperty("added").GetArrayLength().ShouldBe(0);
        removed.GetProperty("removed").EnumerateArray().Select(r => r.GetProperty("login").GetString()).ShouldBe(["dana"]);

        // The bot's own reaction went: the count moved, the people's reactions did not, so there is nothing to tell.
        Reacted(second, Read(second, ("lee", "rocket"))).ShouldBeNull();
    }
}
