using System.IO.Abstractions.TestingHelpers;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// GitHub #239: the scripts' after-merge reports (the nightly and rc lanes' test runs, the deploy commands' deployments): the body,
/// the operator token header and ANTIPHON_API, the off switch, a missing token or SHA, and a failed post never throwing. In process
/// with a fake HTTP and file system: nothing is sent anywhere.
/// </summary>
[Category("Unit")]
public sealed class AfterMergeReportTests
{
    private const string TokenPath = @"C:\op\operator-token";
    private static readonly string Sha = new('d', 40);

    private static Func<string, string?> Variables(params (string Name, string Value)[] values) =>
        name => values.FirstOrDefault(v => v.Name == name).Value;

    [Test]
    public void A_test_run_posts_to_the_api_with_the_operator_token()
    {
        var files = new MockFileSystem(new Dictionary<string, MockFileData> { [TokenPath] = new("secret-token\n") });
        var sent = new List<(string Method, string Uri, IReadOnlyDictionary<string, string> Headers, string Body)>();
        NightlyReportHttp http = (m, u, h, b) =>
        {
            sent.Add((m, u, h, b));
            return new NightlyReportHttpResponse(200, "{}");
        };
        var variables = Variables(("ANTIPHON_OPERATOR_TOKEN_FILE", TokenPath), ("ANTIPHON_API", "http://api.test/"));

        var body = AfterMergeReport.TestRun(AfterMergeReport.Repo(variables!), "rc", Sha, true, "cand-7", "run-1", "exit 0");
        AfterMergeReport.Post(http, files, variables!, AfterMergeReport.TestRunsRoute, body).ShouldBe("after-merge report: POST /api/test-runs ok");

        var (method, uri, headers, json) = sent.ShouldHaveSingleItem();
        (method, uri).ShouldBe(("POST", "http://api.test/api/test-runs"));
        headers[OperatorApi.OperatorTokenHeader].ShouldBe("secret-token");
        var posted = JsonNode.Parse(json)!.AsObject();
        ((string?)posted["repo"], (string?)posted["name"], (string?)posted["sha"], (string?)posted["status"], (string?)posted["release"],
            (string?)posted["source"], (string?)posted["externalId"]).ShouldBe((AfterMergeReport.DefaultRepo, "rc", Sha, "passed", "cand-7", "nightly", "run-1"));
    }

    [Test]
    public void A_deployment_names_its_environment_and_outcome()
    {
        var body = AfterMergeReport.Deployment("acme/widgets", "server2", Sha, false, null, null, "op", "failed");
        ((string?)body["environment"], (string?)body["status"], (string?)body["startedBy"], body["release"]).ShouldBe(("server2", "failed", "op", null));
        AfterMergeReport.Repo(Variables(("ANTIPHON_AFTER_MERGE_REPO", " acme/widgets "))!).ShouldBe("acme/widgets");
        AfterMergeReport.TokenPath(Variables(("LOCALAPPDATA", "local"))!).ShouldBe(Path.Combine("local", "Antiphon", "operator-token"));
    }

    [Test]
    public void A_report_is_off_skipped_or_failed_without_throwing()
    {
        var calls = 0;
        NightlyReportHttp http = (_, _, _, _) =>
        {
            calls++;
            throw new HttpRequestException("connection refused");
        };
        var body = AfterMergeReport.TestRun("acme/widgets", "nightly", Sha, false, null, null, null);
        var files = new MockFileSystem(new Dictionary<string, MockFileData> { [TokenPath] = new("t") });

        AfterMergeReport.Post(http, files, Variables(("ANTIPHON_AFTER_MERGE_REPORT", "0"))!, AfterMergeReport.TestRunsRoute, body)
            .ShouldBe("after-merge report: off (ANTIPHON_AFTER_MERGE_REPORT=0)");
        AfterMergeReport.Post(http, new MockFileSystem(), Variables(("ANTIPHON_OPERATOR_TOKEN_FILE", TokenPath))!, AfterMergeReport.TestRunsRoute, body)
            .ShouldStartWith("after-merge report skipped: Operator token file not found at");
        AfterMergeReport.Post(http, files, Variables(("ANTIPHON_OPERATOR_TOKEN_FILE", TokenPath))!, AfterMergeReport.TestRunsRoute,
            AfterMergeReport.TestRun("acme/widgets", "nightly", "", true, null, null, null)).ShouldBe("after-merge report skipped: no SHA");
        calls.ShouldBe(0);
        AfterMergeReport.Post(http, files, Variables(("ANTIPHON_OPERATOR_TOKEN_FILE", TokenPath))!, AfterMergeReport.TestRunsRoute, body)
            .ShouldBe("after-merge report: POST /api/test-runs failed: connection refused");
        calls.ShouldBe(1);
    }
}
