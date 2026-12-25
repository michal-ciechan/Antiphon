using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Stats;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #335: reading reactions on inline review comments from GitHub, against a fake handler: no network.</summary>
[Category("Unit")]
public class GitHubReactionsTests
{
    private static readonly CodeHostTarget Target = new("ghe", ReviewHost.GitHub, "acme/widgets", 42,
        Repository: new CodeHostRepositoryIdentity(new Uri("https://ghe.example/api/v3/"), 501));

    [Test]
    public async Task The_thread_listing_carries_the_opening_comments_reaction_count_and_only_that_one()
    {
        var queries = new List<string>();
        var host = Host(new Handler((request, content) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/graphql")
            {
                using var body = JsonDocument.Parse(content!);
                queries.Add(body.RootElement.GetProperty("query").GetString()!);
                return Json("""
                    { "data": { "node": { "reviewThreads": { "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [
                      { "id": "PRRT_1", "isResolved": false, "isOutdated": false, "path": "src/Lease.cs", "line": 13,
                        "comments": { "nodes": [
                          { "databaseId": 5001, "body": "F1", "createdAt": "2026-12-17T10:00:00Z", "author": { "login": "antiphon-bot" } },
                          { "databaseId": 5002, "body": "fixed", "createdAt": "2026-12-17T10:05:00Z", "author": { "login": "dana" } } ] },
                        "opening": { "nodes": [ { "reactions": { "totalCount": 3 } } ] } },
                      { "id": "PRRT_2", "isResolved": false, "isOutdated": false, "path": "src/Other.cs", "line": 4,
                        "comments": { "nodes": [ { "databaseId": 6001, "body": "F2", "createdAt": "2026-12-17T10:00:00Z", "author": { "login": "antiphon-bot" } } ] } }
                    ] } } } }
                    """);
            }

            return request.RequestUri.PathAndQuery == "/api/v3/repositories/501/pulls/42"
                ? Json("""{ "number": 42, "node_id": "PR_kwDO42" }""")
                : throw new InvalidOperationException($"Unexpected request {request.RequestUri}");
        }));

        var threads = await host.ListReviewThreadsAsync(Target, CancellationToken.None);

        threads[0].Comments.Select(c => c.Reactions).ShouldBe([(int?)3, null], "the count is read for the opening comment only");
        threads[1].Comments[0].Reactions.ShouldBeNull("a thread without the count is not read as zero");
        queries.ShouldHaveSingleItem().ShouldContain("opening: comments(first: 1) { nodes { reactions { totalCount } } }");
    }

    [Test]
    public async Task A_comments_reactions_are_read_from_every_page_with_who_and_when()
    {
        var paths = new List<string>();
        var host = Host(new Handler((request, _) =>
        {
            paths.Add(request.RequestUri!.PathAndQuery);
            var page = request.RequestUri.Query.Contains("page=2") ? 2 : 1;
            var entries = page == 1
                ? Enumerable.Range(0, 100).Select(i => $$"""{ "content": "+1", "created_at": "2026-12-17T10:00:00Z", "user": { "login": "user{{i}}" } }""")
                : ["""{ "content": "confused", "created_at": "2026-12-17T11:00:00Z", "user": { "login": "dana" } }""", """{ "content": "heart", "user": null }"""];
            return Json("[" + string.Join(",", entries) + "]");
        }));

        var reactions = await host.ListReviewCommentReactionsAsync(Target, "5001", CancellationToken.None);

        reactions.Count.ShouldBe(101, "a full page asks for the next; an entry without a user is skipped");
        reactions[^1].ShouldBe(new CodeHostReaction("dana", "confused", new DateTime(2026, 12, 17, 11, 0, 0, DateTimeKind.Utc)));
        paths.ShouldBe([
            "/api/v3/repositories/501/pulls/comments/5001/reactions?per_page=100&page=1",
            "/api/v3/repositories/501/pulls/comments/5001/reactions?per_page=100&page=2",
        ]);
    }

    [Test]
    public async Task C2598_the_reactions_read_is_metered_under_its_own_route()
    {
        var stats = new CodeHostCallStats();
        var host = new GitHubCodeHost(new HttpClient(new Handler((_, _) =>
                Json("""[ { "content": "+1", "created_at": "2026-12-17T10:00:00Z", "user": { "login": "dana" } } ]"""))),
            Options.Create(Settings()), new CodeHostResponseCache(), callStats: stats);

        (await host.ListReviewCommentReactionsAsync(Target, "5001", CancellationToken.None)).ShouldHaveSingleItem();

        var report = stats.Read(null, null, null);
        report.ByEndpoint.ShouldHaveSingleItem().Key.ShouldBe("GET /repositories/{id}/pulls/comments/{comment}/reactions",
            "the reactions read has its own route, not /other, and no comment id in the label");
        var call = report.Recent.ShouldHaveSingleItem();
        (call.Caller, call.Status).ShouldBe(("other", "200"));
    }

    private static GitHubCodeHost Host(HttpMessageHandler handler)
    {
        return new GitHubCodeHost(new HttpClient(handler), Options.Create(Settings()), new CodeHostResponseCache());
    }

    private static ReviewCodeHostSettings Settings()
    {
        var settings = new ReviewCodeHostSettings();
        settings.Hosts["ghe"] = new ReviewCodeHost { Kind = ReviewHost.GitHub, BaseUrl = "https://ghe.example/api/v3/", Token = "tok-ghe" };
        return settings;
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>Answers each request from <c>respond</c>, given the request and its body.</summary>
    private sealed class Handler(Func<HttpRequestMessage, string?, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var response = respond(request, content);
            response.RequestMessage ??= request;
            return response;
        }
    }
}
