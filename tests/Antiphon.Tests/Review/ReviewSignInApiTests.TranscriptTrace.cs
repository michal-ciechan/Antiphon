using System.Net;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewSignInApiTests
{
    /// <summary>
    /// GitHub #147: the transcript trace routes keep their siblings' read scope. A repository cookie reads an execution trace
    /// of a run on its granted repository; another repository's run, its execution trace and the run trace with content
    /// answer exactly like a missing id (masked 404), and a session's transcript trace (like its transcript) needs an
    /// instance-wide cookie.
    /// </summary>
    [Test]
    public async Task Transcript_trace_routes_mask_another_repositorys_runs_and_sessions()
    {
        using (var boss = NewClient())
        {
            await SignInAsync(boss, "boss-code", "/reviews");
            using var seeded = await SeedDemoAsync(boss);
            seeded.EnsureSuccessStatusCode();
        }

        var (allowedRun, otherRun, _, _) = await PinOtherRevisionAsync();
        var allowedExecution = Guid.NewGuid();
        var otherExecution = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var (id, run) in new[] { (allowedExecution, allowedRun), (otherExecution, otherRun) })
            {
                db.ReviewNodeExecutions.Add(new ReviewNodeExecution
                {
                    Id = id, RunId = run, Iteration = 1, ItemKey = "transcript-trace", NodeId = "reviewer", Kind = ReviewNodeKind.Agent,
                    Status = ReviewNodeStatus.Succeeded, Transport = ReviewTransport.OneShot, StartedAt = now, CompletedAt = now,
                });
            }
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId, DefinitionName = "claude", Cwd = Path.GetTempPath(), Status = SessionStatus.Stopped,
                CreatedAt = now, StartedAt = now, LastSeenAt = now,
            });
            await db.SaveChangesAsync();
        }

        using var dev = NewClient();
        await SignInAsync(dev, "dev-code", "/reviews");
        dev.DefaultRequestHeaders.Add("X-Correlation-Id", "review-repository-scope");
        using (var visible = await dev.GetAsync($"/api/review-runs/{allowedRun}/executions/{allowedExecution}/trace?content=true"))
            visible.StatusCode.ShouldBe(HttpStatusCode.OK, "the granted repository's execution trace is readable");

        var missing = Guid.NewGuid();
        foreach (var (route, denied, absent) in new (string Route, string Denied, string Absent)[]
        {
            ("execution trace", $"/api/review-runs/{otherRun}/executions/{otherExecution}/trace?content=true",
                $"/api/review-runs/{missing}/executions/{missing}/trace?content=true"),
            ("execution trace, granted run", $"/api/review-runs/{allowedRun}/executions/{otherExecution}/trace",
                $"/api/review-runs/{allowedRun}/executions/{missing}/trace"),
            ("run trace with content", $"/api/review-runs/{otherRun}/trace?sessions=true&content=true",
                $"/api/review-runs/{missing}/trace?sessions=true&content=true"),
            ("session transcript trace", $"/api/sessions/{sessionId}/transcript/trace?content=true",
                $"/api/sessions/{missing}/transcript/trace?content=true"),
        })
        {
            using var deniedResponse = await dev.GetAsync(denied);
            using var absentResponse = await dev.GetAsync(absent);
            await AssertMaskedAsync(deniedResponse, absentResponse, route);
        }
    }
}
