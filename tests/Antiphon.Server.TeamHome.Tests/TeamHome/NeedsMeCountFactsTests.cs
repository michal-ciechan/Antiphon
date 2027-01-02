using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>
/// CARD-2933: the header's Needs me count reads review gates and my changes without the queue's and the runs list's
/// enrichment: the same ids in the same order and the same newest five as the Me page, and no header-viewer permission
/// probe (the page asks the code host once per repository; the count never does).
/// </summary>
[Category("Integration")]
[NotInParallel]
[ClassDataSource<NeedsMeCountFactsTests.Factory>(Shared = SharedType.PerClass)]
public sealed class NeedsMeCountFactsTests(NeedsMeCountFactsTests.Factory factory)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    [Test]
    public async Task The_count_matches_the_page_for_gates_and_changes_and_asks_the_code_host_nothing()
    {
        var me = $"c2933.{Guid.NewGuid():N}"[..20];
        var repo = $"octo/c2933-{Guid.NewGuid():N}"[..24];
        var now = DateTime.UtcNow;
        var assigned = Run(repo, "someone-else", "Assigned to me", 1, now.AddHours(-30), ReviewRunStatus.AtGate);
        var fresh = Run(repo, "someone-else", "Also assigned, newer", 2, now.AddMinutes(-5), ReviewRunStatus.AtGate);
        var mineToo = Run(repo, me, "My own PR waits on others", 3, now.AddHours(-2), ReviewRunStatus.AtGate);
        var fixes = Run(repo, me, "My change waiting for fixes", 4, now.AddHours(-1), ReviewRunStatus.AwaitingFixes);
        var fixedAll = Run(repo, me, "My change with nothing open", 5, now.AddHours(-1), ReviewRunStatus.AwaitingFixes);
        var gates = new[] { assigned, fresh, mineToo }.Select(run => new ReviewGate
        {
            Id = Guid.NewGuid(), RunId = run.Id, Kind = ReviewGateKind.ApprovalGate, Status = ReviewQueueItemStatus.Assigned,
            AssigneeLogin = me, OpenedAt = run.UpdatedAt,
        }).ToList();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var run in new[] { assigned, fresh, mineToo, fixes, fixedAll })
                db.AddRange(run.Subject, run);
            db.AddRange(gates);
            db.Add(new ReviewFinding
            {
                Id = Guid.NewGuid(), RunId = fixes.Id, Key = "F1", Title = "Null check", Body = "b", FilePath = "a.cs", Anchor = "a",
                Status = ReviewFindingStatus.Open, CreatedAt = now, UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Review-Viewer", me);
        var page = (await client.GetFromJsonAsync<NeedsMeDto>("/api/needs-me", Json))!;
        page.Items.Select(i => i.Id).ShouldBe([$"gate:{gates[0].Id:D}", $"gate:{gates[1].Id:D}", $"change:{fixes.Id:D}"], ignoreOrder: true);
        factory.RepoAccess.Calls.ShouldBeGreaterThan(0);
        var probes = factory.RepoAccess.Calls;

        var count = (await client.GetFromJsonAsync<NeedsMeCountDto>("/api/needs-me/count", Json))!;

        factory.RepoAccess.Calls.ShouldBe(probes);
        count.Count.ShouldBe(page.Count);
        count.Ids.ShouldBe(page.Items.Select(i => i.Id));
        count.Newest.Select(n => (n.Id, n.Title, n.Link, n.Since)).ShouldBe(
            page.Items.OrderByDescending(i => i.Since).Take(5).Select(i => (i.Id, i.Title, i.Link, i.Since)));
    }

    /// <summary>
    /// CARD-2933 review: more than five items (the newest five), a change linked to my task but opened by someone else, and the
    /// latest fix deciding: a change whose latest fix is still working is left out, one whose earlier fix was working but whose
    /// latest fix finished is counted. The header and the page agree on all of it.
    /// </summary>
    [Test]
    public async Task The_count_keeps_the_newest_five_reads_linked_changes_and_follows_the_latest_fix()
    {
        var me = $"c2933.{Guid.NewGuid():N}"[..20];
        var repo = $"octo/c2933-{Guid.NewGuid():N}"[..24];
        var now = DateTime.UtcNow;
        var gated = Enumerable.Range(1, 6)
            .Select(n => Run(repo, "someone-else", $"Gate {n}", n, now.AddMinutes(-10 * n), ReviewRunStatus.AtGate)).ToList();
        var gates = gated.Select(run => new ReviewGate
        {
            Id = Guid.NewGuid(), RunId = run.Id, Kind = ReviewGateKind.ApprovalGate, Status = ReviewQueueItemStatus.Assigned,
            AssigneeLogin = me, OpenedAt = run.UpdatedAt,
        }).ToList();
        var linked = Run(repo, "someone-else", "Built by my agent, opened by a colleague", 20, now.AddMinutes(-3), ReviewRunStatus.AwaitingFixes);
        var beingFixed = Run(repo, me, "An agent is fixing it", 21, now.AddMinutes(-4), ReviewRunStatus.AwaitingFixes);
        var fixedBefore = Run(repo, me, "Its last fix finished", 22, now.AddMinutes(-2), ReviewRunStatus.AwaitingFixes);
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = $"c2933-{Guid.NewGuid():N}"[..14], Slug = $"c2933-{Guid.NewGuid():N}"[..14],
            WorkingDirectory = Path.GetTempPath(), Details = "fixes", Status = AgentStatus.Idle, IsPoolDelegate = true, CreatedAt = now,
            UpdatedAt = now,
        };
        AgentTask NewTask(AgentTaskStatus status)
        {
            var task = new AgentTask
            {
                Id = Guid.NewGuid(), Title = "Fix it", Goal = "Fix it", WorkingDirectory = agent.WorkingDirectory, Status = status,
                Role = AgentTaskRole.Code, AgentId = agent.Id, OwnerLogin = me, CreatedAt = now,
            };
            task.RootTaskId = task.Id;
            return task;
        }
        var builder = NewTask(AgentTaskStatus.Succeeded);
        var oldDone = NewTask(AgentTaskStatus.Succeeded);
        var nowWorking = NewTask(AgentTaskStatus.Working);
        var oldWorking = NewTask(AgentTaskStatus.Working);
        var nowDone = NewTask(AgentTaskStatus.Succeeded);
        ChangeFix Fix(ReviewRun run, AgentTask task, int minutesAgo) => new()
        {
            Id = Guid.NewGuid(), RunId = run.Id, Repo = repo, PrNumber = run.Subject.PrNumber, Round = 1, HeadSha = run.Subject.HeadSha,
            StartedBy = me, Reason = "findings", AgentTaskId = task.Id, CreatedAt = now.AddMinutes(-minutesAgo),
        };
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var run in gated.Append(linked).Append(beingFixed).Append(fixedBefore))
                db.AddRange(run.Subject, run);
            db.AddRange(gates);
            foreach (var run in new[] { linked, beingFixed, fixedBefore })
                db.Add(Finding(run, now));
            db.Agents.Add(agent);
            db.AgentTasks.AddRange(builder, oldDone, nowWorking, oldWorking, nowDone);
            db.Add(new ChangeLink
            {
                Id = Guid.NewGuid(), Repo = repo, PrNumber = 20, HeadRef = "feat", AgentTaskId = builder.Id, OwnerLogin = me,
                Source = ChangeLink.SourceDetected, CreatedAt = now, UpdatedAt = now,
            });
            db.AddRange(Fix(beingFixed, oldDone, 60), Fix(beingFixed, nowWorking, 30), Fix(fixedBefore, oldWorking, 60),
                Fix(fixedBefore, nowDone, 30));
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Review-Viewer", me);
        var page = (await client.GetFromJsonAsync<NeedsMeDto>("/api/needs-me", Json))!;
        var ids = page.Items.Select(i => i.Id).ToList();
        ids.ShouldContain($"change:{linked.Id:D}");
        ids.ShouldContain($"change:{fixedBefore.Id:D}");
        ids.ShouldNotContain($"change:{beingFixed.Id:D}");
        ids.Count.ShouldBe(8);

        var count = (await client.GetFromJsonAsync<NeedsMeCountDto>("/api/needs-me/count", Json))!;

        count.Count.ShouldBe(page.Count);
        count.Ids.ShouldBe(ids);
        count.Newest.Count.ShouldBe(5);
        count.Newest.Select(n => (n.Id, n.Title, n.Link, n.Since)).ShouldBe(
            page.Items.OrderByDescending(i => i.Since).Take(5).Select(i => (i.Id, i.Title, i.Link, i.Since)));
    }

    /// <summary>CARD-2933 review: a source that fails fails the count; it never answers with that source's items left out.</summary>
    [Test]
    public async Task A_failing_source_fails_the_count_instead_of_leaving_its_items_out()
    {
        var me = $"c2933.{Guid.NewGuid():N}"[..20];
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Review-Viewer", me);
        (await client.GetAsync("/api/needs-me/count")).IsSuccessStatusCode.ShouldBeTrue();

        factory.ChangesFail = true;
        try
        {
            (await client.GetAsync("/api/needs-me/count")).IsSuccessStatusCode.ShouldBeFalse();
        }
        finally
        {
            factory.ChangesFail = false;
        }
    }

    private static ReviewFinding Finding(ReviewRun run, DateTime now) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, Key = "F1", Title = "Null check", Body = "b", FilePath = "a.cs", Anchor = "a",
        Status = ReviewFindingStatus.Open, CreatedAt = now, UpdatedAt = now,
    };

    private static ReviewRun Run(string repo, string author, string title, int number, DateTime at, ReviewRunStatus status)
    {
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = repo, ProviderRepositoryKey = $"https://api.github.com/|{repo}",
            PrNumber = number, Title = title, AuthorLogin = author, OpenedByLogin = author, BaseRef = "main",
            HeadRef = "feat", BaseSha = new string('a', 40), HeadSha = new string('b', 40), CreatedAt = at,
        };
        return new ReviewRun
        {
            Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = status,
            Stage = ReviewStage.Review, StartedAt = at, UpdatedAt = at,
        };
    }

    /// <summary>Counts the header-viewer permission reads (GitHub #96), answering "write".</summary>
    public sealed class CountingRepoAccess : IReviewRepoAccess
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<ReviewRepositoryPermission?> GetPermissionAsync(string repo, GitHubSignInUser user, CancellationToken ct) =>
            Task.FromResult<ReviewRepositoryPermission?>(null);

        public Task<string?> GetLoginPermissionAsync(string repo, string login, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult<string?>("write");
        }

        public Task<string?> GetLoginPermissionAsync(string repo, string repositoryKey, string login, CancellationToken ct) =>
            GetLoginPermissionAsync(repo, login, ct);
    }

    /// <summary>Header viewers, with a required repository permission so each gate's canDecide asks the code host.</summary>
    public sealed class Factory : AntiphonWebAppFactory
    {
        public CountingRepoAccess RepoAccess { get; } = new();

        /// <summary>While set, the change store's link read fails (a failing source).</summary>
        public volatile bool ChangesFail;

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<IDataProtectionProvider>();
            services.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
            services.RemoveAll<IReviewRepoAccess>();
            services.AddSingleton<IReviewRepoAccess>(RepoAccess);
            services.RemoveAll<IChangeStore>();
            services.AddScoped<ChangeStore>();
            services.AddScoped(sp => FailingChanges.Wrap(sp.GetRequiredService<ChangeStore>(), this));
            services.PostConfigure<ReviewSettings>(s =>
            {
                s.AllowViewerHeader = true;
                s.DefaultViewerLogin = null;
                s.HeaderViewerRequiredRepoPermission = "write";
            });
        }
    }

    /// <summary>Passes every call to the real store, except the link read while <see cref="Factory.ChangesFail"/> is set.</summary>
    public class FailingChanges : DispatchProxy
    {
        private IChangeStore _inner = null!;
        private Factory _factory = null!;

        public static IChangeStore Wrap(IChangeStore inner, Factory factory)
        {
            var proxy = Create<IChangeStore, FailingChanges>();
            var self = (FailingChanges)(object)proxy;
            self._inner = inner;
            self._factory = factory;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (_factory.ChangesFail && targetMethod!.Name == nameof(IChangeStore.LinksAsync))
                return Task.FromException<List<ChangeLink>>(new InvalidOperationException("change store down"));
            try
            {
                return targetMethod!.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }
}
