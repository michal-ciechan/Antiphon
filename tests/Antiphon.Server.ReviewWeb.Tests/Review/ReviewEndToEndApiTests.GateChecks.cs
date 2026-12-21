using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #300 end to end: a clean round that needs a person parks at the approval gate without waiting on CI, but reads its checks as
    /// the gate opens (here still running: pending, not clean), and a refresh (what a check event or a due poll does) reads them again:
    /// passed, so the run is clean while it still waits for the person.
    /// </summary>
    [Test]
    public async Task GH300_a_run_at_a_persons_gate_reads_its_checks_when_the_gate_opens_and_on_a_refresh_without_waiting_on_them()
    {
        const int number = 3001;
        const string head = "3001300130013001300130013001300130013001";
        factory.Host.Open(number, "Name the lease holder", "dana", BaseSha, head, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();
        string? id = null;
        try
        {
            factory.Host.Checks[head] = [new CodeHostCheck("build", CodeHostCheckState.Pending, "https://ci.example/build/3001", "in_progress")];
            // The base branch's protection reads with no required check (an unreadable one stays CI unknown, CARD-2534), so with
            // waitForChecks all every reported check counts.
            factory.Host.RequiredChecks = [];
            // A clean round that a person approves (its category needs one).
            id = await StartWithPolicyAsync(client, number, new { waitForChecks = "all", humanRequiredCategories = new[] { "bugfix" } });

            var run = await WaitForAsync(client, id, "AtGate");
            var checks = run.GetProperty("checks");
            (checks.GetProperty("headSha").GetString(), checks.GetProperty("state").GetString(), checks.GetProperty("total").GetInt32())
                .ShouldBe((head, "pending", 1), "the gate read the checks as it opened, and did not wait for them");
            run.GetProperty("clean").GetBoolean().ShouldBeFalse("the required build is still running");

            factory.Host.Checks[head] = [new CodeHostCheck("build", CodeHostCheckState.Passed, "https://ci.example/build/3001", "success")];
            using (var refreshed = await client.PostAsync($"/api/review-runs/{id}/refresh", null))
                refreshed.StatusCode.ShouldBe(HttpStatusCode.Accepted);

            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("status").GetString().ShouldBe("AtGate", "the gate still waits for the person");
            (run.GetProperty("checks").GetProperty("state").GetString(), run.GetProperty("checks").GetProperty("passed").GetInt32()).ShouldBe(("passed", 1));
            run.GetProperty("clean").GetBoolean().ShouldBeTrue("no finding is open and the required build passed");
        }
        finally
        {
            factory.Host.Checks.TryRemove(head, out _);
            factory.Host.RequiredChecks = null;
            if (id is not null)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }
    }
}
