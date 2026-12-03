using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Byoa;

/// <summary>
/// GitHub #113: BYOA keys over HTTP. The key is shown once and only its hash is stored; a key reaches only the routes
/// its scopes name (fail closed) and never the key, secret or settings routes; unknown, malformed, revoked and expired
/// keys answer 401 and never fall back to the default viewer; a key over its per-minute limit answers 429; every request
/// is attributed to the key and its owner. Raw JSON is inspected so a leaked property cannot hide behind a DTO.
/// </summary>
[NotInParallel]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerClass)]
[Category("Integration")]
public sealed class ByoaKeyApiTests(AntiphonWebAppFactory factory)
{
    private const string ViewerHeader = "X-Review-Viewer";

    [Before(Test)]
    public Task ResetAsync() => factory.ResetAsync();

    [Test]
    public async Task Create_shows_the_key_once_and_stores_only_its_hash()
    {
        using var client = factory.CreateClient();
        var created = await CreateAsync(client, "laptop claude code", ["reviews.read"]);
        created.Secret.ShouldStartWith("byoa_");
        created.Secret.ShouldStartWith("byoa_" + created.Prefix);
        var hash = ByoaKeyFormat.Hash(created.Secret);

        var list = await client.GetAsync("/api/byoa/keys");
        list.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await list.Content.ReadAsStringAsync();
        body.ShouldContain(created.Prefix);
        body.ShouldNotContain(created.Secret);
        body.ShouldNotContain(hash);
        body.ShouldNotContain("keyHash", Case.Insensitive);
        body.ShouldNotContain("\"secret\"", Case.Insensitive);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.ByoaKeys.AsNoTracking().SingleAsync(k => k.Id == created.Id);
        row.KeyHash.ShouldBe(hash);
        row.KeyHash.ShouldNotContain(created.Secret);
        row.Prefix.ShouldBe(created.Prefix);
    }

    [Test]
    public async Task A_key_reaches_only_the_routes_its_scopes_name()
    {
        using var client = factory.CreateClient();
        var reader = await CreateAsync(client, "reader", ["reviews.read"]);

        (await SendAsync(client, HttpMethod.Get, "/api/review-runs", reader.Secret)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SendAsync(client, HttpMethod.Get, "/api/byoa/me", reader.Secret)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await AssertProblemAsync(await SendAsync(client, HttpMethod.Get, "/api/cards?status=Backlog", reader.Secret),
            HttpStatusCode.Forbidden, "byoa_scope_required");
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Post, "/api/review-runs", reader.Secret, NewRun(dryRun: true)),
            HttpStatusCode.Forbidden, "byoa_scope_required");
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Get, "/api/agents/" + Guid.NewGuid() + "/sessions", reader.Secret),
            HttpStatusCode.Forbidden, "byoa_scope_required");
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Delete, "/api/agents/" + Guid.NewGuid(), reader.Secret),
            HttpStatusCode.Forbidden, "byoa_route_not_allowed");

        // A dry-run key may start a dry run but not a run that writes to the code host.
        var dryRunner = await CreateAsync(client, "dry runner", ["reviews.dryrun"]);
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Post, "/api/review-runs", dryRunner.Secret, NewRun(dryRun: false)),
            HttpStatusCode.Forbidden, "byoa_scope_required");
    }

    [Test]
    public async Task A_key_can_never_reach_keys_secrets_or_settings_whatever_its_scopes()
    {
        using var client = factory.CreateClient();
        var everything = await CreateAsync(client, "everything", ByoaScopes.All.Select(s => s.Name).ToArray());

        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Get, "/api/byoa/keys"),
                     (HttpMethod.Post, "/api/byoa/keys"),
                     (HttpMethod.Post, $"/api/byoa/keys/{everything.Id}/revoke"),
                     (HttpMethod.Get, "/api/api-keys"),
                     (HttpMethod.Get, "/api/delegation-capabilities"),
                     (HttpMethod.Get, "/api/settings"),
                 })
        {
            var response = await SendAsync(client, method, path, everything.Secret,
                method == HttpMethod.Post ? new { name = "widened", scopes = new[] { "reviews.read" } } : null);
            await AssertProblemAsync(response, HttpStatusCode.Forbidden, "byoa_route_not_allowed");
        }
    }

    [Test]
    public async Task Unknown_malformed_revoked_and_expired_keys_answer_401_and_never_fall_back()
    {
        using var client = factory.CreateClient();
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Get, "/api/version", "not-a-key"), HttpStatusCode.Unauthorized,
            ByoaKeyService.FailureInvalid);
        var (unknown, _, _) = ByoaKeyFormat.Generate();
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Get, "/api/version", unknown), HttpStatusCode.Unauthorized,
            ByoaKeyService.FailureInvalid);

        var revoked = await CreateAsync(client, "to revoke", ["reviews.read"]);
        (await client.PostAsync($"/api/byoa/keys/{revoked.Id}/revoke", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Get, "/api/review-me", revoked.Secret), HttpStatusCode.Unauthorized,
            ByoaKeyService.FailureRevoked);

        var expired = await CreateAsync(client, "to expire", ["reviews.read"], expiresInMinutes: 5);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.ByoaKeys.Where(k => k.Id == expired.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(k => k.ExpiresAt, (DateTime?)DateTime.UtcNow.AddMinutes(-1)));
        }

        await AssertProblemAsync(await SendAsync(client, HttpMethod.Get, "/api/review-me", expired.Secret), HttpStatusCode.Unauthorized,
            ByoaKeyService.FailureExpired);

        var keys = await (await client.GetAsync("/api/byoa/keys")).Content.ReadFromJsonAsync<JsonElement>();
        var statuses = keys.EnumerateArray().ToDictionary(k => k.GetProperty("id").GetGuid(), k => k.GetProperty("status").GetString());
        statuses[revoked.Id].ShouldBe("revoked");
        statuses[expired.Id].ShouldBe("expired");
    }

    [Test]
    public async Task A_key_acts_as_its_owner_even_when_a_viewer_header_names_someone_else()
    {
        using var client = factory.CreateClient();
        using var create = new HttpRequestMessage(HttpMethod.Post, "/api/byoa/keys")
        {
            Content = JsonContent.Create(new { name = "alice's agent", scopes = new[] { "reviews.read" } }),
        };
        create.Headers.Add(ViewerHeader, "alice");
        var created = await client.SendAsync(create);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var secret = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;

        using var me = new HttpRequestMessage(HttpMethod.Get, "/api/review-me");
        me.Headers.Add(ByoaAuth.HeaderName, secret);
        me.Headers.Add(ViewerHeader, "mallory");
        var response = await client.SendAsync(me);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var viewer = await response.Content.ReadFromJsonAsync<JsonElement>();
        viewer.GetProperty("login").GetString().ShouldBe("alice");
        viewer.GetProperty("loginSource").GetString().ShouldBe(ByoaAuth.LoginSource);
    }

    [Test]
    public async Task A_key_over_its_rate_limit_answers_429_with_retry_after()
    {
        using var client = factory.CreateClient();
        var slow = await CreateAsync(client, "slow", ["reviews.read"], rateLimitPerMinute: 2);

        (await SendAsync(client, HttpMethod.Get, "/api/byoa/me", slow.Secret)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SendAsync(client, HttpMethod.Get, "/api/byoa/me", slow.Secret)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var limited = await SendAsync(client, HttpMethod.Get, "/api/byoa/me", slow.Secret);
        await AssertProblemAsync(limited, HttpStatusCode.TooManyRequests, "byoa_rate_limited");
        limited.Headers.RetryAfter.ShouldNotBeNull();
    }

    [Test]
    public async Task Every_request_is_attributed_to_the_key_and_its_owner()
    {
        using var client = factory.CreateClient();
        var key = await CreateAsync(client, "audited", ["reviews.read"]);
        var runId = Guid.NewGuid();

        (await SendAsync(client, HttpMethod.Get, "/api/byoa/me", key.Secret)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SendAsync(client, HttpMethod.Get, $"/api/review-runs/{runId}", key.Secret)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await SendAsync(client, HttpMethod.Get, "/api/cards?status=Backlog", key.Secret)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var history = await (await client.GetAsync($"/api/byoa/keys/{key.Id}/requests")).Content.ReadFromJsonAsync<JsonElement>();
        var rows = history.EnumerateArray().ToList();
        rows.Count.ShouldBe(3);
        rows.ShouldAllBe(r => r.GetProperty("keyName").GetString() == "audited" && r.GetProperty("ownerLogin").GetString() == key.OwnerLogin);
        rows.ShouldContain(r => r.GetProperty("path").GetString() == "/api/byoa/me" && r.GetProperty("statusCode").GetInt32() == 200
                                && r.GetProperty("outcome").GetString() == ByoaKeyService.OutcomeAllowed);
        rows.ShouldContain(r => r.GetProperty("outcome").GetString() == ByoaKeyService.OutcomeScopeDenied
                                && r.GetProperty("statusCode").GetInt32() == 403);
        rows.ShouldContain(r => r.GetProperty("reviewRunId").ValueKind == JsonValueKind.String
                                && r.GetProperty("reviewRunId").GetGuid() == runId && r.GetProperty("statusCode").GetInt32() == 404);

        var listed = await (await client.GetAsync("/api/byoa/keys")).Content.ReadFromJsonAsync<JsonElement>();
        var row = listed.EnumerateArray().Single(k => k.GetProperty("id").GetGuid() == key.Id);
        row.GetProperty("requestCount").GetInt64().ShouldBe(3);
        row.GetProperty("lastUsedAt").ValueKind.ShouldBe(JsonValueKind.String);

        await using var scope = factory.Services.CreateAsyncScope();
        var activity = await scope.ServiceProvider.GetRequiredService<ByoaKeyService>().ListRunActivityAsync(runId, null, CancellationToken.None);
        activity.ShouldHaveSingleItem().KeyName.ShouldBe("audited");
    }

    [Test]
    public async Task A_one_off_key_is_short_lived_and_lifetimes_are_validated()
    {
        using var client = factory.CreateClient();
        var before = DateTime.UtcNow;
        var oneOff = await client.PostAsJsonAsync("/api/byoa/keys", new { scopes = new[] { "reviews.read" }, oneOff = true });
        oneOff.StatusCode.ShouldBe(HttpStatusCode.Created);
        var key = (await oneOff.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("key");
        key.GetProperty("oneOff").GetBoolean().ShouldBeTrue();
        var expires = key.GetProperty("expiresAt").GetDateTime().ToUniversalTime();
        expires.ShouldBeGreaterThan(before);
        expires.ShouldBeLessThanOrEqualTo(DateTime.UtcNow.AddMinutes(61));

        var unknownScope = await client.PostAsJsonAsync("/api/byoa/keys", new { name = "bad", scopes = new[] { "reviews.admin" } });
        unknownScope.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var noScope = await client.PostAsJsonAsync("/api/byoa/keys", new { name = "none", scopes = Array.Empty<string>() });
        noScope.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    [Test]
    public async Task Auth_mode_is_direct_and_becomes_header_identity_behind_the_viewer_header()
    {
        using var client = factory.CreateClient();
        var direct = await (await client.GetAsync("/api/byoa/auth")).Content.ReadFromJsonAsync<JsonElement>();
        direct.GetProperty("mode").GetString().ShouldBe(ByoaAuth.Modes.Direct);
        direct.GetProperty("keysReachApp").GetBoolean().ShouldBeTrue();
        direct.GetProperty("keyHeader").GetString().ShouldBe(ByoaAuth.HeaderName);

        using var proxied = new HttpRequestMessage(HttpMethod.Get, "/api/byoa/auth");
        proxied.Headers.Add(ViewerHeader, "alice");
        var gateway = await (await client.SendAsync(proxied)).Content.ReadFromJsonAsync<JsonElement>();
        gateway.GetProperty("mode").GetString().ShouldBe(ByoaAuth.Modes.HeaderIdentity);
        gateway.GetProperty("keysReachApp").GetBoolean().ShouldBeFalse();
    }

    private static object NewRun(bool dryRun) => new { host = "GitHub", repo = "octo/repo", prNumber = 1, dryRun };

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string key, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add(ByoaAuth.HeaderName, key);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(status, text);
        using var json = JsonDocument.Parse(text);
        json.RootElement.GetProperty("code").GetString().ShouldBe(code, text);
    }

    private static async Task<Created> CreateAsync(HttpClient client, string name, string[] scopes, int? expiresInMinutes = null,
        int? rateLimitPerMinute = null)
    {
        var response = await client.PostAsJsonAsync("/api/byoa/keys", new { name, scopes, expiresInMinutes, rateLimitPerMinute });
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.Created, text);
        var json = JsonDocument.Parse(text).RootElement;
        var key = json.GetProperty("key");
        return new Created(
            key.GetProperty("id").GetGuid(),
            key.GetProperty("prefix").GetString()!,
            key.GetProperty("ownerLogin").GetString()!,
            json.GetProperty("secret").GetString()!);
    }

    private sealed record Created(Guid Id, string Prefix, string OwnerLogin, string Secret);
}
