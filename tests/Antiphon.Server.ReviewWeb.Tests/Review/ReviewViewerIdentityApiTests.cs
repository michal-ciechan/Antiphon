using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Settings;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #97: <c>PUT /api/me/identities</c> is what the next <c>GET /api/review-me</c> maps for that viewer.
/// One factory and one database clone for the class. Each test uses its own identity.
/// </summary>
[Category("Integration")]
[ClassDataSource<ReviewViewerIdentityApiTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ReviewViewerIdentityApiTests(ReviewViewerIdentityApiTests.Factory factory)
{
    private const string ViewerHeader = "X-Review-Viewer";

    private HttpClient Client(string identity)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(ViewerHeader, identity);
        return client;
    }

    [Test]
    public async Task A_saved_login_beats_the_override_and_a_clear_restores_it()
    {
        using var client = Client("c2187.first");

        using var saved = await client.PutAsJsonAsync("/api/me/identities", new { login = "flast-mine", identity = "c2187.first" });
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var me = await client.GetFromJsonAsync<JsonElement>("/api/review-me");
        (me.GetProperty("login").GetString(), me.GetProperty("loginSource").GetString()).ShouldBe(("flast-mine", "user"));

        using var identities = await client.GetAsync("/api/me/identities");
        var body = await identities.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("canEdit").GetBoolean().ShouldBeTrue();
        var items = body.GetProperty("items");
        items.GetArrayLength().ShouldBe(1);
        items[0].GetProperty("login").GetString().ShouldBe("flast-mine");
        var savedCache = identities.Headers.CacheControl?.ToString();

        using var cleared = await client.PutAsJsonAsync("/api/me/identities", new { login = (string?)null, identity = "c2187.first" });
        cleared.StatusCode.ShouldBe(HttpStatusCode.OK, await cleared.Content.ReadAsStringAsync());
        var restored = await client.GetFromJsonAsync<JsonElement>("/api/review-me");
        (restored.GetProperty("login").GetString(), restored.GetProperty("loginSource").GetString()).ShouldBe(("flast-gh", "override"));
        using var empty = await client.GetAsync("/api/me/identities");
        var emptyBody = await empty.Content.ReadFromJsonAsync<JsonElement>();
        emptyBody.GetProperty("items").GetArrayLength().ShouldBe(0);
        var emptyCache = empty.Headers.CacheControl?.ToString();

        (savedCache, emptyCache).ShouldBe(("no-store", "no-store"));
    }

    [Test]
    public async Task An_old_page_without_the_identity_neither_saves_nor_clears_and_another_identity_is_refused()
    {
        // CARD-2933 review 2: the identity is required for saving and clearing; a different one is a 409.
        using var client = Client("c2187.fourth");
        using var saved = await client.PutAsJsonAsync("/api/me/identities", new { login = "flast-kept", identity = "c2187.fourth" });
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

        foreach (object body in new object[] { new { login = "flast-other" }, new { login = (string?)null }, new { login = "flast-other", identity = " " } })
        {
            using var refused = await client.PutAsJsonAsync("/api/me/identities", body);
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync());
            (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().ShouldBe("identity_required");
        }
        using var other = await client.PutAsJsonAsync("/api/me/identities", new { login = (string?)null, identity = "c2187.someone" });
        other.StatusCode.ShouldBe(HttpStatusCode.Conflict, await other.Content.ReadAsStringAsync());
        (await other.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().ShouldBe("identity_changed");

        var items = (await client.GetFromJsonAsync<JsonElement>("/api/me/identities")).GetProperty("items");
        items.GetArrayLength().ShouldBe(1);
        items[0].GetProperty("login").GetString().ShouldBe("flast-kept");
    }

    [Test]
    public async Task A_login_with_a_dot_is_refused_and_the_override_stands()
    {
        using var client = Client("c2187.second");

        using var denied = await client.PutAsJsonAsync("/api/me/identities", new { login = "first.last", identity = "c2187.second" });
        denied.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await denied.Content.ReadAsStringAsync());
        var problem = await denied.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("code").GetString().ShouldBe("identity_login_invalid");

        var me = await client.GetFromJsonAsync<JsonElement>("/api/review-me");
        (me.GetProperty("login").GetString(), me.GetProperty("loginSource").GetString()).ShouldBe(("flast-gh", "override"));
    }

    [Test]
    public async Task Another_viewers_identity_is_not_visible()
    {
        using (var owner = Client("c2187.third"))
        {
            using var saved = await owner.PutAsJsonAsync("/api/me/identities", new { login = "flast-mine", identity = "c2187.third" });
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        }

        using var other = Client("c2187.other");
        using var read = await other.GetAsync("/api/me/identities");
        var body = await read.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("identity").GetString().ShouldBe("c2187.other");
        body.GetProperty("items").GetArrayLength().ShouldBe(0);
        read.Headers.CacheControl?.ToString().ShouldBe("no-store");
    }

    /// <summary>Header viewers, with the two overrides the saved-login cases beat and restore.</summary>
    public sealed class Factory : AntiphonWebAppFactory
    {
        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.PostConfigure<ReviewSettings>(s =>
            {
                s.AllowViewerHeader = true;
                s.DefaultViewerLogin = "ops";
                s.Identity.Overrides["c2187.first"] = new(StringComparer.OrdinalIgnoreCase) { ["github"] = "flast-gh" };
                s.Identity.Overrides["c2187.second"] = new(StringComparer.OrdinalIgnoreCase) { ["github"] = "flast-gh" };
            });
        }
    }
}
