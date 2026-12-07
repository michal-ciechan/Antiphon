using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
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
    public async Task An_unknown_route_says_so_to_a_key_whether_the_gate_refuses_it_or_lets_it_through()
    {
        // GitHub #180: the key gate still refuses a route its table does not name (403, fail closed), but the body says the
        // route does not exist instead of "not open to keys". A route the table opens to the key that does not exist is the
        // plain 404 everyone gets. Denied areas and a wrong method on a route that exists keep their own refusal.
        using var client = factory.CreateClient();
        var reader = await CreateAsync(client, "guesser", ["reviews.read"]);

        var unknown = await SendAsync(client, HttpMethod.Get, "/api/no-such-route", reader.Secret);
        await AssertProblemAsync(unknown, HttpStatusCode.Forbidden, "route_not_found");
        await AssertRouteNotFoundBodyAsync(unknown, "GET /api/no-such-route");
        var guessedList = await SendAsync(client, HttpMethod.Get, "/api/review-credentials", reader.Secret);
        await AssertProblemAsync(guessedList, HttpStatusCode.Forbidden, "route_not_found");
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Get, "/api/cards/not-a-route-xyz/unknown-segment", reader.Secret),
            HttpStatusCode.Forbidden, "route_not_found");

        var openButMissing = $"/api/review-runs/{Guid.NewGuid()}/no-such-part/deeper";
        var missing = await SendAsync(client, HttpMethod.Get, openButMissing, reader.Secret);
        await AssertProblemAsync(missing, HttpStatusCode.NotFound, "route_not_found");
        await AssertRouteNotFoundBodyAsync(missing, "GET " + openButMissing);

        await AssertProblemAsync(await SendAsync(client, HttpMethod.Get, "/api/settings/no-such-route", reader.Secret),
            HttpStatusCode.Forbidden, "byoa_route_not_allowed");
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Post, "/api/version", reader.Secret),
            HttpStatusCode.Forbidden, "byoa_route_not_allowed");
    }

    private static async Task AssertRouteNotFoundBodyAsync(HttpResponseMessage response, string request)
    {
        var text = await response.Content.ReadAsStringAsync();
        (response.Content.Headers.ContentType?.MediaType).ShouldBe("application/problem+json");
        using var json = JsonDocument.Parse(text);
        json.RootElement.GetProperty("detail").GetString()!.ShouldStartWith($"No API route {request}.", customMessage: text);
        json.RootElement.GetProperty("agentGuide").GetString().ShouldBe("/api/byoa");
    }

    [Test]
    public async Task Publishing_a_dry_run_needs_reviews_write_and_approving_it_also_needs_reviews_approve()
    {
        // GitHub #144: publish-dry-run posts to the code host, so a dry-run key cannot reach it. An unknown run answers 404
        // once the scopes are enough, so a 404 here means the scope check let the request through.
        using var client = factory.CreateClient();
        var path = $"/api/review-runs/{Guid.NewGuid()}/publish-dry-run";
        var dryRunner = await CreateAsync(client, "dry runner", ["reviews.dryrun"]);
        var writer = await CreateAsync(client, "writer", ["reviews.write"]);
        var approver = await CreateAsync(client, "writer and approver", ["reviews.write", "reviews.approve"]);
        var approveOnly = await CreateAsync(client, "approver only", ["reviews.approve"]);

        await AssertProblemAsync(await SendAsync(client, HttpMethod.Post, path, dryRunner.Secret), HttpStatusCode.Forbidden, "byoa_scope_required");
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Post, path + "?approve=true", dryRunner.Secret),
            HttpStatusCode.Forbidden, "byoa_scope_required");
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Post, path + "?approve=true", writer.Secret),
            HttpStatusCode.Forbidden, "byoa_scope_required");
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Post, path + "?approve=true", approveOnly.Secret),
            HttpStatusCode.Forbidden, "byoa_scope_required");

        (await SendAsync(client, HttpMethod.Post, path, writer.Secret)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await SendAsync(client, HttpMethod.Post, path + "?approve=false", writer.Secret)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await SendAsync(client, HttpMethod.Post, path + "?approve=true", approver.Secret)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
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

    [Test]
    public async Task A_key_sent_as_a_bearer_token_works_like_the_key_header()
    {
        using var client = factory.CreateClient();
        var key = await CreateAsync(client, "bearer agent", ["reviews.read"]);

        var me = await SendBearerAsync(client, HttpMethod.Get, "/api/byoa/me", key.Secret);
        me.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await me.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("keyName").GetString().ShouldBe("bearer agent");

        // Same scopes, same 401 codes, same audit as the key header.
        await AssertProblemAsync(await SendBearerAsync(client, HttpMethod.Get, "/api/cards?status=Backlog", key.Secret),
            HttpStatusCode.Forbidden, "byoa_scope_required");
        await AssertProblemAsync(await SendBearerAsync(client, HttpMethod.Get, "/api/version", "byoa_not-a-key"),
            HttpStatusCode.Unauthorized, ByoaKeyService.FailureInvalid);
        using (var both = new HttpRequestMessage(HttpMethod.Get, "/api/byoa/me"))
        {
            both.Headers.Add(ByoaAuth.HeaderName, key.Secret);
            both.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Secret);
            await AssertProblemAsync(await client.SendAsync(both), HttpStatusCode.Unauthorized, ByoaKeyService.FailureInvalid);
        }

        var history = await (await client.GetAsync($"/api/byoa/keys/{key.Id}/requests")).Content.ReadFromJsonAsync<JsonElement>();
        history.EnumerateArray().Count().ShouldBe(2);

        // A bearer token that is not a BYOA key (an identity provider's, read by a gateway) is not a key request.
        var other = await SendBearerAsync(client, HttpMethod.Get, "/api/byoa/me", "eyJhbGciOiJSUzI1NiJ9.e30.sig");
        other.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await other.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("keyId").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Test]
    public async Task The_agent_header_is_logged_with_a_key_request_and_a_proxy_authorization_is_reported_by_scheme_only()
    {
        using var client = factory.CreateClient();
        var key = await CreateAsync(client, "labelled", ["reviews.read"]);

        using (var labelled = new HttpRequestMessage(HttpMethod.Get, "/api/byoa/me"))
        {
            labelled.Headers.Add(ByoaAuth.HeaderName, key.Secret);
            labelled.Headers.Add(ByoaAuth.AgentHeaderName, "codex");
            (await client.SendAsync(labelled)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        // Behind a proxy that authenticates with Authorization, the key travels in its own header beside it.
        using (var proxied = new HttpRequestMessage(HttpMethod.Get, "/api/byoa/scopes"))
        {
            proxied.Headers.TryAddWithoutValidation("Authorization", "Negotiate abc");
            proxied.Headers.Add(ByoaAuth.HeaderName, key.Secret);
            (await client.SendAsync(proxied)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var history = (await (await client.GetAsync($"/api/byoa/keys/{key.Id}/requests")).Content.ReadFromJsonAsync<JsonElement>())
            .EnumerateArray().ToList();
        history.Single(r => r.GetProperty("path").GetString() == "/api/byoa/me").GetProperty("agent").GetString().ShouldBe("codex");
        history.Single(r => r.GetProperty("path").GetString() == "/api/byoa/scopes").GetProperty("agent").ValueKind
            .ShouldBe(JsonValueKind.Null);

        // The auth mode names the page request's non-key Authorization scheme, never its value.
        var plain = await (await client.GetAsync("/api/byoa/auth")).Content.ReadFromJsonAsync<JsonElement>();
        plain.GetProperty("proxyAuthorizationScheme").ValueKind.ShouldBe(JsonValueKind.Null);
        using var behindProxy = new HttpRequestMessage(HttpMethod.Get, "/api/byoa/auth");
        behindProxy.Headers.TryAddWithoutValidation("Authorization", "Negotiate c2VjcmV0LXRpY2tldA==");
        var proxiedText = await (await client.SendAsync(behindProxy)).Content.ReadAsStringAsync();
        JsonDocument.Parse(proxiedText).RootElement.GetProperty("proxyAuthorizationScheme").GetString().ShouldBe("Negotiate");
        proxiedText.ShouldNotContain("c2VjcmV0LXRpY2tldA==");
    }

    [Test]
    public async Task A_response_made_with_a_key_is_stored_via_byoa_and_an_approving_one_carries_the_hint()
    {
        using var client = factory.CreateClient();
        var key = await CreateAsync(client, "responder", ["reviews.write"]);
        var (willFixId, dismissId) = await SeedRunWithFindingsAsync();

        // A direct response: no mark, no hint.
        var direct = await client.PostAsJsonAsync($"/api/review-findings/{willFixId}/responses", new { action = "WillFix" });
        var directJson = await direct.Content.ReadFromJsonAsync<JsonElement>();
        direct.StatusCode.ShouldBe(HttpStatusCode.OK, directJson.ToString());
        directJson.TryGetProperty("hint", out _).ShouldBeFalse();
        // One event per response: the response used to list its new event twice ("Sequence contains more than one element").
        PersonEvents(directJson).ShouldHaveSingleItem().GetProperty("viaByoa").GetBoolean().ShouldBeFalse();

        // A dismissal through a key: marked via BYOA, and the response repeats the approval rule.
        var viaKey = await SendBearerAsync(client, HttpMethod.Post, $"/api/review-findings/{dismissId}/responses", key.Secret,
            new { action = "Dismiss", reasonCategory = "FalsePositive" });
        var viaKeyJson = await viaKey.Content.ReadFromJsonAsync<JsonElement>();
        viaKey.StatusCode.ShouldBe(HttpStatusCode.OK, viaKeyJson.ToString());
        viaKeyJson.GetProperty("hint").GetString().ShouldBe(ByoaAuth.ApprovalHint);
        viaKeyJson.GetProperty("status").GetString().ShouldBe("Dismissed");
        PersonEvents(viaKeyJson).ShouldHaveSingleItem().GetProperty("viaByoa").GetBoolean().ShouldBeTrue();

        // A non-approving response through a key is marked but carries no hint.
        var reply = await SendBearerAsync(client, HttpMethod.Post, $"/api/review-findings/{willFixId}/responses", key.Secret,
            new { action = "Reply", text = "Looking at it." });
        var replyJson = await reply.Content.ReadFromJsonAsync<JsonElement>();
        reply.StatusCode.ShouldBe(HttpStatusCode.OK, replyJson.ToString());
        replyJson.TryGetProperty("hint", out _).ShouldBeFalse();
        var replyEvents = PersonEvents(replyJson);
        replyEvents.Count.ShouldBe(2);
        replyEvents.Single(e => e.GetProperty("action").GetString() == "Reply").GetProperty("viaByoa").GetBoolean().ShouldBeTrue();

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.Set<ReviewFindingEvent>().AsNoTracking()
            .Where(e => e.FindingId == dismissId && e.Action == ReviewFindingAction.Dismiss).SingleAsync();
        stored.ViaByoaKeyId.ShouldBe(key.Id);
        stored.ActorLogin.ShouldBe(key.OwnerLogin);
        (await db.Set<ReviewFindingEvent>().AsNoTracking()
                .Where(e => e.FindingId == willFixId && e.Action == ReviewFindingAction.WillFix).SingleAsync())
            .ViaByoaKeyId.ShouldBeNull();
    }

    [Test]
    public async Task The_guide_index_searches_actions_and_routes()
    {
        using var client = factory.CreateClient();
        var index = await (await client.GetAsync("/api/byoa")).Content.ReadFromJsonAsync<JsonElement>();
        index.GetProperty("hits").ValueKind.ShouldBe(JsonValueKind.Null);

        var found = await (await client.GetAsync("/api/byoa?q=decide%20gate")).Content.ReadFromJsonAsync<JsonElement>();
        found.GetProperty("query").GetString().ShouldBe("decide gate");
        var hit = found.GetProperty("hits").EnumerateArray().ShouldHaveSingleItem();
        hit.GetProperty("area").GetString().ShouldBe("reviews");
        hit.GetProperty("scope").GetString().ShouldBe(ByoaScopes.ReviewsApprove);
        hit.GetProperty("request").GetString()!.ShouldEndWith("/api/review-gates/{id}/decision");
        hit.GetProperty("markdownUrl").GetString()!.ShouldEndWith("/byoa/reviews.md");
    }

    [Test]
    public async Task Bulk_publishing_dry_runs_previews_with_a_read_key_and_posts_only_with_write_and_approves_only_with_approve()
    {
        // GitHub #145 item 2: a preview reads; posting writes to the code host; approving is the person's decision. With no dry
        // runs in the database every allowed call answers 200 with an empty report.
        using var client = factory.CreateClient();
        const string path = "/api/review-runs/publish-dry-runs";
        var reader = await CreateAsync(client, "reader", ["reviews.read"]);
        var dryRunner = await CreateAsync(client, "dry runner", ["reviews.dryrun"]);
        var writer = await CreateAsync(client, "writer", ["reviews.write"]);
        var approver = await CreateAsync(client, "writer and approver", ["reviews.write", "reviews.approve"]);

        (await SendAsync(client, HttpMethod.Post, path + "?preview=true", reader.Secret)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SendAsync(client, HttpMethod.Post, path + "?preview=true&approve=true", dryRunner.Secret)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Post, path, reader.Secret), HttpStatusCode.Forbidden, "byoa_scope_required");
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Post, path, dryRunner.Secret), HttpStatusCode.Forbidden, "byoa_scope_required");
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Post, path + "?approve=true", writer.Secret),
            HttpStatusCode.Forbidden, "byoa_scope_required");

        var published = await SendAsync(client, HttpMethod.Post, path, writer.Secret);
        published.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await published.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").GetArrayLength().ShouldBe(0);
        (await SendAsync(client, HttpMethod.Post, path + "?approve=true", approver.Secret)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Test]
    public async Task Promoting_a_dry_run_needs_reviews_write_and_posting_its_approval_also_needs_reviews_approve()
    {
        // GitHub #145 item 3: promotion posts the recorded review and makes the run live. An unknown run answers 404 once the scopes
        // are enough, so a 404 here means the scope check let the request through.
        using var client = factory.CreateClient();
        var path = $"/api/review-runs/{Guid.NewGuid()}/promote-dry-run";
        var dryRunner = await CreateAsync(client, "dry runner", ["reviews.dryrun"]);
        var writer = await CreateAsync(client, "writer", ["reviews.write"]);
        var approver = await CreateAsync(client, "writer and approver", ["reviews.write", "reviews.approve"]);

        await AssertProblemAsync(await SendAsync(client, HttpMethod.Post, path, dryRunner.Secret), HttpStatusCode.Forbidden, "byoa_scope_required");
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Post, path + "?approve=true", writer.Secret),
            HttpStatusCode.Forbidden, "byoa_scope_required");
        (await SendAsync(client, HttpMethod.Post, path, writer.Secret)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await SendAsync(client, HttpMethod.Post, path + "?approve=true", approver.Secret)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    private async Task<(Guid WillFixId, Guid DismissId)> SeedRunWithFindingsAsync()
    {
        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Subject = new ReviewSubject { Host = ReviewHost.Local, Repo = $"acme/byoa-{Guid.NewGuid():N}", CreatedAt = now },
            Status = ReviewRunStatus.AtGate,
            Stage = ReviewStage.Review,
            StartedAt = now,
            UpdatedAt = now,
        };
        var willFix = NewFinding("F1", now);
        var dismiss = NewFinding("F2", now);
        run.Findings.Add(willFix);
        run.Findings.Add(dismiss);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();
        return (willFix.Id, dismiss.Id);
    }

    private static ReviewFinding NewFinding(string key, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        Key = key,
        Severity = ReviewSeverity.Major,
        FilePath = "src/Lease.cs",
        LineStart = 12,
        Anchor = "public sealed class Lease",
        Title = $"Finding {key}",
        Body = "A body.",
        Status = ReviewFindingStatus.Open,
        CreatedAt = now,
        UpdatedAt = now,
    };

    /// <summary>A finding response's events, without any bot event the woken executor may have added meanwhile.</summary>
    private static List<JsonElement> PersonEvents(JsonElement finding) =>
        finding.GetProperty("events").EnumerateArray().Where(e => e.GetProperty("actorLogin").GetString() != ReviewWalk.BotLogin).ToList();

    private static async Task<HttpResponseMessage> SendBearerAsync(HttpClient client, HttpMethod method, string path, string token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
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
