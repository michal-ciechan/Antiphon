using System.Net;
using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.TimingWorld;

namespace Antiphon.Tests.Application;

[Category("Integration"), NotInParallel("TimingApi")]
[ClassDataSource<TimingApiFixture>(Shared = SharedType.PerTestSession)]
public sealed class TaskTimingCommandTests(TimingApiFixture fixture)
{
    [Test]
    public async Task TaskView()
    {
        await using var w = await fixture.WorldAsync();
        var task = await w.Seed(complete: true);
        var id = task.Id.ToString();
        using var client = w.Client(task);
        (await w.Success(client, "task", id)).ShouldContain("Coverage missing");
        var bytes = Batch(w.Span(task));
        (await Post(client, task, bytes)).Code.ShouldBe(HttpStatusCode.OK);
        w.Queries = new();
        var text = await w.Success(client, "task", id[..8]);
        var lookup = w.Queries.Commands.Single(sql => sql.Contains("UNION"));
        lookup.ShouldNotContain("::text");
        lookup.ShouldNotContain("CASE");
        lookup.ShouldContain(">=");
        lookup.ShouldContain("<=");
        var json = JsonSerializer.Deserialize<JsonElement>(await w.Success(client, "task", id, "--json"));
        json.GetProperty("version").GetInt32().ShouldBe(1);
        json.GetProperty("taskId").GetGuid().ShouldBe(task.Id);
        json.GetProperty("wall").GetProperty("elapsedSeconds").GetDouble().ShouldBe(30);
        json.GetProperty("wall").GetProperty("unattributedSeconds").ValueKind.ShouldBe(JsonValueKind.Null);
        json.GetProperty("phases").GetProperty("build").GetDouble().ShouldBe(5);
        json.GetProperty("coverage").GetString().ShouldBe("observed");
        text.ShouldContain("elapsed 30s");
        text.ShouldContain("unattributed unknown");
        text.ShouldContain("build 5s summed");
        text.ShouldContain("Coverage observed");
        text.ShouldContain("checkpoint/" + json.GetProperty("provenance")[0].GetProperty("digest").GetString()![..8]);
        await w.Seed(id: Guid.Parse(id[..8] + Guid.NewGuid().ToString()[8..]));
        (await w.Cli(client, "task", id[..8])).Text.ShouldContain("Ambiguous");
        (await w.Cli(client, "task", Guid.NewGuid().ToString())).Code.ShouldBe(1);
        w.Clock.Advance(TimeSpan.FromDays(91));
        (await w.Success(client, "task", id)).ShouldContain("Coverage expired");
    }

    [Test]
    public async Task PhaseTop()
    {
        await using var w = await fixture.WorldAsync();
        var project = Guid.NewGuid();
        var task = await w.Seed(project);
        var foreign = await w.Seed(Guid.NewGuid());
        var boardId = Guid.NewGuid();
        await using (var db = w.Db())
        {
            db.Boards.Add(new Board { Id = boardId, Name = "Sample", CardFilesDirectorySlug = "sample",
                ProjectId = project, CreatedAt = w.Now.UtcDateTime, UpdatedAt = w.Now.UtcDateTime });
            await db.SaveChangesAsync();
        }
        using var client = w.Client(task);
        using var other = w.Client(foreign);
        string[] names = ["build", "test-host", "cleanup", "preflight", "verification", "slot-wait",
            "scan", "startup", "teardown", "report", "cases"];
        for (int i = 0; i < names.Length; i++)
            (await Post(client, task, Batch(w.Span(task, names[i], 11 - i)))).Code.ShouldBe(HttpStatusCode.OK);
        (await Post(other, foreign, Batch(w.Span(foreign, "hold", 500)))).Code.ShouldBe(HttpStatusCode.OK);
        var old = w.Span(task, "producer", 100);
        (await Post(client, task, Batch(old with { StartedAt = old.StartedAt.AddDays(-4), EndedAt = old.EndedAt!.Value.AddDays(-4) })))
            .Code.ShouldBe(HttpStatusCode.OK);
        var before = await w.Read(task.Id);
        string[] args = ["top", "--phases", "--since", "2d", "--project", project.ToString()];
        w.Queries = new();
        var text = await w.Success(client, args);
        var ranking = w.Queries.Commands.Single(sql => sql.Contains("TaskTimingSummaries"));
        ranking.ShouldContain("substr");
        ranking.ShouldContain("LIMIT");
        var first = await w.Success(client, [..args, "--json"]);
        args[3] = w.Now.AddDays(-2).UtcDateTime.ToString("O");
        (await w.Success(client, [..args, "--json"])).ShouldBe(first);
        var json = JsonSerializer.Deserialize<JsonElement>(first);
        json.GetProperty("next").GetInt32().ShouldBe(10);
        var items = json.GetProperty("items").EnumerateArray().ToArray();
        items.Select(i => i.GetProperty("phase").GetString()).ShouldBe(names.Take(10));
        items.Select(i => i.GetProperty("seconds").GetDouble()).ShouldBe(Enumerable.Range(2, 10).Reverse().Select(n => (double)n));
        foreach (var name in names.Take(10)) text.ShouldContain(name + " ");
        text.ShouldNotContain("cases ");
        var tail = JsonSerializer.Deserialize<JsonElement>(await w.Success(client, [..args, "--offset", "10", "--json"]));
        tail.GetProperty("items").EnumerateArray().Single().GetProperty("phase").GetString().ShouldBe("cases");
        tail.GetProperty("next").ValueKind.ShouldBe(JsonValueKind.Null);
        (await w.Cli(client, [..args, "--classes"])).Code.ShouldBe(2);
        foreach (var key in new[] { boardId.ToString(), "sample" })
        {
            args[5] = key;
            (await w.Success(client, [..args, "--json"])).ShouldBe(first);
        }
        args[5] = foreign.ProjectId.ToString()!;
        (await w.Cli(client, args)).Code.ShouldBe(1);
        (await w.Read(task.Id))!.Revision.ShouldBe(before!.Revision);
    }
}
