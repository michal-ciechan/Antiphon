using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #134: <c>GET /api/review-artifacts/status</c> and <c>POST /api/review-artifacts/prune</c> over a file store in
/// this test's own temporary directory (the background pruner is off, so only the requests delete).
/// </summary>
[Category("Integration")]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerClass)]
public sealed class ReviewArtifactPruneApiTests(AntiphonWebAppFactory factory)
{
    [Test]
    public async Task Prune_previews_by_default_deletes_with_dry_run_false_and_status_reports_the_store()
    {
        var root = Directory.CreateTempSubdirectory("review-artifact-api-");
        try
        {
            await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.PostConfigure<ReviewArtifactSettings>(settings =>
                {
                    settings.Store = "File";
                    settings.Path = root.FullName;
                    settings.RetentionDays = 30;
                    settings.MaxTotalBytes = 0;
                    settings.Prune.Enabled = false;
                })));
            var now = DateTime.UtcNow;
            var closed = NewRun(ReviewRunStatus.Closed, now.AddDays(-41), now.AddDays(-40));
            var open = NewRun(ReviewRunStatus.AtGate, now.AddDays(-41), now.AddDays(-40));
            await using (var scope = host.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.ReviewRuns.AddRange(closed, open);
                await db.SaveChangesAsync();
            }
            var store = host.Services.GetRequiredService<IReviewArtifactStore>();
            foreach (var run in new[] { closed, open })
            {
                var location = new ReviewArtifactLocation(run.Id, Guid.NewGuid(), 1, run.StartedAt, run.StartedAt, run.Subject.Repo, 12,
                    "review", "security");
                await store.WriteAsync(location, 1, "input", "brief " + run.Id, default);
                await store.WriteAsync(location, 1, "output", "answer " + run.Id, default);
            }

            using var client = host.CreateClient();
            var status = await SendAsync(client, HttpMethod.Get, "/api/review-artifacts/status");
            status.GetProperty("store").GetString().ShouldBe("File");
            status.GetProperty("pruneSupported").GetBoolean().ShouldBeTrue();
            status.GetProperty("pruneEnabled").GetBoolean().ShouldBeFalse();
            status.GetProperty("runCount").GetInt32().ShouldBe(2);
            status.GetProperty("fileCount").GetInt32().ShouldBe(4);
            status.GetProperty("totalBytes").GetInt64().ShouldBeGreaterThan(0);
            status.GetProperty("oldestDate").GetString().ShouldBe(DateOnly.FromDateTime(closed.StartedAt).ToString("yyyy-MM-dd"));
            status.GetProperty("freeBytes").ValueKind.ShouldBe(JsonValueKind.Number);
            status.GetProperty("lowSpace").ValueKind.ShouldBeOneOf(JsonValueKind.True, JsonValueKind.False);
            status.GetProperty("lastPrune").ValueKind.ShouldBe(JsonValueKind.Null);

            var preview = await SendAsync(client, HttpMethod.Post, "/api/review-artifacts/prune");
            preview.GetProperty("dryRun").GetBoolean().ShouldBeTrue();
            preview.GetProperty("openRunsKept").GetInt32().ShouldBe(1);
            preview.GetProperty("runsDeleted").GetInt32().ShouldBe(0);
            var listed = preview.GetProperty("runs").EnumerateArray().ToList();
            listed.Select(run => run.GetProperty("runId").GetGuid()).ShouldBe([closed.Id]);
            listed[0].GetProperty("reason").GetString().ShouldBe("retention");
            listed[0].GetProperty("basis").GetString().ShouldBe("run-finished");
            RunFiles(root, closed.Id).Count.ShouldBe(2, "the preview deletes nothing");

            var pruned = await SendAsync(client, HttpMethod.Post, "/api/review-artifacts/prune?dryRun=false");
            pruned.GetProperty("dryRun").GetBoolean().ShouldBeFalse();
            pruned.GetProperty("runsDeleted").GetInt32().ShouldBe(1);
            pruned.GetProperty("filesDeleted").GetInt32().ShouldBe(2);
            pruned.GetProperty("bytesFreed").GetInt64().ShouldBeGreaterThan(0);
            RunFiles(root, closed.Id).ShouldBeEmpty();
            RunFiles(root, open.Id).Count.ShouldBe(2, "an open run is kept whatever its age");

            var after = await SendAsync(client, HttpMethod.Get, "/api/review-artifacts/status");
            after.GetProperty("fileCount").GetInt32().ShouldBe(2);
            after.GetProperty("lastPrune").GetProperty("runsDeleted").GetInt32().ShouldBe(1);

            using var invalid = await client.PostAsync("/api/review-artifacts/prune?dryRun=maybe", null);
            invalid.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        }
        finally
        {
            // Only this test's own temporary directory.
            root.Delete(recursive: true);
        }
    }

    private static List<string> RunFiles(DirectoryInfo root, Guid runId) =>
        Directory.EnumerateDirectories(root.FullName, runId.ToString("N"), SearchOption.AllDirectories)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.txt.gz", SearchOption.AllDirectories))
            .ToList();

    private static async Task<JsonElement> SendAsync(HttpClient client, HttpMethod method, string url)
    {
        using var request = new HttpRequestMessage(method, url);
        using var response = await client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, url + ": " + await response.Content.ReadAsStringAsync());
        response.Headers.CacheControl!.NoStore.ShouldBeTrue(url);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    // AtGate waits on a person, so nothing in the host moves the open run while the test runs.
    private static ReviewRun NewRun(ReviewRunStatus status, DateTime startedAt, DateTime updatedAt) => new()
    {
        Id = Guid.NewGuid(),
        Subject = new ReviewSubject { Host = ReviewHost.Local, Repo = "acme/widgets", CreatedAt = startedAt },
        Status = status,
        Stage = status == ReviewRunStatus.AtGate ? ReviewStage.HumanGate : ReviewStage.Done,
        StartedAt = startedAt,
        UpdatedAt = updatedAt,
    };
}
