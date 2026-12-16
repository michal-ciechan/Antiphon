using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #295: GitHub refuses a pull request's diff past 300 files (406 too large) while its compare still renders it, so a run reads a
/// refused pull request diff from compare, then from the server's git mirror, and says where it read it.
/// </summary>
[Category("Unit")]
public sealed class ReviewDiffSourceTests
{
    private static readonly string BaseSha = new('a', 40);
    private static readonly string HeadSha = new('b', 40);
    private const string Diff = "diff --git a/src/A.cs b/src/A.cs\n--- a/src/A.cs\n+++ b/src/A.cs\n@@ -1 +1 @@\n-old\n+new\n";
    private static readonly CodeHostException TooLarge = new(CodeHostFailureKind.TooLarge, "diff too large");

    [Test]
    public async Task The_pull_request_diff_is_read_as_before_and_named_as_such()
    {
        var (walk, _) = Walk(failure: null);

        (await walk.DiffAsync(walk.WholeRange, CancellationToken.None)).ShouldBe(Diff);
        walk.DiffSourceOf(walk.WholeRange).ShouldBe(ReviewDiffSources.PullRequest);
        ReviewDiffSources.Note(ReviewDiffSources.PullRequest).ShouldBeNull("the usual source needs no note");
    }

    [Test]
    public async Task A_refused_pull_request_diff_is_read_from_compare()
    {
        var (walk, host) = Walk(failure: (target, _) => target.PinnedRange ? null : TooLarge);

        (await walk.DiffAsync(walk.WholeRange, CancellationToken.None)).ShouldBe(Diff);
        walk.DiffSourceOf(walk.WholeRange).ShouldBe(ReviewDiffSources.Compare);
        ReviewDiffSources.Note(ReviewDiffSources.Compare).ShouldBe("from compare (GitHub refused the pull request diff as too large)");
        host.TargetDiffFailure = (_, _) => throw new InvalidOperationException("read once");
        (await walk.DiffAsync(walk.WholeRange, CancellationToken.None)).ShouldBe(Diff, "the walk keeps the diff it read");
    }

    [Test]
    public async Task When_compare_refuses_too_the_server_mirror_renders_it_and_without_a_mirror_there_is_none()
    {
        var checkout = new DiffingCheckout("mirror diff");
        var mirrorRoot = Path.Combine(Path.GetTempPath(), "antiphon-mirrors");
        var (walk, _) = Walk(failure: (_, _) => TooLarge, checkout, new ReviewAgentSettings { MirrorRoot = mirrorRoot });

        (await walk.DiffAsync(walk.WholeRange, CancellationToken.None)).ShouldBe("mirror diff");
        walk.DiffSourceOf(walk.WholeRange).ShouldBe(ReviewDiffSources.Mirror);
        checkout.Calls.ShouldHaveSingleItem().ShouldBe((ReviewAgentSettings.MirrorPath(mirrorRoot, "acme/widgets")!, true, 7, BaseSha, HeadSha));

        var (bare, _) = Walk(failure: (_, _) => TooLarge);
        (await bare.DiffAsync(bare.WholeRange, CancellationToken.None)).ShouldBeNull();
        bare.DiffSourceOf(bare.WholeRange).ShouldBe(ReviewDiffSources.None);

        var failing = new DiffingCheckout(null) { Failure = "git diff failed" };
        var (broken, _) = Walk(failure: (_, _) => TooLarge, failing, new ReviewAgentSettings { MirrorRoot = mirrorRoot });
        (await broken.DiffAsync(broken.WholeRange, CancellationToken.None)).ShouldBeNull();
        broken.Warnings.ShouldContain(w => w.Contains("git diff failed"));
    }

    private static (ReviewWalk Walk, ScriptedCodeHost Host) Walk(Func<CodeHostTarget, CodeHostRange, CodeHostException?>? failure,
        IReviewCheckout? checkout = null, ReviewAgentSettings? agents = null)
    {
        var host = new ScriptedCodeHost();
        host.Open(7, "Change A", "dana", BaseSha, HeadSha, [new CodeHostChangedFile("src/A.cs", CodeHostFileStatus.Modified, 1, 1)], Diff);
        host.TargetDiffFailure = failure;
        var hosts = new ReviewCodeHostSettings();
        hosts.ApplyDefaults();
        var services = new ServiceCollection().AddSingleton(new CodeHostRouter([host], Options.Create(hosts)));
        if (checkout is not null)
            services.AddSingleton(checkout);
        if (agents is not null)
            services.AddSingleton(Options.Create(agents));
        var run = new ReviewRun { Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 7, BaseSha = BaseSha, HeadSha = HeadSha } };
        var iteration = new ReviewIteration { Iteration = 1, BaseSha = BaseSha, HeadSha = HeadSha };
        return (new ReviewWalk(services.BuildServiceProvider(), null!, null!, run, iteration, ReviewWorkflowYaml.LoadDefault(), TimeProvider.System), host);
    }

    private sealed class DiffingCheckout(string? diff) : IReviewCheckout
    {
        public List<(string Path, bool CreateMirror, int? Pr, string From, string Head)> Calls { get; } = [];

        public string? Failure { get; init; }

        public Task<string?> DiffAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string fromSha, string headSha, CancellationToken ct)
        {
            Calls.Add((repoPath, remote?.CreateMirror == true, prNumber, fromSha, headSha));
            return Failure is { } failure ? throw new ReviewAgentRunnerException(failure) : Task.FromResult(diff);
        }

        public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task RemoveAsync(string repoPath, string directory, CancellationToken ct) => Task.CompletedTask;
    }
}
