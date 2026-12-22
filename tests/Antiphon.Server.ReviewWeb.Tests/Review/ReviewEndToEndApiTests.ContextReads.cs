using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #274: a run's lookups come back per iteration and group in call order, with the grep pattern, the line range, whether the
    /// pack held the file, the other groups that made the same lookup, and the run's numbers; an unknown run is a 404.
    /// </summary>
    [Test]
    public async Task C274_a_runs_lookups_list_each_groups_calls_with_patterns_kinds_and_repeats_across_groups()
    {
        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "acme/widgets", CreatedAt = now },
            StartedAt = now, UpdatedAt = now,
        };
        const string grep = """{"type":"tool_use","id":"g","name":"Grep","input":{"pattern":"ReleaseAsync","glob":"*.cs"}}""";
        const string read = """{"type":"tool_use","id":"r","name":"Read","input":{"file_path":"src/Retry.cs","offset":10,"limit":20}}""";
        static string Turn(string id, params string[] calls) =>
            "{\"type\":\"assistant\",\"message\":{\"id\":\"" + id + "\",\"content\":[" + string.Join(',', calls) + "]}}";
        var known = new HashSet<string>(StringComparer.Ordinal) { "src/Lease.cs", "src/Retry.cs" };
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ReviewRuns.Add(run);
            db.ReviewContextLookups.AddRange(ReviewContextReadRecorder.Lookups(run.Id, 1, "acme/widgets", now,
                [("correctness", Turn("m1", read) + "\n" + Turn("m2", grep)), ("security", Turn("m1", grep))], known,
                inDiff: new HashSet<string>(StringComparer.Ordinal) { "src/Lease.cs" },
                changed: new HashSet<string>(StringComparer.Ordinal) { "src/Lease.cs" }, plan: null));
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        var body = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{run.Id}/context-reads");

        body.GetProperty("runId").GetGuid().ShouldBe(run.Id);
        var summary = body.GetProperty("summary");
        (summary.GetProperty("lookups").GetInt32(), summary.GetProperty("reads").GetInt32(), summary.GetProperty("unchangedReads").GetInt32(),
            summary.GetProperty("greps").GetInt32(), summary.GetProperty("repeated").GetInt32()).ShouldBe((3, 1, 1, 2, 1));
        var iteration = body.GetProperty("iterations").EnumerateArray().ShouldHaveSingleItem();
        iteration.GetProperty("iteration").GetInt32().ShouldBe(1);
        var groups = iteration.GetProperty("groups").EnumerateArray().ToList();
        groups.Select(g => g.GetProperty("group").GetString()).ShouldBe(["correctness", "security"]);
        var items = groups[0].GetProperty("items").EnumerateArray().ToList();
        groups[0].GetProperty("turns").GetInt32().ShouldBe(2);
        items[0].GetProperty("tool").GetString().ShouldBe("read");
        items[0].GetProperty("path").GetString().ShouldBe("src/Retry.cs");
        (items[0].GetProperty("lineStart").GetInt32(), items[0].GetProperty("lineEnd").GetInt32()).ShouldBe((10, 29));
        items[0].GetProperty("kind").GetString().ShouldBe("unchanged");
        items[0].GetProperty("outsidePack").GetBoolean().ShouldBeTrue();
        items[1].GetProperty("turn").GetInt32().ShouldBe(2);
        items[1].GetProperty("pattern").GetString().ShouldBe("ReleaseAsync");
        items[1].GetProperty("glob").GetString().ShouldBe("*.cs");
        items[1].GetProperty("alsoBy").EnumerateArray().Select(g => g.GetString()).ShouldBe(["security"]);
        var repeat = iteration.GetProperty("repeats").EnumerateArray().ShouldHaveSingleItem();
        repeat.GetProperty("pattern").GetString().ShouldBe("ReleaseAsync");
        repeat.GetProperty("groups").EnumerateArray().Select(g => g.GetString()).ShouldBe(["correctness", "security"]);

        using var missing = await client.GetAsync($"/api/review-runs/{Guid.NewGuid()}/context-reads");
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// GitHub #274: a repository's context map ranks a file two pull requests opened outside their packs above one a single pull request
    /// opened, keeps a held file a reviewer opened as held and used, lists search patterns, and takes a pin and its removal.
    /// </summary>
    [Test]
    public async Task C274_the_repository_context_map_ranks_by_pull_requests_and_takes_pins()
    {
        const string repo = "acme/map-widgets";
        var now = DateTime.UtcNow;
        ReviewRun Run(int pr) => new()
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = repo, PrNumber = pr, CreatedAt = now },
            StartedAt = now, UpdatedAt = now,
        };
        var first = Run(31);
        var second = Run(32);
        ReviewContextRead Read(ReviewRun run, string path, bool inPack) => new()
        {
            Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Repo = repo, GroupKey = "correctness", Path = path, Reads = 1, InPack = inPack, CreatedAt = now,
        };
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ReviewRuns.AddRange(first, second);
            db.ReviewContextReads.AddRange(Read(first, "src/Retry.cs", false), Read(second, "src/Retry.cs", false), Read(second, "src/Clock.cs", false),
                Read(first, "src/Lease.cs", true));
            db.ReviewContextLookups.Add(new ReviewContextLookup
            {
                Id = Guid.NewGuid(), RunId = first.Id, Iteration = 1, Repo = repo, GroupKey = "correctness", Turn = 1, Sequence = 1, Tool = "grep",
                Pattern = "ReleaseAsync", CreatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        var map = await client.GetFromJsonAsync<JsonElement>($"/api/review-context/map?repo={repo}&kind=file");
        map.GetProperty("repo").GetString().ShouldBe(repo);
        var files = map.GetProperty("items").EnumerateArray().ToList();
        files.Select(i => i.GetProperty("key").GetString()).ShouldBe(["src/Retry.cs", "src/Clock.cs", "src/Lease.cs"]);
        (files[0].GetProperty("pullRequests").GetInt32(), files[0].GetProperty("repoWide").GetBoolean()).ShouldBe((2, true));
        (files[2].GetProperty("heldAndUsed").GetBoolean(), files[2].GetProperty("heldShare").GetDouble()).ShouldBe((true, 1.0));
        files[0].GetProperty("evidence").EnumerateArray().Select(e => e.GetProperty("prNumber").GetInt32()).Order().ShouldBe([31, 32]);
        var patterns = await client.GetFromJsonAsync<JsonElement>($"/api/review-context/map?repo={repo}&kind=pattern");
        patterns.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("key").GetString()).ShouldBe(["ReleaseAsync"]);

        using var pinned = await client.PutAsJsonAsync("/api/review-context/map/pins", new { repo, kind = "file", key = "src/Lease.cs", action = "pin" });
        pinned.StatusCode.ShouldBe(HttpStatusCode.OK, await pinned.Content.ReadAsStringAsync());
        var after = await client.GetFromJsonAsync<JsonElement>($"/api/review-context/map?repo={repo}&kind=file");
        var top = after.GetProperty("items").EnumerateArray().First();
        (top.GetProperty("key").GetString(), top.GetProperty("pin").GetString()).ShouldBe(("src/Lease.cs", "pin"));

        using var removed = await client.DeleteAsync($"/api/review-context/map/pins?repo={repo}&kind=file&key=src/Lease.cs");
        removed.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        using var again = await client.DeleteAsync($"/api/review-context/map/pins?repo={repo}&kind=file&key=src/Lease.cs");
        again.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using var badKind = await client.GetAsync($"/api/review-context/map?repo={repo}&kind=symbol");
        badKind.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var badRepo = await client.GetAsync("/api/review-context/map?repo=widgets");
        badRepo.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
