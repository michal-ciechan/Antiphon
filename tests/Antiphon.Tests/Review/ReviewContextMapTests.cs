using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #274: the per-repository context-miss map ranks files, folders and search patterns by distinct pull requests weighted by age (an
/// eval replay under an alias counts as the pull request it replays), keeps a held file a reviewer opened as held and used, lists pins and
/// excludes, and feeds the context plan's history: repo-wide or own-pull-request items and pins, never excluded ones.
/// </summary>
[Category("Unit")]
public class ReviewContextMapTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Guid RunA = Guid.NewGuid(), RunB = Guid.NewGuid(), RunC = Guid.NewGuid(), RunD = Guid.NewGuid();

    private static readonly ReviewContextMapSettings Settings = new()
    {
        HalfLifeDays = 14, MinPullRequests = 2, Aliases = [new() { Alias = "acme/widgets-eval", Repo = "acme/widgets" }],
    };

    private static ReviewContextMapRead Read(Guid run, string repo, int pr, string path, bool inPack, int daysAgo, string group = "deep") =>
        new(run, 1, group, repo, pr, path, 2, 0, inPack, inPack ? "full" : null, Now.AddDays(-daysAgo));

    private static readonly ReviewContextMapRead[] Reads =
    [
        Read(RunA, "acme/widgets", 10, "src/Cache/Hydrator.cs", false, 0),
        Read(RunB, "acme/widgets-eval", 10, "src/Cache/Hydrator.cs", false, 0, "security"),
        Read(RunC, "acme/widgets", 11, "src/Cache/Hydrator.cs", false, 14),
        Read(RunC, "acme/widgets", 11, "src/Billing/Tax.cs", true, 14),
        Read(RunD, "acme/widgets", 12, "src/Old.cs", false, 28),
    ];

    private static readonly ReviewContextMapSearch[] Searches =
    [
        new(RunA, 1, "deep", "acme/widgets", 10, "grep", "src/Billing", "RoundTax", Now),
        new(RunC, 1, "deep", "acme/widgets", 11, "grep", null, "RoundTax", Now.AddDays(-14)),
    ];

    private static ReviewContextMapPin Pin(string kind, string key, string action) =>
        new() { Id = Guid.NewGuid(), Repo = "acme/widgets", Kind = kind, Key = key, Action = action, SetBy = "dana", CreatedAt = Now };

    private static readonly ReviewContextMapPin[] Pins =
    [
        Pin(ReviewContextMap.File, "src/Old.cs", ReviewContextMapPin.Exclude), Pin(ReviewContextMap.File, "src/Pinned.cs", ReviewContextMapPin.Pin),
    ];

    [Test]
    public void Items_rank_by_decayed_distinct_pull_requests_with_held_and_used_files_pins_and_excludes()
    {
        var items = ReviewContextMap.Items(Reads, Searches, Pins, Settings, Now);
        ReviewContextMapItemDto Item(string kind, string key) => items.Single(i => i.Kind == kind && i.Key == key);

        (items[0].Key, items[0].Pin, items[0].PullRequests).ShouldBe(("src/Pinned.cs", "pin", 0), "a pin with no evidence is listed first");
        (items[^1].Key, items[^1].Pin).ShouldBe(("src/Old.cs", "exclude"), "an excluded item is listed last");

        var hydrator = Item(ReviewContextMap.File, "src/Cache/Hydrator.cs");
        (hydrator.Score, hydrator.PullRequests, hydrator.Runs, hydrator.OutsidePackRuns, hydrator.HeldRuns, hydrator.RepoWide)
            .ShouldBe((1.5, 2, 3, 3, 0, true), "the eval replay under the alias is the same pull request; 14 days old counts half");
        hydrator.Groups.ShouldBe(["deep", "security"]);
        hydrator.Evidence.Select(e => e.PrNumber).ShouldBe([10, 10, 11]);
        (hydrator.FirstSeen, hydrator.LastSeen).ShouldBe((Now.AddDays(-14), Now));

        var tax = Item(ReviewContextMap.File, "src/Billing/Tax.cs");
        (tax.Score, tax.HeldRuns, tax.HeldShare, tax.HeldAndUsed, tax.OutsidePackRuns, tax.RepoWide).ShouldBe((0.5, 1, 1.0, true, 0, false));

        var pattern = Item(ReviewContextMap.Pattern, "RoundTax");
        (pattern.Score, pattern.PullRequests, pattern.OutsidePackRuns).ShouldBe((1.5, 2, 2));
        Item(ReviewContextMap.Folder, "src/Billing").PullRequests.ShouldBe(2, "a searched directory and a read file's folder are one folder");
        Item(ReviewContextMap.Folder, "src/Cache").Score.ShouldBe(1.5);
        Item(ReviewContextMap.File, "src/Old.cs").Score.ShouldBe(0.25);
    }

    [Test]
    public void History_takes_repo_wide_and_own_pull_request_files_and_pins_and_never_excluded_ones()
    {
        ReviewContextMap.History(Reads, Pins, Settings, "acme/widgets", 13, Guid.NewGuid(), 1, Now, 20)
            .Select(h => (h.Path, h.Runs, h.PullRequests, h.HeldRuns, h.Pinned))
            .ShouldBe([("src/Pinned.cs", 0, 0, 0, true), ("src/Cache/Hydrator.cs", 3, 2, 0, false)]);

        ReviewContextMap.History(Reads, [.. Pins, Pin(ReviewContextMap.Folder, "src/Cache", ReviewContextMapPin.Exclude)], Settings, "acme/widgets", 13,
            Guid.NewGuid(), 1, Now, 20).Select(h => h.Path).ShouldBe(["src/Pinned.cs"], "a file under an excluded folder is never a candidate");

        ReviewContextMap.History(Reads, [], Settings, "acme/widgets-eval", 11, Guid.NewGuid(), 1, Now, 20)
            .Select(h => (h.Path, h.HeldRuns)).ShouldBe([("src/Cache/Hydrator.cs", 0), ("src/Billing/Tax.cs", 1)],
                "the pull request's own held file stays, as held and used");

        ReviewContextMap.History(Reads, [], Settings, "acme/widgets", 11, RunC, 1, Now, 20).ShouldBeEmpty(
            "the run's own current iteration is not its history: what is left is one other pull request's");
        ReviewContextMap.History(Reads, Pins, Settings, "acme/widgets", 13, Guid.NewGuid(), 1, Now, 1).Select(h => h.Path).ShouldBe(["src/Pinned.cs"]);
    }

    [Test]
    public void Aliases_share_one_map_and_bad_settings_are_refused_with_their_key()
    {
        Settings.Canonical("Acme/Widgets-Eval").ShouldBe("acme/widgets");
        Settings.Canonical("acme/other").ShouldBe("acme/other");
        Settings.Names("acme/widgets").ShouldBe(["acme/widgets", "acme/widgets-eval"]);

        var validator = new ReviewContextMapSettingsValidator();
        validator.Validate(null, new ReviewContextMapSettings()).Succeeded.ShouldBeTrue();
        var failed = validator.Validate(null, new ReviewContextMapSettings
        {
            HalfLifeDays = 0, MinPullRequests = 0,
            Aliases = [new() { Alias = "a/b", Repo = "A/B" }, new() { Alias = "nope", Repo = "c/d" }, new() { Alias = "a/b", Repo = "c/d" }],
        });
        failed.Failures!.ShouldBe([
            "Review:ContextMap:HalfLifeDays must be between 0.5 and 3650.", "Review:ContextMap:MinPullRequests must be between 1 and 100.",
            "Review:ContextMap:Aliases:0 maps a/b to itself.", "Review:ContextMap:Aliases:1 needs Alias and Repo as owner/name.",
            "Review:ContextMap:Aliases names a/b more than once.",
        ]);
    }
}
