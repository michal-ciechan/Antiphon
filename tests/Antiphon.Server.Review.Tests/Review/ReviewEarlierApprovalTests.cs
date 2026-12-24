using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #371: how the change since an approval is counted, and what makes an approval ask again whatever its size.</summary>
[Category("Unit")]
public sealed class ReviewEarlierApprovalTests
{
    private static readonly CodeHostTarget Target = new("github", ReviewHost.GitHub, "acme/widgets", 7);

    [Test]
    public async Task A_push_counts_its_lines_and_bringing_in_the_base_counts_none()
    {
        var (host, pr) = Open();
        pr.Commits.AddRange([new("base", [], "Base"), new("one", ["base"], "Work"), new("two", ["one"], "Tidy")]);
        pr.Heads["one"] = ([], File("a.cs", "+first"));
        pr.Ranges[("one", "two")] = ([], File("a.cs", "-first", "+second"));
        pr.Diff = File("a.cs", "+second");
        (await Measure(host, "two")).ShouldBe((2, null));

        // The author merges a base that changed another file.
        pr.Commits.AddRange([new("tip", ["base"], "Theirs"), new("merged", ["one", "tip"], "Merge main")]);
        pr.Ranges[("one", "merged")] = pr.Ranges[("one", "tip")] = ([new("other.cs", CodeHostFileStatus.Modified, 1, 0)], File("other.cs", "+theirs"));
        pr.Diff = File("a.cs", "+first");
        (await Measure(host, "merged", "tip")).ShouldBe((0, null));

        // The same merge with a line slipped in, in a file the base changed too: the commit walk leaves that file out.
        pr.Diff = File("a.cs", "+first") + File("other.cs", "+slipped in");
        (await Measure(host, "merged", "tip")).ShouldBe((1, null));
    }

    [Test]
    [Arguments("diff --git a/run.sh b/run.sh\nold mode 100644\nnew mode 100755\n")]
    [Arguments("diff --git a/logo.png b/logo.png\nindex 1..2 100644\nBinary files a/logo.png and b/logo.png differ\n")]
    [Arguments("diff --git a/lib b/lib\nindex 1..2 160000\n--- a/lib\n+++ b/lib\n@@ -1 +1 @@\n-Subproject commit 1\n+Subproject commit 2\n")]
    [Arguments("diff --git a/a.cs b/b.cs\nsimilarity index 98%\nrename from a.cs\nrename to b.cs\n--- a/a.cs\n+++ b/b.cs\n@@ -1 +1 @@\n-x\n+y\n")]
    public async Task What_lines_do_not_show_is_never_small(string change)
    {
        var (host, pr) = Open();
        pr.Commits.AddRange([new("base", [], "Base"), new("one", ["base"], "Work"), new("two", ["one"], "Tidy")]);
        pr.Heads["one"] = ([], File("z.cs", "+first"));
        pr.Ranges[("one", "two")] = ([], change);
        pr.Diff = File("z.cs", "+first") + change;
        var (lines, unknown) = await Measure(host, "two");
        lines.ShouldBeNull();
        unknown.ShouldNotBeNull().ShouldContain("cannot be counted in lines");
    }

    [Test]
    public async Task A_change_that_cannot_be_read_is_never_small()
    {
        var (host, pr) = Open();
        pr.Diff = File("a.cs", "+second");
        (await Measure(host, "two")).Lines.ShouldBeNull("the host lists no commits");
    }

    [Test]
    public void Moved_lines_count_and_only_a_reason_that_was_not_there_before_asks_again()
    {
        ReviewEarlierApproval.Distance(["+a", "+b", "+c"], ["+b", "+a", "+c"]).ShouldBe(2);
        ReviewEarlierApproval.Distance(["+a"], ["+a"]).ShouldBe(0);

        string[] approved = ["blast radius: external contract 0.9 >= 0.7 (HumanRequiredExternalContractAtLeast)"];
        ReviewEarlierApproval.NewReason(approved, ["an earlier round needed a human approval (sticky)",
            "blast radius: external contract 0.8 >= 0.7 (HumanRequiredExternalContractAtLeast)"]).ShouldBeNull();
        ReviewEarlierApproval.NewReason(approved, [approved[0], "risk category auth (HumanRequiredCategories)"])
            .ShouldBe("risk category auth (HumanRequiredCategories)");
        const string outside = "a blocker outside the diff needs a person's decision (F12, OutOfDiffFindings)";
        ReviewEarlierApproval.NewReason([outside], [outside]).ShouldBeNull("the person saw this one");
        var another = outside.Replace("F12", "F13", StringComparison.Ordinal);
        ReviewEarlierApproval.NewReason([outside], [another]).ShouldBe(another, "GitHub #381: nobody decided F13");
        const string failed = "reviewer g1 failed, so its checks (SEED-0001) were not run: timeout";
        ReviewEarlierApproval.NewReason([failed], [failed]).ShouldBe(failed, "nobody looked at that part of this push");
    }

    private static Task<(int? Lines, string? Unknown)> Measure(ScriptedCodeHost host, string head, string baseSha = "base") =>
        ReviewEarlierApproval.MeasureAsync(host, Target, "base", "one", baseSha, head, CancellationToken.None);

    private static (ScriptedCodeHost Host, ScriptedPr Pr) Open()
    {
        var host = new ScriptedCodeHost();
        return (host, host.Open(7, "Work", "dana", "base", "two", [], ""));
    }

    private static string File(string path, params string[] lines) =>
        $"diff --git a/{path} b/{path}\nindex 1..2 100644\n--- a/{path}\n+++ b/{path}\n@@ -1,1 +1,1 @@\n{string.Join('\n', lines)}\n";
}
