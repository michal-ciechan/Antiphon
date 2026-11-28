using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// Sign-in with GitHub (<c>Review:Auth:Mode</c> GitHub) against the real host and Postgres, with GitHub's
/// OAuth answers and each person's repo access faked: the API needs a session, a sign-in round trip sets
/// one for the GitHub login, a person decides gates only on repos they can write to, someone with no
/// access gets no session, a forged state is refused, and signing out ends the session.
/// </summary>
[Category("Integration")]
[NotInParallel("ReviewEndToEnd")]
[ClassDataSource<ReviewSignInApiTests.Factory>(Shared = SharedType.PerClass)]
public class ReviewSignInApiTests(ReviewSignInApiTests.Factory factory)
{
    private const string WritableRepo = "acme/billing";

    [Before(Test)]
    public Task ResetAsync() => factory.ResetAsync();

    [Test]
    public async Task The_api_needs_a_session_but_the_sign_in_routes_and_version_stay_open()
    {
        using var client = NewClient();

        var runs = await client.GetAsync("/api/review-runs");
        runs.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await runs.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().ShouldBe("sign_in_required");
        (await client.GetAsync("/api/review-me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var status = await client.GetFromJsonAsync<JsonElement>("/api/review-auth/status");
        status.GetProperty("mode").GetString().ShouldBe("GitHub");
        status.GetProperty("signedIn").GetBoolean().ShouldBeFalse();
        (await client.GetAsync("/api/version")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Test]
    public async Task A_signed_in_person_acts_as_their_login_and_decides_only_where_they_can_write()
    {
        // The demo runs give the reviewed repos open gates; an allowed login seeds them.
        using (var boss = NewClient())
        {
            await SignInAsync(boss, "boss-code", "/reviews");
            (await boss.PostAsync("/api/review-runs/demo", null)).EnsureSuccessStatusCode();
        }

        using var client = NewClient();
        var landed = await SignInAsync(client, "dev-code", "/reviews/queue?scope=All");
        landed.ShouldBe("/reviews/queue?scope=All");

        var me = await client.GetFromJsonAsync<JsonElement>("/api/review-me");
        me.GetProperty("login").GetString().ShouldBe("dev");
        me.GetProperty("displayName").GetString().ShouldBe("Dev Eloper");
        var status = await client.GetFromJsonAsync<JsonElement>("/api/review-auth/status");
        status.GetProperty("signedIn").GetBoolean().ShouldBeTrue();
        status.GetProperty("login").GetString().ShouldBe("dev");

        var open = (await client.GetFromJsonAsync<JsonElement>("/api/review-queue?scope=All")).GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("gate").GetProperty("status").GetString() != "Done")
            .Select(i => (Repo: i.GetProperty("run").GetProperty("subject").GetProperty("repo").GetString()!, Gate: i.GetProperty("gate")))
            .ToList();
        var writable = open.Where(i => i.Repo == WritableRepo).ToList();
        var other = open.Where(i => i.Repo != WritableRepo).ToList();
        writable.ShouldNotBeEmpty();
        other.ShouldNotBeEmpty();
        writable.ShouldAllBe(i => i.Gate.GetProperty("viewerCanDecide").GetBoolean());
        foreach (var (repo, gate) in other)
        {
            gate.GetProperty("viewerCanDecide").GetBoolean().ShouldBeFalse();
            gate.GetProperty("viewerCannotDecideReason").GetString().ShouldBe(
                $"You need write access to {repo} on GitHub to decide its gates (checked when you signed in: sign out and in again after your access changes)");
        }

        var refused = await client.PostAsJsonAsync($"/api/review-gates/{other[0].Gate.GetProperty("id").GetString()}/decision", new { decision = "Approve" });
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task Reclaimed_slug_hold_masks_historical_run_for_restricted_caller(CancellationToken ct)
    {
        const int number = 209698;
        const string oldSlug = "acme/retired-billing";
        factory.Host.Open(number, "Moved repository", "author", new string('a', 40), new string('b', 40), [], "");
        using var boss = NewClient();
        await SignInAsync(boss, "boss-code", "/");
        var legacy = await CreateAsync(boss, oldSlug, number, ct);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.ReviewRuns.Where(r => r.Id == legacy).ExecuteUpdateAsync(update => update
                .SetProperty(r => r.GitHubRepo, oldSlug)
                .SetProperty(r => r.GitHubRepositoryId, (long?)null), ct)).ShouldBe(1);
        }

        using var dev = NewClient();
        await SignInAsync(dev, "dev-code", "/");
        factory.Host.RepositoryLookup = (_, _) => Task.FromResult(24698L);
        try
        {
            using var denied = await dev.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = WritableRepo, prNumber = number }, ct);
            var body = await denied.Content.ReadAsStringAsync(ct);
            denied.StatusCode.ShouldBe(HttpStatusCode.Conflict, body);
            using var problem = JsonDocument.Parse(body);
            problem.RootElement.GetProperty("code").GetString().ShouldBe("legacy_review_run_open");
            problem.RootElement.GetProperty("detail").GetString().ShouldBe("An operator must resolve the historical review run for this pull request.");
            body.ShouldNotContain("legacyRunId");
            body.ShouldNotContain("recovery");
            body.ShouldNotContain(legacy.ToString("D"));
            body.ShouldNotContain(oldSlug);
        }
        finally
        {
            factory.Host.RepositoryLookup = null;
        }
    }

    [Test]
    public async Task Historical_conflict_poll_and_run_reads_respect_signed_in_repository_scope(CancellationToken ct)
    {
        const int legacyNumber = 209691;
        const int visibleNumber = 209692;
        const int hiddenNumber = 209693;
        foreach (var number in new[] { legacyNumber, visibleNumber, hiddenNumber })
            factory.Host.Open(number, $"Review {number}", "author", new string('a', 40), new string('b', 40), [], "");

        using var boss = NewClient();
        await SignInAsync(boss, "boss-code", "/");
        var legacy = await CreateAsync(boss, WritableRepo, legacyNumber, ct);
        var visible = await CreateAsync(boss, WritableRepo, visibleNumber, ct);
        var hidden = await CreateAsync(boss, "acme/private-review", hiddenNumber, ct);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.ReviewRuns.Where(r => r.Id == legacy).ExecuteUpdateAsync(update => update
                .SetProperty(r => r.GitHubRepo, WritableRepo)
                .SetProperty(r => r.GitHubRepositoryId, (long?)null), ct)).ShouldBe(1);
            db.ReviewContextPacks.Add(new ReviewContextPack
            {
                Id = Guid.NewGuid(), RunId = hidden, Iteration = 1, GroupKey = "witness",
                Content = "private review pack", CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);
        }

        using var dev = NewClient();
        await SignInAsync(dev, "dev-code", "/");
        var request = new { host = "GitHub", repo = WritableRepo, prNumber = legacyNumber };
        using var denied = await dev.PostAsJsonAsync("/api/review-runs", request, ct);
        denied.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var deniedBody = await denied.Content.ReadAsStringAsync(ct);
        using var problem = JsonDocument.Parse(deniedBody);
        problem.RootElement.GetProperty("code").GetString().ShouldBe("legacy_review_run_open");
        problem.RootElement.GetProperty("detail").GetString().ShouldBe("An operator must resolve the historical review run for this pull request.");
        deniedBody.ShouldNotContain("legacyRunId");
        deniedBody.ShouldNotContain(legacy.ToString("D"));

        using var disclosed = await boss.PostAsJsonAsync("/api/review-runs", request, ct);
        disclosed.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var disclosedBody = await disclosed.Content.ReadFromJsonAsync<JsonElement>(ct);
        disclosedBody.GetProperty("legacyRunId").GetGuid().ShouldBe(legacy);
        disclosedBody.GetProperty("detail").GetString().ShouldContain($"/api/review-runs/{legacy:D}/close");

        var list = await dev.GetFromJsonAsync<JsonElement>("/api/review-runs", ct);
        var ids = list.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToArray();
        ids.ShouldContain(visible);
        ids.ShouldNotContain(hidden);
        ids.ShouldNotContain(legacy);

        var absent = Guid.NewGuid();
        foreach (var suffix in new[] { "", "/findings", "/packs/1/witness" })
        {
            using var missing = await dev.GetAsync($"/api/review-runs/{absent:D}{suffix}", ct);
            missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            var missingBody = await missing.Content.ReadAsStringAsync(ct);
            foreach (var id in new[] { hidden, legacy })
            {
                using var masked = await dev.GetAsync($"/api/review-runs/{id:D}{suffix}", ct);
                masked.StatusCode.ShouldBe(HttpStatusCode.NotFound);
                (await masked.Content.ReadAsStringAsync(ct)).ShouldBe(missingBody);
            }
        }
        (await dev.GetFromJsonAsync<JsonElement>($"/api/review-runs/{visible:D}", ct)).GetProperty("id").GetGuid().ShouldBe(visible);
        (await boss.GetStringAsync($"/api/review-runs/{hidden:D}/packs/1/witness", ct)).ShouldBe("private review pack");

        factory.Host.IncludedPollPullRequests = new HashSet<int> { legacyNumber };
        try
        {
            using var poll = await dev.PostAsync("/api/review-polling/poll", null, ct);
            poll.StatusCode.ShouldBe(HttpStatusCode.OK);
            var scopedPoll = await poll.Content.ReadAsStringAsync(ct);
            scopedPoll.ShouldContain("legacy_review_run_open");
            scopedPoll.ShouldNotContain(legacy.ToString("D"));
            (await dev.GetStringAsync("/api/review-polling", ct)).ShouldNotContain(legacy.ToString("D"));
            (await boss.GetStringAsync("/api/review-polling", ct)).ShouldContain(legacy.ToString("D"));
        }
        finally
        {
            factory.Host.IncludedPollPullRequests = null;
        }
    }

    private static async Task<Guid> CreateAsync(HttpClient client, string repo, int prNumber, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo, prNumber }, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
    }

    [Test]
    public Task Close_masks_missing_out_of_scope_and_held_run_ids(CancellationToken ct) =>
        AssertMaskedRouteAsync("POST", "/api/review-runs/{0}/close", "run", ct);

    [Test]
    [Arguments("GET", "/api/review-runs/{0}", "run")]
    [Arguments("GET", "/api/review-runs/{0}/findings", "run")]
    [Arguments("GET", "/api/review-runs/{0}/packs/1/witness", "run")]
    [Arguments("POST", "/api/review-runs/{0}/refresh", "run")]
    [Arguments("POST", "/api/review-runs/{0}/rounds", "run")]
    [Arguments("POST", "/api/review-runs/{0}/responses", "run")]
    [Arguments("POST", "/api/review-findings/{0}/responses", "finding")]
    [Arguments("POST", "/api/review-gates/{0}/assign", "gate")]
    [Arguments("POST", "/api/review-gates/{0}/pass", "gate")]
    [Arguments("POST", "/api/review-gates/{0}/decision", "gate")]
    [Arguments("GET", "/api/review-workflows/revisions/{0}", "revision")]
    public Task Review_ID_routes_mask_missing_out_of_scope_and_held_resources(string method, string route, string resource, CancellationToken ct) =>
        AssertMaskedRouteAsync(method, route, resource, ct);

    private async Task AssertMaskedRouteAsync(string method, string route, string resource, CancellationToken ct)
    {
        const string privateRepo = "acme/private-masking-witness";
        using var boss = NewClient();
        await SignInAsync(boss, "boss-code", "/");
        var held = await SeedMaskedRunAsync(boss, WritableRepo, factory.NextMaskPrNumber(), held: true, ct);
        var hidden = await SeedMaskedRunAsync(boss, privateRepo, factory.NextMaskPrNumber(), held: false, ct);
        using var dev = NewClient();
        await SignInAsync(dev, "dev-code", "/");
        var missingId = Guid.NewGuid();
        var heldId = held.GetId(resource);
        var hiddenId = hidden.GetId(resource);

        var missing = await SendMaskedRequestAsync(dev, method, route, missingId, ct);
        var outsideGrant = await SendMaskedRequestAsync(dev, method, route, hiddenId, ct);
        var heldHistory = await SendMaskedRequestAsync(dev, method, route, heldId, ct);

        missing.Status.ShouldBe(HttpStatusCode.NotFound);
        outsideGrant.Status.ShouldBe(missing.Status, route);
        heldHistory.Status.ShouldBe(missing.Status, route);
        outsideGrant.Headers.ShouldBe(missing.Headers, route);
        heldHistory.Headers.ShouldBe(missing.Headers, route);
        outsideGrant.Body.ShouldBe(missing.Body, route);
        heldHistory.Body.ShouldBe(missing.Body, route);
        missing.Headers.ShouldContain("X-Correlation-Id:masking-witness");
        Encoding.UTF8.GetString(missing.Body).ShouldNotContain(privateRepo);
        Encoding.UTF8.GetString(missing.Body).ShouldNotContain(missingId.ToString("D"));
    }

    private static async Task<(HttpStatusCode Status, string[] Headers, byte[] Body)> SendMaskedRequestAsync(
        HttpClient client, string method, string route, Guid id, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), string.Format(route, id));
        request.Headers.Add("X-Correlation-Id", "masking-witness");
        if (method == "POST")
            request.Content = JsonContent.Create(new
            {
                concurrencyToken = 1,
                reason = "request reason",
                responses = Array.Empty<object>(),
                action = "WillFix",
                login = "dev",
                decision = "Approve",
            });
        using var response = await client.SendAsync(request, ct);
        var headers = response.Headers.Concat(response.Content.Headers).OrderBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
            .Select(header => $"{header.Key}:{string.Join(",", header.Value)}").ToArray();
        return (response.StatusCode, headers, await response.Content.ReadAsByteArrayAsync(ct));
    }

    [Test]
    public async Task Held_run_close_sends_no_identifying_data_to_a_restricted_subscriber(CancellationToken ct)
    {
        const string privateRepo = "acme/private-event-witness";
        using var boss = NewClient();
        await SignInAsync(boss, "boss-code", "/");
        var held = await SeedMaskedRunAsync(boss, privateRepo, 209725, held: true, ct);
        var detail = await boss.GetFromJsonAsync<JsonElement>($"/api/review-runs/{held.Run}", ct);
        detail.GetProperty("subject").GetProperty("repo").GetString().ShouldBe(privateRepo);

        using var dev = NewClient();
        var state = await StartAsync(dev, "/");
        using var callback = await dev.GetAsync($"/api/review-auth/callback?code=dev-code&state={Uri.EscapeDataString(state)}", ct);
        callback.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var cookie = callback.Headers.GetValues("Set-Cookie")
            .Single(value => value.StartsWith("antiphon.review.session=", StringComparison.Ordinal)).Split(';')[0];
        var websocket = factory.Server.CreateWebSocketClient();
        websocket.ConfigureRequest = request => request.Headers.Cookie = cookie;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var socketCt = deadline.Token;
        using var subscriber = await websocket.ConnectAsync(new Uri("ws://localhost/hubs/antiphon"), socketCt);
        await subscriber.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e").AsMemory(),
            WebSocketMessageType.Text, endOfMessage: true, socketCt);
        (await ReceiveSocketMessageAsync(subscriber, socketCt)).ShouldBe("{}\u001e");

        using var close = await boss.PostAsJsonAsync($"/api/review-runs/{held.Run}/close",
            new { concurrencyToken = detail.GetProperty("concurrencyToken").GetUInt32(), reason = "operator closed" }, ct);
        close.StatusCode.ShouldBe(HttpStatusCode.OK, await close.Content.ReadAsStringAsync(ct));
        var closed = await close.Content.ReadFromJsonAsync<JsonElement>(ct);
        closed.GetProperty("status").GetString().ShouldBe("Closed");
        closed.GetProperty("id").GetGuid().ShouldBe(held.Run);

        string message;
        do { message = await ReceiveSocketMessageAsync(subscriber, socketCt); }
        while (!message.Contains("ReviewRunChanged", StringComparison.Ordinal));
        using var invocation = JsonDocument.Parse(message.TrimEnd('\u001e'));
        invocation.RootElement.GetProperty("arguments").EnumerateArray().Single().EnumerateObject().ShouldBeEmpty();
    }

    private static async Task<string> ReceiveSocketMessageAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var bytes = new MemoryStream();
        ValueWebSocketReceiveResult frame;
        do
        {
            frame = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            frame.MessageType.ShouldBe(WebSocketMessageType.Text);
            bytes.Write(buffer, 0, frame.Count);
        }
        while (!frame.EndOfMessage);
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private async Task<MaskedRun> SeedMaskedRunAsync(HttpClient boss, string repo, int number, bool held, CancellationToken ct)
    {
        factory.Host.Open(number, "Masking witness", "author", new string('a', 40), new string('b', 40), [], "");
        var runId = await CreateAsync(boss, repo, number, ct);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = await db.ReviewRuns.SingleAsync(r => r.Id == runId, ct);
        var revision = await db.ReviewWorkflowRevisions.AsNoTracking().SingleAsync(r => r.Id == run.WorkflowRevisionId, ct);
        var ids = new MaskedRun(runId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var now = DateTime.UtcNow;
        db.ReviewWorkflowRevisions.Add(new ReviewWorkflowRevision
        {
            Id = ids.Revision, Name = revision.Name, Hash = ids.Revision.ToString("N"), GraphJson = revision.GraphJson, CreatedAt = now,
        });
        run.WorkflowRevisionId = ids.Revision;
        if (held)
            run.GitHubRepo = repo;
        db.ReviewFindings.Add(new ReviewFinding { Id = ids.Finding, RunId = runId, Key = "F1", CreatedAt = now, UpdatedAt = now });
        db.ReviewGates.Add(new ReviewGate { Id = ids.Gate, RunId = runId, Iteration = 1, OpenedAt = now });
        db.ReviewContextPacks.Add(new ReviewContextPack
        {
            Id = Guid.NewGuid(), RunId = runId, Iteration = 1, GroupKey = "witness", Content = "review pack", CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        return ids;
    }

    private sealed record MaskedRun(Guid Run, Guid Finding, Guid Gate, Guid Revision)
    {
        public Guid GetId(string resource) => resource switch
        {
            "run" => Run,
            "finding" => Finding,
            "gate" => Gate,
            "revision" => Revision,
            _ => throw new ArgumentOutOfRangeException(nameof(resource)),
        };
    }

    [Test]
    public async Task Someone_with_no_access_to_a_reviewed_repo_gets_no_session()
    {
        using var client = NewClient();
        var state = await StartAsync(client, "/");

        var callback = await client.GetAsync($"/api/review-auth/callback?code=stranger-code&state={Uri.EscapeDataString(state)}");

        callback.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await callback.Content.ReadAsStringAsync()).ShouldContain("@stranger needs write access to one of the repos this Antiphon reviews");
        (await client.GetAsync("/api/review-me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task A_callback_whose_state_does_not_match_is_refused()
    {
        using var client = NewClient();
        await StartAsync(client, "/");

        var callback = await client.GetAsync("/api/review-auth/callback?code=forged-code&state=forged");

        callback.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        factory.GitHub.Exchanged.ShouldNotContain("forged-code");
        (await client.GetAsync("/api/review-me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task Signing_out_ends_the_session()
    {
        using var client = NewClient();
        await SignInAsync(client, "boss-code", "/");
        (await client.GetAsync("/api/review-me")).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await client.PostAsync("/api/review-auth/logout", null)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await client.GetAsync("/api/review-me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        // The cookies were protected with sign-in's own key ring (Review:Auth:KeyRingPath), not the server's.
        Directory.EnumerateFiles(factory.SignInKeys, "key-*.xml").ShouldNotBeEmpty();
    }

    [Test]
    [Arguments("/reviews/1?x=2", "/reviews/1?x=2")]
    [Arguments("//evil.example/x", "/")]
    [Arguments("/\\evil.example", "/")]
    [Arguments("https://evil.example/", "/")]
    [Arguments(null, "/")]
    public void A_return_url_stays_on_this_site(string? returnUrl, string expected) =>
        ReviewAuthEndpoints.LocalReturnUrl(returnUrl).ShouldBe(expected);

    private HttpClient NewClient() => factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    /// <summary>Starts sign-in and returns the state GitHub would hand back.</summary>
    private static async Task<string> StartAsync(HttpClient client, string returnUrl)
    {
        var login = await client.GetAsync($"/api/review-auth/login?returnUrl={Uri.EscapeDataString(returnUrl)}");
        login.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var location = login.Headers.Location!.ToString();
        location.ShouldStartWith(FakeGitHubSignIn.AuthorizePrefix);
        return location[FakeGitHubSignIn.AuthorizePrefix.Length..];
    }

    /// <summary>The whole round trip; returns where the callback sends the browser.</summary>
    private static async Task<string> SignInAsync(HttpClient client, string code, string returnUrl)
    {
        var state = await StartAsync(client, returnUrl);
        var callback = await client.GetAsync($"/api/review-auth/callback?code={code}&state={Uri.EscapeDataString(state)}");
        callback.StatusCode.ShouldBe(HttpStatusCode.Redirect, await callback.Content.ReadAsStringAsync());
        return callback.Headers.Location!.ToString();
    }

    public sealed class FakeGitHubSignIn : IGitHubSignIn
    {
        public const string AuthorizePrefix = "https://github.test/authorize?state=";

        private static readonly Dictionary<string, GitHubSignInUser> Users = new()
        {
            ["dev-code"] = new GitHubSignInUser(1, "dev", "Dev Eloper"),
            ["boss-code"] = new GitHubSignInUser(2, "boss", null),
            ["stranger-code"] = new GitHubSignInUser(3, "stranger", null),
        };

        public List<string> Exchanged { get; } = [];

        public Uri AuthorizeUrl(string state, string redirectUri)
        {
            redirectUri.ShouldEndWith(ReviewAuthEndpoints.CallbackPath);
            return new Uri(AuthorizePrefix + state);
        }

        public Task<string> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct)
        {
            lock (Exchanged)
                Exchanged.Add(code);
            return Users.ContainsKey(code) ? Task.FromResult("token-" + code) : throw new GitHubSignInException("bad_verification_code");
        }

        public Task<GitHubSignInUser> GetUserAsync(string accessToken, CancellationToken ct) =>
            Task.FromResult(Users[accessToken["token-".Length..]]);
    }

    /// <summary>dev can write to acme/billing and only read the rest; nobody else has access; boss is an allowed login.</summary>
    public sealed class FakeRepoAccess : IReviewRepoAccess
    {
        public Task<string> GetPermissionAsync(string repo, string login, CancellationToken ct) =>
            Task.FromResult(login == "dev" ? repo == WritableRepo ? "write" : "read" : "none");
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        private int _maskPrNumber = 209730;

        internal int NextMaskPrNumber() => Interlocked.Increment(ref _maskPrNumber);

        public FakeGitHubSignIn GitHub { get; } = new();
        internal ScriptedCodeHost Host { get; } = new();

        /// <summary>Sign-in's own key ring, as docker-compose.review.yml sets it.</summary>
        public string SignInKeys { get; } = Path.Combine(Path.GetTempPath(), "antiphon-signin-keys-" + Guid.NewGuid().ToString("N"));

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            try
            {
                Directory.Delete(SignInKeys, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            services.PostConfigure<ReviewExecutorSettings>(settings => settings.Enabled = false);
            services.RemoveAll<IGitHubSignIn>();
            services.AddSingleton<IGitHubSignIn>(GitHub);
            services.RemoveAll<IReviewRepoAccess>();
            services.AddSingleton<IReviewRepoAccess, FakeRepoAccess>();
            services.PostConfigure<ReviewSettings>(s =>
            {
                s.DemoSeedEnabled = true;
                s.AllowViewerHeader = true; // ignored while sign-in is on
                s.DefaultViewerLogin = "ops";
                s.PublicBaseUrl = null;
                s.Auth.Mode = ReviewAuthModes.GitHub;
                s.Auth.ClientId = "Iv23test";
                s.Auth.ClientSecret = "test-secret";
                s.Auth.AllowedLogins = ["boss"];
                s.Auth.KeyRingPath = SignInKeys;
            });
            services.PostConfigure<ReviewPollingSettings>(s =>
            {
                s.Enabled = false;
                s.Repos = [new ReviewPollingRepo { Repo = WritableRepo }];
            });
        }
    }
}
