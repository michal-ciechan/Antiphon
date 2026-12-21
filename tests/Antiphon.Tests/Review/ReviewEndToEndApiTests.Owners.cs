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
        factory.Decisions.OfflineButCategorise();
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
        factory.Decisions.OfflineButCategorise();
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

    /// <summary>
    /// CARD-2170 (GitHub #75): when the token refuses the team list, assign keeps the <c>@org/team</c> handle and picks from
    /// <c>Review:Viewers</c> of that team. A synced <see cref="TeamMembership"/> row is not the token's permission, so a failed
    /// list with only the author among the viewers is the loud 409, never the synced member.
    /// </summary>
    [Test]
    public async Task A_refused_team_list_keeps_the_owner_handle_and_picks_a_viewer()
    {
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var originalOwners = settings.Owners;
        var originalCapabilities = factory.Host.Capabilities;
        var membershipId = Guid.NewGuid();
        factory.Decisions.OfflineButCategorise();
        using var client = factory.CreateClient();
        try
        {
            factory.Host.Capabilities = originalCapabilities with { CanReadTeamMembership = true };

            // Phase A: a Rejected (401/403) list call. erin is the team's only viewer.
            settings.Viewers["erin"] = new ReviewViewerSettings { Teams = ["acme/refuse-team"] };
            factory.Host.TeamListFailure = new CodeHostException(CodeHostFailureKind.Rejected, "team list refused");
            var refused = await AssignOnceAsync(client, settings, 21741, "@acme/refuse-team");
            refused.ListCalls.ShouldBe(1, "assign asks the host for the owner team's members");
            refused.Status.ShouldBe(HttpStatusCode.OK, refused.Body);
            refused.Assignee.ShouldBe("erin", "a refused list picks from Review:Viewers of that team");
            refused.Owners.ShouldBe([("Team", "@acme/refuse-team")], "the owner handle stays on the run");

            // Phase B: a failed (Unavailable) list call; the only viewer is the author and frank is a synced member row.
            settings.Viewers.Remove("erin");
            settings.Viewers["dana"] = new ReviewViewerSettings { Teams = ["acme/fail-team"] };
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var now = DateTime.UtcNow;
                db.Set<TeamMembership>().Add(new TeamMembership
                {
                    Id = membershipId, TeamKey = "fail-team", Login = "frank", Synced = true, Override = null, Role = "member",
                    CreatedAt = now, UpdatedAt = now,
                });
                await db.SaveChangesAsync();
            }
            factory.Host.TeamListFailure = new CodeHostException(CodeHostFailureKind.Unavailable, "team list failed");
            var failed = await AssignOnceAsync(client, settings, 21742, "@acme/fail-team");
            failed.Status.ShouldBe(HttpStatusCode.Conflict, failed.Body);
            failed.Body.ShouldContain("review_no_eligible_reviewer");
            failed.ListCalls.ShouldBe(1);
            failed.Assignee.ShouldBeNull("a synced membership row is not the token's permission");
            failed.Owners.ShouldBe([("Team", "@acme/fail-team")]);
        }
        finally
        {
            settings.Owners = originalOwners;
            settings.Viewers.Remove("erin");
            settings.Viewers.Remove("dana");
            factory.Host.Capabilities = originalCapabilities;
            factory.Host.ResetTeamList();
            await using var scope = factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<TeamMembership>()
                .Where(m => m.Id == membershipId).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// CARD-2170 (GitHub #75): a team list the token allows is the team's pool, so assign picks a member the viewers list
    /// does not name; an empty list is a successful read of nobody, so the team's viewers are not added.
    /// </summary>
    [Test]
    public async Task An_allowed_team_list_picks_a_member_the_viewers_list_does_not_name()
    {
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var originalOwners = settings.Owners;
        var originalCapabilities = factory.Host.Capabilities;
        factory.Decisions.OfflineButCategorise();
        using var client = factory.CreateClient();
        try
        {
            factory.Host.Capabilities = originalCapabilities with { CanReadTeamMembership = true };

            // Phase A: the host lists gail; erin is the team's only viewer.
            settings.Viewers["erin"] = new ReviewViewerSettings { Teams = ["acme/allow-team", "acme/empty-team"] };
            factory.Host.TeamList = (_, _) => [new CodeHostTeamMember("gail", "member")];
            var allowed = await AssignOnceAsync(client, settings, 21743, "@acme/allow-team");
            allowed.Status.ShouldBe(HttpStatusCode.OK, allowed.Body);
            allowed.Assignee.ShouldBe("gail", "a listed member is the team's pool, not the configured viewers");
            allowed.ListCalls.ShouldBe(1);
            allowed.Owners.ShouldBe([("Team", "@acme/allow-team")]);

            // Phase B: the host lists nobody.
            factory.Host.TeamList = (_, _) => [];
            var empty = await AssignOnceAsync(client, settings, 21744, "@acme/empty-team");
            empty.Status.ShouldBe(HttpStatusCode.Conflict, empty.Body);
            empty.Body.ShouldContain("review_no_eligible_reviewer");
            empty.ListCalls.ShouldBe(1);
            empty.Assignee.ShouldBeNull("an empty list is a successful read of nobody, not a refusal");
            empty.Owners.ShouldBe([("Team", "@acme/empty-team")]);
        }
        finally
        {
            settings.Owners = originalOwners;
            settings.Viewers.Remove("erin");
            factory.Host.Capabilities = originalCapabilities;
            factory.Host.ResetTeamList();
        }
    }

    private sealed record TeamAssignOutcome(HttpStatusCode Status, string Body, string? Assignee, int ListCalls,
        IReadOnlyList<(string Kind, string Name)> Owners);

    /// <summary>CARD-2170: opens a PR owned by one team, walks it offline to the merge gate and assigns once at random.</summary>
    private async Task<TeamAssignOutcome> AssignOnceAsync(HttpClient client, ReviewSettings settings, int number, string ownerTeam)
    {
        settings.Owners = new ReviewOwnerSettings
        {
            Fallbacks = [ReviewOwnerSettings.Fixed],
            Repos = { ["acme/widgets"] = new() { Owners = [ownerTeam] } },
        };
        factory.Host.Open(number, "Owner team expansion fixture", "dana", BaseSha, HeadSha, Files, Diff);
        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var run = await WaitForGateAsync(client, id, "MergeGate");
        var gate = OpenGate(run, "MergeGate").GetProperty("id").GetString();

        var before = factory.Host.TeamListCalls;
        using var assigned = await client.PostAsJsonAsync($"/api/review-gates/{gate}/assign", new { });
        var calls = factory.Host.TeamListCalls - before;
        var body = await assigned.Content.ReadAsStringAsync();
        string? assignee = null;
        if (assigned.StatusCode == HttpStatusCode.OK)
            assignee = JsonDocument.Parse(body).RootElement.GetProperty("assigneeLogin").GetString();

        using var after = await client.GetAsync($"/api/review-runs/{id}");
        after.StatusCode.ShouldBe(HttpStatusCode.OK, await after.Content.ReadAsStringAsync());
        var owners = (await after.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subject").GetProperty("owners").EnumerateArray()
            .Select(o => (o.GetProperty("kind").GetString()!, o.GetProperty("name").GetString()!)).ToList();
        return new TeamAssignOutcome(assigned.StatusCode, body, assignee, calls, owners);
    }
}
