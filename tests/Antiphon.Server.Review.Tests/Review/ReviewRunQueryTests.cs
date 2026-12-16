using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #280: the review list query syntax: reading it, its errors, and what each qualifier matches.</summary>
[Category("Unit")]
public sealed class ReviewRunQueryTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);

    private static readonly ReviewQueryContext Context = new("lee", ["acme/payments"],
        new Dictionary<string, IReadOnlySet<string>> { ["acme/payments"] = new HashSet<string>(["dana", "lee"], StringComparer.OrdinalIgnoreCase) },
        ["*[bot]", "ci-*"], Now);

    private static readonly ReviewRunSummaryDto Dana = Run(
        Subject(1, "dana", "acme/widgets", "Release the lease after the save") with { Labels = ["needs-review", "lease"], Size = "M" },
        ReviewRunStatus.AtGate, round: 4, open: 3, blockers: 1, majors: 2, cost: 6.5m, waiting: ReviewWaitingOn.Humans, started: Now.AddDays(-2),
        gate: new ReviewOpenGateDto(Guid.NewGuid(), ReviewGateKind.ApprovalGate, null, "Approval", null, Now) { AssigneeLogin = "lee" },
        viewerTeams: ["@acme/payments"], paused: new ReviewRunPauseDto("lee", Now, null));

    private static readonly ReviewRunSummaryDto Renovate = Run(
        Subject(2, "renovate[bot]", "acme/infra", "Bump Lease.Core to 2.1") with { IsDraft = true, Size = "XS" },
        ReviewRunStatus.AwaitingFixes, cost: 0.4m, waiting: ReviewWaitingOn.Author, started: Now.AddDays(-9));

    private static readonly ReviewRunSummaryDto Merged = Run(
        Subject(3, "ci-tagger", "other/tools", "Cut 1.4") with { Owners = [new ReviewOwnerDto("Team", "@acme/payments")] },
        ReviewRunStatus.Merged, open: 1, nits: 1);

    private static readonly ReviewRunSummaryDto[] All = [Dana, Renovate, Merged];

    [Test]
    [Arguments("", new[] { 1, 2, 3 })]
    [Arguments("-author:*[bot]", new[] { 1, 3 })]
    [Arguments("author:dana,ci-*", new[] { 1, 3 })]
    [Arguments("author:@acme/payments", new[] { 1 })]
    [Arguments("author:@payments", new[] { 1 })]
    [Arguments("author:@my-teams", new[] { 1 })]
    [Arguments("author:@me", new int[0])]
    // GitHub #280 follow-up: @name with no org and no known team of that slug is the login with a stray @.
    [Arguments("author:@dana", new[] { 1 })]
    [Arguments("author:@ci-*", new[] { 3 })]
    [Arguments("author:@nobody", new int[0])]
    [Arguments("repo:acme/*", new[] { 1, 2 })]
    [Arguments("repo:tools", new[] { 3 })]
    [Arguments("org:other", new[] { 3 })]
    [Arguments("owner:@acme/payments", new[] { 3 })]
    [Arguments("owner:@my-teams", new[] { 3 })]
    [Arguments("label:needs-*", new[] { 1 })]
    [Arguments("-label:lease", new[] { 2, 3 })]
    [Arguments("status:open", new[] { 1, 2 })]
    [Arguments("status:at-gate,merged", new[] { 1, 3 })]
    [Arguments("gate:approval", new[] { 1 })]
    [Arguments("gate:any", new[] { 1 })]
    [Arguments("waiting:me", new[] { 1 })]
    [Arguments("waiting:anyone", new[] { 1 })]
    [Arguments("waiting:author", new[] { 2 })]
    [Arguments("waiting:my-team", new[] { 1 })]
    [Arguments("severity:blocker", new[] { 1 })]
    [Arguments("severity:nit", new[] { 3 })]
    [Arguments("open:>0", new[] { 1, 3 })]
    [Arguments("open:1..3", new[] { 1, 3 })]
    [Arguments("blocker:>0", new[] { 1 })]
    [Arguments("round:>3", new[] { 1 })]
    [Arguments("cost:>5", new[] { 1 })]
    [Arguments("cost:<=$0.40", new[] { 2, 3 })]
    [Arguments("age:<7d", new[] { 1, 3 })]
    [Arguments("age:>1w", new[] { 2 })]
    [Arguments("paused:true", new[] { 1 })]
    [Arguments("paused:false", new[] { 2, 3 })]
    [Arguments("-paused:true", new[] { 2, 3 })]
    [Arguments("paused:true author:dana", new[] { 1 })]
    [Arguments("paused:true draft:true", new int[0])]
    [Arguments("draft:true", new[] { 2 })]
    [Arguments("bot:true", new[] { 2, 3 })]
    [Arguments("bot:false", new[] { 1 })]
    [Arguments("size:M", new[] { 1 })]
    [Arguments("size:xs,s", new[] { 2 })]
    [Arguments("lease", new[] { 1, 2 })]
    [Arguments("#3", new[] { 3 })]
    [Arguments("\"Cut 1.4\"", new[] { 3 })]
    [Arguments("lease -author:*[bot]", new[] { 1 })]
    [Arguments("author:dana OR draft:true", new[] { 1, 2 })]
    [Arguments("(author:dana OR draft:true) cost:<1", new[] { 2 })]
    [Arguments("-(author:dana OR draft:true)", new[] { 3 })]
    [Arguments("fix/pr-2", new[] { 2 })]
    public void Each_qualifier_and_combination_keeps_the_runs_it_names(string query, int[] numbers) =>
        All.Where(run => ReviewRunQuery.Parse(query).Matches(run, Context)).Select(run => run.Subject.PrNumber!.Value).ShouldBe(numbers);

    [Test]
    [Arguments("nope:1", "Unknown qualifier 'nope:'", 0)]
    [Arguments("status:pending", "use open, queued", 0)]
    [Arguments("round:>x", "'x' is not a number", 0)]
    [Arguments("age:<7y", "with a unit", 0)]
    [Arguments("paused:maybe", "use true or false", 0)]
    [Arguments("draft:maybe", "use true or false", 0)]
    [Arguments("author:", "needs a value", 0)]
    [Arguments("(author:dana", "A '(' is not closed", 0)]
    [Arguments("author:dana)", "A ')' has no '('", 11)]
    [Arguments("OR author:dana", "OR needs a term before it", 0)]
    [Arguments("author:dana OR", "OR needs a term after it", 12)]
    [Arguments("()", "The parentheses are empty", 0)]
    [Arguments("\"open quote", "A quote is not closed", 0)]
    public void A_query_that_does_not_read_names_what_is_wrong_and_where(string query, string message, int position)
    {
        var error = Should.Throw<ReviewQueryException>(() => ReviewRunQuery.Parse(query));
        error.Message.ShouldContain(message);
        error.Position.ShouldBe(position);
    }

    [Test]
    public void An_upper_case_qualifier_still_reads_and_OR_is_only_a_keyword_in_capitals()
    {
        ReviewRunQuery.Parse("AUTHOR:dana").Matches(Dana, Context).ShouldBeTrue();
        ReviewRunQuery.Parse("lease or bump").Matches(Dana, Context).ShouldBeFalse("lower-case or is a word to match");
        ReviewRunQuery.Parse("lease OR bump").Matches(Renovate, Context).ShouldBeTrue();
    }

    [Test]
    public void Team_members_are_read_only_when_the_query_names_a_team_author()
    {
        ReviewRunQuery.Parse("author:@acme/payments").NeedsTeamMembers.ShouldBeTrue();
        ReviewRunQuery.Parse("-author:@my-teams").NeedsTeamMembers.ShouldBeTrue();
        ReviewRunQuery.Parse("author:@me owner:@acme/payments").NeedsTeamMembers.ShouldBeFalse();
        ReviewRunQuery.Parse("  ").IsEmpty.ShouldBeTrue();
    }

    [Test]
    public void Without_configured_service_accounts_bot_means_GitHub_apps()
    {
        var plain = ReviewQueryContext.Empty(Now);
        ReviewRunQuery.Parse("bot:true").Matches(Renovate, plain).ShouldBeTrue();
        ReviewRunQuery.Parse("bot:true").Matches(Merged, plain).ShouldBeFalse("ci-tagger is a service account only when configured");
        new ReviewRunsListSettings().EffectiveServiceAccounts.ShouldBe(["*[bot]"]);
        new ReviewRunsListSettings { ServiceAccounts = [" "] }.Problems().ShouldHaveSingleItem().ShouldContain("Review:RunsList:ServiceAccounts:0");
    }

    [Test]
    public void Queue_filters_need_a_unique_name_without_commas_a_query_that_reads_and_on_or_off()
    {
        var problems = ReviewPolicySettingsValidator.QueueFilterProblems("Review:Policy:QueueFilters",
        [
            new() { Name = "Hide bots", Query = "-author:*[bot]", Default = "on", Icon = "robot" },
            new() { Name = "hide BOTS", Query = "bot:true" },
            new() { Name = "a,b", Query = "open:>0" },
            new() { Name = "Broken", Query = "nope:1", Default = "yes" },
            new() { Name = "", Query = "" },
            new() { Name = "Icon", Query = "open:>0", Icon = "<svg>" },
        ]).ToList();
        problems.ShouldBe(
        [
            "Review:Policy:QueueFilters:1:Name 'hide BOTS' is used by an earlier filter.",
            "Review:Policy:QueueFilters:2:Name 'a,b' has a comma; the UI keeps the chips that are on in the URL, comma-separated.",
            "Review:Policy:QueueFilters:3:Query 'nope:1': " + ReviewRunQuery.Problem("nope:1"),
            "Review:Policy:QueueFilters:3:Default 'yes' is not on or off.",
            "Review:Policy:QueueFilters:4:Name is required.",
            "Review:Policy:QueueFilters:4:Query is required.",
            "Review:Policy:QueueFilters:5:Icon '<svg>' is not a short icon name (letters, digits and -).",
        ]);
        ReviewRunQuery.Combine(["-author:*[bot]", " ", null, "a OR b"]).ShouldBe("(-author:*[bot]) (a OR b)");
    }

    [Test]
    public void The_reference_page_lists_every_qualifier_with_its_example()
    {
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "features", "012-review-engine", "queue-filters.md"));
        foreach (var qualifier in ReviewRunQuery.Reference)
        {
            page.ShouldContain($"| `{qualifier.Qualifier}:`", Case.Sensitive, $"the {qualifier.Qualifier}: row");
            page.ShouldContain($"`{qualifier.Example}`", Case.Sensitive, $"the {qualifier.Qualifier}: example");
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }

    internal static ReviewSubjectDto Subject(int number, string author, string repo, string title) =>
        new(Guid.NewGuid(), ReviewHost.GitHub, repo, null, number, title, null, author, null, null, author, "main", $"fix/pr-{number}", "b", "h", []);

    internal static ReviewRunSummaryDto Run(ReviewSubjectDto subject, ReviewRunStatus status, int round = 1, int open = 0, int blockers = 0,
        int majors = 0, int nits = 0, decimal cost = 0, ReviewWaitingOn? waiting = null, DateTime? started = null, ReviewOpenGateDto? gate = null,
        IReadOnlyList<string>? viewerTeams = null, ReviewRunPauseDto? paused = null) => new()
    {
        Id = Guid.NewGuid(), Subject = subject, Status = status, Stage = ReviewStage.Review, Round = round, BotOnlyRounds = 0, NeedsHumanApproval = null,
        OpenFindings = open, OpenBlockers = blockers, OpenMajors = majors, OpenNits = nits, Models = [], CostUsd = cost, CostActualUsd = cost,
        CostEstimatedUsd = 0, BlastRadius = null, StartedAt = started ?? Now.AddHours(-1), UpdatedAt = Now, WaitingOn = waiting, OpenGate = gate,
        ViewerTeams = viewerTeams, Paused = paused,
    };
}
