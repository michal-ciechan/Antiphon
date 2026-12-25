using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Observability;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Antiphon.Tests.Review;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class C2272HistoricalLocalEvalTests
{
    private const string Suite = "pipeline-local";
    private const string Repo = "antiphon-pipeline-local";
    private const string EvalRoute = "/api/review-evals";
    private const string Pilot = "checkpoint-numbered-list";
    private const string PilotFile = "tests/Antiphon.Tests.Invariants/AgentContextContractTests.cs";
    private const string PilotHead = "71092d1eb498a4a3e676302d65ba55dc7b0372ac";
    private const string PilotRepair = "f55ae41a533f29cb3ee9b02f32d4bb2ff317966c";
    private const string Check = "SEED-0001";
    private const string Anchor =
        "return checkpointBlocks.Any(span => span.Start <= start && start + match.Length - 1 <= span.End);";
    private const string Title = "Checkpoint context stops before the numbered list";
    private const string Body = "A numbered list after a checkpoint introduction loses that context, allowing a clone instruction to escape the guard.";

    private static readonly Seed[] Seeds =
    [
        new(Pilot, "c0a118434f20d6730031478d05a875f4c8669873", PilotHead, PilotFile, 234, 241,
            ["checkpoint", "numbered list"]),
        new("tracker-claim-lock", "b0dad86406ee31f099c3180baf406aaa4a56f7b2", "24b7622758f29e20dc9beec7bbcf1061342c3e8c",
            "server/Application/Services/ExternalTrackerSyncService.cs", 101, 125, ["tracker", "lock"]),
        new("watch-input-deadline", "f6dfd9d4768d770b0197b9251d6a06adc6e34538", "e73d457337143d4bd441302e3013a50d97b84516",
            "scripts/lib/Antiphon.Nightly/DelegateWatch.cs", 149, 158, ["path", "deadline"]),
    ];

    [Test]
    public async Task Seeds_and_replays_the_pipeline_local_eval()
    {
        var repoRoot = RepoPaths.FindRoot(AppContext.BaseDirectory);
        var evalRoot = Path.Combine(repoRoot, "docs", "features", "012-review-engine", "evals");
        ReviewEvals.Suites(evalRoot).ShouldContain(Suite, "Missing canonical pipeline-local eval suite");
        var cases = ReviewEvals.Load(evalRoot, Suite);
        cases.Select(c => c.Name).ShouldBe(Seeds.Select(s => s.Name));
        Directory.EnumerateFiles(Path.Combine(evalRoot, Suite), "*.yaml").Select(Path.GetFileName)
            .Order(StringComparer.Ordinal).ShouldBe(Seeds.Select(s => s.Name + ".yaml"));
        foreach (var (item, seed) in cases.Zip(Seeds))
        {
            (item.Host, item.Repo, item.PrNumber, item.BaseSha, item.HeadSha)
                .ShouldBe((ReviewHost.Local, Repo, null, seed.BaseSha, seed.HeadSha), seed.Name);
            item.WorkflowRevisionId.ShouldBeNull();
            item.CliProfile.ShouldBeNull();
            var label = item.Expect.MustFind.ShouldHaveSingleItem();
            (label.File, label.MinSeverity, label.Posted).ShouldBe((seed.File, "major", false), seed.Name);
            label.Lines.ShouldBe([seed.FirstLine, seed.LastLine]);
            label.Phrases.ShouldBe(seed.Phrases);
        }

        if (Environment.GetEnvironmentVariable("ANTIPHON_C2272_HISTORICAL") == "1")
            await RunHistoricalPilotAsync(repoRoot, evalRoot, cases.Single(item => item.Name == Pilot));
    }

    private static async Task RunHistoricalPilotAsync(string repoRoot, string evalRoot, ReviewEvalCase pilot)
    {
        var wall = Stopwatch.StartNew();
        using var preflightTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var gitReads = new ConcurrentQueue<GitRead>();
        using var gitTrace = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AntiphonTrace.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllData,
            ActivityStopped = span =>
            {
                if (span.GetTagItem("git.runner") is "workspace" && span.GetTagItem("git.spawned") is bool spawned)
                    gitReads.Enqueue(new(span.DisplayName, spawned, span.Duration.TotalMilliseconds));
            },
        };
        ActivitySource.AddActivityListener(gitTrace);
        var history = await PreflightAsync(repoRoot, evalRoot, preflightTimeout.Token);
        var preflightMs = wall.Elapsed.TotalMilliseconds;
        string evidencePath;
        var setup = Stopwatch.StartNew();
        var execution = new List<CallTiming>();
        var teardown = new Stopwatch();

        await using (var factory = new Factory(repoRoot))
        {
            Directory.CreateDirectory(Path.Combine(factory.SuiteRoot, Suite));
            var pilotBytes = await File.ReadAllBytesAsync(Path.Combine(evalRoot, Suite, Pilot + ".yaml"), preflightTimeout.Token);
            Hash(pilotBytes).ShouldBe(history.LabelHashes[Pilot]);
            await File.WriteAllBytesAsync(Path.Combine(factory.SuiteRoot, Suite, Pilot + ".yaml"), pilotBytes, preflightTimeout.Token);
            ConfigureScript(factory);
            var stageMs = setup.Elapsed.TotalMilliseconds;
            using var client = factory.CreateDefaultClient(new TimedRequests(execution));
            var hostStartupMs = setup.Elapsed.TotalMilliseconds - stageMs;
            var workflow = factory.Services.GetRequiredService<ReviewWorkflowService>();
            workflow.Default.Name.ShouldBe("pr-review");
            var defaultHash = workflow.DefaultHash;
            factory.Services.GetRequiredService<IReviewArtifactStore>().Enabled.ShouldBeTrue();

            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = budget.Token;
            var suites = (await client.GetFromJsonAsync<ReviewEvalSuiteDto[]>(EvalRoute + "/suites", ReviewWalk.Json, ct))
                .ShouldNotBeNull();
            var suite = suites.ShouldHaveSingleItem();
            suite.Suite.ShouldBe(Suite);
            suite.Cases.ShouldBe([Pilot]);

            using var started = await client.PostAsJsonAsync(EvalRoute + "/runs", new ReviewEvalStartRequest(Suite, "bypass"), ct);
            started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync(ct));
            var eval = (await started.Content.ReadFromJsonAsync<ReviewEvalStarted>(ReviewWalk.Json, ct)).ShouldNotBeNull();
            eval.Suite.ShouldBe(Suite);
            eval.EvalId.ShouldMatch("^[0-9a-f]{12}$");
            var item = eval.Cases.ShouldHaveSingleItem();
            item.Case.ShouldBe(Pilot);
            item.RunId.ShouldNotBe(Guid.Empty);

            var runPath = $"/api/review-runs/{item.RunId}";
            var evalPath = $"{EvalRoute}/runs/{eval.EvalId}";
            var run = await WaitForClosedAsync(client, runPath, ct);
            var completion = AssertGraph(run, item.RunId.ShouldNotBeNull(), eval.EvalId, pilot);
            var reviewer = factory.Reviewer.Requests.ShouldHaveSingleItem();
            (reviewer.RunId, reviewer.Iteration, reviewer.Round, reviewer.Host, reviewer.Repo, reviewer.PrNumber, reviewer.HeadSha)
                .ShouldBe((run.Id, 1, 1, ReviewHost.Local, Repo, null, PilotHead));
            reviewer.LocalPath.ShouldBe(repoRoot);
            reviewer.AssignedChecks.ShouldBe([Check]);
            reviewer.PackHash.ShouldBe(Hash(Encoding.UTF8.GetBytes(reviewer.Pack)));
            ContainsAddedAnchor(reviewer).ShouldBeTrue();
            factory.SessionRunner.LaunchAttempts.ShouldBeEmpty();

            var findings = (await client.GetFromJsonAsync<ReviewListDto<ReviewFindingDto>>(runPath + "/findings", ReviewWalk.Json, ct))
                .ShouldNotBeNull();
            var finding = findings.Items.ShouldHaveSingleItem();
            (finding.RunId, finding.CheckId, finding.FilePath, finding.LineStart, finding.Anchor, finding.Posted)
                .ShouldBe((run.Id, Check, PilotFile, history.AnchorLine, Anchor, false));

            var live = (await client.GetFromJsonAsync<ReviewEvalScore>(evalPath, ReviewWalk.Json, ct)).ShouldNotBeNull();
            var bundleBytes = await ExportAsync(client, evalPath, ct);
            var bundle = JsonSerializer.Deserialize<ReviewEvalArtifactBundle>(bundleBytes, ReviewWalk.Json).ShouldNotBeNull();
            (bundle.Version, bundle.EvalId, bundle.Suite).ShouldBe((1, eval.EvalId, Suite));
            var captured = bundle.Cases.ShouldHaveSingleItem();
            captured.Case.ShouldBe(Pilot);
            (captured.State.RunId, captured.State.Status).ShouldBe((run.Id, ReviewRunStatus.Closed));
            var pack = captured.State.PackEvidence.ShouldNotBeNull();
            pack.Input.ShouldBe(new ReviewEvalPackInput(ReviewHost.Local, Repo, null, pilot.BaseSha, PilotHead, defaultHash));
            pack.Packs.ShouldHaveSingleItem().Group.ShouldBe(reviewer.GroupKey);
            captured.State.Selected.ShouldBe([Check]);
            pack.InputTokens.ShouldBe(run.Nodes.Sum(node => node.InputTokens));
            pack.OutputTokens.ShouldBe(run.Nodes.Sum(node => node.OutputTokens));

            var retained = captured.State.Findings.ShouldHaveSingleItem();
            (retained.Key, retained.File, retained.Line, retained.Severity, retained.Title, retained.Body, retained.Posted)
                .ShouldBe((finding.Key, PilotFile, history.AnchorLine, ReviewSeverity.Major, Title, Body, false));
            captured.State.VerifyDecisions.ShouldHaveSingleItem().ShouldBe(new VerifyDecision(PilotFile, history.AnchorLine, Title, "kept"));
            ReviewEvals.FindExpected(pilot.Expect.MustFind.ShouldHaveSingleItem(), captured.State)?.Key.ShouldBe(retained.Key);

            var callsBefore = ModelCalls(factory);
            callsBefore.Decisions.ShouldBeGreaterThan(0);
            callsBefore.Verifiers.ShouldBeGreaterThan(0);
            using var replayContent = new ByteArrayContent(bundleBytes);
            replayContent.Headers.ContentType = new("application/json");
            using var replayResponse = await client.PostAsync(EvalRoute + "/replay", replayContent, ct);
            replayResponse.StatusCode.ShouldBe(HttpStatusCode.OK, await replayResponse.Content.ReadAsStringAsync(ct));
            var replay = (await replayResponse.Content.ReadFromJsonAsync<ReviewEvalScore>(ReviewWalk.Json, ct)).ShouldNotBeNull();
            var runAfterReplay = (await client.GetFromJsonAsync<ReviewRunDetailDto>(runPath, ReviewWalk.Json, ct)).ShouldNotBeNull();
            runAfterReplay.Nodes.Select(node => node.Id).ShouldBe(run.Nodes.Select(node => node.Id));
            var callsAfter = ModelCalls(factory);
            callsAfter.ShouldBe(callsBefore);
            factory.SessionRunner.LaunchAttempts.ShouldBeEmpty();

            AssertScore(live, eval.EvalId, run.Id, captured.State);
            AssertScore(replay, eval.EvalId, run.Id, captured.State);
            var zeroCostScore = replay with { CostUsd = 0m, Cases = [replay.Cases[0] with { CostUsd = 0m }] };
            var zeroCostState = captured.State with { CostUsd = 0m };
            Should.Throw<ShouldAssertException>(() => AssertScore(zeroCostScore, eval.EvalId, run.Id, zeroCostState))
                .Message.ShouldContain("Scripted actual eval cost");
            replay.Cases[0].Checks.ShouldBe(live.Cases[0].Checks);
            run.Nodes.Single(node => node.NodeId == "categorise").CostUsd.ShouldBe(0.0007m, "Scripted categorisation charge");
            run.Nodes.Single(node => node.NodeId == "select").CostUsd.ShouldBe(0.0006m, "Scripted selection charge");
            run.Nodes.Single(node => node.NodeId == "verify").CostUsd.ShouldBe(0.0010m, "Scripted verification charge");
            live.CostUsd.ShouldBe(run.CostActualUsd);
            run.CostEstimatedUsd.ShouldBe(run.Nodes.Single(node => node.NodeId == "reviewer").CostUsd);
            run.CostUsd.ShouldBe(live.CostUsd + run.CostEstimatedUsd);
            run.CostUsd.ShouldBe(0.0223m, "Run detail total including the API-equivalent reviewer estimate");
            live.SavedUsd.ShouldBe(run.CacheSavedUsd);
            live.SavedUsd.ShouldBe(0m);
            var emptyScore = ReviewEvals.Score(pilot, captured.State with { Findings = [] });
            emptyScore.Checks.ShouldHaveSingleItem().Passed.ShouldBeFalse();
            emptyScore.Recall.ShouldBe(0d);
            emptyScore.Passed.ShouldBeFalse();

            var dbTime = Stopwatch.StartNew();
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.ReviewRuns.CountAsync(ct)).ShouldBe(1);
            var storedNodes = await db.ReviewNodeExecutions.AsNoTracking().Where(n => n.RunId == run.Id)
                .OrderBy(n => n.Sequence).ToListAsync(ct);
            storedNodes.Single(n => n.NodeId == "reviewer").CostBasis.ShouldBe("api-equivalent");
            live.CostUsd.ShouldBe(storedNodes.Where(n => n.ItemKey is null).Sum(n => n.CostUsd));
            var packs = ReviewWalk.Output<PacksOutput>(storedNodes.Single(n => n.NodeId == "packs")).ShouldNotBeNull();
            packs.Packs.ShouldHaveSingleItem().Hash.ShouldBe(reviewer.PackHash);
            var selected = ReviewWalk.Output<SelectOutput>(storedNodes.Single(n => n.NodeId == "select")).ShouldNotBeNull();
            var metadataMs = dbTime.Elapsed.TotalMilliseconds;

            evidencePath = Path.Combine(repoRoot, ".antiphon", "card-2272-eval", eval.EvalId);
            Directory.CreateDirectory(evidencePath);
            await File.WriteAllBytesAsync(Path.Combine(evidencePath, "bundle.json"), bundleBytes, ct);
            await WriteJsonAsync(evidencePath, "live-score.json", live, ct);
            await WriteJsonAsync(evidencePath, "replay-score.json", replay, ct);
            await WriteJsonAsync(evidencePath, "evidence.json", new
            {
                kind = "offline mechanics baseline",
                sourceHead = history.SourceHead,
                engineInformationalVersion = typeof(ReviewEvalService).Assembly
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                os = RuntimeInformation.OSDescription,
                history.Ranges,
                history.Repair,
                history.LabelSetHash,
                labelHashes = history.LabelHashes,
                labelProvenance = "CARD-2274 S2 R2 50d3e0c6, numbered-list closure R3 37105ca0",
                eval.EvalId,
                runId = run.Id,
                subject = pack.Input,
                iteration = run.Iterations[0],
                run.WorkflowRevisionId,
                workflow = workflow.Default.Name,
                selectedChecks = selected.Selected,
                eligibleChecks = selected.Candidates.Select(c => new { c.Id, c.Layer }),
                selected.Sources,
                packs.Mode,
                packs.PrefixHash,
                packs.InstructionsHash,
                packHash = reviewer.PackHash,
                effectiveSections = reviewer.PackSpans?.Where(s => s.Source is "checks" or "policy" or "template-context")
                    .Select(s => new { s.Source, hash = Hash(Encoding.UTF8.GetBytes(reviewer.Pack.Substring(s.Start, s.Length))) }),
                usedPackTokens = pack.Packs,
                run.ModelCache,
                run.Status,
                completion = new { completion.NodeId, completion.Outcome, completion.Summary },
                scriptedChainCalls = run.Nodes.Where(n => n.Decision?.Calls is not null)
                    .Select(n => new { n.NodeId, n.Decision!.Calls }),
                nodes = storedNodes.Select(n => new
                {
                    n.Id, n.NodeId, n.ItemKey, n.Status, n.Outcome, n.StartedAt, n.CompletedAt,
                    durationMs = (n.CompletedAt - n.StartedAt)?.TotalMilliseconds,
                    n.InputsHash, n.Provider, n.Model, n.Transport, n.InputTokens, n.OutputTokens,
                    n.CostUsd, n.CostBasis, n.CacheStatus, n.CacheSavedUsd,
                }),
                callsBefore,
                callsAfter,
                launches = factory.SessionRunner.LaunchAttempts.Count,
                verifierDecisions = captured.State.VerifyDecisions,
                queueMs = (storedNodes.First().StartedAt - run.StartedAt)?.TotalMilliseconds,
                preflightMs,
                stageMs,
                hostStartupMs,
                metadataMs,
                bundle.Version,
                bundleSha256 = Hash(bundleBytes),
                externalModelSpendUsd = 0m,
                scriptedEvalCostUsd = live.CostUsd,
                scriptedGraphCostUsd = run.CostUsd,
                scriptedGraphCostActualUsd = run.CostActualUsd,
                scriptedGraphCostEstimatedUsd = run.CostEstimatedUsd,
                scriptedGraphCostPerConfirmedCatchUsd = run.CostUsd / live.Passed,
                savedUsd = live.SavedUsd,
                recall = new { caught = 1, labelled = 1, defectClass = "checkpoint guard coverage" },
                falsePositives = 0,
                additionalValid = 0,
                duplicates = 0,
                unresolved = 0,
                unmatched = captured.State.Findings.Count - 1,
                postedNoise = replay.Noise,
                emptyFindingsScore = emptyScore,
            }, ct);
            await File.WriteAllTextAsync(Path.Combine(evidencePath, "annotation.md"),
                "The retained finding matches the CARD-2274 S2 round-2 label at the added checkpoint range check. "
                + "The repair comparison confirms sibling numbered-list context is carried into the list. "
                + "The other two labels have no engine observation in this pilot. "
                + "The scripted response exercises offline mechanics and supplies no model-quality measurement.\n", ct);
            teardown.Start();
        }

        teardown.Stop();
        using var timingTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await WriteJsonAsync(evidencePath, "timing.json", new
        {
            wallMs = wall.Elapsed.TotalMilliseconds,
            teardownMs = teardown.Elapsed.TotalMilliseconds,
            git = gitReads.ToArray(),
            gitChildStarts = gitReads.Where(read => read.Spawned).GroupBy(read => read.Operation)
                .ToDictionary(group => group.Key, group => group.Count()),
            http = execution,
        }, timingTimeout.Token);
        Console.WriteLine($"CARD-2272 eval evidence {evidencePath}");
    }

    private static void ConfigureScript(Factory factory)
    {
        factory.Decisions.Categorise(externalContract: 0.1).Yes("applies_seed_0001", 0.9);
        foreach (var id in new[] { "0002", "0003", "0004", "0005", "0006", "0007" })
            factory.Decisions.Yes($"applies_seed_{id}", 0.05);

        // The script has its own answer. Its only inputs are the assigned check and the actual diff sent to it.
        factory.Reviewer.BeforeRun = (request, _) =>
        {
            if (request.AssignedChecks.Contains(Check) && ContainsAddedAnchor(request))
                factory.Reviewer.Script(request.PrNumber ?? 0, request.Round, request.GroupKey,
                    new ScriptedFinding(Check, "major", 0.9, PilotFile, Anchor, Title, Body));
            return Task.CompletedTask;
        };
    }

    private static bool ContainsAddedAnchor(ReviewAgentRequest request) =>
        request.PackSpans?.Where(span => span.Source == "diff")
            .Select(span => ReviewDiffAnchors.Sections(request.Pack.Substring(span.Start, span.Length)))
            .Any(sections => sections.TryGetValue(PilotFile, out var diff) && diff.Split('\n')
                .Any(line => line.StartsWith('+') && line[1..].Trim() == Anchor)) == true;

    private static async Task<ReviewRunDetailDto> WaitForClosedAsync(HttpClient client, string path, CancellationToken ct)
    {
        while (true)
        {
            var run = (await client.GetFromJsonAsync<ReviewRunDetailDto>(path, ReviewWalk.Json, ct)).ShouldNotBeNull();
            if (run.Status is not (ReviewRunStatus.Queued or ReviewRunStatus.Running))
            {
                run.Status.ShouldBe(ReviewRunStatus.Closed, $"Run {run.Id} ended at {run.Nodes.LastOrDefault()?.NodeId}: {run.Nodes.LastOrDefault()?.Outcome}");
                return run;
            }
            await Task.Delay(100, ct);
        }
    }

    private static NodeExecutionDto AssertGraph(ReviewRunDetailDto run, Guid runId, string evalId, ReviewEvalCase pilot)
    {
        (run.Id, run.Subject.Host, run.Subject.Repo, run.Subject.PrNumber, run.Subject.BaseSha, run.Subject.HeadSha)
            .ShouldBe((runId, ReviewHost.Local, Repo, null, pilot.BaseSha, PilotHead));
        run.DryRun.ShouldBeTrue();
        run.ModelCache.ShouldBe("bypass");
        run.WorkflowRevisionId.ShouldNotBeNull();
        run.WorkflowRevisionId.ShouldNotBe(Guid.Empty);
        var iteration = run.Iterations.ShouldHaveSingleItem();
        (iteration.Iteration, iteration.Round, iteration.BaseSha, iteration.HeadSha, iteration.Trigger)
            .ShouldBe((1, 1, pilot.BaseSha, PilotHead, ReviewEvals.Trigger(evalId, Suite, Pilot)));
        foreach (var nodeId in new[] { "select", "packs", "reviewer", "collate", "verify" })
        {
            var node = run.Nodes.Single(node => node.NodeId == nodeId);
            node.Status.ShouldBe(ReviewNodeStatus.Succeeded, nodeId);
            node.Iteration.ShouldBe(1);
        }

        var reviewer = run.Nodes.Single(node => node.NodeId == "reviewer");
        reviewer.ItemKey.ShouldBe("correctness");
        (reviewer.Provider, reviewer.Model, reviewer.Transport, reviewer.InputTokens, reviewer.OutputTokens)
            .ShouldBe(("scripted-reviewer", "claude-scripted", ReviewTransport.Seat, 2000L, 300L));
        reviewer.CostUsd.ShouldBe(0.02m);
        reviewer.ReviewerTaskId.ShouldBeNull();
        run.OpenGate.ShouldBeNull();
        run.ActiveExecutions.ShouldBeEmpty();
        var closed = run.Nodes.Single(node => node.NodeId == "await-fixes");
        closed.Outcome.ShouldBe("would-wait");
        return closed;
    }

    private static async Task<byte[]> ExportAsync(HttpClient client, string evalPath, CancellationToken ct)
    {
        while (true)
        {
            using var reply = await client.GetAsync(evalPath + "/artifacts", ct);
            if (reply.StatusCode == HttpStatusCode.OK)
                return await reply.Content.ReadAsByteArrayAsync(ct);
            reply.StatusCode.ShouldBe(HttpStatusCode.NotFound, await reply.Content.ReadAsStringAsync(ct));
            await Task.Delay(100, ct);
        }
    }

    private static void AssertScore(ReviewEvalScore score, string evalId, Guid runId, ReviewEvalRunState state)
    {
        (score.EvalId, score.Suite, score.Passed, score.Failed, score.Pending).ShouldBe((evalId, Suite, 1, 0, 0));
        (score.Recall, score.Noise, score.CostUsd, score.SavedUsd).ShouldBe((1d, 0, state.CostUsd, state.SavedUsd));
        score.CostUsd.ShouldBe(0.0023m, "Scripted actual eval cost from categorisation, selection and verification");
        var only = score.Cases.ShouldHaveSingleItem();
        (only.Case, only.RunId, only.State, only.Recall, only.Noise, only.CostUsd, only.SavedUsd)
            .ShouldBe((Pilot, runId, "scored", 1d, 0, state.CostUsd, state.SavedUsd));
        only.Checks.ShouldHaveSingleItem().Passed.ShouldBeTrue();
        only.PackMode.ShouldBe(state.PackMode);
    }

    private static async Task<History> PreflightAsync(string repoRoot, string evalRoot, CancellationToken ct)
    {
        var git = new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance);
        async Task<string> ReadAsync(params string[] args)
        {
            var (code, stdout, stderr) = await git.RunAsync(repoRoot, ct, args);
            code.ShouldBe(0, $"Historical Git preflight: {string.Join(' ', args)}: {stderr}");
            return stdout.TrimEnd();
        }

        async Task<Range> RangeAsync(string name, string from, string to)
        {
            var mergeBase = await ReadAsync("merge-base", from, to);
            mergeBase.ShouldBe(from, name);
            var shortstat = await ReadAsync("diff", "--no-ext-diff", "--no-textconv", "--shortstat", $"{from}...{to}", "--");
            shortstat.ShouldNotBeNullOrWhiteSpace(name);
            var paths = await ReadAsync("diff", "--no-ext-diff", "--name-only", $"{from}...{to}", "--");
            return new(name, from, to, mergeBase, shortstat.Trim(), paths.Split('\n', StringSplitOptions.TrimEntries));
        }

        var ranges = new List<Range>();
        var labelHashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var seed in Seeds)
        {
            ranges.Add(await RangeAsync(seed.Name, seed.BaseSha, seed.HeadSha));
            labelHashes.Add(seed.Name, Hash(await File.ReadAllBytesAsync(Path.Combine(evalRoot, Suite, seed.Name + ".yaml"), ct)));
        }

        var repair = await RangeAsync("checkpoint-numbered-list-repair", PilotHead, PilotRepair);
        var historicFile = await ReadAsync("show", $"{PilotHead}:{PilotFile}");
        var anchorLine = historicFile.Split('\n').Select((line, index) => (line, index))
            .Single(entry => entry.line.Trim() == Anchor).index + 1;
        anchorLine.ShouldBe(240);
        var repairDiff = await ReadAsync("diff", "--no-ext-diff", "--no-textconv", $"{PilotHead}...{PilotRepair}", "--", PilotFile);
        repairDiff.ShouldContain("block is ListBlock or FencedCodeBlock");
        repairDiff.ShouldContain("previous is ParagraphBlock paragraph && HasVerificationContext(paragraph, text)");
        var repairedSource = await ReadAsync("show", $"{PilotRepair}:{PilotFile}");
        repairedSource.ShouldContain("CheckpointBlocks(child, text, inContext)");
        var head = await ReadAsync("rev-parse", "--verify", "HEAD");
        var labelSetHash = Hash(Encoding.UTF8.GetBytes(string.Concat(labelHashes.Select(pair => $"{pair.Key} {pair.Value}\n"))));
        return new(head, ranges, repair, anchorLine, labelHashes, labelSetHash);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static Task WriteJsonAsync<T>(string path, string name, T value, CancellationToken ct) =>
        File.WriteAllTextAsync(Path.Combine(path, name), JsonSerializer.Serialize(value, ReviewWalk.Json), ct);

    private static InvocationCounts ModelCalls(Factory factory) =>
        new(factory.Reviewer.Requests.Count, factory.Decisions.Requests.Count, factory.Completions.Requests.Count);

    private sealed record Seed(string Name, string BaseSha, string HeadSha, string File, int FirstLine, int LastLine, string[] Phrases);
    private sealed record Range(string Name, string BaseSha, string HeadSha, string MergeBase, string Shortstat, string[] Paths);
    private sealed record History(string SourceHead, List<Range> Ranges, Range Repair, int AnchorLine,
        SortedDictionary<string, string> LabelHashes, string LabelSetHash);
    private sealed record InvocationCounts(int Reviewers, int Decisions, int Verifiers);
    private sealed record GitRead(string Operation, bool Spawned, double DurationMs);
    private sealed record CallTiming(string Method, string Route, int Status, double DurationMs);

    private sealed class TimedRequests(List<CallTiming> timings) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var clock = Stopwatch.StartNew();
            var response = await base.SendAsync(request, cancellationToken);
            timings.Add(new(request.Method.Method, request.RequestUri!.AbsolutePath, (int)response.StatusCode, clock.Elapsed.TotalMilliseconds));
            return response;
        }
    }

    private sealed class Factory(string repoRoot) : ReviewEndToEndApiTests.Factory
    {
        public string SuiteRoot => Path.Combine(Path.GetDirectoryName(OperatorTokenPath)!, "evals");

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            base.ApplyTestOverrides(services);
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost, LocalGitCodeHost>();
            services.RemoveAll<IReviewArtifactStore>();
            services.AddSingleton<IReviewArtifactStore, FileReviewArtifactStore>();
            var messaging = new FakeAntiphonMessagingClient();
            services.RemoveAll<IAntiphonMessagingProducer>();
            services.RemoveAll<IAntiphonMessagingConsumer>();
            services.AddSingleton<IAntiphonMessagingProducer>(messaging);
            services.AddSingleton<IAntiphonMessagingConsumer>(messaging);
            services.PostConfigure<ReviewSettings>(settings => settings.EvalSuitesPath = SuiteRoot);
            services.PostConfigure<ReviewCodeHostSettings>(settings =>
            {
                settings.ApplyDefaults();
                settings.Repos = [new() { Repo = Repo, Host = ReviewCodeHostSettings.DefaultLocalHostId, LocalPath = repoRoot }];
            });
            services.PostConfigure<ReviewArtifactSettings>(settings =>
            {
                settings.Path = Path.Combine(Path.GetDirectoryName(OperatorTokenPath)!, "review-artifacts");
                settings.ExcludePullRequestText = false;
                settings.Prune.Enabled = false;
                settings.SweepEnabled = false;
            });
        }
    }
}
