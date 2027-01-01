using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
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

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<IDataProtectionProvider>();
            services.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
            services.RemoveAll<IReviewRepoAccess>();
            services.AddSingleton<IReviewRepoAccess>(RepoAccess);
            services.PostConfigure<ReviewSettings>(s =>
            {
                s.AllowViewerHeader = true;
                s.DefaultViewerLogin = null;
                s.HeaderViewerRequiredRepoPermission = "write";
            });
        }
    }
}
