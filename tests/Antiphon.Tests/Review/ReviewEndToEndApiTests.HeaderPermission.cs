using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>A repo-permission answer per login, for header-mode viewers (GitHub #96).</summary>
public sealed class ScriptedRepoAccess : IReviewRepoAccess
{
    public Dictionary<string, string> Permissions { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<ReviewRepositoryPermission?> GetPermissionAsync(string repo, GitHubSignInUser user, CancellationToken ct) =>
        Task.FromResult<ReviewRepositoryPermission?>(null);

    public Task<string?> GetLoginPermissionAsync(string repo, string login, CancellationToken ct) =>
        Task.FromResult(Permissions.TryGetValue(login, out var permission) ? permission : null);
}

public partial class ReviewEndToEndApiTests
{
    /// <summary>GitHub #96: a header viewer decides a gate only with HeaderViewerRequiredRepoPermission on the repo.</summary>
    [Test]
    public async Task A_header_viewer_needs_the_configured_repo_permission_to_decide_a_gate()
    {
        const int number = 112;
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        factory.Host.Open(number, "Change the public API", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.95);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.RepoAccess.Permissions["reader"] = "read";
        factory.RepoAccess.Permissions["writer"] = "write";
        using var client = factory.CreateClient();
        try
        {
            settings.HeaderViewerRequiredRepoPermission = "write";
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForGateAsync(client, id, "ApprovalGate");
            var gateId = OpenGate(run, "ApprovalGate").GetProperty("id").GetString();

            foreach (var viewer in new[] { "reader", "stranger" })
            {
                using var request = Request(HttpMethod.Post, $"/api/review-gates/{gateId}/decision", viewer, new { decision = "Approve" });
                using var refused = await client.SendAsync(request);
                refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden, viewer);
                (await refused.Content.ReadAsStringAsync()).ShouldContain("needs write permission on acme/widgets");
            }

            using var byWriter = Request(HttpMethod.Post, $"/api/review-gates/{gateId}/decision", "writer", new { decision = "Approve" });
            using var decided = await client.SendAsync(byWriter);
            decided.StatusCode.ShouldBe(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());
        }
        finally
        {
            settings.HeaderViewerRequiredRepoPermission = null;
        }
    }
}
