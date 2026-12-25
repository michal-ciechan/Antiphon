using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub thread resolution over GraphQL (design 8.2) against a fake handler: no network.</summary>
[Category("Unit")]
public class GitHubThreadResolutionTests
{
    /// <summary>Writes need the repository identity captured at intake (GH-56 D-3), so the PR is addressed by id.</summary>
    private static readonly CodeHostTarget Target = new("ghe", ReviewHost.GitHub, "acme/widgets", 42,
        Repository: new CodeHostRepositoryIdentity(new Uri("https://ghe.example/api/v3/"), 501));

    private const string PullRequestNode = """{ "number": 42, "node_id": "PR_kwDO42" }""";

    [Test]
    public async Task A_posted_review_records_each_thread_id_and_resolving_it_is_one_mutation()
    {
        var handler = new GraphQlHandler(request => (request.Method.Method, request.RequestUri!.PathAndQuery) switch
        {
            ("POST", "/api/v3/repositories/501/pulls/42/reviews") => Json("""{ "id": 900, "html_url": "https://ghe.example/acme/widgets/pull/42#review-900" }"""),
            ("GET", "/api/v3/repositories/501/pulls/42") => Json(PullRequestNode),
            ("GET", "/api/v3/repositories/501/pulls/42/reviews/900/comments?per_page=100") =>
                // GitHub's per-review listing: line null (position only) and the body stored with CRLF.
                Json("""[ { "id": 5001, "path": "src/Lease.cs", "line": null, "original_line": null, "position": 1, "body": "F1\r\nThe release runs early.", "html_url": "https://ghe.example/acme/widgets/pull/42#discussion_r5001" } ]"""),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        }, graphQl => graphQl.Query.Contains("reviewThreads")
            ? Threads(("PRRT_other", 4000), ("PRRT_lease", 5001))
            : Json("""{ "data": { "resolveReviewThread": { "thread": { "id": "PRRT_lease", "isResolved": true } } } }"""));
        var host = Host(handler);
        host.Capabilities.CanResolveThreads.ShouldBeTrue();

        var posted = await host.PostReviewAsync(Target, new CodeHostReview(new string('b', 40), "summary",
            [new CodeHostReviewComment("src/Lease.cs", 13, "F1\nThe release runs early.")]), CancellationToken.None);
        var comment = posted.Comments.ShouldHaveSingleItem();
        (comment.CommentId, comment.ThreadId).ShouldBe(("5001", "PRRT_lease"));

        await host.ResolveThreadAsync(Target, comment.ThreadId!, CancellationToken.None);

        var calls = handler.GraphQl;
        calls.Count.ShouldBe(2, "one thread listing at publish, then the mutation alone");
        calls.ShouldAllBe(c => c.Uri == "https://ghe.example/api/graphql" && c.Authorization == "Bearer tok-ghe");
        var listing = calls[0];
        listing.Variables.GetProperty("id").GetString().ShouldBe("PR_kwDO42", "a bound PR's threads are listed by its node id, not its slug");
        calls[1].Query.ShouldContain("resolveReviewThread");
        calls[1].Variables.GetProperty("threadId").GetString().ShouldBe("PRRT_lease");
    }

    [Test]
    public async Task A_comment_id_is_mapped_to_its_thread_across_pages_and_graphql_errors_map_to_failure_kinds()
    {
        var pages = 0;
        var handler = new GraphQlHandler(request => request.RequestUri!.PathAndQuery == "/api/v3/repositories/501/pulls/42"
            ? Json(PullRequestNode)
            : throw new InvalidOperationException($"Unexpected REST call {request.RequestUri}"), graphQl =>
        {
            if (graphQl.Query.Contains("resolveReviewThread"))
            {
                return graphQl.Variables.GetProperty("threadId").GetString() == "PRRT_two"
                    ? Json("""{ "data": { "resolveReviewThread": { "thread": { "id": "PRRT_two", "isResolved": true } } } }""")
                    : Json("""{ "data": { "resolveReviewThread": null }, "errors": [ { "type": "FORBIDDEN", "message": "Resource not accessible by personal access token" } ] }""");
            }

            pages++;
            return graphQl.Variables.GetProperty("after").ValueKind == JsonValueKind.Null
                ? Threads(next: "cursor-1", ("PRRT_one", 7001))
                : Threads(("PRRT_two", 7002));
        });
        var host = Host(handler);

        await host.ResolveThreadAsync(Target, "7002", CancellationToken.None);
        pages.ShouldBe(2, "the second page holds the thread");
        handler.GraphQl[1].Variables.GetProperty("after").GetString().ShouldBe("cursor-1");
        handler.GraphQl.Last().Variables.GetProperty("threadId").GetString().ShouldBe("PRRT_two");

        var refused = await Should.ThrowAsync<CodeHostException>(() => host.ResolveThreadAsync(Target, "PRRT_denied", CancellationToken.None));
        refused.Kind.ShouldBe(CodeHostFailureKind.Rejected);
        refused.Message.ShouldContain("Resource not accessible");
        refused.Message.ShouldNotContain("tok-ghe");

        (await Should.ThrowAsync<CodeHostException>(() => host.ResolveThreadAsync(Target, "9999", CancellationToken.None)))
            .Kind.ShouldBe(CodeHostFailureKind.NotFound);
    }

    [Test]
    [Arguments(null, "https://api.github.com/graphql")]
    [Arguments("https://ghe.example.com/api/v3/", "https://ghe.example.com/api/graphql")]
    [Arguments("https://proxy.example/github", "https://proxy.example/github/graphql")]
    public async Task The_graphql_endpoint_follows_the_rest_root(string? baseUrl, string expected)
    {
        GitHubCodeHost.GraphQlEndpoint(new ReviewCodeHost { BaseUrl = baseUrl }).ToString().ShouldBe(expected);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Update_branch_rebases_over_graphql_so_no_merge_commit_lands_on_the_branch()
    {
        var head = new string('b', 40);
        var rebased = new string('e', 40);
        var handler = new GraphQlHandler(request => (request.Method.Method, request.RequestUri!.PathAndQuery) switch
        {
            ("GET", "/api/v3/repositories/501/pulls/42") => Json(PullRequestNode),
            var other => throw new InvalidOperationException($"Unexpected request {other}: REST update-branch can only merge"),
        }, _ => Json($$"""{ "data": { "updatePullRequestBranch": { "pullRequest": { "headRefOid": "{{rebased}}" } } } }"""));

        var update = await Host(handler).UpdateBranchAsync(Target, head, CancellationToken.None);

        (update.Updated, update.NewHeadSha).ShouldBe((true, rebased));
        var call = handler.GraphQl.ShouldHaveSingleItem();
        call.Query.ShouldContain("updatePullRequestBranch");
        call.Variables.GetProperty("id").GetString().ShouldBe("PR_kwDO42");
        call.Variables.GetProperty("head").GetString().ShouldBe(head);
        call.Variables.GetProperty("method").GetString().ShouldBe("REBASE");
    }

    /// <summary>Live, GitHub answered the rebase mutation with the old head; the adapter waits for the new one.</summary>
    [Test]
    public async Task Update_branch_waits_for_the_rebased_head_when_github_answers_before_the_rebase_lands()
    {
        var head = new string('b', 40);
        var rebased = new string('e', 40);
        var reads = 0;
        var handler = new GraphQlHandler(request => (request.Method.Method, request.RequestUri!.PathAndQuery) switch
        {
            ("GET", "/api/v3/repositories/501/pulls/42") => Interlocked.Increment(ref reads) == 1
                ? Json($$"""{ "number": 42, "node_id": "PR_kwDO42", "head": { "sha": "{{head}}" } }""")
                : Json($$"""{ "number": 42, "node_id": "PR_kwDO42", "head": { "sha": "{{rebased}}" } }"""),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        }, _ => Json($$"""{ "data": { "updatePullRequestBranch": { "pullRequest": { "headRefOid": "{{head}}" } } } }"""));

        var update = await Host(handler).UpdateBranchAsync(Target, head, CancellationToken.None);

        update.NewHeadSha.ShouldBe(rebased, "the run accepts the rebased head as base-only only when it is reported");
        reads.ShouldBe(2, "one read for the node id, one after the mutation");
    }

    private static GitHubCodeHost Host(HttpMessageHandler handler)
    {
        var settings = new ReviewCodeHostSettings();
        settings.Hosts["ghe"] = new ReviewCodeHost { Kind = ReviewHost.GitHub, BaseUrl = "https://ghe.example/api/v3/", Token = "tok-ghe" };
        return new GitHubCodeHost(new HttpClient(handler), Options.Create(settings), new CodeHostResponseCache());
    }

    private static HttpResponseMessage Threads(params (string Id, long CommentId)[] threads) => Threads(null, threads);

    private static HttpResponseMessage Threads(string? next, params (string Id, long CommentId)[] threads)
    {
        var nodes = string.Join(",", threads.Select(t =>
            $$"""{ "id": "{{t.Id}}", "isResolved": false, "comments": { "nodes": [ { "databaseId": {{t.CommentId}} } ] } }"""));
        var pageInfo = next is null ? """{ "hasNextPage": false, "endCursor": null }""" : $$"""{ "hasNextPage": true, "endCursor": "{{next}}" }""";
        return Json($$"""{ "data": { "node": { "reviewThreads": { "pageInfo": {{pageInfo}}, "nodes": [ {{nodes}} ] } } } }""");
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed record GraphQlCall(string Uri, string? Authorization, string Query, JsonElement Variables);

    /// <summary>REST requests go to <c>rest</c>; POSTs to <c>/api/graphql</c> are recorded with their query and variables.</summary>
    private sealed class GraphQlHandler(Func<HttpRequestMessage, HttpResponseMessage> rest, Func<GraphQlCall, HttpResponseMessage> graphQl)
        : HttpMessageHandler
    {
        public List<GraphQlCall> GraphQl { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response;
            if (request.RequestUri!.AbsolutePath != "/api/graphql")
            {
                response = rest(request);
            }
            else
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var call = new GraphQlCall(request.RequestUri.ToString(), request.Headers.Authorization?.ToString(),
                    body.RootElement.GetProperty("query").GetString()!, body.RootElement.GetProperty("variables").Clone());
                GraphQl.Add(call);
                response = graphQl(call);
            }

            // A repository-bound request checks that the answer came from the URI it asked.
            response.RequestMessage ??= request;
            return response;
        }
    }
}
