using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2412: <see cref="ReviewService.SyncThreadsAsync"/> records a PR comment that names a summary-only finding
/// when the thread list is empty or the thread read fails, and a listing failure keeps a thread reply already added.
/// </summary>
[Category("Integration")]
[NotInParallel("c2412-reply-sync")]
[ParallelLimiter<ProcessSpawnLimit>]
[ClassDataSource<ReviewConversationReplySyncTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ReviewConversationReplySyncTests(ReviewConversationReplySyncTests.Factory factory)
{
    private const string Body = "F8: fixed in abc1234";
    private static readonly DateTime Stamp = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Empty_thread_list_still_records_the_named_comment()
    {
        var empty = await Sync(241210, Stamp, host =>
            host.Comment(241210, "c-empty", "author", "OWNER", Body, Stamp.AddMinutes(5)));
        empty.Count.ShouldBe(1, string.Join(" | ", empty.Select(e => $"{e.ActorLogin} {e.Action} {e.ImportedCommentId} {e.CreatedAt:O}: {e.Text}")));
        empty[0].ActorLogin.ShouldBe("author");
        empty[0].Text.ShouldContain("F8: fixed in abc1234");
        empty[0].Text.ShouldContain("(pr comment ");

        var thrown = await Sync(241211, Stamp.AddHours(1), host =>
        {
            host.ListReviewThreadsFailure = new CodeHostException(CodeHostFailureKind.Unavailable, "threads down");
            host.Comment(241211, "c-threads-down", "author", "OWNER", Body, Stamp.AddHours(1).AddMinutes(5));
        });
        thrown.Count.ShouldBe(1);
        thrown[0].Text.ShouldContain("(pr comment ");

        var login = await Sync(241212, Stamp.AddHours(2), host =>
        {
            host.PostingLoginFailure = new CodeHostException(CodeHostFailureKind.Unavailable, "login down");
            host.Comment(241212, "c-login-down", "author", "OWNER", Body, Stamp.AddHours(2).AddMinutes(5));
        });
        login.Count.ShouldBe(0);

        var prDown = await Sync(241213, Stamp.AddHours(3), host =>
        {
            host.PullRequestFailure = new CodeHostException(CodeHostFailureKind.Unavailable, "pr down");
            var at = Stamp.AddHours(3).AddMinutes(5);
            host.Comment(241213, "c-owner", "owner", "OWNER", Body, at);
            host.Comment(241213, "c-none", "stranger", "NONE", Body, at);
            host.Comment(241213, "c-contrib", "contributor", "CONTRIBUTOR", Body, at);
        });
        prDown.Count.ShouldBe(1);
        prDown[0].ActorLogin.ShouldBe("owner");
    }

    [Test]
    public async Task Review_list_failure_keeps_the_thread_reply()
    {
        var reviewDown = await Sync(241214, Stamp.AddHours(4), host => ArmThread(host, 241214, Stamp.AddHours(4), reviewsFail: true));
        AssertThreadOnly(reviewDown);

        var commentDown = await Sync(241215, Stamp.AddHours(5), host => ArmThread(host, 241215, Stamp.AddHours(5), commentsFail: true));
        AssertThreadOnly(commentDown);
    }

    private static void ArmThread(ScriptedCodeHost host, int number, DateTime created, bool reviewsFail = false, bool commentsFail = false)
    {
        host.Threads[number] =
        [
            new CodeHostReviewThread("t-" + number, false, false, "src/App.csproj", 12,
            [
                new CodeHostThreadComment("c-bot-" + number, "antiphon[bot]", "**F8** package bump", created, null),
                new CodeHostThreadComment("c-human-" + number, "author", "Fixed in abc1234", created.AddMinutes(1), null),
            ]),
        ];
        host.Comment(number, "c-named-" + number, "author", "OWNER", Body, created.AddMinutes(5));
        host.SubmittedReview(number, "r-named-" + number, "author", "OWNER", Body, "COMMENTED", created.AddMinutes(5));
        if (reviewsFail)
            host.ListSubmittedReviewsFailure = new CodeHostException(CodeHostFailureKind.Unavailable, "reviews down");
        if (commentsFail)
            host.ListConversationCommentsFailure = new CodeHostException(CodeHostFailureKind.Unavailable, "comments down");
    }

    private static void AssertThreadOnly(IReadOnlyList<ReviewFindingEvent> events)
    {
        var evt = events.ShouldHaveSingleItem();
        evt.Text.ShouldContain("Fixed in abc1234");
        evt.Text.ShouldNotContain("(pr review ");
        evt.Text.ShouldNotContain("(pr comment ");
    }

    private async Task<IReadOnlyList<ReviewFindingEvent>> Sync(int number, DateTime created, Action<ScriptedCodeHost> arrange)
    {
        var host = factory.Host;
        host.ListReviewThreadsFailure = null;
        host.PostingLoginFailure = null;
        host.PullRequestFailure = null;
        host.ListConversationCommentsFailure = null;
        host.ListSubmittedReviewsFailure = null;
        host.Open(number, "widgets", "author", new string('a', 40), new string('b', 40), [], "");
        arrange(host);

        var run = new ReviewRun
        {
            Id = Guid.NewGuid(),
            Status = ReviewRunStatus.AwaitingFixes,
            Stage = ReviewStage.Review,
            DryRun = false,
            Round = 1,
            StartedAt = created,
            UpdatedAt = created,
            Subject = new ReviewSubject
            {
                Id = Guid.NewGuid(),
                Host = ReviewHost.GitHub,
                Repo = "acme/widgets",
                PrNumber = number,
                Title = "widgets",
                AuthorLogin = "author",
                CreatedAt = created,
                BaseSha = new string('a', 40),
                HeadSha = new string('b', 40),
            },
        };
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            Key = "F8",
            Severity = ReviewSeverity.Major,
            FilePath = "src/App.csproj",
            LineStart = 12,
            Anchor = "PackageReference",
            Title = "unrelated package bump on a reference that is still declared twice",
            Body = "The duplicate entries are still declared.",
            Status = ReviewFindingStatus.Open,
            CreatedAt = created,
            UpdatedAt = created,
            ExternalCommentId = host.Threads.ContainsKey(number) ? "c-bot-" + number : null,
        };
        run.Findings.Add(finding);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();
        var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer("ops", null, []));
        try
        {
            await service.SyncThreadsAsync(run, created.AddHours(2), CancellationToken.None);
            if (db.ChangeTracker.HasChanges())
                await db.SaveChangesAsync();
        }
        catch (CodeHostException)
        {
            // A listing exception that leaves SyncThreadsAsync is not saved, so a thread reply added before it is gone.
        }

        await using var read = factory.Services.CreateAsyncScope();
        var readDb = read.ServiceProvider.GetRequiredService<AppDbContext>();
        return await readDb.ReviewFindingEvents.AsNoTracking().Where(e => e.FindingId == finding.Id).ToListAsync();
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        internal ScriptedCodeHost Host { get; } = new();

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            services.PostConfigure<ReviewExecutorSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewPollingSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewSettings>(options =>
            {
                options.AllowViewerHeader = true;
                options.DefaultViewerLogin = "ops";
            });
        }
    }
}
