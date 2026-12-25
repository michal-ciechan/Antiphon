using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #329: a viewer's people display (avatars, avatar and initials, full names, auto) and the instance default.</summary>
[Category("Unit")]
public class ReviewPeopleDisplayTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task C329_a_people_display_is_one_of_the_four_values_saved_beside_the_other_preferences_and_null_follows_the_instance()
    {
        var store = new Preferences();
        store.Rows["lee"] = new ReviewUserPreference { Login = "lee", DeckGeneration = "lazy", SummaryLayout = "title: x", UpdatedAt = Now.UtcDateTime.AddDays(-1) };
        var service = new ReviewPreferenceService(new ReviewViewer("lee", null, [], new HashSet<string>(StringComparer.Ordinal)), store,
            new FakeTimeProvider(Now));

        var refused = await Should.ThrowAsync<BadRequestException>(() => service.SetPeopleDisplayAsync(new("Letters"), CancellationToken.None));
        refused.Message.ShouldBe("peopleDisplay must be avatar, letters, full, auto or null.");
        (await Should.ThrowAsync<BadRequestException>(() => service.SetPeopleDisplayAsync(new("initials"), CancellationToken.None))).ShouldNotBeNull();
        store.Rows["lee"].PeopleDisplay.ShouldBeNull();

        var saved = await service.SetPeopleDisplayAsync(new(" letters "), CancellationToken.None);
        (saved.PeopleDisplay, saved.DeckGeneration, saved.SummaryLayout, saved.UpdatedAt).ShouldBe(("letters", "lazy", "title: x", Now.UtcDateTime));
        (await service.GetAsync(CancellationToken.None)).PeopleDisplay.ShouldBe("letters");
        (await service.SetAsync(new("never"), CancellationToken.None)).PeopleDisplay.ShouldBe("letters", "the other preferences keep it");

        (await service.SetPeopleDisplayAsync(new("  "), CancellationToken.None)).PeopleDisplay.ShouldBeNull();
        (await service.SetPeopleDisplayAsync(new(null), CancellationToken.None)).PeopleDisplay.ShouldBeNull();
    }

    [Test]
    public void C329_the_instance_display_defaults_to_auto_and_an_unknown_value_reads_as_auto()
    {
        var settings = new PeopleAvatarSettings();
        settings.EffectiveDisplay.ShouldBe("auto");
        settings.Display = "full";
        settings.EffectiveDisplay.ShouldBe("full");
        settings.Display = "Full";
        settings.EffectiveDisplay.ShouldBe("auto", "one spelling");
        PeopleAvatarSettings.Displays.ShouldBe(["avatar", "letters", "full", "auto"]);
    }

    private sealed class Preferences : IReviewUserPreferenceStore
    {
        public Dictionary<string, ReviewUserPreference> Rows { get; } = new(StringComparer.Ordinal);

        public Task<ReviewUserPreference?> FindAsync(string login, CancellationToken ct) => Task.FromResult(Rows.GetValueOrDefault(login));

        public Task<ReviewUserPreference> SetDeckGenerationAsync(string login, string? deckGeneration, DateTime now, CancellationToken ct) =>
            Task.FromResult(Save(login, now, r => r.DeckGeneration = deckGeneration));

        public Task<ReviewUserPreference> SetSummaryLayoutAsync(string login, string? summaryLayout, DateTime now, CancellationToken ct) =>
            Task.FromResult(Save(login, now, r => r.SummaryLayout = summaryLayout));

        public Task<ReviewUserPreference> SetQueueFiltersAsync(string login, string? queueFilters, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ReviewUserPreference> SetQueueSectionsAsync(string login, string? queueSections, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ReviewUserPreference> SetPeopleDisplayAsync(string login, string? peopleDisplay, DateTime now, CancellationToken ct) =>
            Task.FromResult(Save(login, now, r => r.PeopleDisplay = peopleDisplay));

        private ReviewUserPreference Save(string login, DateTime now, Action<ReviewUserPreference> change)
        {
            if (!Rows.TryGetValue(login, out var row)) Rows[login] = row = new ReviewUserPreference { Login = login };
            change(row);
            row.UpdatedAt = now;
            return row;
        }
    }
}
