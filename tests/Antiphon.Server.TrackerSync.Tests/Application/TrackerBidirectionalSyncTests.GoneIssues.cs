using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.IssueTrackers;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-2879: a linked issue that is no longer there does not stop the rest of its board. Real GitHub adapter.</summary>
public partial class TrackerBidirectionalSyncTests
{
    [Test]
    [Arguments(HttpStatusCode.NotFound)]
    [Arguments(HttpStatusCode.Gone)]
    [Arguments(HttpStatusCode.MovedPermanently)]
    public async Task A_gone_issue_is_named_and_the_others_still_close(HttpStatusCode answer)
    {
        await using var world = await GoneWorld.CreateAsync(1, 2, 3);
        world.Issues[1] = () => GoneWorld.Status(answer);
        world.Issues[2] = () => GoneWorld.Issue(2, "closed");

        var result = await world.SyncAsync();

        result.Error.ShouldBeNull();
        result.Skips.ShouldHaveSingleItem().ShouldBe($"#1 skipped: GitHub answers {(int)answer} for this issue (deleted, moved or not visible)");
        (await world.CardsAsync()).ShouldBe([(1, CardStatus.Backlog, "open"), (2, CardStatus.Done, "closed"), (3, CardStatus.Backlog, "open")]);
    }

    /// <summary>GitHub sends the old address on to the new one: the answer is another issue than the one asked for.</summary>
    [Test]
    [Arguments(2)] // the number of another card's issue
    [Arguments(1)] // by chance the same number
    public async Task A_transferred_issue_is_named_and_matched_to_no_card(int newNumber)
    {
        await using var world = await GoneWorld.CreateAsync(1, 2);
        world.Issues[1] = () => GoneWorld.Issue(newNumber, newNumber == 1 ? "closed" : "open", "other/app");
        world.Issues[2] = () => GoneWorld.Issue(2, "closed");

        var result = await world.SyncAsync();

        result.Skips.ShouldHaveSingleItem().ShouldBe($"#1 skipped: transferred to other/app#{newNumber}");
        (await world.CardsAsync()).ShouldBe([(1, CardStatus.Backlog, "open"), (2, CardStatus.Done, "closed")]);
    }

    /// <summary>A renamed repository sends every address on, with the same numbers: nothing is gone.</summary>
    [Test]
    public async Task A_renamed_repository_is_followed_as_before()
    {
        await using var world = await GoneWorld.CreateAsync(1, 2);
        world.Repository = "acme/renamed";
        world.Issues[1] = () => GoneWorld.Issue(1, "closed", "acme/renamed");
        world.Issues[2] = () => GoneWorld.Issue(2, "open", "acme/renamed");

        (await world.SyncAsync()).Skips.ShouldBeEmpty();
        (await world.CardsAsync()).ShouldBe([(1, CardStatus.Done, "closed"), (2, CardStatus.Backlog, "open")]);
    }

    /// <summary>An outage or a refusal says nothing about the issue: the closed ones wait for the next run, as before.</summary>
    [Test]
    [Arguments(401)]
    [Arguments(403)]
    [Arguments(429)]
    [Arguments(500)]
    [Arguments(503)]
    [Arguments(0)] // no answer in time
    public async Task An_outage_is_not_taken_for_a_deletion(int status)
    {
        await using var world = await GoneWorld.CreateAsync(1, 2, 3);
        world.Issues[1] = () => GoneWorld.Status(HttpStatusCode.NotFound);
        world.Issues[2] = () => status == 0 ? throw new TaskCanceledException("timeout") : GoneWorld.Status((HttpStatusCode)status);
        world.Issues[3] = () => GoneWorld.Issue(3, "closed");

        var result = await world.SyncAsync();

        result.Skips.ShouldBeEmpty();
        (result.Error is null).ShouldBe(status != 0);
        (await world.CardsAsync()).ShouldAllBe(c => c.Status == CardStatus.Backlog && c.State == "open");
    }

    /// <summary>The repository itself stops answering between the list of open issues and the single ones.</summary>
    [Test]
    [Arguments(404)]
    [Arguments(410)]
    [Arguments(500)]
    public async Task A_repository_that_does_not_answer_is_not_a_list_of_deleted_issues(int status)
    {
        await using var world = await GoneWorld.CreateAsync(1, 2);
        world.Issues[1] = world.Issues[2] = () => GoneWorld.Status(HttpStatusCode.NotFound);
        world.Confirm = () => GoneWorld.Status((HttpStatusCode)status);

        (await world.SyncAsync()).Skips.ShouldBeEmpty();
        (await world.CardsAsync()).ShouldAllBe(c => c.Status == CardStatus.Backlog && c.State == "open");
    }

    /// <summary>A deleted issue costs what it cost while it was closed, and all of them together one request more. Its card was
    /// finished on both sides before, so there is nothing to say about it, run after run.</summary>
    [Test]
    [Arguments(1)]
    [Arguments(25)]
    public async Task Gone_issues_cost_one_request_more_per_run(int gone)
    {
        var numbers = Enumerable.Range(1, gone).ToArray();
        await using var world = await GoneWorld.CreateAsync(numbers);
        foreach (var number in numbers)
            world.Issues[number] = () => GoneWorld.Issue(number, "closed");
        await world.SyncAsync();
        world.Requests.Clear();
        await world.SyncAsync();
        var before = world.Requests.Count;

        foreach (var number in numbers)
            world.Issues[number] = () => GoneWorld.Status(HttpStatusCode.NotFound);
        for (var run = 0; run < 2; run++)
        {
            world.Requests.Clear();
            (await world.SyncAsync()).Skips.ShouldBeEmpty();
            world.Requests.Count.ShouldBe(before + 1);
        }
    }

    /// <summary>Nothing is sent to an issue this run found gone: it would fail and be named a second time.</summary>
    [Test]
    public async Task Nothing_is_pushed_to_a_gone_issue()
    {
        await using var world = await GoneWorld.CreateAsync(1);
        await world.FinishCardAsync();
        world.Issues[1] = () => GoneWorld.Status(HttpStatusCode.Gone);

        (await world.SyncAsync()).Skips.ShouldHaveSingleItem().ShouldContain("410");
        world.Requests.ShouldAllBe(r => r.StartsWith("GET "));
        (await world.CardsAsync()).ShouldBe([(1, CardStatus.Done, "open")]);
    }

    /// <summary>One 404 was wrong. The comment written meanwhile is not lost, although the comments are read from a later time on.</summary>
    [Test]
    public async Task A_comment_on_an_issue_that_was_gone_for_one_run_arrives()
    {
        await using var world = await GoneWorld.CreateAsync(1, 2);
        await world.SyncAsync();
        var issue = world.Issues[1];
        world.Issues[1] = () => GoneWorld.Status(HttpStatusCode.NotFound);
        world.CommentOnFirst();
        (await world.SyncAsync()).Skips.ShouldHaveSingleItem();
        world.Issues[1] = issue;
        await world.SyncAsync();
        await world.SyncAsync();

        (await world.CommentsAsync()).ShouldBe(["please look at this"]);
    }

    /// <summary>The same number in the repository the board names now is an unrelated issue: not read, not written to.</summary>
    [Test]
    [Arguments("open", false)]
    [Arguments("closed", false)]
    [Arguments("open", true)]
    public async Task A_board_pointed_at_another_repository_leaves_its_old_issues_alone(string there, bool closeIsWaiting)
    {
        await using var world = await GoneWorld.CreateAsync(1);
        if (closeIsWaiting)
            await world.FinishCardAsync();
        await world.PointAtAsync("acme/next");
        world.Issues[1] = () => GoneWorld.Issue(1, there, "acme/next");

        var result = await world.SyncAsync();

        result.Skips.ShouldHaveSingleItem().ShouldBe("#1 skipped: belongs to acme/app, and the board names acme/next");
        world.Requests.ShouldAllBe(r => r.StartsWith("GET ") && !r.Contains("/issues/1") && !r.Contains("state=all"));
        (await world.OldCardAsync()).ShouldBe((closeIsWaiting ? CardStatus.Done : CardStatus.Backlog, "open"));
    }

    private sealed partial class GoneWorld(IsolatedTestSchema schema, string tempRoot, FakeTimeProvider clock) : HttpMessageHandler, IAsyncDisposable
    {
        public Dictionary<int, Func<HttpResponseMessage>> Issues { get; } = [];
        /// <summary>The name the repository's own list gives it.</summary>
        public string Repository { get; set; } = "acme/app";
        /// <summary>What the list of all issues answers; null: the issues.</summary>
        public Func<HttpResponseMessage>? Confirm { get; set; }
        public List<string> Requests { get; } = [];
        /// <summary>Open issues the list of open issues leaves out, as it does with those after the first 100.</summary>
        public HashSet<int> NotListed { get; } = [];
        /// <summary>CARD-2882: pull requests placed ahead of the open issues, so a linked issue can sit on a later page.</summary>
        public int PullRequestPad { get; set; }
        /// <summary>CARD-2882: this page of the open list answers 502. Later pages are still linked.</summary>
        public int FailListPage { get; set; }
        /// <summary>How many times <see cref="FailListPage"/> fails before it answers.</summary>
        public int FailListPageTimes { get; set; } = int.MaxValue;
        public int CompleteListsBeforeFailure { get; set; }
        /// <summary>CARD-2882: every page offers another, so the reader is the one that stops.</summary>
        public bool RepeatNext { get; set; }
        /// <summary>How many of the next lists of open issues fail.</summary>
        public int ListingFailures { get; set; }
        /// <summary>What GitHub answers to every write; null: it does as asked.</summary>
        public Func<HttpResponseMessage>? Write { get; set; } = () => Status(HttpStatusCode.NotFound);

        /// <summary>One open card for each number, linked to the open issue acme/app#number.</summary>
        public static async Task<GoneWorld> CreateAsync(params int[] numbers)
        {
            var world = new GoneWorld(await TestDbFixture.CreateIsolatedSchemaAsync(), NewTempRoot(), new FakeTimeProvider(FaultStart));
            await using var db = world.Open();
            var now = FaultStart.UtcDateTime;
            var graph = await SeedBoardAsync(db, world.TempRoot, world.Clock, syncOutCreate: false);
            foreach (var number in numbers)
            {
                world.Issues[number] = () => Issue(number, "open");
                var card = NewCard(graph, now);
                card.Identifier = $"CARD-{number:0000}";
                card.ExternalIssueRef = new ExternalIssueRef
                {
                    Id = Guid.NewGuid(), CardId = card.Id, TrackerKind = TrackerKind.GitHubIssues,
                    ExternalId = $"acme/app#{number}", ExternalKey = $"#{number}", Url = "", RawPayloadJson = "{}",
                    LastSyncedAt = now, Origin = ExternalIssueOrigin.ExternalImport, LastKnownExternalState = "open", Card = card,
                };
                db.Cards.Add(card);
            }

            await GiveTokenAsync(db);
            await db.SaveChangesAsync();
            return world;
        }

        private string TempRoot => tempRoot;

        private FakeTimeProvider Clock => clock;

        private DateTime? _commentAt;

        /// <summary>Somebody comments on issue 1 a minute from now.</summary>
        public void CommentOnFirst() => _commentAt = clock.GetUtcNow().UtcDateTime.AddMinutes(1);

        public async Task<List<string>> CommentsAsync()
        {
            await using var db = Open();
            return await db.CardComments.Select(c => c.Body).ToListAsync();
        }

        public async Task PointAtAsync(string repository)
        {
            Repository = repository;
            await using var db = Open();
            var workflow = await db.Set<BoardWorkflowDefinition>().SingleAsync();
            workflow.Content = workflow.Content.Replace("repository: acme/app", "repository: " + repository);
            await db.SaveChangesAsync();
        }

        /// <summary>The card linked to acme/app#1. The other repository's open issues bring cards of their own.</summary>
        public async Task<(CardStatus Status, string? State)> OldCardAsync()
        {
            await using var db = Open();
            var issueRef = await db.ExternalIssueRefs.Include(r => r.Card).SingleAsync(r => r.ExternalId == "acme/app#1");
            return (issueRef.Card.Status, issueRef.LastKnownExternalState);
        }

        private AppDbContext Open(params IInterceptor[] interceptors) =>
            new(new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions(schema.ConnectionString))
                .AddInterceptors(interceptors).Options);

        public async Task<TrackerSyncBoardResult> SyncAsync(params IInterceptor[] interceptors)
        {
            clock.Advance(TimeSpan.FromMinutes(5));
            await using var db = Open(interceptors);
            using var client = new HttpClient(this, disposeHandler: false);
            var tracker = new GitHubIssuesTracker(client, time: clock);
            return (await NewSut(db, tracker, clock).RunAsync(null, CancellationToken.None)).Boards.Single();
        }

        public async Task FinishCardAsync(int number = 1)
        {
            await using var db = Open();
            var card = await db.Cards.SingleAsync(c => c.ExternalIssueRef!.ExternalKey == $"#{number}");
            card.BoardColumnId = (await db.BoardColumns.SingleAsync(c => c.IsTerminal)).Id;
            card.Status = CardStatus.Done;
            card.CompletedAt = clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync();
        }

        public async Task<List<(int Number, CardStatus Status, string? State)>> CardsAsync()
        {
            await using var db = Open();
            var cards = await db.Cards.Include(c => c.ExternalIssueRef).OrderBy(c => c.Identifier).ToListAsync();
            return cards.Select(c => (int.Parse(c.ExternalIssueRef!.ExternalKey[1..]), c.Status, c.ExternalIssueRef.LastKnownExternalState)).ToList();
        }

        public static HttpResponseMessage Status(HttpStatusCode code) => new(code) { Content = new StringContent("{}") };

        public static HttpResponseMessage Issue(int number, string state, string repository = "acme/app", string? title = null) =>
            Json(Payload(number, state, repository, title));

        private static object Payload(int number, string state, string repository, string? title = null, string body = "") => new
        {
            number, title = title ?? $"Issue {number}", body, state,
            labels = new[] { new { name = "status:backlog" } },
            html_url = $"https://github.test/{repository}/issues/{number}",
            repository_url = $"https://api.github.test/repos/{repository}",
        };

        private static HttpResponseMessage Json(object value) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            Requests.Add($"{request.Method} {path}");
            if (request.Method != HttpMethod.Get)
                return Write?.Invoke() ?? await DoAsync(request, path, ct);
            if (path.Contains("/issues/comments") && _commentAt is { } at)
            {
                var since = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["since"];
                return Json(since is null || DateTimeOffset.Parse(since).UtcDateTime <= at
                    ? new object[]
                    {
                        new
                        {
                            id = 77, body = "please look at this", created_at = at.ToString("o"), updated_at = at.ToString("o"),
                            html_url = "https://github.test/c/77", user = new { login = "someone" },
                            issue_url = "https://api.github.test/repos/acme/app/issues/1",
                        },
                    }
                    : []);
            }

            if (path.Contains("/comments"))
                return Json(Array.Empty<object>());
            if (path.Split("/issues/") is [_, var number])
                return Issues[int.Parse(number)]();
            var allStates = path.Contains("state=all", StringComparison.Ordinal);
            if (allStates && (Confirm is not null || !ExportEnabled))
                return Confirm?.Invoke() ?? Json(new[] { Payload(99, "open", Repository) });

            if (!allStates && ListingFailures > 0)
            {
                ListingFailures--;
                return Status(HttpStatusCode.BadGateway);
            }

            if (!allStates && (PullRequestPad > 0 || FailListPage > 0 || RepeatNext))
                return await PagedListAsync(request, ct);

            var open = new List<JsonElement>();
            foreach (var issue in Issues.Where(i => !NotListed.Contains(i.Key)).Select(i => i.Value).Select(answer => { try { return answer(); } catch (TaskCanceledException) { return Status(HttpStatusCode.OK); } })
                .Where(r => r.IsSuccessStatusCode))
            {
                var element = JsonSerializer.Deserialize<JsonElement>(await issue.Content.ReadAsStringAsync(ct));
                if (element.TryGetProperty("state", out var state) && (allStates || state.GetString() == "open")
                    && element.GetProperty("repository_url").GetString()!.EndsWith("/" + Repository))
                    open.Add(element);
            }

            return allStates && LongHistory ? WithNext(request, ListPage(request), Json(open)) : Json(open);
        }

        private async Task<HttpResponseMessage> PagedListAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var page = ListPage(request);
            if (FailListPage == page && CompleteListsBeforeFailure-- <= 0 && FailListPageTimes-- > 0)
                return Status(HttpStatusCode.BadGateway);
            if (RepeatNext)
                return WithNext(request, page, Json(new[] { PullRequest(page) }));

            var items = new List<JsonElement>();
            for (var i = 0; i < PullRequestPad; i++)
                items.Add(PullRequest(i + 1));
            foreach (var issue in Issues.Where(i => !NotListed.Contains(i.Key)))
            {
                HttpResponseMessage answer;
                try { answer = issue.Value(); }
                catch (TaskCanceledException) { answer = Status(HttpStatusCode.OK); }
                if (!answer.IsSuccessStatusCode)
                    continue;
                var element = JsonSerializer.Deserialize<JsonElement>(await answer.Content.ReadAsStringAsync(ct));
                if (element.TryGetProperty("state", out var state) && state.GetString() == "open"
                    && element.TryGetProperty("repository_url", out var repository)
                    && repository.GetString()!.EndsWith("/" + Repository, StringComparison.Ordinal)
                    && !element.TryGetProperty("pull_request", out _))
                    items.Add(element.Clone());
            }

            const int size = 100;
            var slice = items.Skip((page - 1) * size).Take(size).ToArray();
            var message = Json(slice);
            if ((page - 1) * size + slice.Length < items.Count || FailListPage > page)
                WithNext(request, page, message);
            return message;
        }

        private static HttpResponseMessage WithNext(HttpRequestMessage request, int page, HttpResponseMessage message)
        {
            message.Headers.TryAddWithoutValidation("Link", $"<{NextListUrl(request, page + 1)}>; rel=\"next\"");
            return message;
        }

        private static int ListPage(HttpRequestMessage request)
        {
            var raw = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["page"];
            return int.TryParse(raw, out var page) && page > 0 ? page : 1;
        }

        private static string NextListUrl(HttpRequestMessage request, int page)
        {
            var uri = request.RequestUri!;
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            query["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return new UriBuilder(uri) { Query = query.ToString() }.Uri.AbsoluteUri;
        }

        private static JsonElement PullRequest(int number)
        {
            using var doc = JsonDocument.Parse(
                $$"""{"number":{{number}},"title":"PR {{number}}","state":"open","pull_request":{},"labels":[]}""");
            return doc.RootElement.Clone();
        }

        private async Task<HttpResponseMessage> DoAsync(HttpRequestMessage request, string path, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post && path.EndsWith("/issues", StringComparison.Ordinal))
                return await CreateIssueAsync(request, ct);

            var number = int.Parse(path.Split("/issues/")[1].Split('/')[0]);
            if (request.Method == HttpMethod.Patch
                && JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct)).TryGetProperty("state", out var state))
                Issues[number] = () => Issue(number, state.GetString()!);
            return Json(new
            {
                id = Requests.Count, body = "", created_at = clock.GetUtcNow().ToString("o"), html_url = "https://github.test/c/1",
                issue_url = $"https://api.github.test/repos/acme/app/issues/{number}",
            });
        }

        async ValueTask IAsyncDisposable.DisposeAsync()
        {
            await schema.DisposeAsync();
            try { Directory.Delete(tempRoot, true); } catch (IOException) { }
        }
    }
}
