using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2338 S4: <c>GET /api/review-runs/{id}/config/repo-lock</c> over HTTP against the real host and Postgres with a scripted code host: the
/// repo root's <c>sources.lock</c> as Antiphon writes it for one run, at the run's exact base and against the org, team and ordered facet
/// bundles the run stamped, read again at their stamped commits. Each case seeds its own run and its own commits; a case reads only what it
/// scripted. The download is the deliverable: the bytes, their filename and the base and context they name, read at the HTTP recipient.
/// </summary>
[Category("Integration")]
[NotInParallel("review-repo-lock")]
[ParallelLimiter<ProcessSpawnLimit>]
[ClassDataSource<ReviewRepoLockTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ReviewRepoLockTests(ReviewRepoLockTests.Factory factory)
{
    private const string Repo = "acme/widgets";
    private const string ConfigRepo = "acme/review-config";
    private const string TeamRepo = "acme/payments-review";
    private const string Granted = "https://github.example/api/v3/|2338";

    private const string Template = "Escalate {{finding}} to the owners.\n";

    [Test]
    public async Task C2338_Exports_the_stamped_root_lock(CancellationToken ct)
    {
        var world = World.Create("a1");
        world.HostAll(factory.Host);
        // A misleading live ref: the floating refs of the shared repos now point at other commits with other text; the run's stamp wins.
        factory.Host.RefComparisons[(ConfigRepo, "main", "main")] = new CodeHostComparison("main", Sha("ff", "a1"), Sha("ff", "a1"), 0, 0, []);
        factory.Host.FileContents[(Sha("ff", "a1"), "company/policy.yaml")] = "approval:\n  blockMinConfidence: 0.01\n";
        var runId = await SeedRunAsync(world.Stamp(), world.BaseSha, ct,
            new ReviewRunOverrides { CheckIds = ["SEED-0001"], DecisionChain = "decisions-cheap" });
        var writes = WriteCount();
        using var client = factory.CreateClient();

        using var first = await client.GetAsync($"/api/review-runs/{runId}/config/repo-lock", ct);
        first.StatusCode.ShouldBe(HttpStatusCode.OK, await first.Content.ReadAsStringAsync(ct));
        using var second = await client.GetAsync($"/api/review-runs/{runId}/config/repo-lock", ct);
        second.StatusCode.ShouldBe(HttpStatusCode.OK, await second.Content.ReadAsStringAsync(ct));

        var bytes = await first.Content.ReadAsByteArrayAsync(ct);
        (await second.Content.ReadAsByteArrayAsync(ct)).ShouldBe(bytes, "a repeat export of the same run is byte-equal");
        first.Content.Headers.ContentDisposition.ShouldNotBeNull().FileName.ShouldNotBeNull().Trim('"').ShouldBe("sources.lock");
        first.Content.Headers.ContentType?.MediaType.ShouldBe("application/yaml");
        first.Headers.GetValues("X-Antiphon-Repo-Lock-Base").ShouldHaveSingleItem().ShouldBe(world.BaseSha);
        first.Headers.GetValues("X-Antiphon-Repo-Lock-Context").ShouldHaveSingleItem().ShouldBe(world.Context);

        var text = Encoding.UTF8.GetString(bytes);
        var root = Yaml(text);
        Scalar(root, "context").ShouldBe(world.Context, "the ordered org, team, csharp, k8s identities");
        var generated = (YamlMappingNode)root.Children[new YamlScalarNode("generated")];
        (Scalar(generated, "repo"), Scalar(generated, "base")).ShouldBe((Repo, world.BaseSha));

        var parsed = ReviewLayerLock.Parse(text);
        parsed.Parents.Keys.Order(StringComparer.Ordinal).ShouldBe(["facet/csharp", "facet/k8s", "org", "system", "team"]);
        parsed.Parents["org"].ShouldBe(new ReviewBundlePin(ConfigRepo, "company", "main", world.OrgSha));
        parsed.Parents["team"].ShouldBe(new ReviewBundlePin(TeamRepo, "", null, world.TeamSha));
        (parsed.Parents["facet/csharp"].Sha, parsed.Parents["facet/k8s"].Sha).ShouldBe((world.CsharpSha, world.K8sSha));
        parsed.Parents["system"].Version.ShouldNotBeNullOrWhiteSpace();
        parsed.Parents.Values.ShouldAllBe(p => p.Sha == null || p.Sha.Length == 40, "full upstream commits");

        // Exact effective parent per kind: the team's key over the org's, the nearest facet's template, the org's model route.
        var policy = parsed.Items["policy.yaml"];
        policy.Parts["approval.blockMinConfidence"].ShouldBe(Hash("0.8"));
        parsed.Text(policy.Parts["approval.blockMinConfidence"]).ShouldBe("0.8");
        var models = parsed.Items["models.yaml"];
        parsed.Text(models.Parts["paths.\"src/**\""]).ShouldBe("{\"tier\":\"deep\"}");
        var copy = parsed.Items["prompts/escalate.tpl"];
        copy.Parts.ShouldHaveSingleItem().Value.ShouldBe(Hash(Template.TrimEnd()));
        text.ShouldNotContain("0.01", customMessage: "the live ref's commit supplies nothing");

        // Read only: no write, pull request, review, reply or merge on the code host, and no ref resolved or polled.
        WriteCount().ShouldBe(writes);
        factory.Host.SourceReads.ShouldNotContain(r => r.Kind == "compare" && r.From == "main");
    }

    [Test]
    public async Task C2338_Export_composes_only_the_ordered_lower_layers(CancellationToken ct)
    {
        var world = World.Create("a2");
        world.HostAll(factory.Host);
        // The repo's path layer and the repo root itself carry distinct sentinels; neither may become the root's parent.
        factory.Host.FileContents[(world.BaseSha, ".antiphon/review/paths/api/policy.yaml")] = "approval:\n  blockMinConfidence: 0.11\n";
        var stamp = world.Stamp();
        var path = new ReviewBundle(ReviewLayerKinds.Path, "api", ReviewHost.GitHub, Repo, ".antiphon/review/paths/api", world.BaseSha, true, null,
            new Dictionary<string, string> { ["policy.yaml"] = "approval:\n  blockMinConfidence: 0.11\n" }, []);
        stamp = stamp with { Bundles = [.. stamp.Bundles, path.Entry()] };
        var runId = await SeedRunAsync(stamp, world.BaseSha, ct, new ReviewRunOverrides { CheckIds = ["SEED-0002"] });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/api/review-runs/{runId}/config/repo-lock", ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        var text = await response.Content.ReadAsStringAsync(ct);
        var parsed = ReviewLayerLock.Parse(text);

        parsed.Parents.Keys.ShouldNotContain(k => k.StartsWith("path", StringComparison.Ordinal) || k.StartsWith("repo", StringComparison.Ordinal));
        parsed.Parents.Values.ShouldNotContain(p => p.Repo == Repo, "the reviewed repo is never its own parent");
        var part = parsed.Items["policy.yaml"].Parts["approval.blockMinConfidence"];
        (part, parsed.Text(part)).ShouldBe((Hash("0.8"), "0.8"), "the team's value, not the path layer's 0.11 nor the root's own 0.9");
        parsed.Texts.Values.ShouldNotContain(t => t.Contains("0.11") || t.Contains("0.9"));
        parsed.Text(parsed.Items["prompts/escalate.tpl"].Parts.Single().Value).ShouldBe(Template.TrimEnd(), "the nearest facet's (k8s) template");
    }

    [Test]
    public async Task C2338_Missing_or_mismatched_stamp_cannot_export(CancellationToken ct)
    {
        var world = World.Create("a3");
        world.HostAll(factory.Host);
        using var client = factory.CreateClient();

        // No layer stamp at all.
        var unstamped = await SeedRunAsync(null, world.BaseSha, ct);
        await RefusedAsync(client, unstamped, "review_repo_lock_unavailable", ct);

        // The team bundle reads differently at its stamped commit than the run recorded.
        var changed = await SeedRunAsync(world.Stamp(), world.BaseSha, ct);
        factory.Host.FileContents[(world.TeamSha, "policy.yaml")] = "approval:\n  blockMinConfidence: 0.81\n";
        var body = await RefusedAsync(client, changed, "review_repo_lock_inputs", ct);
        body.ShouldContain("reads differently");

        // An unavailable pin: the facet's stamped commit is not a full commit.
        var stamp = world.Stamp();
        var shortPin = stamp with { Bundles = stamp.Bundles.Select(b => b.Name == "k8s" ? b with { Sha = b.Sha[..12] } : b).ToList() };
        var unavailable = await SeedRunAsync(shortPin, world.BaseSha, ct);
        (await RefusedAsync(client, unavailable, "review_repo_lock_inputs", ct)).ShouldContain("no full commit");
    }

    [Test]
    public async Task C2338_Eval_candidate_cannot_export_a_repo_lock(CancellationToken ct)
    {
        var world = World.Create("a4");
        world.HostAll(factory.Host);
        using var client = factory.CreateClient();

        var stamp = world.Stamp();
        var candidateStamp = stamp with { Bundles = stamp.Bundles.Select(b => b.Kind == ReviewLayerKinds.Team ? b with { Candidate = true } : b).ToList() };
        var candidate = await SeedRunAsync(candidateStamp, world.BaseSha, ct);
        (await RefusedAsync(client, candidate, "review_repo_lock_inputs", ct)).ShouldContain("eval candidate");

        var variant = await SeedRunAsync(world.Stamp(), world.BaseSha, ct, new ReviewRunOverrides
        {
            Files = [new ReviewLayerFileOverride { Layer = "repo", Path = "policy.yaml", Text = "approval:\n  blockMinConfidence: 0.3\n" }],
        });
        await RefusedAsync(client, variant, "review_repo_lock_candidate", ct);
    }

    [Test]
    public async Task C2338_Foreign_lock_context_supplies_no_history(CancellationToken ct)
    {
        var world = World.Create("a5");
        world.HostAll(factory.Host);
        using var client = factory.CreateClient();

        // Export from run A and commit the bytes at a new base: the repo owner's step.
        var exported = await DownloadAsync(client, await SeedRunAsync(world.Stamp(), world.BaseSha, ct), ct);
        var committed = world.Commit(factory.Host, exported);

        // The same layers again: the committed lock is current, so there is no eligible change.
        var same = await SeedRunAsync(world.Stamp(baseSha: committed), committed, ct);
        (await RefusedAsync(client, same, "review_repo_lock_current", ct)).ShouldContain("no eligible change");

        // Reordered facets are another context: the committed lock reads as no lock, so the run gets its own export, not "current".
        var reordered = world.Stamp(facetsReversed: true, baseSha: committed);
        var foreign = await DownloadAsync(client, await SeedRunAsync(reordered, committed, ct), ct);
        var foreignContext = Scalar(Yaml(foreign), "context");
        foreignContext.ShouldBe(World.ContextOf(reordered));
        foreignContext.ShouldNotBe(world.Context);
        ReviewLayerLock.Parse(foreign).Merges.ShouldBeEmpty();

        // A commit advance alone keeps the context: the team moved only an unrelated key, so the lock refreshes (drifted clean) under it.
        world.HostTeamNext(factory.Host, "approval:\n  blockMinConfidence: 0.8\npost:\n  minConfidence: 0.6\n");
        var advanced = world.Stamp(teamSha: world.TeamNextSha, baseSha: committed);
        var refreshed = await DownloadAsync(client, await SeedRunAsync(advanced, committed, ct), ct);
        Scalar(Yaml(refreshed), "context").ShouldBe(world.Context);
        ReviewLayerLock.Parse(refreshed).Parents["team"].Sha.ShouldBe(world.TeamNextSha);
    }

    [Test]
    public async Task C2338_Touched_or_conflicted_lock_cannot_be_downloaded(CancellationToken ct)
    {
        var world = World.Create("a6");
        world.HostAll(factory.Host);
        using var client = factory.CreateClient();
        var exported = await DownloadAsync(client, await SeedRunAsync(world.Stamp(), world.BaseSha, ct), ct);
        var committed = world.Commit(factory.Host, exported);

        // The team changes the very key the repo root overrides: touched drift needs a re-merge, not a fresh lock.
        world.HostTeamNext(factory.Host, "approval:\n  blockMinConfidence: 0.85\n");
        var touched = await SeedRunAsync(world.Stamp(teamSha: world.TeamNextSha, baseSha: committed), committed, ct);
        (await RefusedAsync(client, touched, "review_repo_lock_drifted", ct)).ShouldContain("policy.yaml: drifted-touched");

        // The org drops the model route the repo root overrides: the locked part is gone, a conflict.
        world.HostOrgWithoutModels(factory.Host);
        var gone = await SeedRunAsync(world.Stamp(orgSha: world.OrgNextSha, baseSha: committed), committed, ct);
        (await RefusedAsync(client, gone, "review_repo_lock_drifted", ct)).ShouldContain("models.yaml: conflict");
    }

    [Test]
    public async Task C2338_Wrong_viewer_cannot_obtain_a_repo_lock(CancellationToken ct)
    {
        var world = World.Create("a7");
        world.HostAll(factory.Host);
        var runId = await SeedRunAsync(world.Stamp(), world.BaseSha, ct);
        var reads = new ConcurrentQueue<string>();
        factory.Host.BeforeRead = (path, _) =>
        {
            reads.Enqueue(path);
            return Task.CompletedTask;
        };
        try
        {
            // Sign-in scoping as GitHub mode applies it: a viewer reads only runs of the repositories their grants name.
            var gitHub = Options.Create(new ReviewSettings { Auth = { Mode = ReviewAuthModes.GitHub } });
            async Task<T> AsAsync<T>(string grant, Func<ReviewEffectiveConfigService, Task<T>> call)
            {
                var viewer = new ReviewViewer("viewer", null, [], new HashSet<string>(StringComparer.Ordinal) { grant });
                await using var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), viewer);
                var scoped = ActivatorUtilities.CreateInstance<ReviewReadScope>(scope.ServiceProvider, gitHub);
                return await call(ActivatorUtilities.CreateInstance<ReviewEffectiveConfigService>(scope.ServiceProvider, scoped, viewer));
            }

            const string other = "https://github.example/api/v3/|9999";
            var denied = await Should.ThrowAsync<MaskedNotFoundException>(() => AsAsync(other, s => s.GetRunRepoLockAsync(runId, ct)));
            var configDenied = await Should.ThrowAsync<MaskedNotFoundException>(() => AsAsync(other, s => s.GetRunAsync(runId, ct)));
            denied.Message.ShouldBe(configDenied.Message, "the same refusal as the config view");
            reads.ShouldBeEmpty("refused before any bundle or repo file is read");

            var granted = await AsAsync(Granted, s => s.GetRunRepoLockAsync(runId, ct));
            granted.BaseSha.ShouldBe(world.BaseSha);
            reads.ShouldNotBeEmpty();
        }
        finally
        {
            factory.Host.BeforeRead = null;
        }

        // Over HTTP a run that does not exist gets the config view's refusal.
        using var client = factory.CreateClient();
        var missing = Guid.NewGuid();
        using var lockResponse = await client.GetAsync($"/api/review-runs/{missing}/config/repo-lock", ct);
        using var configResponse = await client.GetAsync($"/api/review-runs/{missing}/config", ct);
        (lockResponse.StatusCode, configResponse.StatusCode).ShouldBe((HttpStatusCode.NotFound, HttpStatusCode.NotFound));
        lockResponse.Content.Headers.ContentDisposition.ShouldBeNull();
    }

    private async Task<string> DownloadAsync(HttpClient client, Guid runId, CancellationToken ct)
    {
        using var response = await client.GetAsync($"/api/review-runs/{runId}/config/repo-lock", ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        return await response.Content.ReadAsStringAsync(ct);
    }

    private static async Task<string> RefusedAsync(HttpClient client, Guid runId, string code, CancellationToken ct)
    {
        using var response = await client.GetAsync($"/api/review-runs/{runId}/config/repo-lock", ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, body);
        response.Content.Headers.ContentDisposition.ShouldBeNull("a refusal carries no attachment");
        body.ShouldNotContain("parents:");
        (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("code").GetString().ShouldBe(code, body);
        return body;
    }

    private int WriteCount() => factory.Host.OpenedPullRequests.Count + factory.Host.ReviewPostAttempts.Count
        + factory.Host.ConversationReplyTargets.Count;

    private async Task<Guid> SeedRunAsync(ReviewConfigBundleStamp? stamp, string baseSha, CancellationToken ct, ReviewRunOverrides? overrides = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = new ReviewRun
        {
            Subject = new ReviewSubject
            {
                Host = ReviewHost.GitHub, Repo = Repo, ProviderRepositoryKey = Granted, PrNumber = 2338, Title = "Repo lock",
                BaseSha = baseSha, HeadSha = new string('9', 40),
            },
            Stage = ReviewStage.Done, Status = ReviewRunStatus.Approved,
            ConfigBundles = stamp?.ToJson(),
            RunOverrides = overrides?.ToJson(),
        };
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync(ct);
        return run.Id;
    }

    private static string Sha(string prefix, string salt) => (prefix + salt + new string('0', 40))[..40];

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static YamlMappingNode Yaml(string text)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(text));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    private static string? Scalar(YamlMappingNode map, string key) =>
        map.Children.TryGetValue(new YamlScalarNode(key), out var node) ? (node as YamlScalarNode)?.Value : null;

    /// <summary>
    /// One case's commits: the org, team and two facet bundles and the repo root at its base, each at its own salted commit. Every commit hosted
    /// through <see cref="Put"/> is remembered, so a stamp records exactly the files the host serves at each stamped commit.
    /// </summary>
    private sealed class World(string salt)
    {
        private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _commits = new(StringComparer.Ordinal);

        public string OrgSha => Sha("01", salt);
        public string TeamSha => Sha("02", salt);
        public string TeamNextSha => Sha("12", salt);
        public string CsharpSha => Sha("03", salt);
        public string K8sSha => Sha("04", salt);
        public string OrgNextSha => Sha("11", salt);
        public string BaseSha => Sha("0b", salt);
        public string CommittedSha => Sha("1b", salt);

        public static World Create(string salt) => new(salt);

        private static readonly Dictionary<string, string> OrgFiles = new()
        {
            ["policy.yaml"] = "approval:\n  blockMinConfidence: 0.7\npost:\n  minConfidence: 0.5\n",
            ["models.yaml"] = "paths:\n  \"src/**\": { tier: deep }\n",
        };

        private static readonly Dictionary<string, string> TeamFiles = new() { ["policy.yaml"] = "approval:\n  blockMinConfidence: 0.8\n" };

        private static readonly Dictionary<string, string> CsharpFiles = new()
        {
            ["prompts/reviewer.md"] = "C# rule: no async void.",
            ["prompts/escalate.tpl"] = "An older escalation template.\n",
        };

        private static readonly Dictionary<string, string> K8sFiles = new()
        {
            ["prompts/reviewer.md"] = "K8s rule: limits on every container.",
            ["prompts/escalate.tpl"] = Template,
        };

        /// <summary>The repo root: a policy key and a model route over the layers below, and a whole copy of the nearest template.</summary>
        private static readonly Dictionary<string, string> RepoFiles = new()
        {
            ["policy.yaml"] = "approval:\n  blockMinConfidence: 0.9\n",
            ["models.yaml"] = "paths:\n  \"src/**\": { tier: fast }\n",
            ["prompts/escalate.tpl"] = "Escalate {{finding}} to the payments owners.\n",
            ["layer.yaml"] = "name: widgets\npaths:\n  - name: api\n    match: [\"src/Api/**\"]\n",
        };

        public string Context => ContextOf(Stamp());

        public void HostAll(ScriptedCodeHost host)
        {
            host.Capabilities = host.Capabilities with { CanReadFiles = true };
            Put(host, OrgSha, "company", OrgFiles);
            Put(host, TeamSha, "", TeamFiles);
            Put(host, CsharpSha, "facets/csharp", CsharpFiles);
            Put(host, K8sSha, "facets/k8s", K8sFiles);
            Put(host, BaseSha, ".antiphon/review", RepoFiles);
        }

        /// <summary>The team bundle at its next commit with <paramref name="policy"/> as its <c>policy.yaml</c>.</summary>
        public void HostTeamNext(ScriptedCodeHost host, string policy) =>
            Put(host, TeamNextSha, "", new Dictionary<string, string> { ["policy.yaml"] = policy });

        /// <summary>The org bundle at its next commit, without the <c>models.yaml</c> whose route the repo root overrides.</summary>
        public void HostOrgWithoutModels(ScriptedCodeHost host) =>
            Put(host, OrgNextSha, "company", OrgFiles.Where(f => f.Key != "models.yaml").ToDictionary(f => f.Key, f => f.Value));

        /// <summary>The repo owner commits an exported lock: the repo root again at a new base, with <c>sources.lock</c>.</summary>
        public string Commit(ScriptedCodeHost host, string lockText)
        {
            Put(host, CommittedSha, ".antiphon/review", new Dictionary<string, string>(RepoFiles) { ["sources.lock"] = lockText });
            return CommittedSha;
        }

        /// <summary>The stamp a run of these layers records: org, team, the two facets in order (k8s first when reversed), then the repo root.</summary>
        public ReviewConfigBundleStamp Stamp(bool facetsReversed = false, string? teamSha = null, string? orgSha = null, string? baseSha = null)
        {
            var org = Bundle(ReviewLayerKinds.Org, "org", ConfigRepo, "company", orgSha ?? OrgSha, "main");
            var team = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamRepo, "", teamSha ?? TeamSha, null);
            var csharp = Bundle(ReviewLayerKinds.Facet, "csharp", ConfigRepo, "facets/csharp", CsharpSha, "main");
            var k8s = Bundle(ReviewLayerKinds.Facet, "k8s", ConfigRepo, "facets/k8s", K8sSha, "main");
            // What intake's layering read of the repo records: its named root files (never policy.yaml, read by the policy resolver).
            var layering = _commits[baseSha ?? BaseSha].Where(f => f.Key is "layer.yaml" or "workflow.yaml" or "models.yaml" or "checks.patch.yaml" or "sources.lock")
                .ToDictionary(f => f.Key, f => f.Value);
            var repo = new ReviewBundle(ReviewLayerKinds.Repo, Repo, ReviewHost.GitHub, Repo, ".antiphon/review", baseSha ?? BaseSha, true, null, layering, [])
                { Selected = "the repo's .antiphon/review at the base SHA" };
            IReadOnlyList<ReviewBundle> facets = facetsReversed ? [k8s, csharp] : [csharp, k8s];
            return ReviewConfigBundleStamp.Of([org, team, .. facets, repo], "acme/payments",
                facets.Select(f => new ReviewFacetChoice(f.Name, "forced by the run")).ToList(), []);
        }

        private ReviewBundle Bundle(string kind, string name, string repo, string root, string sha, string? reference) =>
            new(kind, name, ReviewHost.GitHub, repo, root, sha, reference is null, reference, _commits[sha], []) { Selected = $"{kind} {name}" };

        /// <summary>The context an exported lock names, worked out here from the stamp: the ordered org, team and facet identities, no commits.</summary>
        public static string ContextOf(ReviewConfigBundleStamp stamp) => Hash(string.Join("\n", stamp.Bundles
            .Where(b => b.Kind is ReviewLayerKinds.Org or ReviewLayerKinds.Team or ReviewLayerKinds.Facet)
            .Select(b => $"{b.Kind}|{b.Name}|{b.Host}|{b.Repo}|{b.Path.Trim('/')}")));

        private void Put(ScriptedCodeHost host, string sha, string root, IReadOnlyDictionary<string, string> files)
        {
            _commits[sha] = files;
            foreach (var (path, text) in files)
                host.FileContents[(sha, root.Length == 0 ? path : $"{root}/{path}")] = text;
        }
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        public ScriptedCodeHost Host { get; } = new();

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            services.RemoveAll<IReviewWatchedSourceProvider>();
            services.PostConfigure<ReviewExecutorSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewPollingSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewSettings>(options =>
            {
                options.AllowViewerHeader = true;
                options.DefaultViewerLogin = "ops";
            });
        }
    }
}
