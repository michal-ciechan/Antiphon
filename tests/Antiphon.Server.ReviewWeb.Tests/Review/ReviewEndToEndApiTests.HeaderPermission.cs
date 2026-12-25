using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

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

    /// <summary>
    /// GitHub #96 (CARD-2196): an unknown required permission (a typo, or none) refuses everyone instead of letting everyone
    /// through; maintain does not admit write; and the gate's canDecide carries the permission check, so the UI does not
    /// offer a decision the server then refuses.
    /// </summary>
    [Test]
    public async Task An_unknown_required_permission_fails_closed_maintain_is_above_write_and_can_decide_carries_the_check()
    {
        const int number = 21201;
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        factory.Host.Open(number, "Change the public API (#96 fail closed)", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.95);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.RepoAccess.Permissions["c2196-nobody"] = "none";
        factory.RepoAccess.Permissions["c2196-writer"] = "write";
        factory.RepoAccess.Permissions["c2196-maintainer"] = "maintain";
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForGateAsync(client, id, "ApprovalGate");
            var gateId = OpenGate(run, "ApprovalGate").GetProperty("id").GetString();

            foreach (var unknown in new[] { "wirte", "none" })
            {
                settings.HeaderViewerRequiredRepoPermission = unknown;
                using var request = Request(HttpMethod.Post, $"/api/review-gates/{gateId}/decision", "c2196-nobody", new { decision = "Approve" });
                using var refused = await client.SendAsync(request);
                refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden, unknown);
                (await refused.Content.ReadAsStringAsync()).ShouldContain("is not read, triage, write, maintain or admin");
                var asNobody = OpenGate(await GetAsAsync(client, $"/api/review-runs/{id}", "c2196-nobody"), "ApprovalGate");
                asNobody.GetProperty("viewerCanDecide").GetBoolean().ShouldBeFalse(unknown);
            }

            settings.HeaderViewerRequiredRepoPermission = "maintain";
            var asWriter = OpenGate(await GetAsAsync(client, $"/api/review-runs/{id}", "c2196-writer"), "ApprovalGate");
            asWriter.GetProperty("viewerCanDecide").GetBoolean().ShouldBeFalse("write is below maintain");
            asWriter.GetProperty("viewerCannotDecideReason").GetString()!.ShouldContain("needs maintain permission on acme/widgets");
            var queue = (await GetAsAsync(client, "/api/review-queue?scope=All", "c2196-writer")).GetProperty("items").EnumerateArray()
                .Single(i => i.GetProperty("gate").GetProperty("id").GetString() == gateId);
            queue.GetProperty("gate").GetProperty("viewerCanDecide").GetBoolean().ShouldBeFalse("the queue carries the check too");
            using (var request = Request(HttpMethod.Post, $"/api/review-gates/{gateId}/decision", "c2196-writer", new { decision = "Approve" }))
            using (var refused = await client.SendAsync(request))
            {
                refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
                (await refused.Content.ReadAsStringAsync()).ShouldContain("needs maintain permission on acme/widgets");
            }

            OpenGate(await GetAsAsync(client, $"/api/review-runs/{id}", "c2196-maintainer"), "ApprovalGate")
                .GetProperty("viewerCanDecide").GetBoolean().ShouldBeTrue();
            using var byMaintainer = Request(HttpMethod.Post, $"/api/review-gates/{gateId}/decision", "c2196-maintainer", new { decision = "Approve" });
            using var decided = await client.SendAsync(byMaintainer);
            decided.StatusCode.ShouldBe(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());
        }
        finally
        {
            settings.HeaderViewerRequiredRepoPermission = null;
        }
    }

    /// <summary>
    /// GitHub #96 (CARD-2196): a trusted proxy's own header names pick the viewer, its display name and e-mail; the
    /// identity is mapped (#97: removing the mapper from the composition turns this red), and the permission check asks
    /// for the mapped login, not the proxy's name.
    /// </summary>
    [Test]
    public async Task A_proxy_header_viewer_is_mapped_and_the_permission_check_uses_the_mapped_login()
    {
        const int number = 21202;
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var monitored = factory.Services.GetRequiredService<IOptionsMonitor<ReviewSettings>>().CurrentValue;
        factory.Host.Open(number, "Change the public API (#96 proxy)", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.95);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.RepoAccess.Permissions["c2196-jo-proxy"] = "write";
        using var client = factory.CreateClient();
        try
        {
            settings.ViewerHeaderName = "X-Proxy-User";
            settings.ViewerDisplayNameHeader = "X-Proxy-Name";
            settings.ViewerEmailHeader = "X-Proxy-Email";
            monitored.Identity.Rule = new ReviewIdentityRule { Lowercase = true, Replace = { ["."] = "-" } };

            using (var me = new HttpRequestMessage(HttpMethod.Get, "/api/review-me"))
            {
                me.Headers.Add("X-Proxy-User", "C2196.Jo.Proxy");
                me.Headers.Add("X-Proxy-Name", "Jo Proxy");
                me.Headers.Add("X-Proxy-Email", "jo@example.test");
                using var answer = await client.SendAsync(me);
                var viewer = await answer.Content.ReadFromJsonAsync<JsonElement>();
                viewer.GetProperty("login").GetString().ShouldBe("c2196-jo-proxy", "the composition maps the header identity");
                viewer.GetProperty("identity").GetString().ShouldBe("C2196.Jo.Proxy");
                viewer.GetProperty("loginSource").GetString().ShouldBe("rule");
                viewer.GetProperty("displayName").GetString().ShouldBe("Jo Proxy");
                viewer.GetProperty("email").GetString().ShouldBe("jo@example.test");
            }

            using (var me = new HttpRequestMessage(HttpMethod.Get, "/api/review-me"))
            {
                me.Headers.Add(ReviewViewer.HeaderName, "someone-else");
                me.Headers.Add("X-Proxy-Name", "Not Used");
                me.Headers.Add("X-Proxy-Email", "not-used@example.test");
                using var answer = await client.SendAsync(me);
                var viewer = await answer.Content.ReadFromJsonAsync<JsonElement>();
                viewer.GetProperty("login").GetString().ShouldBe("ops", "the default header name is not read once ViewerHeaderName names another");
                Kind(viewer, "displayName").ShouldBe(JsonValueKind.Null, "the display-name header counts only for a header-named viewer");
                Kind(viewer, "email").ShouldBe(JsonValueKind.Null);
            }

            settings.HeaderViewerRequiredRepoPermission = "write";
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForGateAsync(client, id, "ApprovalGate");
            var gateId = OpenGate(run, "ApprovalGate").GetProperty("id").GetString();
            using var decision = new HttpRequestMessage(HttpMethod.Post, $"/api/review-gates/{gateId}/decision")
            {
                Content = JsonContent.Create(new { decision = "Approve" }),
            };
            decision.Headers.Add("X-Proxy-User", "C2196.Jo.Proxy");
            using var decided = await client.SendAsync(decision);
            decided.StatusCode.ShouldBe(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());
        }
        finally
        {
            settings.ViewerHeaderName = ReviewViewer.HeaderName;
            settings.ViewerDisplayNameHeader = null;
            settings.ViewerEmailHeader = null;
            settings.HeaderViewerRequiredRepoPermission = null;
            monitored.Identity.Rule = null;
        }
    }

    /// <summary>
    /// GitHub #96 (CARD-2196): a subject on a host the check cannot ask (a local review) is refused while the permission is
    /// required, rather than skipped silently.
    /// </summary>
    [Test]
    public async Task A_required_permission_refuses_a_gate_on_a_host_it_cannot_check()
    {
        const int number = 21203;
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        factory.Host.Open(number, "Change the public API (#96 local)", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.95);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.RepoAccess.Permissions["c2196-local-writer"] = "write";
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForGateAsync(client, id, "ApprovalGate");
            var gateId = OpenGate(run, "ApprovalGate").GetProperty("id").GetString();
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var runId = Guid.Parse(id);
                var subjectId = await db.ReviewRuns.Where(r => r.Id == runId).Select(r => r.SubjectId).SingleAsync();
                await db.ReviewSubjects.Where(s => s.Id == subjectId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Host, ReviewHost.Local));
            }

            settings.HeaderViewerRequiredRepoPermission = "write";
            using var request = Request(HttpMethod.Post, $"/api/review-gates/{gateId}/decision", "c2196-local-writer", new { decision = "Approve" });
            using var refused = await client.SendAsync(request);
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await refused.Content.ReadAsStringAsync()).ShouldContain("cannot be checked for a Local review");
        }
        finally
        {
            settings.HeaderViewerRequiredRepoPermission = null;
        }
    }

    private static JsonValueKind Kind(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) ? value.ValueKind : JsonValueKind.Null;

    private static async Task<JsonElement> GetAsAsync(HttpClient client, string path, string viewer)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(ReviewViewer.HeaderName, viewer);
        using var response = await client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
