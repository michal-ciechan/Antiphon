using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Antiphon.Resilience;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.IssueTrackers;
using Antiphon.Server.Infrastructure.WorkflowDefinitions;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

using static Antiphon.Tests.Application.PickupFixture;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public class GitHubReviewPickupIntakeTests
{
    [Test]
    public async Task OptInTracksActivationAndCadence()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var f = new PickupFixture(schema.ConnectionString);
        await using var h = await f.Start();
        var id = await f.BoardAsync(options: "");
        var export = f.Now;
        await f.Tick(h, 0);
        f.Lists.ShouldBe(0);
        await f.Save(id, "review_pickup_accept_spend: false");
        await f.Tick(h);
        f.Lists.ShouldBe(0);
        var t = f.Now;
        await f.Save(id, Enabled);
        (await f.Reload(id)).ReviewPickupEnabledAtUtc.ShouldBe(t);
        var control = h.Provider.GetRequiredService<OrchestratorControlState>();
        control.Pause();
        await f.Tick(h);
        control.Resume();
        f.Settings.Enabled = false;
        await f.Tick(h);
        f.Settings.Enabled = true;
        await f.Save(id, Enabled + "\nimport_column: active");
        await f.Tick(h);
        await f.Save(id, Enabled + "\nbase_url: https://elsewhere.test");
        await f.Tick(h);
        await f.Save(id, Enabled);
        await using (var db = f.Db())
        {
            var board = await db.Boards.Include(b => b.Project).SingleAsync(b => b.Id == id);
            board.ArchivedAt = f.Now;
            await db.SaveChangesAsync();
            await f.Tick(h);
            board.ArchivedAt = null;
            board.Project.GitRepositoryUrl = "https://github.com/acme/wrong";
            await db.SaveChangesAsync();
            await f.Tick(h);
            board.Project.GitRepositoryUrl = "https://github.com/acme/app.git";
            await db.SaveChangesAsync();
        }
        f.Lists.ShouldBe(0);
        (await f.Reload(id)).ReviewPickupEnabledAtUtc.ShouldBe(t);
        f.Add(1, f.Grant(1, timestamp: t.ToString("O")));
        f.Add(2, f.Grant(2, timestamp: t.AddSeconds(-1).ToString("O")));
        f.Add(3);
        await using var restart = await f.Start();
        var imports = f.Imports;
        foreach (var (advance, list, ordinary) in new[] { (0,1,1), (4,1,1), (1,2,1), (25,3,2) })
        {
            await f.Tick(restart, advance);
            f.Lists.ShouldBe(list);
            (f.Imports - imports).ShouldBe(ordinary);
        }
        var rows = await f.Ledger();
        rows.Count(r => r.IssueNumber == 1 && r.Disposition == ReviewPickupDisposition.Pending).ShouldBe(0);
        rows.Select(r => r.IssueNumber).ShouldBe([3]);
        await f.Save(id, "review_pickup_accept_spend: false");
        (await f.Reload(id)).ReviewPickupEnabledAtUtc.ShouldBeNull();
        foreach (var invalid in new[] { "mode: implement", "backfill: true", "accept_spend: yes", "backfill: [false]" })
            await Should.ThrowAsync<ValidationException>(() => f.Save(id, "review_pickup_" + invalid));
        (await f.Reload(id)).ReviewPickupEnabledAtUtc.ShouldBeNull();
        await f.Save(id, Enabled);
        (await f.Reload(id)).ReviewPickupEnabledAtUtc.ShouldBe(f.Now);
        await f.Tick(restart);
        (await f.Ledger()).Single().EnabledAtUtc.ShouldBe(t);
        await f.Save(id, Enabled, "acme/moved");
        (await f.Reload(id)).ReviewPickupEnabledAtUtc.ShouldBe(f.Now);
        await f.Save(id, "", null);
        var removed = await f.Reload(id);
        removed.ReviewPickupEnabledAtUtc.ShouldBeNull();
        removed.TrackerActivatedAt.ShouldBe(export);

        var validator = new OrchestratorSettingsValidator();
        validator.Validate(null, f.Settings).Succeeded.ShouldBeTrue();
        foreach (var edit in new Action<GitHubReviewPickupSettings>[]
        {
            s => s.PollIntervalMinutes = 0, s => s.PollIntervalMinutes = 6,
            s => s.MaxInFlight = 2, s => s.MaxInFlight = 0,
            s => s.MaxPerUtcDay = 7, s => s.MaxPerUtcDay = 0,
            s => s.AgentKind = AgentKind.Raw, s => s.ModelLevel = (AgentModelLevel)42
        })
        {
            var settings = new OrchestratorSettings();
            edit(settings.GitHubReviewPickup);
            validator.Validate(null, settings).Failed.ShouldBeTrue();
        }
    }

    [Test]
    public async Task LatestEventWinsOnce()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var f = new PickupFixture(schema.ConnectionString);
        await using var h = await f.Start();
        var board = await f.BoardAsync("Acme/App");
        var t = f.Now;
        for (var i = 10; i < 110; i++)
            f.Issues[i] = new { number = i, pull_request = new { } };
        var first = Enumerable.Repeat(f.Grant(91, seconds: 2, action: "unlabeled"), 99)
            .Append(f.Grant(90)).Append(f.Grant(1, seconds: 3)).ToArray();
        f.Add(1, first);
        f.Add(2, f.Grant(2), f.Grant(20, seconds: 2, action: "unlabeled"));
        f.Add(3, f.Grant(3, label: "status:in-progress"));
        f.Add(4, f.Grant(4, timestamp: "today"));
        f.Add(5, f.Grant(0));
        f.Add(6, f.Grant(6), f.Grant(66));
        f.Add(7, new { id = 7, @event = "labeled", label = new { name = "status:review" } });
        await f.Tick(h);
        var rows = await f.Ledger();
        rows.Any(r => r.EventId == 1).ShouldBeTrue();
        rows.Count(r => r.IssueNumber == 2).ShouldBe(0);
        var key = rows.Single();
        key.Repository.ShouldBe("acme/app");
        key.IssueNumber.ShouldBe(1);
        key.ActorId.ShouldBe(7);
        key.BoardId.ShouldBe(board);
        key.EnabledAtUtc.ShouldBe(t);
        key.EventAtUtc.ShouldBe(t.AddSeconds(3));
        key.EventAtUtc.Kind.ShouldBe(DateTimeKind.Utc);
        key.Disposition.ShouldBe(ReviewPickupDisposition.Pending);
        foreach (var page in new[] { 1, 2 })
        {
            f.Requests.ShouldContain(r => r.Contains($"issues?state=open&labels=status%3Areview&per_page=100&page={page}"));
            f.Requests.ShouldContain(r => r.EndsWith($"/1/events?per_page=100&page={page}"));
        }
        f.Requests.ShouldNotContain(r => r.Contains("/10/events"));
        await f.Save(board, Enabled);
        await f.Tick(h);
        (await f.Ledger()).Single().EnabledAtUtc.ShouldBe(t);
        f.Add(1, f.Grant(4294967297), first.Last());
        await f.Tick(h);
        (await f.Ledger()).Select(r => r.EventId).ShouldBe([1L, 4294967297L]);
    }

    [Test]
    public async Task LabelerControlsEligibility()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var f = new PickupFixture(schema.ConnectionString);
        await using var h = await f.Start();
        var id = await f.BoardAsync(options: Enabled + "\noperator_logins: [operator]");
        f.Permissions["user8"] = (8, "admin");
        f.Permissions["user9"] = (9, "read");
        f.Permissions["user10"] = (11, "write");
        f.Add(1);
        f.Add(2, f.Grant(2, 8));
        f.Add(3, f.Grant(30), f.Grant(3, 9, 2));
        f.Issues[3] = Issue(3, author: "operator");
        f.Add(4, f.Grant(4, 10));
        await f.Tick(h);
        await f.Tick(h);
        var rows = await f.Ledger();
        rows.Length.ShouldBe(4);
        rows.Single(r => r.EventId == 4).Disposition.ShouldBe(ReviewPickupDisposition.Ignored);
        rows.Where(r => r.Disposition == ReviewPickupDisposition.Pending).Select(r => r.ActorId).ShouldBe([7L,8L]);
        foreach (var (issue, actor) in new[] { (3,9), (4,10) })
            f.Log.Entries.Count(e => e.Message.Contains($"acme/app#{issue} event {issue} actor {actor} denied:")).ShouldBe(1);
        f.Add(5, f.Grant(5, 8));
        await f.Save(id, Enabled + "\nreview_pickup_actors: []");
        await f.Tick(h);
        (await f.Ledger()).Count(r => r.EventId == 5 && r.Disposition == ReviewPickupDisposition.Pending).ShouldBe(0);
        await f.Save(id, Enabled + "\nreview_pickup_actors: [9]");
        f.Add(6, f.Grant(6, 9));
        f.Add(7);
        await f.Tick(h);
        (await f.Ledger()).Where(r => r.Disposition == ReviewPickupDisposition.Pending)
            .Select(r => r.EventId).ShouldBe([1L, 2L, 6L]);
        foreach (var invalid in new[] { "[0]", "[-1]", "[x]", "7", "[[7]]", "{}" })
            await Should.ThrowAsync<ValidationException>(() => f.Save(id, Enabled + "\nreview_pickup_actors: " + invalid));
        await f.Save(id, Enabled);
        f.Add(8, f.Grant(8, 12));
        f.Respond = (path, _) => path.Contains("/user12/") ? new(HttpStatusCode.Forbidden) : null;
        await f.Tick(h);
        (await f.Ledger()).ShouldNotContain(r => r.EventId == 8);
        f.Respond = null;
        f.Permissions["user12"] = (12, "write");
        await f.Tick(h);
        (await f.Ledger()).Single(r => r.EventId == 8).Disposition.ShouldBe(ReviewPickupDisposition.Pending);
    }

    [Test]
    public async Task IncompletePollRecoversWithoutChangingImports()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var f = new PickupFixture(schema.ConnectionString);
        await using var h = await f.Start();
        var board = await f.BoardAsync();
        var other = await f.BoardAsync("acme/other");
        f.Add(1, Enumerable.Repeat(f.Grant(1), 100).ToArray());
        f.Respond = (path, _) =>
        {
            if (path.Contains("/other/issues?") && path.Contains("labels=")) return Json(new[] { Issue(2) });
            if (path.Contains("/other/issues/2/events")) return Json(new[] { f.Grant(2) });
            if (path.Contains("/app/issues?state=open&per_page=100")) return Json(new[] { Issue(9, tags: []) });
            return path.EndsWith("events?per_page=100&page=2") ? new(HttpStatusCode.ServiceUnavailable) : null;
        };
        await f.Tick(h);
        (await f.Ledger()).Any(r => r.BoardId == other).ShouldBeTrue();
        (await f.Ledger()).Count(r => r.BoardId == board).ShouldBe(0);
        await using var db = f.Db();
        (await db.ExternalIssueRefs.AnyAsync(r => r.ExternalId == "acme/app#9")).ShouldBeTrue();
        f.Imports.ShouldBe(2);
        f.Respond = null;
        await f.Tick(h, 4);
        f.Lists.ShouldBe(2);
        f.Budgets.Clear();
        await f.Tick(h, 1);
        (await f.Ledger()).Single(r => r.BoardId == board).Disposition.ShouldBe(ReviewPickupDisposition.Pending);
        f.Budgets.GroupBy(b => b).Count(g => g.Count() >= 4).ShouldBe(2);
        await f.Save(other, "review_pickup_accept_spend: false", "acme/other");
        f.Add(3);
        var expired = false;
        f.Respond = (path, ct) =>
        {
            if (!path.Contains("/events")) return null;
            f.Clock.Advance(TimeSpan.FromSeconds(120));
            expired = ct.IsCancellationRequested;
            ct.ThrowIfCancellationRequested();
            return null;
        };
        await f.Tick(h);
        expired.ShouldBeTrue();
        (await f.Ledger()).ShouldNotContain(r => r.IssueNumber == 3);
        using var shutdown = new CancellationTokenSource();
        f.Respond = (path, ct) =>
        {
            if (path.Contains("labels=")) shutdown.Cancel();
            ct.ThrowIfCancellationRequested();
            return null;
        };
        await Should.ThrowAsync<OperationCanceledException>(() => f.Tick(h, 5, shutdown.Token));
        shutdown.IsCancellationRequested.ShouldBeTrue();
        f.Requests.ShouldAllBe(r => r.StartsWith("GET "));
    }
}
