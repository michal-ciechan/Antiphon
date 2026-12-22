using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewSignInApiTests
{
    /// <summary>
    /// GitHub #113: with GitHub sign-in on, a BYOA key made in a session stands in for that session: it reads as the
    /// signed-in login with no cookie, a bad key is 401 rather than <c>sign_in_required</c>, the guides stay open, and a
    /// key made under another issuer is refused.
    /// </summary>
    [Test]
    public async Task C113_a_key_stands_in_for_the_session_and_a_key_from_another_issuer_is_refused()
    {
        using var boss = NewClient();
        await SignInAsync(boss, "boss-code", "/reviews");
        var created = await boss.PostAsJsonAsync("/api/byoa/keys", new { name = "boss agent", scopes = new[] { "reviews.read" } });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        var secret = body.GetProperty("secret").GetString()!;
        var id = body.GetProperty("key").GetProperty("id").GetGuid();

        using var agent = factory.CreateClient();
        agent.DefaultRequestHeaders.Add(ByoaAuth.HeaderName, secret);
        var me = await agent.GetAsync("/api/review-me");
        me.StatusCode.ShouldBe(HttpStatusCode.OK, await me.Content.ReadAsStringAsync());
        var viewer = await me.Content.ReadFromJsonAsync<JsonElement>();
        viewer.GetProperty("login").GetString().ShouldBe("boss");
        viewer.GetProperty("loginSource").GetString().ShouldBe(ByoaAuth.LoginSource);
        (await agent.GetAsync("/api/review-runs")).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var anonymous = factory.CreateClient();
        (await anonymous.GetAsync("/api/byoa")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await anonymous.GetAsync("/api/byoa/guides/reviews")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await anonymous.GetAsync("/api/byoa/keys")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var forged = factory.CreateClient();
        forged.DefaultRequestHeaders.Add(ByoaAuth.HeaderName, "byoa_" + new string('Z', 43));
        var refused = await forged.GetAsync("/api/review-runs");
        refused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await refused.Content.ReadAsStringAsync()).ShouldContain("byoa_key_invalid");

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.ByoaKeys.Where(k => k.Id == id)
                .ExecuteUpdateAsync(set => set.SetProperty(k => k.OwnerIssuer, "https://another-instance.example/"));
        }

        var otherIssuer = await agent.GetAsync("/api/review-me");
        otherIssuer.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await otherIssuer.Content.ReadAsStringAsync()).ShouldContain("byoa_key_issuer_mismatch");
    }
}
