using System.Net;
using System.Text;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.IssueTrackers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public class IssueTrackerAdapterTests
{
    [Test]
    public async Task TrackerCache_dedupes_same_id_lookup_within_tick()
    {
        var tracker = new FakeIssueTracker();
        var cache = new TrackerCache();
        var config = NewConfig(TrackerKind.GitHubIssues);

        var first = await cache.FetchByIdsAsync(tracker, config, ["A", "B"], CancellationToken.None);
        var second = await cache.FetchByIdsAsync(tracker, config, ["B", "A"], CancellationToken.None);
        var differentAuth = await cache.FetchByIdsAsync(
            tracker,
            config with { ApiKeyEnv = "ANTIPHON_OTHER_TOKEN" },
            ["B", "A"],
            CancellationToken.None);

        tracker.FetchByIdsCalls.ShouldBe(2);
        second.ShouldBeSameAs(first);
        differentAuth.ShouldBe(first);
    }

    [Test]
    public async Task GitHubIssuesTracker_normalises_priority_from_label_convention_and_excludes_pull_requests()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json("""
                [
                  {
                    "number": 42,
                    "title": "Fix sync",
                    "body": "Details",
                    "state": "open",
                    "html_url": "https://github.test/acme/app/issues/42",
                    "labels": [
                      { "name": "Priority: High" },
                      { "name": "Backend" }
                    ]
                  },
                  {
                    "number": 43,
                    "title": "PR should not become a card",
                    "state": "open",
                    "html_url": "https://github.test/acme/app/pull/43",
                    "pull_request": {},
                    "labels": []
                  }
                ]
                """)
        });
        var tracker = new GitHubIssuesTracker(new HttpClient(handler));
        var config = NewConfig(TrackerKind.GitHubIssues) with
        {
            BaseUrl = "https://github.test/api/v3",
            Repository = "acme/app",
            ActiveStates = ["open"]
        };

        var issues = await tracker.FetchCandidatesAsync(config, CancellationToken.None);

        issues.Count.ShouldBe(1);
        issues[0].ExternalId.ShouldBe("acme/app#42");
        issues[0].ExternalKey.ShouldBe("#42");
        issues[0].Title.ShouldBe("Fix sync");
        issues[0].Priority.ShouldBe(4);
        issues[0].Labels.ShouldBe(["priority: high", "backend"]);
        issues[0].Author.ShouldBeNull();
        handler.Requests.Single().RequestUri!.ToString()
            .ShouldBe("https://github.test/api/v3/repos/acme/app/issues?state=open&per_page=100");
    }

    /// <summary>CARD-2879: GitHub answers for a transferred issue with the issue at its new place, under another number.</summary>
    [Test]
    public async Task GitHubIssuesTracker_returns_no_other_issue_than_the_one_asked_for()
    {
        var tracker = new GitHubIssuesTracker(new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json("""{ "number": 12, "title": "Moved", "state": "open", "repository_url": "https://github.test/repos/other/app" }"""),
        })));
        var config = NewConfig(TrackerKind.GitHubIssues) with { Repository = "acme/app" };

        (await tracker.FetchByIdsAsync(config, ["acme/app#7"], CancellationToken.None)).ShouldBeEmpty();
    }

    /// <summary>CARD-2879: moved to another repository under the same number by chance, or followed because the whole repository was renamed.</summary>
    [Test]
    [Arguments("acme/app", 0)]
    [Arguments("other/app", 1)]
    public async Task GitHubIssuesTracker_tells_a_transfer_under_the_same_number_from_a_renamed_repository(string repositoryNow, int found)
    {
        static string Moved(string repository) =>
            $$"""{ "number": 7, "title": "T", "state": "open", "repository_url": "https://github.test/repos/{{repository}}" }""";
        var tracker = new GitHubIssuesTracker(new HttpClient(new StubHttpMessageHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json(request.RequestUri!.AbsolutePath.EndsWith("/issues/7") ? Moved("other/app") : $"[{Moved(repositoryNow)}]"),
        })));
        var config = NewConfig(TrackerKind.GitHubIssues) with { Repository = "acme/app" };

        (await tracker.FetchByIdsAsync(config, ["acme/app#7"], CancellationToken.None)).Count.ShouldBe(found);
    }

    /// <summary>CARD-2879: the number alone would name an unrelated issue of the configured repository.</summary>
    [Test]
    public async Task GitHubIssuesTracker_sends_nothing_for_an_issue_of_another_repository()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = Json("[]") });
        var tracker = new GitHubIssuesTracker(new HttpClient(handler));
        var config = NewConfig(TrackerKind.GitHubIssues) with { Repository = "acme/app" };
        const string id = "acme/old#7";
        var ct = CancellationToken.None;
        Func<Task>[] calls =
        [
            () => tracker.FetchByIdsAsync(config, [id], ct),
            () => tracker.FetchIssueCommentsSinceAsync(config, id, DateTime.UnixEpoch, ct),
            () => tracker.PostCommentAsync(config, id, "b", ct),
            () => tracker.AddLabelsAsync(config, id, ["l"], ct),
            () => tracker.RemoveLabelAsync(config, id, "l", ct),
            () => tracker.ReplaceLabelsAsync(config, id, ["l"], ct),
            () => tracker.SetStateAsync(config, id, "closed", "completed", ct),
            () => tracker.UpdateIssueContentAsync(config, id, "t", "b", ct),
        ];

        foreach (var call in calls)
            (await Should.ThrowAsync<InvalidOperationException>(call)).Message.ShouldBe("acme/old#7 is not an issue of acme/app.");
        handler.Requests.ShouldBeEmpty();
        await tracker.SetStateAsync(config, "Acme/App#7", "closed", "completed", ct);
        handler.Requests.Count.ShouldBe(1);
    }

    /// <summary>CARD-2879: who asks for one issue is still told that it is not there.</summary>
    [Test]
    public async Task GitHubIssuesTracker_by_ids_still_fails_for_a_missing_issue()
    {
        var tracker = new GitHubIssuesTracker(new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));
        var config = NewConfig(TrackerKind.GitHubIssues) with { Repository = "acme/app" };

        (await Should.ThrowAsync<HttpRequestException>(() => tracker.FetchByIdsAsync(config, ["acme/app#7"], CancellationToken.None)))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task LinearTracker_blockers_derived_from_inverse_blocks()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json("""
                {
                  "data": {
                    "issues": {
                      "nodes": [
                        {
                          "id": "lin-1",
                          "identifier": "ANT-123",
                          "title": "Linear card",
                          "description": "Do the work",
                          "priority": 3,
                          "url": "https://linear.test/ANT-123",
                          "state": { "name": "Todo" },
                          "labels": { "nodes": [ { "name": "api" } ] },
                          "inverseRelations": {
                            "nodes": [
                              { "issue": { "id": "lin-blocker", "identifier": "ANT-100" } }
                            ]
                          }
                        }
                      ]
                    }
                  }
                }
                """)
        });
        var tracker = new LinearTracker(new HttpClient(handler));
        var config = NewConfig(TrackerKind.Linear) with
        {
            BaseUrl = "https://linear.test/graphql",
            ProjectKey = "Antiphon",
            ActiveStates = ["Todo"]
        };

        var issues = await tracker.FetchCandidatesAsync(config, CancellationToken.None);

        issues.Single().ExternalId.ShouldBe("lin-1");
        issues.Single().ExternalKey.ShouldBe("ANT-123");
        issues.Single().BlockedByExternalIds.ShouldBe(["lin-blocker"]);
        issues.Single().Priority.ShouldBe(2);
    }

    [Test]
    public async Task LinearTracker_maps_urgent_onto_the_shared_tracker_scale()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json("""
                {
                  "data": {
                    "issues": {
                      "nodes": [
                        {
                          "id": "lin-urgent",
                          "identifier": "ANT-1",
                          "title": "Urgent",
                          "description": "",
                          "priority": 1,
                          "url": "https://linear.test/ANT-1",
                          "state": { "name": "Todo" },
                          "labels": { "nodes": [] },
                          "inverseRelations": { "nodes": [] }
                        }
                      ]
                    }
                  }
                }
                """)
        });
        var tracker = new LinearTracker(new HttpClient(handler));
        var config = NewConfig(TrackerKind.Linear) with
        {
            BaseUrl = "https://linear.test/graphql",
            ProjectKey = "Antiphon",
            ActiveStates = ["Todo"]
        };

        var issues = await tracker.FetchCandidatesAsync(config, CancellationToken.None);
        issues.Single().Priority.ShouldBe(5);
    }

    [Test]
    public async Task GitHubIssuesTracker_p0_label_is_tracker_scale_five()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json("""
                [
                  {
                    "number": 7,
                    "title": "P0 fire",
                    "body": "",
                    "state": "open",
                    "html_url": "https://github.test/acme/app/issues/7",
                    "labels": [ { "name": "p0" } ]
                  }
                ]
                """)
        });
        var tracker = new GitHubIssuesTracker(new HttpClient(handler));
        var config = NewConfig(TrackerKind.GitHubIssues) with
        {
            BaseUrl = "https://github.test/api/v3",
            Repository = "acme/app",
            ActiveStates = ["open"]
        };

        var issues = await tracker.FetchCandidatesAsync(config, CancellationToken.None);
        issues.Single().Priority.ShouldBe(5);
    }

    [Test]
    public async Task GitHubIssuesTracker_reads_user_login_as_author()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json("""
                [
                  {
                    "number": 28,
                    "title": "Raised by Mike",
                    "body": "",
                    "state": "open",
                    "html_url": "https://github.test/acme/app/issues/28",
                    "user": { "login": "michal-ciechan" },
                    "labels": []
                  }
                ]
                """)
        });
        var tracker = new GitHubIssuesTracker(new HttpClient(handler));
        var config = NewConfig(TrackerKind.GitHubIssues) with
        {
            BaseUrl = "https://github.test/api/v3",
            Repository = "acme/app",
            ActiveStates = ["open"]
        };

        var issues = await tracker.FetchCandidatesAsync(config, CancellationToken.None);
        issues.Single().Author.ShouldBe("michal-ciechan");
    }

    [Test]
    [Arguments("\"2026-08-24T10:00:00Z\"", true)]
    [Arguments("null", false)]
    public async Task GitHubIssuesTracker_reads_when_an_issue_was_closed(string closedAt, bool known)
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json($$"""
                { "number": 9, "title": "Fix", "state": "closed", "html_url": "https://github.test/9", "labels": [], "closed_at": {{closedAt}} }
                """)
        });
        var config = NewConfig(TrackerKind.GitHubIssues) with { BaseUrl = "https://github.test/api/v3", Repository = "acme/app" };

        var issue = (await new GitHubIssuesTracker(new HttpClient(handler)).FetchByIdsAsync(config, ["acme/app#9"], CancellationToken.None)).Single();

        issue.ClosedAt.ShouldBe(known ? new DateTime(2026, 8, 24, 10, 0, 0, DateTimeKind.Utc) : null);
    }

    [Test]
    public async Task JiraTracker_jql_filters_to_active_states()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json("""
                {
                  "issues": [
                    {
                      "id": "10001",
                      "key": "ANT-7",
                      "self": "https://jira.test/rest/api/3/issue/10001",
                      "fields": {
                        "summary": "Jira card",
                        "description": "Jira body",
                        "status": { "name": "In Progress" },
                        "priority": { "name": "High", "id": "2" },
                        "labels": [ "Backend", "E10" ]
                      }
                    }
                  ]
                }
                """)
        });
        var tracker = new JiraTracker(new HttpClient(handler));
        var config = NewConfig(TrackerKind.Jira) with
        {
            BaseUrl = "https://jira.test",
            ProjectKey = "ANT",
            ActiveStates = ["In Progress"]
        };

        var issues = await tracker.FetchCandidatesAsync(config, CancellationToken.None);

        issues.Single().ExternalKey.ShouldBe("ANT-7");
        issues.Single().ExternalId.ShouldBe("https://jira.test|ANT-7");
        issues.Single().Priority.ShouldBe(4);
        issues.Single().Labels.ShouldBe(["backend", "e10"]);
        var query = Uri.UnescapeDataString(handler.Requests.Single().RequestUri!.Query);
        query.ShouldContain("project = ANT");
        query.ShouldContain("status in (\"In Progress\")");
    }

    /// <summary>CARD-2882: 49 open issues fit on the one page a run already reads, so the list is still one call.</summary>
    [Test]
    public async Task GitHubIssuesTracker_reads_forty_nine_issues_in_the_same_single_call()
    {
        var handler = new PagedIssueHandler(_ => Page(Issues(1, 49), next: null));
        var tracker = new GitHubIssuesTracker(new HttpClient(handler));

        var issues = await tracker.FetchByStatesAsync(GitHubConfig(), ["open"], CancellationToken.None);

        issues.Count.ShouldBe(49);
        issues[0].ExternalKey.ShouldBe("#1");
        issues[^1].ExternalKey.ShouldBe("#49");
        handler.Requests.Count.ShouldBe(1);
        handler.Requests[0].RequestUri!.ToString()
            .ShouldBe("https://github.test/api/v3/repos/acme/app/issues?state=open&per_page=100");
        tracker.ListLimitNotice.ShouldBeNull();
    }

    /// <summary>CARD-2882: three pages, 250 rows, 30 of them pull requests. The issues on the later pages are the list.</summary>
    [Test]
    public async Task GitHubIssuesTracker_reads_every_page_and_leaves_pull_requests_out()
    {
        var handler = new PagedIssueHandler(page =>
        {
            var start = (page - 1) * 100 + 1;
            var count = page == 3 ? 50 : 100;
            // 8, 16, …, 240 are the thirty pull requests. 248 stays an issue, so the list is 220.
            return Page(Rows(start, count, pullRequest: number => number % 8 == 0 && number <= 240), next: page < 3 ? page + 1 : null);
        });
        var tracker = new GitHubIssuesTracker(new HttpClient(handler));

        var issues = await tracker.FetchByStatesAsync(GitHubConfig(), ["open"], CancellationToken.None);

        issues.Count.ShouldBe(220);
        issues.Select(issue => int.Parse(issue.ExternalKey[1..])).ShouldBe(
            Enumerable.Range(1, 250).Where(number => number % 8 != 0 || number > 240));
        handler.Requests.Count.ShouldBe(3);
        handler.Requests[2].RequestUri!.Query.ShouldContain("page=3");
        tracker.ListLimitNotice.ShouldBeNull();
    }

    /// <summary>CARD-2882: the cap is told, and the page after it is not requested.</summary>
    [Test]
    public async Task GitHubIssuesTracker_stops_at_the_page_limit_and_says_so()
    {
        var handler = new PagedIssueHandler(page => Page(Issues(page, 1), next: page + 1));
        var tracker = new GitHubIssuesTracker(new HttpClient(handler));

        var issues = await tracker.FetchByStatesAsync(GitHubConfig(), ["open"], CancellationToken.None);

        issues.Count.ShouldBe(GitHubIssuesTracker.MaxIssueListPages);
        handler.Requests.Count.ShouldBe(GitHubIssuesTracker.MaxIssueListPages);
        tracker.ListLimitNotice.ShouldNotBeNull();
        tracker.ListLimitNotice.ShouldContain($"limit of {GitHubIssuesTracker.MaxIssueListPages} pages");
        tracker.ListLimitNotice.ShouldContain("not treated as gone");
    }

    /// <summary>CARD-2882: a later page that fails is an incomplete list, not a short one.</summary>
    [Test]
    [Arguments("502")]
    [Arguments("429")]
    [Arguments("403")]
    [Arguments("timeout")]
    public async Task GitHubIssuesTracker_a_failed_later_page_does_not_shorten_the_list(string failure)
    {
        var handler = new PagedIssueHandler(page => page == 1
            ? Page(Issues(1, 1), next: 2)
            : FailedPage(failure));
        var tracker = new GitHubIssuesTracker(new HttpClient(handler));

        var error = await Should.ThrowAsync<IssueListIncompleteException>(
            () => tracker.FetchByStatesAsync(GitHubConfig(), ["open"], CancellationToken.None));

        error.Message.ShouldContain("page 2");
        error.Message.ShouldContain("incomplete");
        handler.Requests.Count.ShouldBe(2);
        if (failure == "timeout")
            error.Message.ShouldContain("timed out");
        else if (failure == "403")
            error.Message.ShouldContain("rate limit");
        else
            error.Message.ShouldContain(failure);
    }

    /// <summary>CARD-2882: the token belongs to the configured server. A next link that leaves it gets no request at all.</summary>
    [Test]
    [Arguments("https://elsewhere.test/api/v3/repos/acme/app/issues?page=2")]
    [Arguments("//elsewhere.test/api/v3/repos/acme/app/issues?page=2")]
    [Arguments("http://github.test/api/v3/repos/acme/app/issues?page=2")]
    [Arguments("https://github.test:8443/api/v3/repos/acme/app/issues?page=2")]
    public async Task GitHubIssuesTracker_sends_no_request_to_a_next_page_on_another_server(string link)
    {
        var handler = new PagedIssueHandler(page =>
        {
            var response = Page(Issues(page, 1), next: null);
            if (page == 1)
                response.Headers.TryAddWithoutValidation("Link", $"<{link}>; rel=\"next\"");
            return response;
        });
        var tracker = new GitHubIssuesTracker(new HttpClient(handler));

        var error = await Should.ThrowAsync<IssueListIncompleteException>(() => tracker.FetchByStatesAsync(
            GitHubConfig() with { ResolvedToken = "token-for-github-test" }, ["open"], CancellationToken.None));

        error.Message.ShouldContain("page 2");
        error.Message.ShouldContain("on another server");
        var request = handler.Requests.ShouldHaveSingleItem();
        request.RequestUri!.GetLeftPart(UriPartial.Authority).ShouldBe("https://github.test");
        request.Headers.Authorization!.Parameter.ShouldBe("token-for-github-test");
    }

    /// <summary>CARD-2882: a new issue between two requests moves the last one of a page to the next page. The readers of the
    /// list key it by issue, so a second copy would fail the whole board.</summary>
    [Test]
    public async Task GitHubIssuesTracker_lists_an_issue_once_when_it_moves_to_the_next_page()
    {
        var handler = new PagedIssueHandler(page => page == 1
            ? Page(Issues(1, 3), next: 2)
            : Page(Issues(3, 3), next: null));
        var tracker = new GitHubIssuesTracker(new HttpClient(handler));

        var issues = await tracker.FetchByStatesAsync(GitHubConfig(), ["open"], CancellationToken.None);

        issues.Select(issue => issue.ExternalKey).ShouldBe(["#1", "#2", "#3", "#4", "#5"]);
    }

    private static IssueTrackerConfig GitHubConfig() => NewConfig(TrackerKind.GitHubIssues) with
    {
        BaseUrl = "https://github.test/api/v3",
        Repository = "acme/app",
        ActiveStates = ["open"],
    };

    private static string Issues(int start, int count) => Rows(start, count, _ => false);

    private static string Rows(int start, int count, Func<int, bool> pullRequest)
    {
        var rows = new StringBuilder("[");
        for (var number = start; number < start + count; number++)
        {
            if (number > start)
                rows.Append(',');
            rows.Append("{\"number\":").Append(number)
                .Append(",\"title\":\"Issue ").Append(number)
                .Append("\",\"state\":\"open\",\"labels\":[]");
            if (pullRequest(number))
                rows.Append(",\"pull_request\":{}");
            rows.Append('}');
        }

        return rows.Append(']').ToString();
    }

    private static HttpResponseMessage Page(string json, int? next)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = Json(json) };
        if (next is int page)
        {
            response.Headers.TryAddWithoutValidation(
                "Link",
                $"<https://github.test/api/v3/repos/acme/app/issues?state=open&per_page=100&page={page}>; rel=\"next\"");
        }

        return response;
    }

    private static HttpResponseMessage FailedPage(string failure)
    {
        if (failure == "timeout")
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.");

        var status = (HttpStatusCode)int.Parse(failure);
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(failure == "403" ? "API rate limit exceeded" : "{}"),
        };
        if (failure == "403")
            response.Headers.TryAddWithoutValidation("x-ratelimit-remaining", "0");
        return response;
    }

    private sealed class PagedIssueHandler(Func<int, HttpResponseMessage> page) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var raw = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["page"];
            var number = int.TryParse(raw, out var parsed) && parsed > 0 ? parsed : 1;
            return Task.FromResult(page(number));
        }
    }

    private static IssueTrackerConfig NewConfig(TrackerKind kind) =>
        new(
            kind,
            BaseUrl: "https://tracker.test",
            ProjectKey: null,
            Repository: null,
            ActiveStates: [],
            ApiKeyEnv: null,
            Jql: null,
            Options: new Dictionary<string, string>());

    private static StringContent Json(string json) =>
        new(json, Encoding.UTF8, "application/json");

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_handler(request));
        }
    }

    private sealed class FakeIssueTracker : IIssueTracker
    {
        private readonly IReadOnlyList<TrackedIssue> _issues =
        [
            new(
                "A",
                "A",
                "Issue A",
                string.Empty,
                "open",
                0,
                [],
                [],
                string.Empty,
                "{}")
        ];

        public TrackerKind Kind => TrackerKind.GitHubIssues;

        public int FetchByIdsCalls { get; private set; }

        public Task<IReadOnlyList<TrackedIssue>> FetchCandidatesAsync(
            IssueTrackerConfig config,
            CancellationToken ct) =>
            Task.FromResult(_issues);

        public Task<IReadOnlyList<TrackedIssue>> FetchByStatesAsync(
            IssueTrackerConfig config,
            IReadOnlyList<string> states,
            CancellationToken ct) =>
            Task.FromResult(_issues);

        public Task<IReadOnlyList<TrackedIssue>> FetchByIdsAsync(
            IssueTrackerConfig config,
            IReadOnlyList<string> externalIds,
            CancellationToken ct)
        {
            FetchByIdsCalls++;
            return Task.FromResult(_issues);
        }
    }
}
