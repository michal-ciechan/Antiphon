using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Settings;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GH-62 save guards on <c>POST /api/review-workflows/revisions</c>: the operator allow-list
/// <c>Review:WorkflowEditors</c> for instance-wide saves (D-5), and the save concurrency token
/// (<c>baseRevisionId</c>, 409 <c>workflow_save_conflict</c> unless <c>force</c>), plus the
/// GH-179 <c>lockNodes</c> guard for repository saves. Sign-in is off, so
/// every viewer has instance-wide access and the <c>X-Review-Viewer</c> header picks the login.
/// </summary>
[Category("Integration")]
[NotInParallel("review-workflow-save-guard")]
[ParallelLimiter<ProcessSpawnLimit>]
[ClassDataSource<ReviewWorkflowSaveGuardApiTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ReviewWorkflowSaveGuardApiTests(ReviewWorkflowSaveGuardApiTests.Factory factory)
{
    private const string RepositoryKey = "https://github.example/api/v3/|6299";

    [Test]
    public async Task C62_instance_save_refuses_a_login_off_the_allow_list_and_admits_a_listed_one(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var graph = await ReviewWorkflowScopedSaveApiTests.DraftAsync(client, "allow-list", ct);

        using var refused = await PostAsync(client, "mallory", new { scope = "Instance", name = "pr-review", note = "off list", graph }, ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden, await refused.Content.ReadAsStringAsync(ct));
        (await refused.Content.ReadAsStringAsync(ct)).ShouldContain("review_workflow_editor_not_allowed");
        (await MeAsync(client, "mallory", ct)).GetProperty("maySaveInstanceWorkflow").GetBoolean().ShouldBeFalse();

        // The repository scope keeps its own grant rule: the allow-list does not apply there.
        using var repository = await PostAsync(client, "mallory",
            new { scope = "Repository", repositoryKey = RepositoryKey, name = "pr-review", note = "repo", graph }, ct);
        repository.StatusCode.ShouldBe(HttpStatusCode.Created, await repository.Content.ReadAsStringAsync(ct));

        // Listed logins match case-insensitively.
        using var admitted = await PostAsync(client, "OPS", new { scope = "Instance", name = "pr-review", note = "listed", graph }, ct);
        admitted.StatusCode.ShouldBe(HttpStatusCode.Created, await admitted.Content.ReadAsStringAsync(ct));
        (await MeAsync(client, "ops", ct)).GetProperty("maySaveInstanceWorkflow").GetBoolean().ShouldBeTrue();
    }

    [Test]
    public async Task C62_an_empty_allow_list_keeps_instance_saves_open_to_every_instance_viewer(CancellationToken ct)
    {
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var configured = settings.WorkflowEditors.ToList();
        settings.WorkflowEditors.Clear();
        try
        {
            using var client = factory.CreateClient();
            var graph = await ReviewWorkflowScopedSaveApiTests.DraftAsync(client, "empty list", ct);
            using var saved = await PostAsync(client, "mallory", new { scope = "Instance", name = "pr-review", note = "no list", graph }, ct);
            saved.StatusCode.ShouldBe(HttpStatusCode.Created, await saved.Content.ReadAsStringAsync(ct));
            (await MeAsync(client, "mallory", ct)).GetProperty("maySaveInstanceWorkflow").GetBoolean().ShouldBeTrue();
        }
        finally
        {
            settings.WorkflowEditors.AddRange(configured);
        }
    }

    [Test]
    public async Task C62_save_from_a_stale_base_is_refused_409_unless_forced(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var key = "https://github.example/api/v3/|6298";
        var graph = await ReviewWorkflowScopedSaveApiTests.DraftAsync(client, "concurrency", ct);
        object Body(string note, Guid? baseRevisionId, bool force = false) =>
            new { scope = "Repository", repositoryKey = key, name = "pr-review", note, graph, baseRevisionId, force };

        // Two authors both started from an empty scope: the first wins, the second conflicts.
        var first = await CreatedAsync(client, Body("first", Guid.Empty), ct);
        using (var stale = await PostAsync(client, "ops", Body("second from empty", Guid.Empty), ct))
        {
            stale.StatusCode.ShouldBe(HttpStatusCode.Conflict, await stale.Content.ReadAsStringAsync(ct));
            (await stale.Content.ReadAsStringAsync(ct)).ShouldContain("workflow_save_conflict");
        }
        (await ListTotalAsync(client, key, ct)).ShouldBe(1, "a conflicting save stores nothing");

        // From the newest revision it saves; from the now-stale one it conflicts unless forced.
        await CreatedAsync(client, Body("from first", first), ct);
        using (var stale = await PostAsync(client, "ops", Body("again from first", first), ct))
            stale.StatusCode.ShouldBe(HttpStatusCode.Conflict, await stale.Content.ReadAsStringAsync(ct));
        await CreatedAsync(client, Body("forced", first, force: true), ct);

        // No base: the legacy save without a check.
        await CreatedAsync(client, new { scope = "Repository", repositoryKey = key, name = "pr-review", note = "legacy", graph }, ct);
        (await ListTotalAsync(client, key, ct)).ShouldBe(4);
    }

    [Test]
    public async Task C2333_repository_save_refuses_a_changed_locked_gate(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        const string key = "https://github.example/api/v3/|6297";
        var graph = await ReviewWorkflowScopedSaveApiTests.DraftAsync(client, "unlocked intake edit", ct);
        var gateParams = graph["nodes"]!.AsArray().Single(node => node!["id"]!.GetValue<string>() == "merge-gate")!["params"]!;
        gateParams["optional"]!.GetValue<bool>().ShouldBeTrue();

        var first = await CreatedAsync(client,
            new { scope = "Repository", repositoryKey = key, name = "pr-review", note = "unchanged locked gate", graph }, ct);

        gateParams["optional"] = false;
        using var refused = await PostAsync(client, "ops",
            new { scope = "Repository", repositoryKey = key, name = "pr-review", note = "changed locked gate", graph, baseRevisionId = first }, ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync(ct));
        (refused.Content.Headers.ContentType?.MediaType).ShouldBe("application/problem+json");
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(ct);
        problem.GetProperty("code").GetString().ShouldBe("review_guard_rejected");
        var detail = problem.GetProperty("detail").GetString().ShouldNotBeNull();
        detail.ShouldContain("changes node 'merge-gate'");
        detail.ShouldContain("locked by instance (lockNodes merge-gate)");
        (await ListTotalAsync(client, key, ct)).ShouldBe(1, "a rejected save stores no revision");
    }

    private static async Task<Guid> CreatedAsync(HttpClient client, object body, CancellationToken ct)
    {
        using var response = await PostAsync(client, "ops", body, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string login, object body, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/review-workflows/revisions") { Content = JsonContent.Create(body) };
        request.Headers.Add("X-Review-Viewer", login);
        return client.SendAsync(request, ct);
    }

    private static async Task<JsonElement> MeAsync(HttpClient client, string login, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/review-me");
        request.Headers.Add("X-Review-Viewer", login);
        using var response = await client.SendAsync(request, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private static async Task<int> ListTotalAsync(HttpClient client, string key, CancellationToken ct) =>
        (await client.GetFromJsonAsync<JsonElement>(
            $"/api/review-workflows/revisions?scope=Repository&repositoryKey={Uri.EscapeDataString(key)}", ct)).GetProperty("total").GetInt32();

    public sealed class Factory : AntiphonWebAppFactory
    {
        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.PostConfigure<ReviewExecutorSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewPollingSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewSettings>(options =>
            {
                options.AllowViewerHeader = true;
                options.DefaultViewerLogin = "ops";
            });
            // Bind the allow-list and node lock the same way as the Review appsettings section.
            var review = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WorkflowEditors:0"] = "ops",
                ["Layers:Guards:LockNodes:0"] = "merge-gate",
            }).Build();
            services.AddSingleton<IConfigureOptions<ReviewSettings>>(new ConfigureFromConfigurationOptions<ReviewSettings>(review));
        }
    }
}
