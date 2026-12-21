using System.Text;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #182, "Stay in sync with upstream": grill-with-ui is registered with the pinned-source watcher (GitHub #68) as
/// <c>grill-with-ui</c> at the vendored pin. When upstream gets a new commit (a scripted code host, never real GitHub) the
/// change is reported by part (page, skill, schema), the vendored files to refresh are named, the proposed pin.json carries the
/// new commit and the new files' hashes, and a send action or state key the new SKILL.md adds is listed as already carried
/// through. Off by configuration, nothing is watched.
/// </summary>
[Category("Unit")]
public sealed class CardGrillUpstreamWatchTests
{
    private const string Tip = "2222222222222222222222222222222222222222";

    [Test]
    public async Task A_new_upstream_commit_is_reported_by_part_with_a_proposed_pin_bump()
    {
        var pin = GrillUpstream.Pin;
        var host = new ScriptedCodeHost();
        host.RefComparisons[(pin.Repo, pin.Commit, pin.Ref)] = new CodeHostComparison(pin.Commit, Tip, pin.Commit, 2, 0,
        [
            new("page.html", CodeHostFileStatus.Modified, 10, 2),
            new("SKILL.md", CodeHostFileStatus.Modified, 4, 1),
            new("server.mjs", CodeHostFileStatus.Modified, 6, 0),
            new("test/server.test.mjs", CodeHostFileStatus.Modified, 20, 0),
        ]);
        host.RangeDiffs[(pin.Repo, pin.Commit, Tip)] = "diff --git a/page.html b/page.html\n--- a/page.html\n+++ b/page.html\n@@ -1 +1 @@\n-old\n+new\n";
        var newPage = GrillUpstream.ReadText("page.html").Replace("<title>grill</title>", "<title>grill v2</title>", StringComparison.Ordinal);
        host.FileContents[(Tip, "page.html")] = newPage;
        host.FileContents[(Tip, "SKILL.md")] = GrillUpstream.ReadText("SKILL.md")
            .Replace("{ \"type\": \"finish\", \"subagent\": true } ] }", "{ \"type\": \"finish\", \"subagent\": true }, { \"type\": \"summarize\" } ] }", StringComparison.Ordinal);
        host.FileContents[(Tip, "server.mjs")] = GrillUpstream.ReadText("server.mjs") + "\n// new rule\n";

        var (watcher, services) = Watcher(host, watch: true);
        var upstream = await new CardGrillUpstreamService(watcher, services.GetRequiredService<CodeHostRouter>()).StatusAsync(check: true, CancellationToken.None);

        (upstream.Name, upstream.State, upstream.UpstreamSha, upstream.PinnedCommit).ShouldBe((GrillUpstream.SourceName, "moved", Tip, pin.Commit));
        upstream.Changed["page"].ShouldBe(["page.html"]);
        upstream.Changed["skill"].ShouldBe(["SKILL.md"]);
        upstream.Changed["schema"].ShouldBe(["server.mjs"]);
        upstream.Changed["tests"].ShouldBe(["test/server.test.mjs"]);
        upstream.VendoredChanged.ShouldBe(["page.html", "SKILL.md", "server.mjs"], ignoreOrder: true);
        upstream.Diff.ShouldNotBeNull().ShouldContain("+new");
        upstream.Detail.ShouldNotBeNull().ShouldContain("New send actions in the new SKILL.md (queued and forwarded already): summarize");
        upstream.Steps.ShouldContain(s => s.Contains("node --test test/", StringComparison.Ordinal));

        var proposed = JsonNode.Parse(upstream.ProposedPin.ShouldNotBeNull())!;
        ((string)proposed["commit"]!).ShouldBe(Tip);
        ((string)proposed["files"]!["page.html"]!["sha256"]!).ShouldBe(GrillUpstream.Sha256(Encoding.UTF8.GetBytes(newPage)));
        ((string)proposed["files"]!["LICENSE"]!["sha256"]!).ShouldBe(pin.Files.Single(f => f.Name == "LICENSE").Sha256, "unchanged files keep their hash");

        var listed = watcher.Status.Single(s => s.Name == GrillUpstream.SourceName);
        listed.Mode.ShouldBe(ReviewSourceSettings.WatchMode);
        listed.Flagged!.Instructions.ShouldContain("server/ThirdParty/grill-with-ui/page.html", "a move flags the vendored files");
        watcher.Find(GrillUpstream.SourceName).ShouldNotBeNull("accept and reject find it like a configured source");
    }

    [Test]
    public async Task With_the_watch_off_the_upstream_is_not_watched()
    {
        var (watcher, services) = Watcher(new ScriptedCodeHost(), watch: false);
        var upstream = await new CardGrillUpstreamService(watcher, services.GetRequiredService<CodeHostRouter>()).StatusAsync(check: true, CancellationToken.None);
        upstream.State.ShouldBe("not-watched");
        watcher.Status.ShouldBeEmpty();
    }

    private static (ReviewSourceWatcher Watcher, ServiceProvider Services) Watcher(ScriptedCodeHost host, bool watch)
    {
        var services = new ServiceCollection()
            .AddSingleton<ICodeHost>(host)
            .AddSingleton(Options.Create(new ReviewCodeHostSettings
            {
                Hosts = new(StringComparer.OrdinalIgnoreCase) { [ReviewCodeHostSettings.DefaultGitHubHostId] = new ReviewCodeHost() },
            }))
            .AddSingleton(Options.Create(new CardGrillSettings { Upstream = new CardGrillUpstreamSettings { Watch = watch } }))
            .AddScoped<CodeHostRouter>()
            .AddScoped<IReviewWatchedSourceProvider, CardGrillUpstreamSource>()
            .BuildServiceProvider();
        var watcher = new ReviewSourceWatcher(services.GetRequiredService<IServiceScopeFactory>(), Options.Create(new ReviewSettings()), TimeProvider.System,
            NullLogger<ReviewSourceWatcher>.Instance);
        return (watcher, services);
    }
}
