using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Flows;
using Antiphon.Server.Application.Screens;
using Antiphon.Server.Domain.Entities;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>
/// GitHub #238 without a database: <c>.antiphon/screens.yaml</c> parsing, the command line split, the run folder path guard, the rule's
/// note (every introduced overlap or clipped control named), comment text with pixel regions, the UI stage's screens detail (never a
/// waiting or failed state), and the process runner (a real <c>git</c> process: success, a failing exit, a missing program).
/// </summary>
[Category("Unit")]
public sealed class ScreensUnitTests
{
    [Test]
    public void C2860_Screens_apply_the_valid_config_only_within_the_yaml_budget()
    {
        static string Config(int depth) => $"workdir: web\n---\n{new string('[', depth)}{new string(']', depth)}";
        var problems = new List<string>();
        ScreensConfig.Parse(Config(128), problems).Workdir.ShouldBe("web");
        problems.ShouldBeEmpty();

        ScreensConfig.Parse(Config(129), problems).ShouldBe(ScreensConfig.Default);
        problems.ShouldHaveSingleItem().ShouldContain("nests deeper than 128");
    }

    [Test]
    public void Screens_yaml_parses_every_key_and_keeps_defaults_for_bad_values()
    {
        var problems = new List<string>();
        var config = ScreensConfig.Parse("""
            workdir: web/app
            command: node scripts/capture.mjs --fast
            stories: "src/**/*.stories.tsx"
            max-stories: 12
            timeout: 15m
            viewports:
              - { name: wide, width: 1920, height: 1080 }
              - { name: phone, width: 390, height: 844 }
            """, problems);
        problems.ShouldBeEmpty();
        (config.Workdir, config.Command, config.Stories, config.MaxStories, config.Timeout).ShouldBe(
            ("web/app", "node scripts/capture.mjs --fast", "src/**/*.stories.tsx", 12, (TimeSpan?)TimeSpan.FromMinutes(15)));
        config.Viewports.ShouldBe([new ScreensViewport("wide", 1920, 1080), new ScreensViewport("phone", 390, 844)]);
        config.Touches("web/app/src/A.tsx").ShouldBeTrue();
        config.Touches("web/application/A.tsx").ShouldBeFalse();
        config.Touches("server/A.cs").ShouldBeFalse();

        var empty = ScreensConfig.Parse("", problems);
        problems.ShouldBeEmpty();
        empty.ShouldBe(ScreensConfig.Default);
        empty.Workdir.ShouldBe("client");
        empty.Viewports.Select(v => v.Name).ShouldBe(["desktop", "phone"]);

        var bad = ScreensConfig.Parse("""
            workdir: ../outside
            max-stories: 9000
            timeout: forever
            colour: blue
            viewports:
              - { name: tiny, width: 10, height: 10 }
              - { name: ok, width: 800, height: 600 }
              - { name: ok, width: 800, height: 600 }
            """, problems);
        (bad.Workdir, bad.MaxStories, bad.Timeout).ShouldBe(("client", 40, (TimeSpan?)null));
        bad.Viewports.ShouldBe([new ScreensViewport("ok", 800, 600)]);
        problems.ShouldContain(p => p.Contains("workdir must be a relative folder"));
        problems.ShouldContain(p => p.Contains("max-stories must be a number from 1 to 200"));
        problems.ShouldContain(p => p.Contains("timeout must be a duration"));
        problems.ShouldContain(p => p.Contains("unknown key 'colour'"));
        problems.ShouldContain(p => p.Contains("viewport 'tiny' needs a name"));
        problems.ShouldContain(p => p.Contains("viewport 'ok' is listed twice"));

        problems.Clear();
        ScreensConfig.Parse("workdir: [\n", problems);
        problems.ShouldHaveSingleItem().ShouldContain("not valid YAML");
        problems.Clear();
        ScreensConfig.Parse("workdir: C:/abs", problems);
        problems.ShouldHaveSingleItem().ShouldContain("workdir");
        ScreensConfig.Parse("workdir: .", []).Touches("anything/at/all.cs").ShouldBeTrue();
    }

    [Test]
    public void The_command_splits_on_spaces_keeping_quoted_parts()
    {
        ProcessScreensRunner.SplitCommand("node scripts/screens-capture.mjs").ShouldBe(["node", "scripts/screens-capture.mjs"]);
        ProcessScreensRunner.SplitCommand("  \"C:/Program Files/nodejs/node.exe\"  'a b'  c ").ShouldBe(["C:/Program Files/nodejs/node.exe", "a b", "c"]);
        ProcessScreensRunner.SplitCommand("").ShouldBeEmpty();
    }

    [Test]
    public void Manifest_paths_stay_inside_the_run_folder()
    {
        var root = Directory.CreateTempSubdirectory("th238-safe-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "shots"));
            Directory.CreateDirectory(Path.Combine(root, "storybook-head"));
            File.WriteAllText(Path.Combine(root, "shots", "a.png"), "x");
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(root)!, "th238-outside.txt"), "secret");
            ScreensService.SafeRelative(root, "shots/a.png").ShouldBe("shots/a.png");
            ScreensService.SafeRelative(root, "shots\\a.png").ShouldBe("shots/a.png");
            ScreensService.SafeRelative(root, "storybook-head", directory: true).ShouldBe("storybook-head");
            ScreensService.SafeRelative(root, "shots/missing.png").ShouldBeNull();
            ScreensService.SafeRelative(root, "../th238-outside.txt").ShouldBeNull();
            ScreensService.SafeRelative(root, "shots/../../th238-outside.txt").ShouldBeNull();
            ScreensService.SafeRelative(root, Path.Combine(root, "shots", "a.png")).ShouldBeNull("absolute paths are refused");
            ScreensService.SafeRelative(root, null).ShouldBeNull();
            ScreensService.ContentType("x/index.html").ShouldStartWith("text/html");
            ScreensService.ContentType("shots/a.png").ShouldBe("image/png");
            ScreensService.FileUrl(Guid.Empty, "shots/a b.png").ShouldBe("/api/screens/runs/00000000-0000-0000-0000-000000000000/files/shots/a%20b.png");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            File.Delete(Path.Combine(Path.GetDirectoryName(root)!, "th238-outside.txt"));
        }
    }

    [Test]
    public void The_rule_note_says_what_changed_and_names_every_introduced_finding()
    {
        var run = new ScreensRun { Id = Guid.NewGuid(), PrNumber = 5 };
        var manifest = new ScreensManifest(1,
            [
                new ScreensManifestStory("home--desktop", "Pages/Home", "Desktop", "client/src/Home.stories.tsx", "imports client/src/Badge.tsx", true),
                new ScreensManifestStory("badge--new", "Components/Badge", "New", "client/src/Badge.stories.tsx", "changed story file", false),
                new ScreensManifestStory("quiet--x", "Components/Quiet", "X", null, null, true),
            ],
            [
                new ScreensManifestShot("home--desktop", "desktop", 1440, 900, "shots/h.before.png", "shots/h.after.png", "shots/h.diff.png", 0.0421, true,
                    [
                        new ScreensManifestFinding("overlap", "button \"Save\"", "button \"Cancel\"", true, new ScreensRect(60, 12, 30, 28)),
                        new ScreensManifestFinding("clipped", "tab \"Archive\"", "div.tabs", false, null),
                    ]),
                new ScreensManifestShot("home--desktop", "phone", 390, 844, "shots/hp.before.png", "shots/hp.after.png", null, 0.5, true,
                    [new ScreensManifestFinding("clipped", "button \"Export\"", "the viewport edge", true, null)]),
                new ScreensManifestShot("badge--new", "desktop", 1440, 900, null, "shots/b.after.png", null, 0, false, null),
                new ScreensManifestShot("quiet--x", "desktop", 1440, 900, "shots/q.before.png", "shots/q.after.png", "shots/q.diff.png", 0, false, null),
                new ScreensManifestShot("unknown--story", "desktop", 1440, 900, null, null, null, 0, true, null),
            ],
            "storybook-head", Truncated: true, ["quiet--x at phone: timed out"]);
        var root = Directory.CreateTempSubdirectory("th238-note-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "shots"));
            foreach (var name in new[] { "h.before.png", "h.after.png", "h.diff.png", "hp.before.png", "hp.after.png", "b.after.png", "q.before.png", "q.after.png", "q.diff.png" })
                File.WriteAllText(Path.Combine(root, "shots", name), "png");
            var shots = ScreensService.Ingest(run, manifest, root);
            shots.Count.ShouldBe(4, "a shot of a story the manifest does not list is dropped");
            shots.Single(s => s is { StoryId: "badge--new" }).IsChanged.ShouldBeTrue("a new story counts as changed");
            shots.Single(s => s is { StoryId: "quiet--x" }).IsChanged.ShouldBeFalse();
            ScreensService.Findings(shots.First(s => s.Viewport == "desktop" && s.StoryId == "home--desktop")).Count.ShouldBe(2);

            var note = ScreensService.RulesNote(manifest, shots, ["screens.yaml: unknown key 'x'."]);
            note.ShouldStartWith("2 of 3 affected stories changed on screen.");
            note.ShouldContain("- Pages/Home / Desktop: desktop 4.2% of pixels, phone 50% of pixels (imports client/src/Badge.tsx)");
            note.ShouldContain("- Components/Badge / New: desktop new (changed story file)");
            note.ShouldContain("Introduced by this change (2):");
            note.ShouldContain("- Pages/Home / Desktop at desktop: button \"Save\" overlaps button \"Cancel\"");
            note.ShouldContain("- Pages/Home / Desktop at phone: button \"Export\" is clipped by the viewport edge");
            note.ShouldNotContain("tab \"Archive\"", customMessage: "a finding the base already had is not introduced");
            note.ShouldContain("max-stories");
            note.ShouldContain("Note: quiet--x at phone: timed out");
            note.ShouldContain("Note: screens.yaml: unknown key 'x'.");

            var none = ScreensService.RulesNote(manifest with { Truncated = false, Notes = null }, shots.Where(s => s.StoryId == "quiet--x").ToList(), []);
            none.ShouldBe("0 of 1 affected story changed on screen.\nNo overlapping or clipped control was introduced.");

            ScreensService.Describe(new ScreenFindingDto("render-error", "story", "useLocation() may be used only in the context of a <Router> component.", true, null))
                .ShouldBe("the story failed to render: useLocation() may be used only in the context of a <Router> component.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void Comment_text_gives_the_story_the_region_in_pixels_and_links()
    {
        var run = new ScreensRun { Id = Guid.Parse("11111111-2222-3333-4444-555555555555"), StorybookPath = "storybook-head" };
        var shot = new ScreenShot
        {
            RunId = run.Id, StoryId = "home--desktop", Title = "Pages/Home", Name = "Desktop", File = "client/src/Home.stories.tsx", Viewport = "desktop",
            Width = 1440, Height = 900, After = "shots/h.after.png", Before = "shots/h.before.png",
        };
        var comment = new ScreenComment
        {
            RunId = run.Id, StoryId = "home--desktop", Viewport = "desktop", Side = "after", X = 0.25, Y = 0.5, Width = 0.25, Height = 0.1,
            Body = "Save and Cancel overlap.\nGive them a gap.", Author = "dana",
        };
        var text = ScreensService.CommentsText([comment], new Dictionary<Guid, List<ScreenShot>> { [run.Id] = [shot] },
            new Dictionary<Guid, ScreensRun?> { [run.Id] = run }, "https://antiphon.example", "Fix before the demo", markdown: false);
        text.ShouldStartWith("Fix before the demo");
        text.ShouldContain("1. Story Pages/Home / Desktop (id home--desktop, client/src/Home.stories.tsx), desktop viewport, after screenshot, region x 360-720, y 450-540 of 1440x900, from dana:");
        text.ShouldContain("   Save and Cancel overlap.\n   Give them a gap.");
        text.ShouldContain("   Screenshot: https://antiphon.example/api/screens/runs/11111111-2222-3333-4444-555555555555/files/shots/h.after.png");
        text.ShouldContain("   Live story (head): https://antiphon.example/api/screens/runs/11111111-2222-3333-4444-555555555555/files/storybook-head/index.html?path=/story/home--desktop");
        var markdown = ScreensService.CommentsText([comment], new Dictionary<Guid, List<ScreenShot>> { [run.Id] = [shot] },
            new Dictionary<Guid, ScreensRun?> { [run.Id] = run }, null, null, markdown: true);
        markdown.ShouldStartWith("1. **Pages/Home / Desktop** (desktop, after screenshot, x 360-720, y 450-540 of 1440x900) from dana:");
        markdown.ShouldNotContain("Screenshot:", customMessage: "no public base URL, no links");
    }

    [Test]
    public void The_ui_stage_shows_the_screens_run_and_is_never_waiting_or_failed()
    {
        new FlowScreensFact("done", 5, 3, 1, null).Describe().ShouldBe("3 of 5 stories changed on screen, 1 flagged control");
        new FlowScreensFact("done", 1, 0, 0, null).Describe().ShouldBe("0 of 1 story changed on screen");
        new FlowScreensFact("done", 0, 0, 0, null).Describe().ShouldBe("no story affected");
        new FlowScreensFact("running", 0, 0, 0, null).Describe().ShouldBe("screens capturing");
        new FlowScreensFact("failed", 0, 0, 0, "storybook build exited 1").Describe().ShouldBe("screens failed (storybook build exited 1)");
        new FlowScreensFact("skipped", 0, 0, 0, "no change under client/").Describe().ShouldBe("no screens (no change under client/)");

        var flow = FlowFixtures.Set().Flows.Single(f => f.Name == "feature");
        var facts = new FlowFacts("Move the badge", null, [], "feature/badge", ["client/src/Badge.tsx"], 12);
        foreach (var screens in new[] { new FlowScreensFact("done", 2, 2, 1, null), new FlowScreensFact("failed", 0, 0, 0, "boom"), null })
        {
            var state = FlowChangeState.Nothing with { HasPr = true, RunStatus = Antiphon.Server.Domain.Enums.ReviewRunStatus.Running, Screens = screens };
            var ui = FlowStripBuilder.Build(flow, FlowSources.Rules, "r", false, facts, state).Stages.Single(s => s.Id == "ui");
            ui.State.ShouldBe(FlowStageStates.Done, "advisory: never waiting or failed, whatever the run found");
            ui.Detail.ShouldEndWith("never blocks the merge");
            if (screens is not null)
                ui.Detail!.ShouldContain(screens.Describe());
        }
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task The_runner_starts_the_command_in_the_workdir_with_the_spec_and_reports_failures()
    {
        var checkout = Directory.CreateTempSubdirectory("th238-runner-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(checkout, "client"));
            var runner = new ProcessScreensRunner(NullLogger<ProcessScreensRunner>.Instance);
            ScreensJob Job(string command, string workdir = "client") => new(Guid.NewGuid(), "acme/widgets", 7, "base", "head", "b/7", checkout,
                ["client/src/A.tsx"], ScreensConfig.Default with { Command = command, Workdir = workdir }, Path.Combine(checkout, "out-" + Guid.NewGuid().ToString("N")[..6]),
                TimeSpan.FromMinutes(1));

            // git hash-object <spec> succeeds and prints the spec's hash: the spec path is the last argument.
            var ok = Job("git hash-object");
            var result = await runner.RunAsync(ok, CancellationToken.None);
            result.Ok.ShouldBeTrue(result.Error);
            result.LogTail!.Trim().ShouldMatch("^[0-9a-f]{40}$");
            var spec = await File.ReadAllTextAsync(Path.Combine(ok.OutputDirectory, "spec.json"));
            spec.ShouldContain("\"headSha\": \"head\"");
            spec.ShouldContain("\"changedFiles\": [");
            spec.ShouldContain("\"name\": \"phone\"");
            File.Exists(Path.Combine(ok.OutputDirectory, "run.log")).ShouldBeTrue();

            var failing = await runner.RunAsync(Job("git cat-file -e"), CancellationToken.None);
            failing.Ok.ShouldBeFalse();
            failing.Error.ShouldStartWith("The command exited with code ");

            var missing = await runner.RunAsync(Job("th238-no-such-program-anywhere --flag"), CancellationToken.None);
            missing.Error.ShouldStartWith("Could not start 'th238-no-such-program-anywhere'");

            var noFolder = await runner.RunAsync(Job("git hash-object", "web"), CancellationToken.None);
            noFolder.Error.ShouldStartWith("The checkout has no folder 'web'");
        }
        finally
        {
            Directory.Delete(checkout, recursive: true);
        }
    }
}
