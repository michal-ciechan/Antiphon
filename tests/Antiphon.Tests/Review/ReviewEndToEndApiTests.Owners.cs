using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>GitHub #75: intake stores the owners a fallback gives and says where they came from.</summary>
    [Test]
    public async Task Intake_records_fallback_owners_and_their_source_on_the_run()
    {
        const int number = 110;
        const string repo = "acme/widgets";
        const string source = "no CODEOWNERS; fallback: extension:owners";
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 110);
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var originalOwners = settings.Owners;
        var configuration = factory.Services.GetRequiredService<IConfiguration>().ShouldBeOfType<ConfigurationManager>();
        var extensionConfig = new MemoryConfigurationSource
        {
            InitialData = new Dictionary<string, string?>
            {
                ["Review:Extensions:owners-offline:Kind"] = OwnerFixtureBackend.BackendKind,
                ["Review:Extensions:owners-offline:Repositories:0"] = identity.Key,
                ["Review:Extensions:owners:Kind"] = OwnerFixtureBackend.BackendKind,
                ["Review:Extensions:owners:Repositories:0"] = identity.Key,
                ["Review:Extensions:owners:Auth:BearerSecret"] = "synthetic-config-key-canary",
            },
        };
        var originalIdentity = factory.Host.RepositoryIdentity;
        var originalOffline = factory.Decisions.Offline;
        factory.Host.Open(number, "Owners fixture", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity?.Invoke(target);
        factory.Decisions.Offline = true;
        try
        {
            configuration.Sources.Add(extensionConfig);
            settings.Owners = new ReviewOwnerSettings
            {
                Fallbacks = ["extension:owners-offline", "extension:owners", "fixed"],
                Repos = { [repo] = new() { Owners = ["fixed-user"] } },
            };
            using var client = factory.CreateClient();
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo, prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            var subject = run.GetProperty("subject");
            subject.GetProperty("owners").EnumerateArray().Select(o => (o.GetProperty("kind").GetString(), o.GetProperty("name").GetString()))
                .ShouldBe([("Team", "@acme/widgets-team"), ("User", "erin")]);
            subject.GetProperty("ownersSource").GetString().ShouldBe(source);
            Node(run, 1, "intake").GetProperty("summary").GetString()!
                .ShouldContain($"Owners: @acme/widgets-team, erin ({source})");

            await using var reader = factory.Services.CreateAsyncScope();
            var db = reader.ServiceProvider.GetRequiredService<AppDbContext>();
            var intake = await db.ReviewNodeExecutions.AsNoTracking().SingleAsync(
                row => row.RunId == id && row.Iteration == 1 && row.NodeId == ReviewIntake.NodeId && row.ItemKey == null);
            ReviewIntake.OwnersSource([intake]).ShouldBe(source);
            using var stored = JsonDocument.Parse(intake.OutputJson!);
            var audit = stored.RootElement.GetProperty("ownerExtensionCalls");
            var calls = audit.EnumerateArray().ToArray();
            calls.Select(call => call.GetProperty("extension").GetString()).ShouldBe(["owners-offline", "owners"]);
            calls.Select(call => call.GetProperty("status").GetString()).ShouldBe(["transport-error", "ok"]);
            calls.Select(call => call.GetProperty("cacheHit").GetBoolean()).ShouldBe([false, true]);
            calls[0].GetProperty("isolation").ValueKind.ShouldBe(JsonValueKind.Null);
            calls[1].GetProperty("isolation").GetString().ShouldBe("fixture-isolation");
            foreach (var call in calls)
            {
                call.EnumerateObject().Select(field => field.Name).ShouldBe(
                    ["extension", "argumentsHash", "latencyMs", "status", "cacheHit", "isolation"], ignoreOrder: true);
                call.GetProperty("argumentsHash").GetString().ShouldBe("178E6B80AC167F7E99AED602E392BE4CD3E597651052C9EECFC33163D73ADF55");
                call.GetProperty("latencyMs").GetInt64().ShouldBeGreaterThanOrEqualTo(0);
            }
            foreach (var canary in new[] { repo, "output-value-canary", "synthetic-config-key-canary", "exception-text-canary", "erin" })
                audit.GetRawText().ShouldNotContain(canary);

            var legacy = new ReviewNodeExecution
            {
                NodeId = ReviewIntake.NodeId,
                OutputJson = """
                    {
                      "ownersSource": "legacy fallback",
                      "size": { "countedFiles": 2, "countedLines": 20, "totalFiles": 3, "totalLines": 40, "excluded": [] },
                      "pin": { "baseSha": "legacy-base", "headSha": "legacy-head", "pullRequestHeadSha": "live-head" }
                    }
                    """,
            };
            ReviewIntake.OwnersSource([legacy]).ShouldBe("legacy fallback");
            var size = ReviewIntake.Size([legacy]).ShouldNotBeNull();
            (size.CountedFiles, size.CountedLines, size.TotalFiles, size.TotalLines).ShouldBe((2, 20, 3, 40));
            ReviewIntake.Pin([legacy]).ShouldBe(new ReviewIntakePin("legacy-base", "legacy-head", "live-head"));
        }
        finally
        {
            settings.Owners = originalOwners;
            factory.Decisions.Offline = originalOffline;
            factory.Host.RepositoryIdentity = originalIdentity;
            configuration.Sources.Remove(extensionConfig);
        }
    }

    private sealed class OwnerFixtureBackend : IReviewExtensionBackend
    {
        public const string BackendKind = "owner-fixture";
        public string Kind => BackendKind;

        public Task<ReviewExtensionResult> InvokeAsync(string name, ReviewExtensionRequest request, CancellationToken ct)
        {
            var result = name == "owners-offline"
                ? new ReviewExtensionResult("transport-error",
                    JsonSerializer.Deserialize<JsonElement>("""{"exception":"exception-text-canary"}"""))
                : new ReviewExtensionResult("ok",
                    JsonSerializer.Deserialize<JsonElement>("""{"owners":[" @acme/widgets-team ","@erin","ERIN"],"extra":"output-value-canary"}"""),
                    CacheHit: true) { Isolation = "fixture-isolation" };
            return Task.FromResult(result);
        }
    }

    /// <summary>
    /// GitHub #75 symptom: with only an owner team, "assign at random" picks a <c>Review:Viewers</c> member of that team
    /// and never the author, who is in the team too.
    /// </summary>
    [Test]
    public async Task Assign_at_random_picks_a_viewer_of_the_owner_team_and_never_the_author()
    {
        const int number = 132;
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var original = settings.Owners;
        var added = new[] { "dana", "erin", "frank" };
        factory.Host.Open(number, "Owner team fixture", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Offline = true;
        using var client = factory.CreateClient();
        try
        {
            settings.Owners = new ReviewOwnerSettings
            {
                Fallbacks = [ReviewOwnerSettings.Fixed],
                Repos = { ["acme/widgets"] = new() { Owners = ["@acme/widgets-team"] } },
            };
            settings.Viewers["dana"] = new ReviewViewerSettings { Teams = ["acme/widgets-team"] };
            settings.Viewers["erin"] = new ReviewViewerSettings { Teams = ["@acme/widgets-team"] };
            settings.Viewers["frank"] = new ReviewViewerSettings { Teams = ["acme/other-team"] };
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

            var run = await WaitForGateAsync(client, id, "MergeGate");
            run.GetProperty("subject").GetProperty("owners").EnumerateArray().Select(o => o.GetProperty("kind").GetString())
                .ShouldBe(["Team"], "a team-only owner");
            var gate = OpenGate(run, "MergeGate").GetProperty("id").GetString();
            for (var attempt = 0; attempt < 8; attempt++)
            {
                using var assigned = await client.PostAsJsonAsync($"/api/review-gates/{gate}/assign", new { });
                assigned.StatusCode.ShouldBe(HttpStatusCode.OK, await assigned.Content.ReadAsStringAsync());
                (await assigned.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("assigneeLogin").GetString()
                    .ShouldBe("erin", "erin is the only team member who is not the author");
            }
        }
        finally
        {
            settings.Owners = original;
            foreach (var login in added)
                settings.Viewers.Remove(login);
        }
    }
}
