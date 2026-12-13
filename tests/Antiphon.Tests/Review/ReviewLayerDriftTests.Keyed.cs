using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2338 S3: keyed files (<c>policy.yaml</c>, <c>models.yaml</c>) and whole copies of a parent check or template are lock items too.
/// The recorded lock is the authority for what the layer was written against; the parent at the historical commit only fills an entry the
/// lock does not record.
/// </summary>
public partial class ReviewLayerDriftTests
{
    private const string KeyedTeamRoot = "teams/payments";
    private const string KeyedReMerge = "layer-team-acme-payments-from-org";

    /// <summary>
    /// V-3: three distinct values for one overridden policy part: 0.7 as the lock records it, 0.75 at the historical parent commit and 0.9 in the new
    /// parent. The merge request carries the recorded text, the report and the request name the same part, and the proposed lock round-trips.
    /// </summary>
    [Test]
    public async Task C2338_Recorded_part_beats_reconstructed_parent()
    {
        var recorded = ReviewLayerDrift.Sha("0.7");
        var host = KeyedHost(
            orgAtPin: "approval:\n  blockMinConfidence: 0.75\n  other: x\n",
            orgAtTip: "approval:\n  blockMinConfidence: 0.9\n  other: x\n",
            team: new()
            {
                ["policy.yaml"] = "approval:\n  blockMinConfidence: 0.6\n",
                ["sources.lock"] = "parents:\n"
                    + $"  org: {{ repo: acme/review-config, path: company, ref: main, sha: {OrgPin} }}\n"
                    + "items:\n"
                    + "  policy.yaml:\n"
                    + $"    base: {{ layer: org, hash: {ReviewLayerDrift.Sha("org policy as merged")}, keys: {{ approval.blockMinConfidence: {recorded} }} }}\n"
                    + "texts:\n"
                    + $"  {recorded}: \"0.7\"\n",
            });
        var agent = new KeyedMergeAgent(new ReviewLayerMergeProposal(new Dictionary<string, string> { ["policy.yaml"] = "approval:\n  blockMinConfidence: 0.65\n" },
            0.95, [], "Kept the team's stricter bar below the new org value."));
        var settings = KeyedSettings();
        using var services = KeyedServices(host, agent);
        var watcher = new ReviewSourceWatcher(services.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), TimeProvider.System,
            NullLogger<ReviewSourceWatcher>.Instance);
        (await watcher.CheckAsync(CancellationToken.None)).Single(s => s.Name == KeyedReMerge).State.ShouldBe("moved");

        var draft = await watcher.ReMergeAsync(KeyedReMerge, CancellationToken.None);

        var item = agent.Requests.ShouldHaveSingleItem().Items.ShouldHaveSingleItem();
        (item.File, item.Kind, item.State).ShouldBe(("policy.yaml", "keyed", ReviewDriftStates.DriftedTouched));
        var part = item.Parts.ShouldHaveSingleItem();
        part.Name.ShouldBe("approval.blockMinConfidence");
        part.LockedText.ShouldBe("0.7", "the old text the lock records wins over the parent at the historical commit (0.75)");
        part.LockedHash.ShouldBe(recorded);
        (part.NewHash, part.NewText).ShouldBe((ReviewLayerDrift.Sha("0.9"), "0.9"));
        item.Override.ShouldBe("approval:\n  blockMinConfidence: 0.6\n");

        // The layers report reads the same lock against the org now and names the same part.
        await using var scope = services.CreateAsyncScope();
        var report = await new ReviewLayerReportService(settings, scope.ServiceProvider.GetRequiredService<CodeHostRouter>(), ReviewLayerSystem.None, null,
            TimeProvider.System).ReportAsync(CancellationToken.None);
        var reported = report.Bundles.Single(b => b.Name == "acme/payments").Items.Single(i => i.File == "policy.yaml");
        (reported.Kind, reported.State).ShouldBe(("keyed", ReviewDriftStates.DriftedTouched));
        reported.Parts.Select(p => (p.Name, p.Locked, p.Now)).ShouldBe([("approval.blockMinConfidence", recorded, ReviewLayerDrift.Sha("0.9"))]);

        // The proposal's lock records the part against the new parent with its text, and Antiphon writes the same bytes back.
        var lockText = draft.Files.ShouldNotBeNull()["sources.lock"];
        var written = ReviewLayerLock.Parse(lockText);
        written.Parents["org"].Sha.ShouldBe(OrgTip);
        var keyed = written.Item("policy.yaml").ShouldNotBeNull();
        (keyed.Kind, keyed.BaseLayer).ShouldBe(("keyed", "org"));
        keyed.Parts.Keys.ShouldBe(item.Parts.Select(p => p.Name).ToList(), "report, request and lock agree on the part identities");
        keyed.Parts["approval.blockMinConfidence"].ShouldBe(ReviewLayerDrift.Sha("0.9"));
        written.Text(keyed.Parts["approval.blockMinConfidence"]).ShouldBe("0.9");
        written.Write().ShouldBe(lockText);
        ReviewLayerLock.Parse(written.Write()).Write().ShouldBe(lockText);
    }

    private static ReviewSettings KeyedSettings(Action<ReviewLayerSettings>? configure = null)
    {
        var layers = new ReviewLayerSettings
        {
            Org = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "company", Ref = "main" },
            Teams = new(StringComparer.OrdinalIgnoreCase)
            {
                ["acme/payments"] = new ReviewBundleSourceSettings { Repo = "acme/payments-review", Path = KeyedTeamRoot, Sha = TeamPin },
            },
        };
        configure?.Invoke(layers);
        return new ReviewSettings { Layers = layers };
    }

    /// <summary>The org bundle at <see cref="OrgPin"/> and <see cref="OrgTip"/> (its <c>policy.yaml</c>) and the team bundle at <see cref="TeamPin"/>.</summary>
    private static ScriptedCodeHost KeyedHost(string? orgAtPin, string? orgAtTip, Dictionary<string, string> team, Dictionary<string, string>? orgFilesAtPin = null,
        Dictionary<string, string>? orgFilesAtTip = null)
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        host.FileContents[(TeamPin, $"{KeyedTeamRoot}/layer.yaml")] = "name: payments\nparent: org\n";
        foreach (var (path, text) in team)
            host.FileContents[(TeamPin, $"{KeyedTeamRoot}/{path}")] = text;
        if (orgAtPin is not null)
            host.FileContents[(OrgPin, "company/policy.yaml")] = orgAtPin;
        if (orgAtTip is not null)
            host.FileContents[(OrgTip, "company/policy.yaml")] = orgAtTip;
        foreach (var (path, text) in orgFilesAtPin ?? [])
            host.FileContents[(OrgPin, $"company/{path}")] = text;
        foreach (var (path, text) in orgFilesAtTip ?? [])
            host.FileContents[(OrgTip, $"company/{path}")] = text;
        host.RefComparisons[("acme/review-config", "main", "main")] = new CodeHostComparison("main", OrgTip, OrgTip, 0, 0, []);
        host.RefComparisons[("acme/review-config", OrgPin, "main")] = new CodeHostComparison(OrgPin, OrgTip, OrgPin, 1, 0,
            [new("company/policy.yaml", CodeHostFileStatus.Modified, 1, 1)]);
        host.RefComparisons[("acme/review-config", OrgTip, "main")] = new CodeHostComparison(OrgTip, OrgTip, OrgTip, 0, 0, []);
        host.RangeDiffs[("acme/review-config", OrgPin, OrgTip)] = "diff --git a/company/policy.yaml b/company/policy.yaml\n";
        return host;
    }

    private static ServiceProvider KeyedServices(ScriptedCodeHost host, IReviewLayerMergeAgent agent) =>
        new ServiceCollection()
            .AddSingleton<ICodeHost>(host)
            .AddSingleton(Options.Create(new ReviewCodeHostSettings
            {
                Hosts = new(StringComparer.OrdinalIgnoreCase) { [ReviewCodeHostSettings.DefaultGitHubHostId] = new ReviewCodeHost() },
            }))
            .AddScoped<CodeHostRouter>()
            .AddSingleton(agent)
            .AddSingleton<IReviewSourcePinStore>(new ReviewLayerReMergeTests.MemoryPinStore())
            .BuildServiceProvider();

    private sealed class KeyedMergeAgent(ReviewLayerMergeProposal proposal) : IReviewLayerMergeAgent
    {
        public List<ReviewLayerMergeRequest> Requests { get; } = [];

        public Task<ReviewLayerMergeProposal> MergeAsync(ReviewLayerMergeRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(proposal with { Model = "top-tier", PromptVersion = "layer-merge@test" });
        }
    }
}
