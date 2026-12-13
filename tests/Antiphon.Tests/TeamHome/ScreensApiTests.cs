using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Flows;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Screens;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.Tests.Review;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>
/// GitHub #238 through the real composition. The repo's <c>.antiphon/screens.yaml</c> and flows come from a scripted code host at the
/// PRs' base; the screens command is a fake runner that writes the manifest, screenshots and a head Storybook build the way
/// <c>client/scripts/screens-capture.mjs</c> does (the capture script itself is covered by vitest). The sweep queues a run for a PR
/// changing a component and skips the rest with why; the run's screenshots, diff and head Storybook are served (never outside the run
/// folder); the rule's note names the introduced overlap; the UI stage shows the run and never waits; region comments reach the building
/// agent, whose push starts a new run for the new head, or the author as a PR comment; and Needs me lists the changed screens for
/// whoever opted in until they mark the UI stage looked at.
/// </summary>
[Category("Integration")]
[NotInParallel]
[ParallelLimiter<ProcessSpawnLimit>]
[ClassDataSource<ScreensApiTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ScreensApiTests(ScreensApiTests.Factory factory)
{
    private const string BaseSha = "screensbase238";
    private const string NoScreensBase = "plainbase238";
    private const string UiLogin = "th238.ui";
    private const string BookHead1 = "bookhead2401";
    private const string BookHead2 = "bookhead2402";

    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private HttpClient As(string login)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Review-Viewer", login);
        return client;
    }

    [Test]
    public async Task A_component_change_gets_before_after_screens_per_story_the_note_flags_the_overlap_and_the_ui_stage_never_waits()
    {
        var repo = Repo();
        var checkout = await SeedProjectAsync(repo);
        await PrAsync(repo, 23801, "Add the badge colours", "th238.alice", ["client/src/Badge.tsx", "client/src/Badge.stories.tsx"]);
        await PrAsync(repo, 23802, "Tidy the guide", "th238.alice", ["docs/guide.md"]);
        await PrAsync(repo, 23803, "Add a widget", "th238.alice", ["client/src/Widget.tsx"], baseSha: NoScreensBase);
        await PrAsync(repo, 23804, "Add the outside badge", "th238.visitor", ["client/src/Badge.tsx"], association: "CONTRIBUTOR");
        factory.Runner.Fail[$"{repo}#23805"] = "The command exited with code 1.";
        await PrAsync(repo, 23805, "Break the build", "th238.alice", ["client/src/Broken.tsx"]);
        await CaptureAsync();
        using var alice = As("th238.alice");

        var view = await ScreensAsync(alice, repo, 23801);
        var run = view.Run.ShouldNotBeNull();
        (run.Status, run.Stories, run.Changed, run.Flagged, run.NoteBy, run.HeadSha).ShouldBe(("done", 2, 1, 1, "rules", "head00023801"));
        run.Note.ShouldNotBeNull().ShouldContain("1 of 2 affected stories changed on screen.");
        run.Note.ShouldContain("- Components/Badge / Default at desktop: button \"Save\" overlaps button \"Cancel\"");
        run.StorybookUrl.ShouldBe($"/api/screens/runs/{run.Id:D}/files/storybook-head/index.html");
        view.Shots.Count.ShouldBe(4, "two stories at desktop and phone");
        var badge = view.Shots.Single(s => s is { StoryId: "components-badge--default", Viewport: "desktop" });
        (badge.Changed, badge.DiffRatio, badge.Width, badge.Why).ShouldBe((true, 0.05, 1440, "changed story file"));
        badge.BeforeUrl.ShouldNotBeNull();
        badge.DiffUrl.ShouldNotBeNull();
        badge.Findings.ShouldHaveSingleItem().ShouldSatisfyAllConditions(f => (f.Kind, f.Introduced).ShouldBe(("overlap", true)));
        badge.StoryUrl.ShouldBe($"/api/screens/runs/{run.Id:D}/files/storybook-head/index.html?path=/story/components-badge--default");
        view.Shots.Single(s => s is { StoryId: "pages-home--desktop", Viewport: "phone" })
            .ShouldSatisfyAllConditions(s => (s.Changed, s.Width, s.Why).ShouldBe((false, 390, "imports client/src/Badge.tsx")));

        // The command got the checkout, the changed files and the config read at the base.
        var job = factory.Runner.Jobs.Single(j => j.Repo == repo && j.PrNumber == 23801);
        (job.RepositoryPath, job.BaseSha, job.HeadSha, job.Config.Workdir).ShouldBe((checkout, BaseSha, "head00023801", "client"));
        job.ChangedFiles.ShouldBe(["client/src/Badge.tsx", "client/src/Badge.stories.tsx"]);
        job.Config.Viewports.Select(v => (v.Name, v.Width)).ShouldBe([("desktop", 1440), ("phone", 390)]);

        // The screenshots and the head Storybook are served; nothing outside the run folder is.
        using (var png = await alice.GetAsync(badge.AfterUrl))
        {
            png.StatusCode.ShouldBe(HttpStatusCode.OK);
            png.Content.Headers.ContentType!.MediaType.ShouldBe("image/png");
            (await png.Content.ReadAsByteArrayAsync()).ShouldBe(Png);
        }

        using (var storybook = await alice.GetAsync(run.StorybookUrl))
        {
            storybook.Content.Headers.ContentType!.MediaType.ShouldBe("text/html");
            (await storybook.Content.ReadAsStringAsync()).ShouldContain("head storybook");
        }

        File.WriteAllText(Path.Combine(factory.ArtifactsRoot, "th238-secret.txt"), "secret");
        (await alice.GetAsync($"/api/screens/runs/{run.Id:D}/files/..%2F..%2F..%2F..%2Fth238-secret.txt")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await alice.GetAsync($"/api/screens/runs/{run.Id:D}/files/manifest-missing.json")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await alice.GetAsync($"/api/screens/runs/{Guid.NewGuid():D}/files/shots/x.png")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // The UI stage carries the run and stays advisory: done, never waiting, and the merge does not wait on it.
        var change = await ChangeAsync(alice, repo, 23801);
        var ui = change.Strip!.Stages.Single(s => s.Id == "ui");
        (ui.State, ui.Advisory).ShouldBe((FlowStageStates.Done, true));
        ui.Detail.ShouldBe("advisory: 1 of 2 stories changed on screen, 1 flagged control; never blocks the merge");
        change.Strip.Current.ShouldNotBe("ui");

        // The rest are skipped with why.
        (await ScreensAsync(alice, repo, 23802)).Run!.ShouldSatisfyAllConditions(r => (r.Status, r.Reason).ShouldBe(("skipped", "no change under client/")));
        (await ScreensAsync(alice, repo, 23803)).Run!.ShouldSatisfyAllConditions(
            r => (r.Status, r.Reason).ShouldBe(("skipped", "no .antiphon/screens.yaml at the base")));
        var outside = (await ScreensAsync(alice, repo, 23804)).Run!;
        (outside.Status, outside.Reason).ShouldBe(("skipped", "the author has no write access; anyone signed in can start a run from the Screens tab"));
        factory.Runner.Jobs.ShouldNotContain(j => j.Repo == repo && j.PrNumber == 23804);

        // A failed command fails the run with its log; the UI stage still never fails.
        var failed = (await ScreensAsync(alice, repo, 23805)).Run!;
        (failed.Status, failed.Reason, failed.Log).ShouldBe(("failed", "The command exited with code 1.", "storybook build exited 1"));
        var failedUi = (await ChangeAsync(alice, repo, 23805)).Strip!.Stages.Single(s => s.Id == "ui");
        (failedUi.State, failedUi.Detail).ShouldBe((FlowStageStates.Done, "advisory: screens failed (The command exited with code 1.); never blocks the merge"));

        // Anyone signed in can start the skipped one by hand.
        using var bob = As("th238.bob");
        using (var start = await bob.PostAsJsonAsync("/api/screens/run", new StartScreensRunRequest(repo, 23804, null), Json))
        {
            start.StatusCode.ShouldBe(HttpStatusCode.OK, await start.Content.ReadAsStringAsync());
            var queued = (await start.Content.ReadFromJsonAsync<ScreensRunDto>(Json))!;
            (queued.Status, queued.Reason).ShouldBe(("queued", "Started by th238.bob"));
        }

        await WorkAsync();
        (await ScreensAsync(bob, repo, 23804)).Run!.Status.ShouldBe("done");
        using (var docs = await bob.PostAsJsonAsync("/api/screens/run", new StartScreensRunRequest(repo, 23802, null), Json))
        {
            docs.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await docs.Content.ReadAsStringAsync()).ShouldContain("no change under client/");
        }
    }

    [Test]
    public async Task Region_comments_reach_the_building_agent_whose_push_starts_a_new_run_or_the_author()
    {
        var repo = Repo();
        await SeedProjectAsync(repo);
        var built = await SeedBuildingTaskAsync("th238.carol");
        var review = await PrAsync(repo, 23811, "Add the badge colours", "th238.carol", ["client/src/Badge.tsx"]);
        await SeedLinkAsync(repo, 23811, built, "th238.carol");
        await CaptureAsync();
        using var dana = As("th238.dana");
        var run = (await ScreensAsync(dana, repo, 23811)).Run!;
        run.Status.ShouldBe("done");

        AddScreenCommentRequest Comment(string story, double x, double width, string body) =>
            new(repo, 23811, run.Id, story, "desktop", "after", new ScreenRectDto(x, 0.5, width, 0.1), body);
        using (var outside = await dana.PostAsJsonAsync("/api/screens/comments", Comment("components-badge--default", 0.9, 0.5, "off the edge"), Json))
            outside.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        using (var unknown = await dana.PostAsJsonAsync("/api/screens/comments", Comment("no-such--story", 0.25, 0.25, "where?"), Json))
            unknown.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        using (var empty = await dana.PostAsJsonAsync("/api/screens/comments", Comment("components-badge--default", 0.25, 0.25, "  "), Json))
            empty.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        using (var added = await dana.PostAsJsonAsync("/api/screens/comments", Comment("components-badge--default", 0.25, 0.25, "Save and Cancel overlap."), Json))
        {
            added.StatusCode.ShouldBe(HttpStatusCode.OK, await added.Content.ReadAsStringAsync());
            var comment = (await added.Content.ReadFromJsonAsync<ScreenCommentDto>(Json))!;
            (comment.Author, comment.State, comment.Side, comment.Rect.X).ShouldBe(("th238.dana", "open", "after", 0.25));
        }

        // Send to agent: the agent that built the PR is resumed with the comments, where they are, and how to push.
        SendScreenCommentsResultDto sent;
        using (var send = await dana.PostAsJsonAsync("/api/screens/send", new SendScreenCommentsRequest(repo, 23811, "agent", "Before the demo"), Json))
        {
            send.StatusCode.ShouldBe(HttpStatusCode.OK, await send.Content.ReadAsStringAsync());
            sent = (await send.Content.ReadFromJsonAsync<SendScreenCommentsResultDto>(Json))!;
        }

        (sent.To, sent.Comments).ShouldBe(("agent", 1));
        sent.FixId.ShouldNotBeNull();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == sent.TaskId);
            (task.FollowUpOfTaskId, task.OwnerLogin, task.Title).ShouldBe((built.Id, "th238.dana", $"Screen comments on {repo}#23811"));
            task.Goal.ShouldContain($"Screen comments: {repo}#23811 \"Add the badge colours\", branch fix/pr-23811. Started by th238.dana.");
            task.Goal.ShouldContain("git push origin HEAD:fix/pr-23811");
            task.Goal.ShouldContain("Before the demo");
            task.Goal.ShouldContain("Story Components/Badge / Default (id components-badge--default, client/src/Badge.stories.tsx), desktop viewport, after screenshot, region x 360-720, y 450-540 of 1440x900, from th238.dana:");
            task.Goal.ShouldContain("   Save and Cancel overlap.");
            var fix = await db.Set<ChangeFix>().AsNoTracking().SingleAsync(f => f.Id == sent.FixId);
            (fix.RunId, fix.StartedBy, fix.FindingIds.Count, fix.AgentTaskId).ShouldBe((review.Id, "th238.dana", 0, sent.TaskId));
        }

        var afterSend = await ScreensAsync(dana, repo, 23811);
        afterSend.Comments.ShouldHaveSingleItem().ShouldSatisfyAllConditions(c => (c.State, c.SentTo, c.FixId).ShouldBe(("sent", "agent", sent.FixId)));
        using (var again = await dana.PostAsJsonAsync("/api/screens/send", new SendScreenCommentsRequest(repo, 23811, "agent", null), Json))
            again.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        // The agent pushes: the review picks up the new head and the next sweep captures it, regenerating the screenshots.
        var pr = factory.Host.Pr(23811);
        pr.HeadSha = "head00023811b";
        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<ReviewSubject>().Where(s => s.Id == review.SubjectId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.HeadSha, "head00023811b"));
        await CaptureAsync();
        var revised = (await ScreensAsync(dana, repo, 23811)).Run!;
        (revised.HeadSha, revised.Status).ShouldBe(("head00023811b", "done"));
        revised.Id.ShouldNotBe(run.Id);
        factory.Runner.Jobs.Count(j => j.Repo == repo && j.PrNumber == 23811).ShouldBe(2);

        // A comment on the new run goes to the author as one PR comment.
        using (var added = await dana.PostAsJsonAsync("/api/screens/comments",
                   new AddScreenCommentRequest(repo, 23811, revised.Id, "pages-home--desktop", "phone", "before", new ScreenRectDto(0, 0, 1, 1), "The header wraps."), Json))
            added.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var send = await dana.PostAsJsonAsync("/api/screens/send", new SendScreenCommentsRequest(repo, 23811, "author", null), Json))
        {
            send.StatusCode.ShouldBe(HttpStatusCode.OK, await send.Content.ReadAsStringAsync());
            (await send.Content.ReadFromJsonAsync<SendScreenCommentsResultDto>(Json))!.ShouldSatisfyAllConditions(
                r => (r.To, r.Comments, r.FixId).ShouldBe(("author", 1, (Guid?)null)));
        }

        var posted = pr.ConversationReplies.ShouldHaveSingleItem();
        posted.ShouldStartWith("**Screen comments from th238.dana**");
        posted.ShouldContain("1. **Pages/Home / Desktop** (phone, before screenshot, x 0-390, y 0-844 of 390x844) from th238.dana:");
        posted.ShouldContain("The header wraps.");
        (await ScreensAsync(dana, repo, 23811)).Comments.Select(c => (c.State, c.SentTo)).ShouldBe([("sent", "agent"), ("sent", "author")]);
    }

    [Test]
    public async Task Needs_me_lists_changed_screens_for_whoever_opted_in_until_they_look()
    {
        var repo = Repo();
        await SeedProjectAsync(repo);
        await PrAsync(repo, 23821, "Add the badge colours", "th238.erin", ["client/src/Badge.tsx"]);
        await CaptureAsync();
        using var ui = As(UiLogin);
        var run = (await ScreensAsync(ui, repo, 23821)).Run!;
        var id = $"screens:{run.Id:D}";

        var needs = (await ui.GetFromJsonAsync<NeedsMeDto>("/api/needs-me", Json))!;
        var item = needs.Items.Single(i => i.Id == id);
        (item.Source, item.Kind, item.Audience, item.Repo).ShouldBe(("Screens", NeedsMeKind.UI, "me", $"{repo}#23821"));
        item.Detail.ShouldBe("ui (advisory): 1 of 2 stories changed on screen, 1 flagged control");
        item.Link.ShouldBe($"/changes?repo={Uri.EscapeDataString(repo)}&pr=23821&tab=screens");
        item.Actions.Select(a => a.Kind).ShouldBe(["open", "screens-looked", "screens-suggest"]);
        using var other = As("th238.frank");
        (await other.GetFromJsonAsync<NeedsMeDto>("/api/needs-me", Json))!.Items.ShouldNotContain(i => i.Id == id, "frank did not opt in");

        // Looked at (the UI stage's decision) clears it; it never blocks anything.
        var looked = item.Actions.Single(a => a.Kind == "screens-looked");
        using (var decide = await ui.PostAsJsonAsync(looked.Url, looked.Body, Json))
            decide.StatusCode.ShouldBe(HttpStatusCode.OK, await decide.Content.ReadAsStringAsync());
        (await ui.GetFromJsonAsync<NeedsMeDto>("/api/needs-me", Json))!.Items.ShouldNotContain(i => i.Id == id);
        var stage = (await ChangeAsync(ui, repo, 23821)).Strip!.Stages.Single(s => s.Id == "ui");
        (stage.State, stage.Detail).ShouldBe((FlowStageStates.Done, "advisory: 1 of 2 stories changed on screen, 1 flagged control; looked at by th238.ui"));
    }

    /// <summary>
    /// GitHub #240: the scenario book. A repo whose screens.yaml at its default branch head has <c>book: true</c> gets a book (PR 0) from the
    /// sweep: every scenario step at desktop and phone, scored by the rule (no score chain here), on the gallery grouped by job in step
    /// order with the reason. A PR that squeezes a scenario step's title gets the layout finding and a score drop, both flagged. A person's
    /// score override survives a regenerated book; a head that changed nothing under the workdir is skipped with why.
    /// </summary>
    [Test]
    public async Task The_scenario_book_scores_every_step_flags_a_score_drop_and_keeps_overrides_across_books()
    {
        var repo = Repo();
        await SeedProjectAsync(repo);
        var head = BookHead1;
        var originalBranch = factory.Host.RepositoryBranch;
        var originalCompare = factory.Host.CompareRefs;
        factory.Host.RepositoryBranch = (target, branch) => target.Repo == repo
            ? new CodeHostBranchState(head, head, 0, 0)
            : originalBranch!(target, branch);
        try
        {
            await PrAsync(repo, 24001, "Rename the change list column", "th240.alice", ["client/src/scenarios/J2 Where are my changes.stories.tsx"]);
            await CaptureAsync();
            using var alice = As("th240.alice");

            var book = await BookAsync(alice, repo);
            var run = book.Run.ShouldNotBeNull();
            (run.Status, run.PrNumber, run.HeadSha, run.Changed, run.NoteBy).ShouldBe(("done", 0, BookHead1, 0, "rules"));
            run.Reason.ShouldBe($"2 scenario steps at {BookHead1}");
            run.Note.ShouldNotBeNull().ShouldStartWith("2 steps, 4 screenshots:");
            book.Repos.ShouldContain(repo);
            book.Pending.ShouldBeNull();
            var job = book.Jobs.ShouldHaveSingleItem();
            (job.Job, job.Title).ShouldBe(("J1", "What needs me now?"));
            job.Steps.Select(s => (s.Scenario.Step, s.Scenario.StepTitle, s.Scenario.Person)).ShouldBe(
                [(1, "Open the home page", "Alice (author)"), (2, "Answer the top question", "Alice (author)")]);
            var first = job.Steps[0];
            first.Shots.Select(s => s.Viewport).ShouldBe(["desktop", "phone"], "desktop first");
            var desktop = first.Shots[0];
            (desktop.Score.Simple, desktop.Score.Obvious, desktop.Score.By).ShouldBe((5, 5, "rules"));
            desktop.Score.Why.ShouldNotBeNull().ShouldStartWith("rules: ");
            desktop.Url.ShouldNotBeNull();
            (await alice.GetAsync(desktop.Url)).StatusCode.ShouldBe(HttpStatusCode.OK);
            var squeezed = job.Steps[1].Shots.Single(s => s.Viewport == "phone");
            squeezed.Findings.ShouldHaveSingleItem().Kind.ShouldBe("squeezed");
            (squeezed.Score.Simple, squeezed.Score.Obvious).ShouldBe((4, 4), "a layout problem costs a point each");
            var bookJob = factory.Runner.Jobs.Single(j => j.Repo == repo && j.PrNumber == 0);
            (bookJob.Mode, bookJob.HeadSha, bookJob.BaseSha, bookJob.Config.Book).ShouldBe((ScreensModes.Book, BookHead1, "", ScreensConfig.DefaultBook));
            bookJob.ChangedFiles.ShouldBeEmpty();

            // The PR squeezed a scenario step's title: the layout finding and the score drop are both flagged on the change.
            var view = await ScreensAsync(alice, repo, 24001);
            view.Run!.Flagged.ShouldBe(2);
            var step = view.Shots.Single(s => s is { StoryId: "scenarios-j2--1-find-my-change", Viewport: "desktop" });
            step.Score.ShouldNotBeNull().ShouldSatisfyAllConditions(
                score => (score.BaseSimple, score.BaseObvious, score.Simple, score.Obvious, score.By).ShouldBe((5, 5, 4, 4, "rules")));
            step.Findings.Select(f => (f.Kind, f.Introduced)).ShouldBe([("squeezed", true), ("score-drop", true)]);
            step.Findings[1].Other.ShouldBe("simple 5 -> 4, obvious 5 -> 4");
            view.Run.Note.ShouldNotBeNull().ShouldContain("the scenario step scores lower (simple 5 -> 4, obvious 5 -> 4)");

            // A person overrides a score; out-of-range scores are refused.
            using (var bad = await alice.PostAsJsonAsync("/api/scenarios/overrides",
                       new ScenarioOverrideRequest(repo, first.StoryId, "desktop", 6, null, null), Json))
                bad.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
            using (var save = await alice.PostAsJsonAsync("/api/scenarios/overrides",
                       new ScenarioOverrideRequest(repo, first.StoryId, "desktop", 2, null, "Three panels compete for attention"), Json))
                save.StatusCode.ShouldBe(HttpStatusCode.OK, await save.Content.ReadAsStringAsync());
            var overridden = (await BookAsync(alice, repo)).Jobs[0].Steps[0].Shots[0].Override.ShouldNotBeNull();
            (overridden.Simple, overridden.Obvious, overridden.Note, overridden.By).ShouldBe((2, null, "Three panels compete for attention", "th240.alice"));

            // The same head is not booked twice; a head that changed nothing under client/ is skipped with why.
            await SweepAsync();
            factory.Runner.Jobs.Count(j => j.Repo == repo && j.PrNumber == 0).ShouldBe(1);
            head = BookHead2;
            factory.Host.CompareRefs = (r, from, to) => r == repo && from == BookHead1 && to == BookHead2
                ? new CodeHostComparison(from, to, from, 1, 0, [new CodeHostChangedFile("docs/guide.md", CodeHostFileStatus.Modified, 1, 1)])
                : originalCompare?.Invoke(r, from, to);
            await SweepAsync();
            using (var scope = factory.Services.CreateAsyncScope())
            {
                var skipped = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<ScreensRun>().AsNoTracking()
                    .SingleAsync(r => r.Repo == repo && r.PrNumber == 0 && r.HeadSha == BookHead2);
                (skipped.Status, skipped.Reason).ShouldBe(("skipped", $"no change under client/ since the book at {BookHead1}"));
            }

            (await BookAsync(alice, repo)).Run!.HeadSha.ShouldBe(BookHead1, "the gallery keeps the last done book");

            // Making it by hand regenerates the book at the new head; the override is kept.
            using (var start = await alice.PostAsJsonAsync("/api/scenarios/run", new StartScenarioBookRequest(repo), Json))
            {
                start.StatusCode.ShouldBe(HttpStatusCode.OK, await start.Content.ReadAsStringAsync());
                var queued = (await start.Content.ReadFromJsonAsync<ScreensRunDto>(Json))!;
                (queued.Status, queued.Reason, queued.HeadSha).ShouldBe(("queued", "Started by th240.alice", BookHead2));
            }

            await WorkAsync();
            var regenerated = await BookAsync(alice, repo);
            regenerated.Run!.HeadSha.ShouldBe(BookHead2);
            regenerated.Run.Id.ShouldNotBe(run.Id);
            var kept = regenerated.Jobs[0].Steps[0].Shots[0];
            (kept.Override!.Simple, kept.Score.Simple).ShouldBe((2, 5), "the person's score is kept beside the new agent score");
            using (var again = await alice.PostAsJsonAsync("/api/scenarios/run", new StartScenarioBookRequest(repo), Json))
                again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        }
        finally
        {
            factory.Host.RepositoryBranch = originalBranch;
            factory.Host.CompareRefs = originalCompare;
        }
    }

    // ------------------------------------------------------------------ helpers

    private static string Repo() => $"acme/th238-{Guid.NewGuid().ToString("N")[..8]}";

    private static async Task<ScreensViewDto> ScreensAsync(HttpClient client, string repo, int pr)
    {
        using var response = await client.GetAsync($"/api/screens?repo={repo}&pr={pr}");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ScreensViewDto>(Json))!;
    }

    private static async Task<ScenarioBookDto> BookAsync(HttpClient client, string repo)
    {
        using var response = await client.GetAsync($"/api/scenarios?repo={repo}");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ScenarioBookDto>(Json))!;
    }

    private async Task SweepAsync()
    {
        var scopes = factory.Services.GetRequiredService<IServiceScopeFactory>();
        await using (var scope = ReviewSystemViewer.CreateScope(scopes, ScreensHostedService.Actor))
            await scope.ServiceProvider.GetRequiredService<ScreensService>().SweepAsync(CancellationToken.None);
        await WorkAsync();
    }

    private static async Task<ChangeViewDto> ChangeAsync(HttpClient client, string repo, int pr)
    {
        using var response = await client.GetAsync($"/api/changes/view?repo={repo}&pr={pr}");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ChangeViewDto>(Json))!;
    }

    /// <summary>Classifies the PRs into flows, queues screens runs (twice, so other tests' candidates cannot crowd them out) and works them.</summary>
    private async Task CaptureAsync()
    {
        var scopes = factory.Services.GetRequiredService<IServiceScopeFactory>();
        await using (var scope = ReviewSystemViewer.CreateScope(scopes, FlowHostedService.Actor))
            await scope.ServiceProvider.GetRequiredService<FlowService>().SweepAsync(CancellationToken.None);
        for (var i = 0; i < 3; i++)
        {
            await using var scope = ReviewSystemViewer.CreateScope(scopes, ScreensHostedService.Actor);
            await scope.ServiceProvider.GetRequiredService<ScreensService>().SweepAsync(CancellationToken.None);
        }

        await WorkAsync();
    }

    private async Task WorkAsync()
    {
        var scopes = factory.Services.GetRequiredService<IServiceScopeFactory>();
        for (var i = 0; i < 50; i++)
        {
            await using var scope = ReviewSystemViewer.CreateScope(scopes, ScreensHostedService.Actor);
            if (await scope.ServiceProvider.GetRequiredService<ScreensService>().WorkAsync(CancellationToken.None) is null)
                return;
        }
    }

    private async Task<string> SeedProjectAsync(string repo)
    {
        var checkout = Directory.CreateTempSubdirectory("th238-checkout-").FullName;
        Directory.CreateDirectory(Path.Combine(checkout, "client"));
        var now = DateTime.UtcNow;
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Projects.Add(new Project
        {
            Id = Guid.NewGuid(), Name = $"th238-{Guid.NewGuid():N}"[..20], GitRepositoryUrl = $"https://github.com/{repo}.git", LocalRepositoryPath = checkout,
            CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return checkout;
    }

    /// <summary>A PR on the scripted host and its review run. Flows are read at the base; <see cref="BaseSha"/> also has screens.yaml.</summary>
    private async Task<ReviewRun> PrAsync(string repo, int number, string title, string author, string[] paths, string baseSha = BaseSha,
        string association = "MEMBER")
    {
        var head = $"head{number:D8}";
        var pr = factory.Host.Open(number, title, author, baseSha, head,
            paths.Select(p => new CodeHostChangedFile(p, CodeHostFileStatus.Modified, 10, 2)).ToList(), "");
        pr.Description = "";
        pr.AuthorAssociation = association;
        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Subject = new ReviewSubject
            {
                Host = ReviewHost.GitHub, Repo = repo, PrNumber = number, Title = title, Url = $"https://github.com/{repo}/pull/{number}",
                AuthorLogin = author, OpenedByLogin = author, BaseRef = "main", HeadRef = $"fix/pr-{number}", BaseSha = baseSha, HeadSha = head, CreatedAt = now,
            },
            Status = ReviewRunStatus.Running,
            Stage = ReviewStage.Review,
            Round = 1,
            StartedAt = now,
            UpdatedAt = now,
        };
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    /// <summary>The (retired) pool delegate's task that built the PR: a follow-up continues in its directory.</summary>
    private async Task<AgentTask> SeedBuildingTaskAsync(string owner)
    {
        var directory = Directory.CreateTempSubdirectory("th238-agent-").FullName;
        var now = DateTime.UtcNow;
        var task = new AgentTask
        {
            Id = Guid.NewGuid(), Title = "Build the badge", Goal = "Build the badge", WorkingDirectory = directory, Status = AgentTaskStatus.Succeeded,
            Role = AgentTaskRole.Code, WorktreeBranch = "fix/pr-23811", OwnerLogin = owner, CreatedAt = now,
        };
        task.RootTaskId = task.Id;
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private async Task SeedLinkAsync(string repo, int pr, AgentTask task, string owner)
    {
        var now = DateTime.UtcNow;
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Set<ChangeLink>().Add(new ChangeLink
        {
            Id = Guid.NewGuid(), Repo = repo, PrNumber = pr, HeadRef = $"fix/pr-{pr}", AgentTaskId = task.Id, OwnerLogin = owner, Source = ChangeLink.SourceDetected,
            CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Writes what the capture script writes: two affected stories (the changed story file and a page importing the component) at each
    /// viewport, the component's desktop shot changed with an introduced overlap, and a head Storybook build. A job named in
    /// <see cref="Fail"/> fails instead.
    /// </summary>
    public sealed class FakeScreensRunner : IScreensRunner
    {
        public ConcurrentQueue<ScreensJob> Jobs { get; } = new();
        public ConcurrentDictionary<string, string> Fail { get; } = new();

        public async Task<ScreensRunnerResult> RunAsync(ScreensJob job, CancellationToken ct)
        {
            Jobs.Enqueue(job);
            if (Fail.TryGetValue($"{job.Repo}#{job.PrNumber}", out var error))
                return new ScreensRunnerResult(error, "storybook build exited 1");
            var shots = Path.Combine(job.OutputDirectory, "shots");
            Directory.CreateDirectory(shots);
            Directory.CreateDirectory(Path.Combine(job.OutputDirectory, "storybook-head"));
            await File.WriteAllTextAsync(Path.Combine(job.OutputDirectory, "storybook-head", "index.html"), "<html>head storybook</html>", ct);
            if (job.Mode == ScreensModes.Book)
                return await BookAsync(job, shots, ct);
            if (job.ChangedFiles.Any(f => f.StartsWith("client/src/scenarios/", StringComparison.Ordinal)))
                return await ScenarioPrAsync(job, shots, ct);
            var stories = new[]
            {
                new ScreensManifestStory("components-badge--default", "Components/Badge", "Default", "client/src/Badge.stories.tsx", "changed story file", true),
                new ScreensManifestStory("pages-home--desktop", "Pages/Home", "Desktop", "client/src/Home.stories.tsx", "imports client/src/Badge.tsx", true),
            };
            var list = new List<ScreensManifestShot>();
            foreach (var story in stories)
            {
                foreach (var viewport in job.Config.Viewports)
                {
                    var stem = $"{story.Id}--{viewport.Name}";
                    foreach (var side in new[] { "before", "after", "diff" })
                        await File.WriteAllBytesAsync(Path.Combine(shots, $"{stem}.{side}.png"), Png, ct);
                    var changed = story.Id == "components-badge--default" && viewport.Name == "desktop";
                    list.Add(new ScreensManifestShot(story.Id, viewport.Name, viewport.Width, viewport.Height, $"shots/{stem}.before.png", $"shots/{stem}.after.png",
                        $"shots/{stem}.diff.png", changed ? 0.05 : 0, changed,
                        changed ? [new ScreensManifestFinding("overlap", "button \"Save\"", "button \"Cancel\"", true, new ScreensRect(60, 12, 30, 28))] : []));
                }
            }

            var manifest = new ScreensManifest(1, stories, list, "storybook-head", false, null);
            await File.WriteAllTextAsync(Path.Combine(job.OutputDirectory, "manifest.json"), JsonSerializer.Serialize(manifest, ProcessScreensRunner.Json), ct);
            return new ScreensRunnerResult(null, "done");
        }

        private const string GoodOutline = "headings: Needs me\nactions: Answer | Open\ncontrols: 6 (6 above the fold)\ntext: 400 characters\npage: 1440x900 at 1440x900";

        /// <summary>GitHub #240: a book of two J1 steps (the second squeezed on a phone) at the head alone, with a non-scenario story beside them.</summary>
        private static async Task<ScreensRunnerResult> BookAsync(ScreensJob job, string shots, CancellationToken ct)
        {
            ScreensManifestScenario Step(int n, string title) =>
                new("J1", "What needs me now?", n, title, "Alice (author)", "See every approval and question waiting on me");
            var stories = new[]
            {
                new ScreensManifestStory("scenarios-j1--2-answer", "Scenarios/J1 What needs me now?", "2 Answer the top question", "client/src/scenarios/J1.stories.tsx",
                    "scenario book", false) { Scenario = Step(2, "Answer the top question") },
                new ScreensManifestStory("scenarios-j1--1-open-home", "Scenarios/J1 What needs me now?", "1 Open the home page", "client/src/scenarios/J1.stories.tsx",
                    "scenario book", false) { Scenario = Step(1, "Open the home page") },
                new ScreensManifestStory("scenarios-helpers--plain", "Scenarios/Helpers", "Plain", "client/src/scenarios/Helpers.stories.tsx", "scenario book", false),
            };
            var list = new List<ScreensManifestShot>();
            foreach (var story in stories.Where(s => s.Scenario is not null))
            {
                foreach (var viewport in job.Config.Viewports)
                {
                    var stem = $"{story.Id}--{viewport.Name}";
                    await File.WriteAllBytesAsync(Path.Combine(shots, $"{stem}.png"), Png, ct);
                    var squeezed = story.Scenario!.Step == 2 && viewport.Name == "phone";
                    list.Add(new ScreensManifestShot(story.Id, viewport.Name, viewport.Width, viewport.Height, null, $"shots/{stem}.png", null, 0, false,
                        squeezed ? [new ScreensManifestFinding("squeezed", "text \"Rename the settlement job?\"", "4 lines in 60px", false, new ScreensRect(0, 0, 60, 80))] : [])
                    { Outline = GoodOutline });
                }
            }

            var manifest = new ScreensManifest(1, stories, list, "storybook-head", false, null);
            await File.WriteAllTextAsync(Path.Combine(job.OutputDirectory, "manifest.json"), JsonSerializer.Serialize(manifest, ProcessScreensRunner.Json), ct);
            return new ScreensRunnerResult(null, "book done");
        }

        /// <summary>GitHub #240: a PR that squeezes a J2 step's title (the review run defect) at desktop: the head has the finding, the base not.</summary>
        private static async Task<ScreensRunnerResult> ScenarioPrAsync(ScreensJob job, string shots, CancellationToken ct)
        {
            var story = new ScreensManifestStory("scenarios-j2--1-find-my-change", "Scenarios/J2 Where are my changes?", "1 Find my change",
                "client/src/scenarios/J2 Where are my changes.stories.tsx", "changed story file", true)
            {
                Scenario = new ScreensManifestScenario("J2", "Where are my changes?", 1, "Find my change", "Alice (author)", "See where each change waits"),
            };
            var list = new List<ScreensManifestShot>();
            foreach (var viewport in job.Config.Viewports)
            {
                var stem = $"{story.Id}--{viewport.Name}";
                foreach (var side in new[] { "before", "after", "diff" })
                    await File.WriteAllBytesAsync(Path.Combine(shots, $"{stem}.{side}.png"), Png, ct);
                var changed = viewport.Name == "desktop";
                list.Add(new ScreensManifestShot(story.Id, viewport.Name, viewport.Width, viewport.Height, $"shots/{stem}.before.png", $"shots/{stem}.after.png",
                    $"shots/{stem}.diff.png", changed ? 0.08 : 0, changed,
                    changed ? [new ScreensManifestFinding("squeezed", "text \"Settlement retries\"", "3 lines in 52px", true, new ScreensRect(10, 10, 52, 60))] : [])
                { Outline = GoodOutline, BaseOutline = GoodOutline });
            }

            var manifest = new ScreensManifest(1, [story], list, "storybook-head", false, null);
            await File.WriteAllTextAsync(Path.Combine(job.OutputDirectory, "manifest.json"), JsonSerializer.Serialize(manifest, ProcessScreensRunner.Json), ct);
            return new ScreensRunnerResult(null, "done");
        }
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        public ScriptedCodeHost Host { get; } = CreateHost();
        public FakeScreensRunner Runner { get; } = new();
        public string ArtifactsRoot { get; } = Directory.CreateTempSubdirectory("th238-artifacts-").FullName;

        private static ScriptedCodeHost CreateHost()
        {
            var host = new ScriptedCodeHost();
            host.Capabilities = host.Capabilities with { CanReadFiles = true, CanPostConversation = true };
            host.MissingFilesReadAsNull = true;
            host.FileContents[(BaseSha, ".antiphon/flows/feature.yaml")] = FlowFixtures.Feature;
            host.FileContents[(BaseSha, ".antiphon/flows/hotfix.yaml")] = FlowFixtures.Hotfix;
            host.FileContents[(BaseSha, ".antiphon/screens.yaml")] = """
                workdir: client
                viewports:
                  - { name: desktop, width: 1440, height: 900 }
                  - { name: phone, width: 390, height: 844 }
                """;
            foreach (var bookHead in new[] { BookHead1, BookHead2 })
            {
                host.FileContents[(bookHead, ".antiphon/screens.yaml")] = """
                    workdir: client
                    book: true
                    viewports:
                      - { name: desktop, width: 1440, height: 900 }
                      - { name: phone, width: 390, height: 844 }
                    """;
            }

            host.TemplateEvidence = (_, kind, _) => kind == CodeHostTemplateEvidence.DefaultBranch ? new[] { "main" } : null;
            host.RepositoryBranch = (_, _) => new CodeHostBranchState(BaseSha, BaseSha, 0, 0);
            return host;
        }

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.PostConfigure<ReviewSettings>(s =>
            {
                s.AllowViewerHeader = true;
                s.DefaultViewerLogin = null;
            });
            services.PostConfigure<TeamHomeSettings>(s =>
            {
                s.Flows.ClassifierChain = "";
                s.Flows.ArchitectureChain = "";
                s.Flows.CacheMinutes = 0;
                s.Screens.ArtifactsRoot = ArtifactsRoot;
                s.Screens.NoteChain = "";
                s.Screens.ScoreChain = "";
                s.Screens.NeedsMeLogins = [UiLogin];
            });
            // PRs and repo files come from the scripted host, never GitHub; the capture is the fake runner, never node or a browser.
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            services.RemoveAll<IScreensRunner>();
            services.AddSingleton<IScreensRunner>(Runner);
            foreach (var hosted in services.Where(d => d.ServiceType == typeof(IHostedService)
                         && (d.ImplementationType == typeof(FlowHostedService) || d.ImplementationType == typeof(ChangeAutoFixHostedService)
                             || d.ImplementationType == typeof(ScreensHostedService))).ToList())
                services.Remove(hosted);
        }
    }
}
