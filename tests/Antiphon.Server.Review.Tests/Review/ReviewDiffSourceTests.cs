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

    [Test]
    public async Task GH296_patches_that_cover_every_changed_file_come_before_the_mirror_and_partial_ones_only_after_it()
    {
        var mirrorRoot = Path.Combine(Path.GetTempPath(), "antiphon-mirrors");
        var checkout = new DiffingCheckout("mirror diff");
        var (walk, host) = Walk(failure: (_, _) => TooLarge, checkout, new ReviewAgentSettings { MirrorRoot = mirrorRoot });
        host.PatchDiff = (_, _) => new CodeHostPatchDiff(Diff, []);

        (await walk.DiffAsync(walk.WholeRange, CancellationToken.None)).ShouldBe(Diff);
        walk.DiffSourceOf(walk.WholeRange).ShouldBe(ReviewDiffSources.Patches);
        checkout.Calls.ShouldBeEmpty("complete patches need no mirror");
        ReviewDiffSources.Note(ReviewDiffSources.Patches).ShouldBe("from the changed files' patches (the code host refused the diff as too large)");

        var (partial, partialHost) = Walk(failure: (_, _) => TooLarge, checkout, new ReviewAgentSettings { MirrorRoot = mirrorRoot });
        partialHost.PatchDiff = (_, _) => new CodeHostPatchDiff(Diff, ["src/Huge.cs"]);
        (await partial.DiffAsync(partial.WholeRange, CancellationToken.None)).ShouldBe("mirror diff", "patches missing a file lose to the mirror");
        partial.DiffSourceOf(partial.WholeRange).ShouldBe(ReviewDiffSources.Mirror);

        var (bare, bareHost) = Walk(failure: (_, _) => TooLarge);
        bareHost.PatchDiff = (_, _) => new CodeHostPatchDiff(Diff, ["src/Huge.cs"]);
        (await bare.DiffAsync(bare.WholeRange, CancellationToken.None)).ShouldBe(Diff, "without a mirror the partial patches are better than nothing");
        bare.DiffSourceOf(bare.WholeRange).ShouldBe(ReviewDiffSources.Patches);
    }

    [Test]
    public void GH296_a_file_patch_becomes_a_git_diff_section_keyed_by_its_path()
    {
        const string hunk = "@@ -1 +1 @@\n-old\n+new";
        var sections = ReviewDiffAnchors.Sections(string.Concat(
            Antiphon.Server.Infrastructure.Review.GitHubCodeHost.PatchSection(new("src/Mod.cs", CodeHostFileStatus.Modified, 1, 1), hunk),
            Antiphon.Server.Infrastructure.Review.GitHubCodeHost.PatchSection(new("src/New.cs", CodeHostFileStatus.Added, 1, 0), "@@ -0,0 +1 @@\n+new\n"),
            Antiphon.Server.Infrastructure.Review.GitHubCodeHost.PatchSection(new("src/Gone.cs", CodeHostFileStatus.Deleted, 0, 1), "@@ -1 +0,0 @@\n-old"),
            Antiphon.Server.Infrastructure.Review.GitHubCodeHost.PatchSection(
                new("src/Moved.cs", CodeHostFileStatus.Renamed, 1, 1, PreviousPath: "src/Old.cs"), hunk)));

        sections["src/Mod.cs"].ShouldBe("diff --git a/src/Mod.cs b/src/Mod.cs\n--- a/src/Mod.cs\n+++ b/src/Mod.cs\n@@ -1 +1 @@\n-old\n+new\n");
        sections["src/New.cs"].ShouldStartWith("diff --git a/src/New.cs b/src/New.cs\nnew file mode 100644\n--- /dev/null\n+++ b/src/New.cs\n");
        sections.ShouldContainKey("src/Moved.cs");
        sections["src/Moved.cs"].ShouldContain("rename from src/Old.cs\nrename to src/Moved.cs\n");
        ReviewProxyAnchor.RightSideLines(sections["src/Mod.cs"])["src/Mod.cs"].ShouldBe([(1, "new")]);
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
