using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #329 through the API and the database: a viewer's people display is refused when it is not one of the four values, saved
    /// beside their other preferences, read back, and cleared to follow the instance's <c>People:Avatars:Display</c> (Auto by default).
    /// </summary>
    [Test]
    public async Task C329_a_viewers_people_display_is_saved_read_back_and_cleared_and_the_instance_default_is_auto()
    {
        using var client = factory.CreateClient();
        using (var avatars = await client.SendAsync(Request(HttpMethod.Get, "/api/avatars", "c329-viewer", new { })))
        {
            avatars.StatusCode.ShouldBe(HttpStatusCode.OK, await avatars.Content.ReadAsStringAsync());
            (await avatars.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("display").GetString().ShouldBe("auto");
        }
        using (var deck = await client.SendAsync(Request(HttpMethod.Put, "/api/review-preferences", "c329-viewer", new { deckGeneration = "lazy" })))
            deck.StatusCode.ShouldBe(HttpStatusCode.OK, await deck.Content.ReadAsStringAsync());

        using (var refused = await client.SendAsync(Request(HttpMethod.Put, "/api/review-preferences/people-display", "c329-viewer",
                   new { peopleDisplay = "initials" })))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await refused.Content.ReadAsStringAsync()).ShouldContain("invalid_people_display");
        }
        using (var saved = await client.SendAsync(Request(HttpMethod.Put, "/api/review-preferences/people-display", "c329-viewer",
                   new { peopleDisplay = "letters" })))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
            (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("peopleDisplay").GetString().ShouldBe("letters");
        }
        using (var mine = await client.SendAsync(Request(HttpMethod.Get, "/api/review-preferences", "c329-viewer", new { })))
        {
            var body = await mine.Content.ReadFromJsonAsync<JsonElement>();
            (body.GetProperty("peopleDisplay").GetString(), body.GetProperty("deckGeneration").GetString()).ShouldBe(("letters", "lazy"));
        }
        using (var cleared = await client.SendAsync(Request(HttpMethod.Put, "/api/review-preferences/people-display", "c329-viewer",
                   new { peopleDisplay = (string?)null })))
            (await cleared.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("peopleDisplay").ValueKind.ShouldBe(JsonValueKind.Null);
    }
}
