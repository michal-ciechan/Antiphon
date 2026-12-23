using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    private const string ApprovalBotCheck = "approval-bot/bot-review";
    private const string TwoApprovalsDescription = "Bot PR by renovate requires 2 approvals (1 so far)";

    /// <summary>
    /// GitHub #337 through the API and the webhook receiver: under <c>WaitForChecks: watch</c> a clean PR whose required build and approval
    /// bot status still run is approved in the same walk (no AwaitingChecks), and the run keeps reading the checks: the approval bot's
    /// description is kept, a build that then fails is announced once with <c>antiphon/approval</c> set to failure
    /// (<c>WatchOnFailure: status</c>), and once every check passed the status is success again and the approval's summary says so.
    /// </summary>
    [Test]
    public async Task GH337_watch_approves_while_checks_run_and_a_later_failure_is_announced_once_with_the_approval_status_failed()
    {
        const int number = 3371;
        var (pr, client, policy, triggers, owned) = WatchSetup(number);
        string? id = null;
        try
        {
            policy.WaitForChecks = "watch";
            policy.WatchOnFailure = "status";
            factory.Host.RequiredChecks = ["build", ApprovalBotCheck];
            factory.Host.Checks[HeadSha] =
            [
                new CodeHostCheck("build", CodeHostCheckState.Pending, "https://ci.example/build/1", "in_progress"),
                new CodeHostCheck(ApprovalBotCheck, CodeHostCheckState.Pending, "https://bot.example/pr/3371", "pending", TwoApprovalsDescription),
            ];
            id = await StartRunAsync(client, number);

            var run = await WaitForAsync(client, id, "AtGate", iterations: 1);
            pr.Read(p => p.Approvals.Contains(HeadSha)).ShouldBeTrue("approved while the checks still run");
            var wait = Node(run, 1, "await-checks");
            wait.GetProperty("outcome").GetString().ShouldBe("checks-passed");
            wait.GetProperty("summary").GetString()!.ShouldContain($"CI watched after approval: Waiting on CI: build, {ApprovalBotCheck}");
            Node(run, 1, "bot-approve").GetProperty("summary").GetString()!
                .ShouldEndWith($"\nCI watched after approval: Waiting on CI: build, {ApprovalBotCheck}");
            var checks = run.GetProperty("checks");
            checks.GetProperty("watching").GetBoolean().ShouldBeTrue();
            var bot = checks.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("name").GetString() == ApprovalBotCheck);
            (bot.GetProperty("description").GetString(), bot.GetProperty("waitsForApprovals").GetBoolean()).ShouldBe((TwoApprovalsDescription, true));

            factory.Host.Checks[HeadSha] =
            [
                new CodeHostCheck("build", CodeHostCheckState.Failed, "https://ci.example/build/1", "failure"),
                new CodeHostCheck(ApprovalBotCheck, CodeHostCheckState.Pending, "https://bot.example/pr/3371", "pending", TwoApprovalsDescription),
            ];
            await triggers.SendAsync("check_run", "completed", CheckRun(number, "build", "failure"));
            var comment = pr.Read(p => p.ConversationReplies.Where(c => c.Contains("after Antiphon approved it")).ToList()).ShouldHaveSingleItem();
            comment.ShouldContain("- required check failed: [build](https://ci.example/build/1)");
            comment.ShouldContain("set `antiphon/approval` to failure");
            pr.Status("antiphon/approval", HeadSha)!.State.ShouldBe(CodeHostStatusState.Failure);
            await triggers.SendAsync("check_run", "completed", CheckRun(number, "build", "failure"));
            pr.Read(p => p.ConversationReplies.Count(c => c.Contains("after Antiphon approved it"))).ShouldBe(1, "one failure is announced once");
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("checks").GetProperty("state").GetString().ShouldBe("failed");

            factory.Host.Checks[HeadSha] =
            [
                new CodeHostCheck("build", CodeHostCheckState.Passed, "https://ci.example/build/2", "success"),
                new CodeHostCheck(ApprovalBotCheck, CodeHostCheckState.Passed, "https://bot.example/pr/3371", "success", "2 approvals"),
            ];
            await triggers.SendAsync("check_run", "completed", CheckRun(number, "build", "success"));
            var status = pr.Status("antiphon/approval", HeadSha)!;
            (status.State, status.Description).ShouldBe((CodeHostStatusState.Success, "Approved by Antiphon; the required checks passed"));
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            Node(run, 1, "bot-approve").GetProperty("summary").GetString()!.ShouldEndWith("\nCI watched after approval: CI: 2/2 passed");
            run.GetProperty("checks").GetProperty("state").GetString().ShouldBe("passed");
            pr.Read(p => p.Approvals.Contains(HeadSha)).ShouldBeTrue("the approval stood throughout");
        }
        finally
        {
            await WatchCleanupAsync(client, id, owned);
        }
    }

    /// <summary>
    /// GitHub #337: <c>WatchOnFailure: dismiss</c> dismisses the bot's approval when a check fails after it, and with the merge gate off the
    /// merge step does not merge while the awaited checks have not passed (the PR is left to merge once they pass).
    /// </summary>
    [Test]
    public async Task GH337_watch_dismisses_the_approval_on_a_later_failure_and_the_merge_waits_for_green_checks()
    {
        const int number = 3372;
        var (pr, client, policy, triggers, owned) = WatchSetup(number);
        string? id = null;
        try
        {
            policy.WaitForChecks = "watch";
            policy.WatchOnFailure = "dismiss";
            policy.GatesOff["merge-gate"] = [Repo];
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Pending, "https://ci.example/build/5", "in_progress")];
            id = await StartRunAsync(client, number);

            var run = await WaitForAsync(client, id, "AwaitingMerge", iterations: 1);
            pr.Read(p => p.Approvals.Contains(HeadSha)).ShouldBeTrue();
            var merge = Node(run, 1, "merge");
            merge.GetProperty("summary").GetString()!.ShouldContain("the awaited checks have not all passed (Waiting on CI: build)");
            pr.Read(p => p.Merges.Count).ShouldBe(0, "no merge before the checks pass");

            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Failed, "https://ci.example/build/5", "failure")];
            await triggers.SendAsync("check_run", "completed", CheckRun(number, "build", "failure"));
            pr.Read(p => p.Dismissals.Select(d => d.Sha).ToList()).ShouldBe([HeadSha]);
            pr.Read(p => p.Approvals.Contains(HeadSha)).ShouldBeFalse();
            pr.Read(p => p.ConversationReplies.Single(c => c.Contains("after Antiphon approved it"))).ShouldContain("dismissed its approval");
        }
        finally
        {
            policy.GatesOff.Remove("merge-gate");
            await WatchCleanupAsync(client, id, owned);
        }
    }

    [Test]
    public async Task C2601_watch_resumes_with_only_the_approval_count_pending()
    {
        const int number = 26011;
        using var stopped = WatchQueue();
        stopped.Dispose();
        var (pr, client, policy, first, owned) = WatchSetup(number, stopped);
        string? id = null;
        try
        {
            policy.WaitForChecks = "watch";
            policy.FailedChecksBlock = true;
            var count = new CodeHostCheck(ApprovalBotCheck, CodeHostCheckState.Pending, Description: TwoApprovalsDescription);
            factory.Host.RequiredChecks = ["build", ApprovalBotCheck];
            factory.Host.Checks[HeadSha] = [WatchBuild(CodeHostCheckState.Failed), count];
            id = await StartRunAsync(client, number);
            var initial = await WatchRunAsync(client, id);
            initial.GetProperty("status").GetString().ShouldBe("AwaitingChecks", "initial-hold");
            initial.GetProperty("waitingOn").GetString().ShouldBe("Author");
            var waitId = Node(initial, 1, "await-checks").GetProperty("id").GetGuid();
            pr.Read(p => p.Approvals.Count).ShouldBe(0);
            var blocking = pr.Read(p => p.ConversationReplies.Where(c => c.Contains("is not approving")).ToList()).ShouldHaveSingleItem();
            blocking.ShouldContain(FailedBuildLink);

            factory.Host.Checks[HeadSha] = [WatchBuild(CodeHostCheckState.Passed), count];
            var evt = WatchEvent(number, "build", "success");
            (await first.EnqueueAsync(evt)).Completion.IsCompleted.ShouldBeFalse("stopped-receipt");
            await StillBlockedAsync();

            // Replay that uncommitted delivery after restart, with another worker free but this PR busy.
            using var queue = WatchQueue();
            using var replay = WatchDispatcher(number, queue);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = queue.EnqueueAsync(new(ReviewHost.GitHub, DefaultIdentity.Key, number), ReviewRefreshPriority.Foreground,
                "busy", null, _ => { entered.SetResult(); return release.Task; });
            Task delivery = Task.CompletedTask;
            try
            {
                await entered.Task.WaitAsync(StepTimeout);
                delivery = (await replay.EnqueueAsync(evt)).Completion;
                queue.ToDto().Waiting.ShouldBe(1, "busy-lane");
                delivery.IsCompleted.ShouldBeFalse();
                await StillBlockedAsync();
            }
            finally
            {
                release.SetResult();
                await Task.WhenAll(held, delivery).WaitAsync(StepTimeout);
            }
            queue.ToDto().Failed.ShouldBe(0L);

            var run = await WatchRunAsync(client, id);
            run.GetProperty("status").GetString().ShouldBe("AtGate", "resumed-run");
            RequireMergeGate(run);
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
            pr.Read(p => p.ConversationReplies.Where(c => c.Contains("required check failed")).ToList()).ShouldBe([blocking]);
            var wait = Node(run, 1, "await-checks");
            wait.GetProperty("id").GetGuid().ShouldBe(waitId);
            wait.GetProperty("outcome").GetString().ShouldBe("checks-passed");
            const string summary = $"CI watched after approval: Waiting on CI: {ApprovalBotCheck}";
            wait.GetProperty("summary").GetString().ShouldBe($"checks-passed: {summary}");

            // The merge gate reads CI again. Check what the executor actually received from this wait.
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var saved = await db.ReviewNodeExecutions.AsNoTracking().SingleAsync(n => n.Id == waitId);
            var state = ReviewWalk.Output<ReviewChecksWait.Output>(saved)!.State;
            state.Verdict.ShouldBe(ReviewChecksWait.Verdict.Pending, "saved-verdict");
            state.Checks.Single(c => c.Name == "build").State.ShouldBe("passed");
            CiUnchecked(run).ShouldBeTrue("pending-evidence");
            var checks = Watched(run, "pending", 1, 2);
            var bot = checks.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("name").GetString() == ApprovalBotCheck);
            bot.GetProperty("state").GetString().ShouldBe("pending");
            bot.GetProperty("description").GetString().ShouldBe(TwoApprovalsDescription);
            bot.GetProperty("waitsForApprovals").GetBoolean().ShouldBeTrue();
            Summary(run, "bot-approve")!.ShouldEndWith($"\n{summary}");

            async Task StillBlockedAsync()
            {
                var current = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
                current.GetProperty("status").GetString().ShouldBe("AwaitingChecks");
                current.GetProperty("checks").GetProperty("state").GetString().ShouldBe("failed");
                Node(current, 1, "await-checks").GetProperty("id").GetGuid().ShouldBe(waitId);
                pr.Read(p => p.Approvals.Count).ShouldBe(0);
            }
        }
        finally
        {
            policy.FailedChecksBlock = null;
            await WatchCleanupAsync(client, id, owned);
        }
    }

    [Test]
    public async Task C2601_watch_reports_a_failed_rerun_after_initial_green()
    {
        const int number = 26012;
        using var queue = WatchQueue();
        var (pr, client, policy, triggers, owned) = WatchSetup(number, queue);
        string? id = null;
        try
        {
            policy.WaitForChecks = "watch";
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[HeadSha] = [WatchBuild(CodeHostCheckState.Passed)];
            id = await StartRunAsync(client, number);
            var green = await WatchRunAsync(client, id);
            RequireMergeGate(green);
            var approvalId = Node(green, 1, "bot-approve").GetProperty("id").GetGuid();
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
            var success = pr.Status("antiphon/approval", HeadSha)!;
            success.State.ShouldBe(CodeHostStatusState.Success);

            factory.Host.Checks[HeadSha] = [WatchBuild(CodeHostCheckState.Failed)];
            await triggers.RefreshAsync(client, id, "failure");
            var failed = await triggers.RefreshAsync(client, id, "failure");
            var comments = WatchComments(pr);
            comments.Count.ShouldBe(1, "rerun-comments");
            comments[0].ShouldContain($"on {HeadSha[..7]} after Antiphon approved it");
            comments[0].ShouldContain(FailedBuildLink);
            comments[0].ShouldContain("The approval stands");
            Watched(green, "passed", 1, 1);
            CiUnchecked(green).ShouldBeFalse();
            Watched(failed, "failed", 0, 1);
            Summary(failed, "bot-approve")!.ShouldEndWith("\nCI watched after approval: CI: 0/1 passed, build failed");
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
            pr.Read(p => p.Dismissals.Count).ShouldBe(0);
            pr.Status("antiphon/approval", HeadSha).ShouldBe(success);

            factory.Host.Checks[HeadSha] = [WatchBuild(CodeHostCheckState.Passed)];
            var recovered = await triggers.RefreshAsync(client, id, "success");
            Node(recovered, 1, "bot-approve").GetProperty("id").GetGuid().ShouldBe(approvalId);
            Summary(recovered, "bot-approve")!.ShouldEndWith("\nCI watched after approval: CI: 1/1 passed");
        }
        finally
        {
            await WatchCleanupAsync(client, id, owned);
        }

        const int unsupported = 26015;
        var capabilities = factory.Host.Capabilities;
        (pr, client, policy, _, owned) = WatchSetup(unsupported);
        id = null;
        try
        {
            factory.Host.Capabilities = capabilities with { CanApprove = false, CanMerge = true };
            policy.WaitForChecks = "watch";
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[HeadSha] = [WatchBuild(CodeHostCheckState.Passed)];
            id = await StartRunAsync(client, unsupported);
            var run = await WatchRunAsync(client, id);
            RequireMergeGate(run);
            Summary(run, "bot-approve")!.ShouldContain("the code host takes no approvals");
            pr.Read(p => p.Approvals.Count).ShouldBe(0);
            run.GetProperty("checks").GetProperty("watching").GetBoolean().ShouldBeFalse("unsupported-watch");
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
            await WatchCleanupAsync(client, id, owned);
        }
    }

    [Test]
    public async Task C2601_watch_reports_a_later_failure_when_approval_allows_failures()
    {
        const int number = 26013;
        using var queue = WatchQueue();
        var (pr, client, policy, triggers, owned) = WatchSetup(number, queue);
        string? id = null;
        try
        {
            policy.WaitForChecks = "watch";
            policy.WatchOnFailure = "status";
            policy.FailedChecksBlock = false;
            pr.Approvals.Add(HeadSha);
            var lint = new CodeHostCheck("lint", CodeHostCheckState.Passed);
            factory.Host.RequiredChecks = ["build", "lint"];
            factory.Host.Checks[HeadSha] = [WatchBuild(CodeHostCheckState.Pending), lint];
            id = await StartRunAsync(client, number);
            var run = await WatchRunAsync(client, id);
            RequireMergeGate(run);
            run.GetProperty("checks").GetProperty("watching").GetBoolean().ShouldBeTrue("reused-watch");
            run.GetProperty("checks").GetProperty("summary").GetString().ShouldBe("Waiting on CI: build");
            Summary(run, "bot-approve")!.ShouldContain("no second approval posted");
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
            pr.Read(p => p.ApprovalBodies.Count).ShouldBe(0);
            var success = pr.Status("antiphon/approval", HeadSha)!;
            success.State.ShouldBe(CodeHostStatusState.Success);

            factory.Host.Checks[HeadSha] = [WatchBuild(CodeHostCheckState.Failed), lint];
            factory.Host.RefuseStatuses = true;
            run = await triggers.RefreshAsync(client, id, "failure");
            factory.Host.RefuseStatuses = false;
            run.GetProperty("checks").GetProperty("state").GetString().ShouldBe("failed", "observed-failure");
            run.GetProperty("clean").GetBoolean().ShouldBeFalse();
            WatchComments(pr).ShouldBeEmpty();
            pr.Status("antiphon/approval", HeadSha).ShouldBe(success);

            await triggers.RefreshAsync(client, id, "failure");
            pr.Status("antiphon/approval", HeadSha)!.State.ShouldBe(CodeHostStatusState.Failure, "retried-status");
            WatchComments(pr).ShouldHaveSingleItem().ShouldContain(FailedBuildLink);
            var pending = lint with { State = CodeHostCheckState.Pending };
            factory.Host.Checks[HeadSha] = [WatchBuild(CodeHostCheckState.Failed), pending];
            Watched(await triggers.RefreshAsync(client, id, "failure"), "failed", 0, 2);
            WatchComments(pr).Count.ShouldBe(1);

            factory.Host.Checks[HeadSha] = [WatchBuild(CodeHostCheckState.Passed), pending];
            Watched(await triggers.RefreshAsync(client, id, "success"), "pending", 1, 2);
            pr.Status("antiphon/approval", HeadSha)!.State.ShouldBe(CodeHostStatusState.Failure, "partial-recovery");
            factory.Host.Checks[HeadSha] = [WatchBuild(CodeHostCheckState.Passed), lint];
            run = await triggers.RefreshAsync(client, id, "success", "lint");
            Watched(run, "passed", 2, 2);
            run.GetProperty("clean").GetBoolean().ShouldBeTrue();
            pr.Status("antiphon/approval", HeadSha)!.State.ShouldBe(CodeHostStatusState.Success);
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
        }
        finally
        {
            factory.Host.RefuseStatuses = false;
            policy.FailedChecksBlock = null;
            await WatchCleanupAsync(client, id, owned);
        }
    }

    [Test]
    public async Task C2601_watch_never_merges_a_waived_failure()
    {
        const int number = 26014;
        using var queue = WatchQueue();
        var (pr, client, policy, triggers, owned) = WatchSetup(number, queue);
        string? id = null;
        try
        {
            policy.WaitForChecks = "watch";
            policy.WatchOnFailure = "dismiss";
            policy.FailedChecksBlock = false;
            policy.GatesOff["merge-gate"] = [Repo];
            var lint = new CodeHostCheck("lint", CodeHostCheckState.Passed);
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[HeadSha] = [WatchBuild(CodeHostCheckState.Failed)];
            pr.ApproveFailure = () =>
            {
                // Only a fresh read at merge can see lint. The waived failure is unchanged.
                factory.Host.RequiredChecks = ["build", "lint"];
                factory.Host.Checks[HeadSha] = [WatchBuild(CodeHostCheckState.Failed), lint];
                return null;
            };
            id = await StartRunAsync(client, number);
            var run = await WatchRunAsync(client, id);
            pr.Read(p => p.Approvals.Count).ShouldBe(1, "waived-approval");
            pr.Read(p => p.Merges.Count).ShouldBe(0, "merge-count");
            run.GetProperty("status").GetString().ShouldBe("AwaitingMerge");
            Node(run, 1, "merge").GetProperty("status").GetString().ShouldBe("FailedContinued");
            var refusal = Summary(run, "merge")!;
            refusal.ShouldContain("the awaited checks have not all passed (CI: 1/2 passed, build failed)", Case.Sensitive, "merge-read");
            refusal.ShouldNotContain("approval came before CI finished");
            Watched(run, "failed", 0, 1);
            Summary(run, "bot-approve")!.ShouldContain("waived for approval");
            Summary(run, "bot-approve")!.ShouldContain("build failed");
            CiUnchecked(run).ShouldBeTrue();

            run = await triggers.RefreshAsync(client, id, "failure");
            pr.Read(p => p.Dismissals.Count).ShouldBe(0, "waived-repeat");
            Watched(run, "failed", 1, 2);
            WatchComments(pr).ShouldBeEmpty();
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
            factory.Host.Checks[HeadSha] = [WatchBuild(CodeHostCheckState.Passed), lint];
            Watched(await triggers.RefreshAsync(client, id, "success"), "passed", 2, 2);
            pr.Read(p => p.Merges.Count).ShouldBe(0);

            factory.Host.Checks[HeadSha] = [WatchBuild(CodeHostCheckState.Failed), lint];
            await triggers.RefreshAsync(client, id, "failure");
            pr.Read(p => p.Dismissals.Count).ShouldBe(1, "failed-again");
            pr.Read(p => p.Dismissals.Single().Sha).ShouldBe(HeadSha);
            pr.Read(p => p.Approvals.Count).ShouldBe(0);
            var comment = WatchComments(pr).ShouldHaveSingleItem();
            comment.ShouldContain(FailedBuildLink);
            comment.ShouldContain("dismissed its approval");
            pr.Read(p => p.Merges.Count).ShouldBe(0);
        }
        finally
        {
            pr.ApproveFailure = null;
            policy.GatesOff.Remove("merge-gate");
            policy.FailedChecksBlock = null;
            await WatchCleanupAsync(client, id, owned);
        }
    }

    [Test]
    public async Task C2601_watch_keeps_the_waiver_when_wildcard_failures_reorder()
    {
        const int number = 26016;
        using var queue = WatchQueue();
        var (pr, client, policy, triggers, owned) = WatchSetup(number, queue);
        string? id = null;
        try
        {
            policy.WaitForChecks = "watch";
            policy.WatchOnFailure = "dismiss";
            policy.FailedChecksBlock = false;
            policy.RequiredChecks = ["ci/*"];
            var a = new CodeHostCheck("ci/a", CodeHostCheckState.Failed);
            var b = new CodeHostCheck("ci/b", CodeHostCheckState.Failed);
            factory.Host.Checks[HeadSha] = [a, b];
            id = await StartRunAsync(client, number);
            var run = await WatchRunAsync(client, id);
            RequireMergeGate(run);
            Watched(run, "failed", 0, 2);
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);

            factory.Host.Checks[HeadSha] = [b, a];
            var checks = Watched(await triggers.RefreshAsync(client, id, "failure", b.Name), "failed", 0, 2);
            checks.GetProperty("checks")[0].GetProperty("name").GetString().ShouldBe(b.Name);
            pr.Read(p => p.Dismissals.Count).ShouldBe(0, "reordered waiver");
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
            WatchComments(pr).ShouldBeEmpty();
        }
        finally
        {
            policy.RequiredChecks = null;
            policy.FailedChecksBlock = null;
            await WatchCleanupAsync(client, id, owned);
        }
    }

    [Test]
    public async Task C2601_watch_distinguishes_a_waived_name_with_a_comma_from_two_failures()
    {
        const int number = 26017;
        using var queue = WatchQueue();
        var (pr, client, policy, triggers, owned) = WatchSetup(number, queue);
        string? id = null;
        try
        {
            policy.WaitForChecks = "watch";
            policy.WatchOnFailure = "dismiss";
            policy.FailedChecksBlock = false;
            policy.RequiredChecks = ["ci/*"];
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("ci/a,ci/b", CodeHostCheckState.Failed)];
            id = await StartRunAsync(client, number);
            var run = await WatchRunAsync(client, id);
            RequireMergeGate(run);
            Watched(run, "failed", 0, 1);
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
            WatchComments(pr).ShouldBeEmpty();

            var a = new CodeHostCheck("ci/a", CodeHostCheckState.Failed);
            var b = new CodeHostCheck("ci/b", CodeHostCheckState.Failed);
            factory.Host.Checks[HeadSha] = [a, b];
            Watched(await triggers.RefreshAsync(client, id, "failure", a.Name), "failed", 0, 2);
            pr.Read(p => p.Dismissals.Count).ShouldBe(1, "distinct failed set");
            pr.Read(p => p.Dismissals.Single().Sha).ShouldBe(HeadSha);
            pr.Read(p => p.Approvals.Count).ShouldBe(0);
            var comment = WatchComments(pr).ShouldHaveSingleItem();
            comment.ShouldContain("required check failed: `ci/a`");
            comment.ShouldContain("required check failed: `ci/b`");
            comment.ShouldContain("dismissed its approval");

            factory.Host.Checks[HeadSha] = [b, a];
            Watched(await triggers.RefreshAsync(client, id, "failure", b.Name), "failed", 0, 2);
            WatchComments(pr).ShouldBe([comment]);
        }
        finally
        {
            policy.RequiredChecks = null;
            policy.FailedChecksBlock = null;
            await WatchCleanupAsync(client, id, owned);
        }
    }

    private const string FailedBuildLink = "- required check failed: [build](https://ci.example/build/2601)";

    private static CodeHostCheck WatchBuild(CodeHostCheckState state) => new("build", state, "https://ci.example/build/2601");

    private static List<string> WatchComments(ScriptedPr pr) =>
        pr.Read(p => p.ConversationReplies.Where(c => c.Contains("after Antiphon approved it")).ToList());

    private static bool CiUnchecked(JsonElement run) => Node(run, 1, "bot-approve").GetProperty("approval")
        .GetProperty("notChecked").EnumerateArray().Any(c => c.GetString() == "ci-green");

    private static JsonElement Watched(JsonElement run, string state, int passed, int total)
    {
        var checks = run.GetProperty("checks");
        checks.GetProperty("watching").GetBoolean().ShouldBeTrue();
        checks.GetProperty("headSha").GetString().ShouldBe(HeadSha);
        (checks.GetProperty("state").GetString(), checks.GetProperty("passed").GetInt32(), checks.GetProperty("total").GetInt32())
            .ShouldBe((state, passed, total));
        return checks;
    }

    private static void RequireMergeGate(JsonElement run)
    {
        run.GetProperty("status").GetString().ShouldBe("AtGate");
        run.GetProperty("iterations").GetArrayLength().ShouldBe(1);
        var gates = run.GetProperty("gates").EnumerateArray().ToList();
        gates.ShouldNotContain(g => IsApprovalGate(g));
        gates.ShouldContain(g => g.GetProperty("kind").GetString() == "MergeGate" && g.GetProperty("status").GetString() != "Done");
    }

    private static Task<JsonElement> WatchRunAsync(HttpClient client, string id) =>
        UntilRunAsync(client, id, run => run.GetProperty("status").GetString() switch
        {
            "Failed" => throw new InvalidOperationException($"Run {id} failed: {run}"),
            "AtGate" or "AwaitingChecks" => true,
            "AwaitingMerge" => Summary(run, "merge") is not null,
            _ => false,
        });

    private static ReviewRefreshQueue WatchQueue() => new(Options.Create(new ReviewTriggerSettings { RefreshConcurrency = 2 }),
        TimeProvider.System, NullLogger<ReviewRefreshQueue>.Instance);

    private static ReviewWebhookEvent WatchEvent(int number, string name, string conclusion) => new("check_run", "completed",
        JsonSerializer.SerializeToElement(CheckRun(number, name, conclusion)), $"c2601-{Guid.NewGuid():N}", false);

    private static object CheckRun(int number, string name, string conclusion) => new
    {
        action = "completed",
        repository = new { id = DefaultIdentity.Id, full_name = Repo },
        check_run = new { id = 337, name, head_sha = HeadSha, conclusion, pull_requests = new[] { new { number } } },
    };

    private (ScriptedPr Pr, HttpClient Client, ReviewPolicySettings Policy, WatchTriggers Triggers, IDisposable[] Owned) WatchSetup(
        int number, ReviewRefreshQueue? queue = null)
    {
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate == number;
        var pr = factory.Host.Open(number, "Bump the lease config", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.1).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.1).Yes("applies_seed_0005", 0.1).Yes("applies_seed_0006", 0.2).Yes("applies_seed_0007", 0.1);
        var client = factory.CreateClient();
        var services = factory.Services;
        var policy = services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var triggers = WatchDispatcher(number, queue);
        return (pr, client, policy, triggers, [triggers, client]);
    }

    private WatchTriggers WatchDispatcher(int number, ReviewRefreshQueue? queue)
    {
        var services = factory.Services;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()), clock,
            NullLogger<ReviewTriggerSnapshot>.Instance);
        var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot, refreshes: queue);
        var dispatcher = new ReviewTriggerDispatcher(new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>()),
            services.GetRequiredService<ReviewTriggerHealth>(), NullLogger<ReviewTriggerDispatcher>.Instance);
        return new WatchTriggers(number, snapshot, poller, dispatcher, queue);
    }

    private sealed class WatchTriggers(int number, ReviewTriggerSnapshot snapshot, ReviewPoller poller,
        ReviewTriggerDispatcher dispatcher, ReviewRefreshQueue? queue) : IDisposable
    {
        public Task SendAsync(string type, string? action, object payload) =>
            DispatchAsync(new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(payload), $"gh337-{Guid.NewGuid():N}", false));

        private async Task DispatchAsync(ReviewWebhookEvent evt)
        {
            snapshot.TrackingChanged();
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        }

        public async Task<ReviewTriggerReceipt> EnqueueAsync(ReviewWebhookEvent evt)
        {
            var receipt = new ReviewTriggerReceipt();
            using (receipt.Enter())
                await DispatchAsync(evt);
            return receipt;
        }

        public async Task<JsonElement> RefreshAsync(HttpClient client, string id, string conclusion, string name = "build")
        {
            var before = queue!.ToDto().Done;
            var receipt = await EnqueueAsync(WatchEvent(number, name, conclusion));
            await receipt.Completion.WaitAsync(StepTimeout);
            var workers = queue.ToDto();
            (workers.Done, workers.Failed).ShouldBe((before + 1, 0L));
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("status").GetString().ShouldNotBe("Failed");
            return run;
        }

        public void Dispose()
        {
            poller.Dispose();
            snapshot.Dispose();
        }
    }

    private static async Task<string> StartRunAsync(HttpClient client, int number)
    {
        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = Repo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private async Task WatchCleanupAsync(HttpClient client, string? id, IDisposable[] owned)
    {
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        policy.WaitForChecks = null;
        policy.WatchOnFailure = null;
        factory.Host.RequiredChecks = null;
        factory.Host.Checks.Clear();
        factory.Host.ContainsPullRequest = null;
        if (id is not null)
            (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        foreach (var item in owned)
            item.Dispose();
    }
}
