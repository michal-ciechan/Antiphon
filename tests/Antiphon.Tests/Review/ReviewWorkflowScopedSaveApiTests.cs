using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GH-62 S2 scoped save (server): a save validates on the server and stores a new immutable revision
/// at the instance or one repository identity; fresh intake pins the newest revision of the narrowest
/// scope (repository, then instance, then the embedded default); earlier runs keep their pin. Only
/// <see cref="Fresh_intake_resolves_repository_over_instance_over_embedded"/> saves at the instance
/// scope. The executor is off, so a created run stays Queued.
/// </summary>
[Category("Integration")]
[NotInParallel("review-workflow-save")]
[ParallelLimiter<ProcessSpawnLimit>]
[ClassDataSource<ReviewWorkflowScopedSaveApiTests.Factory>(Shared = SharedType.PerClass)]
public sealed partial class ReviewWorkflowScopedSaveApiTests(ReviewWorkflowScopedSaveApiTests.Factory factory)
{
    private static readonly Uri Issuer = new("https://github.example/api/v3/");

    private static readonly Dictionary<string, long> RepositoryIds = new(StringComparer.Ordinal)
    {
        ["acme/save-list"] = 6201, ["acme/save-pin"] = 6202, ["acme/save-repo"] = 6203, ["acme/save-other"] = 6204, ["acme/save-subject"] = 6205, ["acme/save-topology"] = 6206, ["acme/save-next"] = 6207,
    };

    private static string Key(string repo) => $"{Issuer.AbsoluteUri}|{RepositoryIds[repo]}";

    [Test]
    public async Task Save_creates_an_immutable_repository_revision_listed_first_and_an_invalid_draft_stores_nothing(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var key = Key("acme/save-list");
        var first = await SaveAsync(client, "Repository", key, "first edit", await DraftAsync(client, "first", ct), ct);
        var second = await SaveAsync(client, "Repository", key, "second edit", await DraftAsync(client, "second", ct), ct);
        second.GetProperty("id").GetGuid().ShouldNotBe(first.GetProperty("id").GetGuid());
        second.GetProperty("hash").GetString().ShouldNotBe(first.GetProperty("hash").GetString());
        second.GetProperty("authorLogin").GetString().ShouldBe("ops");
        second.GetProperty("scope").GetString().ShouldBe("Repository");

        var listed = await ListAsync(client, key, ct);
        listed.GetProperty("total").GetInt32().ShouldBe(2);
        var items = listed.GetProperty("items").EnumerateArray().ToList();
        items.Select(item => item.GetProperty("id").GetGuid())
            .ShouldBe([second.GetProperty("id").GetGuid(), first.GetProperty("id").GetGuid()], "newest first");
        items[0].GetProperty("note").GetString().ShouldBe("second edit");
        items[0].GetProperty("repositoryKey").GetString().ShouldBe(key);

        // The first revision was not edited by the second save.
        var stored = await client.GetFromJsonAsync<JsonElement>($"/api/review-workflows/revisions/{first.GetProperty("id")}", ct);
        stored.GetProperty("hash").GetString().ShouldBe(first.GetProperty("hash").GetString());
        stored.GetProperty("nodes")[0].GetProperty("description").GetString().ShouldBe("first");

        var invalid = await DraftAsync(client, "broken", ct);
        invalid["edges"]!.AsArray().Add(new JsonObject { ["from"] = invalid["nodes"]![0]!["id"]!.GetValue<string>(), ["to"] = "no-such-node" });
        using var refused = await PostSaveAsync(client, "Repository", key, "broken edit", invalid, ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, await refused.Content.ReadAsStringAsync(ct));
        var body = await refused.Content.ReadFromJsonAsync<JsonElement>(ct);
        body.GetProperty("validation").GetProperty("valid").GetBoolean().ShouldBeFalse();
        body.GetProperty("validation").GetProperty("diagnostics").EnumerateArray()
            .ShouldContain(diagnostic => diagnostic.GetProperty("severity").GetString() == "Error");
        (await ListAsync(client, key, ct)).GetProperty("total").GetInt32().ShouldBe(2, "a refused save stores nothing");
    }

    [Test]
    public async Task A_run_created_after_the_save_pins_it_and_an_earlier_run_keeps_its_pin(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var before = await IntakeAsync(client, "acme/save-pin", 262010, ct);
        var earlierPin = Pin(before);

        var saved = await SaveAsync(client, "Repository", Key("acme/save-pin"), "pin me", await DraftAsync(client, "pinned", ct), ct);
        var after = await IntakeAsync(client, "acme/save-pin", 262011, ct);
        Pin(after).ShouldBe(saved.GetProperty("id").GetGuid());

        var reread = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{before.GetProperty("id")}", ct);
        Pin(reread).ShouldBe(earlierPin, "a save never moves an existing run's pin");
        earlierPin.ShouldNotBe(saved.GetProperty("id").GetGuid());
    }

    [Test]
    public async Task Fresh_intake_resolves_repository_over_instance_over_embedded(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var embedded = (await client.GetFromJsonAsync<JsonElement>("/api/review-workflows/default", ct)).GetProperty("hash").GetString();
        var unsaved = await IntakeAsync(client, "acme/save-repo", 262020, ct);
        var unsavedGraph = await client.GetFromJsonAsync<JsonElement>($"/api/review-workflows/revisions/{Pin(unsaved)}", ct);
        unsavedGraph.GetProperty("hash").GetString().ShouldBe(embedded, "with nothing saved intake pins the embedded default");

        var instance = await SaveAsync(client, "Instance", null, "instance edit", await DraftAsync(client, "instance", ct), ct);
        Pin(await IntakeAsync(client, "acme/save-repo", 262021, ct)).ShouldBe(instance.GetProperty("id").GetGuid());

        var repository = await SaveAsync(client, "Repository", Key("acme/save-repo"), "repo edit", await DraftAsync(client, "repo", ct), ct);
        Pin(await IntakeAsync(client, "acme/save-repo", 262022, ct)).ShouldBe(repository.GetProperty("id").GetGuid());
        Pin(await IntakeAsync(client, "acme/save-other", 262023, ct)).ShouldBe(instance.GetProperty("id").GetGuid(),
            "another repository still inherits the instance revision");
    }

    [Test]
    public async Task Run_subject_carries_the_repository_key_the_save_route_accepts_and_null_without_an_identity(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var run = await IntakeAsync(client, "acme/save-subject", 262030, ct);
        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{run.GetProperty("id")}", ct);
        var key = detail.GetProperty("subject").GetProperty("repositoryKey").GetString();
        key.ShouldBe(Key("acme/save-subject"));
        var saved = await SaveAsync(client, "Repository", key, "from the run subject", await DraftAsync(client, "subject", ct), ct);
        saved.GetProperty("repositoryKey").GetString().ShouldBe(key);

        // A subject captured without a repository identity (legacy) exposes null, never a guessed key.
        var legacy = await IntakeAsync(client, "acme/save-legacy", 262031, ct);
        var legacyDetail = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{legacy.GetProperty("id")}", ct);
        legacyDetail.GetProperty("subject").GetProperty("repositoryKey").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    /// <summary>
    /// GH-62 S3 (D-3): a save may add, remove and rewire nodes and edges when the server validator passes;
    /// only the entry stays fixed (one node runs Intake and its id is <c>intake</c>).
    /// </summary>
    [Test]
    public async Task C62S3_save_accepts_added_removed_and_rewired_nodes_and_refuses_a_moved_entry(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var key = Key("acme/save-topology");

        var graph = await DraftAsync(client, "topology", ct);
        var nodes = graph["nodes"]!.AsArray();
        var edges = graph["edges"]!.AsArray();
        // Insert a RecordBaseDrift step on publish -> route.
        nodes.Add(new JsonObject { ["id"] = "note-publish", ["kind"] = "Code", ["run"] = "RecordBaseDrift", ["description"] = "Notes the base after publishing." });
        edges.Single(e => Endpoint(e, "from") == "publish" && Endpoint(e, "to") == "route")!["to"] = "note-publish";
        edges.Add(new JsonObject { ["from"] = "note-publish", ["to"] = "route" });
        // Remove simple-change and regex-checks, then rewire conventions -> categorise.
        // CARD-2280: regex-checks sits between conventions and simple-change, so dropping only simple-change leaves it with no outgoing edge.
        foreach (var id in new[] { "simple-change", "regex-checks" })
        {
            nodes.Remove(nodes.Single(n => n!["id"]!.GetValue<string>() == id));
            foreach (var edge in edges.Where(e => Endpoint(e, "from") == id || Endpoint(e, "to") == id).ToList())
                edges.Remove(edge);
        }

        edges.Add(new JsonObject { ["from"] = "conventions", ["to"] = "categorise" });
        foreach (var section in graph["sections"]!.AsArray())
        {
            var members = section!["nodeIds"]!.AsArray();
            foreach (var id in new[] { "simple-change", "regex-checks" })
                if (members.FirstOrDefault(m => m!.GetValue<string>() == id) is { } member)
                    members.Remove(member);
        }

        var saved = await SaveAsync(client, "Repository", key, "topology edit", graph, ct);
        var stored = await client.GetFromJsonAsync<JsonElement>($"/api/review-workflows/revisions/{saved.GetProperty("id")}", ct);
        var ids = stored.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetString()).ToList();
        ids.ShouldContain("note-publish");
        ids.ShouldNotContain("simple-change");
        ids.ShouldNotContain("regex-checks");
        stored.GetProperty("edges").EnumerateArray()
            .ShouldContain(e => e.GetProperty("from").GetString() == "conventions" && e.GetProperty("to").GetString() == "categorise");

        // The entry renamed: refused with the entry rule, and nothing is stored.
        var moved = await DraftAsync(client, "moved entry", ct);
        moved["nodes"]!.AsArray().Single(n => n!["id"]!.GetValue<string>() == "intake")!["id"] = "start";
        foreach (var edge in moved["edges"]!.AsArray())
            foreach (var end in new[] { "from", "to" })
                if (Endpoint(edge, end) == "intake")
                    edge![end] = "start";
        foreach (var section in moved["sections"]!.AsArray())
        {
            var members = section!["nodeIds"]!.AsArray();
            if (members.FirstOrDefault(m => m!.GetValue<string>() == "intake") is { } member)
                members[members.IndexOf(member)] = "start";
        }

        using var refused = await PostSaveAsync(client, "Repository", key, "moved entry", moved, ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, await refused.Content.ReadAsStringAsync(ct));
        var body = await refused.Content.ReadFromJsonAsync<JsonElement>(ct);
        body.GetProperty("validation").GetProperty("diagnostics").EnumerateArray().Select(d => d.GetProperty("code").GetString())
            .ShouldContain("workflow_entry_fixed");
        (await ListAsync(client, key, ct)).GetProperty("total").GetInt32().ShouldBe(1, "a refused save stores nothing");

        static string? Endpoint(JsonNode? edge, string end) => edge![end]!.GetValue<string>();
    }

    private static Guid Pin(JsonElement run) => run.GetProperty("workflowRevisionId").GetGuid();

    /// <summary>The embedded default graph with the first node's description changed: same topology.</summary>
    internal static async Task<JsonNode> DraftAsync(HttpClient client, string description, CancellationToken ct)
    {
        var graph = JsonNode.Parse(await client.GetStringAsync("/api/review-workflows/default", ct))!;
        graph["nodes"]![0]!["description"] = description;
        return graph;
    }

    internal static Task<HttpResponseMessage> PostSaveAsync(
        HttpClient client, string scope, string? repositoryKey, string note, JsonNode graph, CancellationToken ct) =>
        client.PostAsJsonAsync("/api/review-workflows/revisions",
            new { scope, repositoryKey, name = "pr-review", note, graph }, ct);

    private static async Task<JsonElement> SaveAsync(
        HttpClient client, string scope, string? repositoryKey, string note, JsonNode graph, CancellationToken ct)
    {
        using var response = await PostSaveAsync(client, scope, repositoryKey, note, graph, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private static Task<JsonElement> ListAsync(HttpClient client, string key, CancellationToken ct) =>
        client.GetFromJsonAsync<JsonElement>($"/api/review-workflows/revisions?scope=Repository&repositoryKey={Uri.EscapeDataString(key)}", ct);

    private async Task<JsonElement> IntakeAsync(HttpClient client, string repo, int number, CancellationToken ct)
    {
        factory.Host.Open(number, "Scoped workflow", "author", new string('a', 40), new string('b', 40), [], "");
        using var response = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo, prNumber = number }, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        internal ScriptedCodeHost Host { get; } = new()
        {
            RepositoryIdentity = target => RepositoryIds.TryGetValue(target.Repo, out var id) ? new CodeHostRepositoryIdentity(Issuer, id) : null,
        };

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            services.PostConfigure<ReviewExecutorSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewPollingSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewSettings>(options =>
            {
                options.AllowViewerHeader = true;
                options.DefaultViewerLogin = "ops";
            });
        }
    }
}
