using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// The one-shot <c>claude -p</c> transport (design 7.2) over a fake <see cref="IClaudeCli"/>: decision
/// answers mapped as Jev's are, refusals per question, the CLI's JSON result, and the background reviewer
/// runner going Pending then Completed with its usage. No process starts.
/// </summary>
[Category("Unit")]
public class ClaudeCliTransportTests
{
    private static readonly DecisionRequest Decision = new("PR #812: release the lock after the save.",
    [
        DecisionQuestion.Noul("persistent_data", "Does this change stored data?"),
        new DecisionQuestion("change_kind", DecisionQuestionKind.Choice, "What kind of change is this?",
            [new("feature"), new("bugfix", "Fixes a defect")]),
        new DecisionQuestion("reach", DecisionQuestionKind.Score, "How many components does this affect?",
            [new("One place"), new("A few"), new("System-wide")]),
    ]);

    private const string Findings = """
        @abf 1 review-findings/1.0
        === checks
        SEED-0001 pass
        === end
        """;

    [Test]
    public async Task Decision_answers_map_as_jev_maps_them_through_a_chain_whose_provider_has_no_key()
    {
        var cli = new FakeClaudeCli(_ => Task.FromResult(Answer("""
            {"answers":[{"name":"persistent_data","value":"no","p":0.8},{"name":"change_kind","value":"bugfix","p":0.9},
                        {"name":"reach","value":"a few","p":0.7}]}
            """)));
        var settings = Options.Create(new ReviewDecisionSettings
        {
            Providers = { ["haiku-cli"] = new ReviewDecisionProvider { Dialect = "claude-cli", Model = "haiku", TimeoutSeconds = 120,
                CostBasis = "actual", PriceMultiplier = 0.5 } },
            Chains = { ["decisions-default"] = [new ReviewDecisionChainEntry { Provider = "haiku-cli", Transport = "OneShot" }] },
        });
        var chain = new DecisionChain([new ClaudeCliDecisionModel(cli, settings)], settings, TimeProvider.System, NullLogger<DecisionChain>.Instance);

        var result = await chain.DecideAsync("decisions-default", Decision, CancellationToken.None);

        var call = result.Calls.ShouldHaveSingleItem();
        call.Outcome.ShouldBe("ok");
        call.Transport.ShouldBe("OneShot");
        call.ResolvedModel.ShouldBe("claude-haiku-5-5");
        call.CostBasis.ShouldBe("actual", "GitHub #76: the provider's CostBasis wins over the environment");
        call.CostUsd.ShouldBe(0.0006m, "the PriceMultiplier scales the CLI's list price");
        call.InputTokens.ShouldBe(900);

        var noul = result.Answers["persistent_data"];
        noul.Value.ShouldBe("no");
        noul.Confidence!.Value.ShouldBe(0.8, 1e-9);
        noul.Probabilities!["yes"].ShouldBe(0.2, 1e-9);
        noul.Probabilities["no"].ShouldBe(0.8, 1e-9);
        var choice = result.Answers["change_kind"];
        choice.Value.ShouldBe("bugfix");
        choice.Confidence.ShouldBe(0.9);
        var score = result.Answers["reach"];
        score.Value.ShouldBe("A few");
        score.Confidence.ShouldBe(0.7);
        score.ServedBy.ShouldBe(new DecisionServedBy("haiku-cli", "OneShot", "claude-haiku-5-5"));

        var sent = cli.Requests.ShouldHaveSingleItem();
        sent.Model.ShouldBe("haiku");
        sent.Tools.ShouldBeEmpty();
        sent.Timeout.ShouldBe(TimeSpan.FromSeconds(120));
        sent.Prompt.ShouldContain("PR #812: release the lock after the save.");
        sent.Prompt.ShouldContain("name: persistent_data");
        sent.Prompt.ShouldContain("\"bugfix\": Fixes a defect");
        sent.Prompt.ShouldContain("\"System-wide\"");
        sent.Prompt.ShouldContain("""{"answers":[{"name":"<question name>","value":"<your answer>","p":0.0}]}""");
        cli.DirectoryExisted.ShouldBe([true]);
        Directory.Exists(sent.WorkingDirectory).ShouldBeFalse();
    }

    /// <summary>
    /// GitHub #76 (CARD-2199): a claude-cli completion records the provider's configured cost basis and the list price
    /// scaled by its PriceMultiplier. Literal expectations, so a revert to "api-equivalent" or the unscaled cost goes red.
    /// </summary>
    [Test]
    public void A_handle_this_server_never_issued_is_lost_not_failed()
    {
        // GitHub #247: after a restart the fan-out polls a handle the new process does not hold. The call did not fail, so the error says
        // it was lost and the fan-out starts it again.
        var cli = new FakeClaudeCli(_ => throw new InvalidOperationException("a poll starts no reviewer"));
        using var runner = new CliReviewAgentRunner(cli, new FakeCheckout(), Options.Create(new ReviewAgentSettings()), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, NewRoot());

        var lost = Should.Throw<ReviewAgentRunnerException>(() =>
            runner.RunAsync(Request("pack") with { Handle = CliReviewAgentRunner.HandlePrefix + "from-before-the-restart" }, CancellationToken.None));

        lost.Lost.ShouldBeTrue();
        lost.Message.ShouldContain("is not known to this server");
        cli.Requests.ShouldBeEmpty();
    }

    [Test]
    public async Task A_completion_records_the_configured_cost_basis_and_the_scaled_price()
    {
        var cli = new FakeClaudeCli(_ => Task.FromResult(new ClaudeCliResult("done", "claude-haiku-5-5", 900, 40, 0.42m)));
        var settings = Options.Create(new ReviewCompletionSettings
        {
            Providers = { ["haiku-cli"] = new ReviewCompletionProvider { Dialect = "claude-cli", Model = "haiku",
                CostBasis = "actual", PriceMultiplier = 0.5 } },
        });

        var result = await new ClaudeCliCompletionModel(cli, settings).CompleteAsync(new CompletionRequest("Summarise.", [], "text"),
            new CompletionOptions("haiku-cli"), CancellationToken.None);

        result.Text.ShouldBe("done");
        result.CostBasis.ShouldBe("actual");
        result.CostUsd.ShouldBe(0.21m);
        result.ServedBy.ShouldBe(new DecisionServedBy("haiku-cli", "OneShot", "claude-haiku-5-5"));
        cli.Requests.ShouldHaveSingleItem().Model.ShouldBe("haiku");
    }

    [Test]
    public async Task A_fenced_answer_is_read_and_a_missing_or_invalid_answer_is_refused_for_that_question_only()
    {
        var cli = new FakeClaudeCli(_ => Task.FromResult(Answer("""
            Here are the answers:
            ```json
            {"answers":[{"name":"persistent_data","value":"yes","p":0.9},{"name":"change_kind","value":"refactor","p":0.8}]}
            ```
            """)));
        var settings = Options.Create(new ReviewDecisionSettings
        {
            Providers = { ["haiku-cli"] = new ReviewDecisionProvider { Dialect = "claude-cli", Model = "haiku" } },
        });

        var result = await new ClaudeCliDecisionModel(cli, settings).DecideAsync(Decision, new DecisionOptions("haiku-cli", "haiku"),
            CancellationToken.None);

        result.Answers["persistent_data"].Value.ShouldBe("yes");
        result.Answers["persistent_data"].Probabilities!["yes"].ShouldBe(0.9);
        result.Answers["change_kind"].Refused.ShouldBeTrue("refactor is not an allowed value");
        result.Answers["reach"].Refused.ShouldBeTrue("no answer was given");
        result.Answers["reach"].ServedBy!.Transport.ShouldBe("OneShot");

        var none = Should.Throw<DecisionProviderException>(() =>
            ClaudeCliDecisionModel.ParseAnswers(Decision, "I cannot answer that.", result.ServedBy));
        none.Kind.ShouldBe(DecisionFailureKind.SchemaFailure);
    }

    [Test]
    public void The_cli_result_is_parsed_and_an_error_carries_a_safe_reason()
    {
        const string ok = """
            {"type":"result","subtype":"success","is_error":false,"result":"pong","total_cost_usd":0.0006598900000000001,
             "usage":{"input_tokens":2,"cache_creation_input_tokens":3256,"cache_read_input_tokens":649,"output_tokens":4},
             "modelUsage":{"claude-haiku-5-5":{"inputTokens":2,"outputTokens":4,"costUSD":0.00065989}}}
            """;
        var parsed = ClaudeCliProcess.Parse(0, ok.ReplaceLineEndings(" "), "");
        parsed.ShouldBe(new ClaudeCliResult("pong", "claude-haiku-5-5", 3907, 4, 0.0006598900000000001m)
        {
            Models = parsed.Models,
            CallUsage = new("claude-haiku-5-5", 2, 4, 649, 3256), // GitHub #339: usage's own split, kept apart from modelUsage
        });
        parsed.Models.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(new ClaudeCliModelUsage("claude-haiku-5-5", 2, 4, 0, 0, 0.00065989m),
            "GitHub #152: modelUsage's own split, per model");

        var failed = Should.Throw<ClaudeCliException>(() => ClaudeCliProcess.Parse(1,
            """{"type":"result","subtype":"success","is_error":true,"result":"Not logged in · Please run /login","api_error_status":null}""", ""));
        failed.Message.ShouldContain("Not logged in");
        failed.Message.ShouldContain("exit 1");
        var unknownOption = Should.Throw<ClaudeCliException>(() => ClaudeCliProcess.Parse(2, "", "error: unknown option '--bogus'"));
        unknownOption.Message.ShouldContain("CLI reported an unknown option");
        unknownOption.Message.ShouldContain("exit 2");
        unknownOption.Message.ShouldNotContain("--bogus");

        ClaudeCliProcess.Arguments(new ClaudeCliRequest("p", "haiku", [], ".", TimeSpan.FromMinutes(1)))
            .ShouldBe(["-p", "--model", "haiku", "--output-format", "json", "--tools", "", "--setting-sources", "", "--no-session-persistence",
                "--strict-mcp-config"]);
        ClaudeCliProcess.Arguments(new ClaudeCliRequest("p", "opus", CliReviewAgentRunner.ReviewerTools, ".", TimeSpan.FromMinutes(1)))
            .ShouldBe(["-p", "--model", "opus", "--output-format", "json", "--tools", "Read,Grep,Glob", "--allowedTools", "Read,Grep,Glob",
                "--setting-sources", "", "--no-session-persistence", "--strict-mcp-config"]);
        ClaudeCliProcess.Arguments(new ClaudeCliRequest("p", "haiku", [], ".", TimeSpan.FromMinutes(1))
        {
            CaptureEventLineAsync = _ => Task.CompletedTask,
        }).ShouldContain("--verbose");
        ClaudeCliProcess.Parse(0, "{\"type\":\"system\"}\n" + ok.ReplaceLineEndings(" "), "").Text.ShouldBe("pong");
    }

    [Test]
    public async Task A_reviewer_runs_in_the_background_pending_then_completed_with_its_usage()
    {
        var root = NewRoot();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new FakeClaudeCli(async call =>
        {
            await call.CaptureEventLineAsync!("""
                {"type":"system","session_id":"a21a6466-7681-47ce-aca0-b7bb7c4330bd","token":"fixture-secret"}
                """);
            captured.SetResult();
            await release.Task;
            await call.CaptureEventLineAsync("""{"type":"result","result":"raw answer"}""");
            call.CaptureOutput?.Invoke(new(0, """{"result":"raw answer"}""", "diagnostic"));
            return new ClaudeCliResult(Findings, "claude-opus-5-5", 12_000, 300, 0.42m);
        });
        var checkout = new FakeCheckout();
        var artifactSettings = Options.Create(new ReviewArtifactSettings
        {
            Path = Path.Combine(root, "artifacts"),
        });
        var artifacts = new FileReviewArtifactStore(artifactSettings, TimeProvider.System, NullLogger<FileReviewArtifactStore>.Instance);
        using var runner = new CliReviewAgentRunner(cli, checkout,
            Options.Create(new ReviewAgentSettings { Cli = { CostBasis = "actual", PriceMultiplier = 0.5 } }), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, root, artifacts, artifactSettings: artifactSettings);
        var token = "ghp_" + new string('a', 36);
        const string description = "PR author supplied text";
        const string heading = "## Description\r\n";
        const string diffHeading = "\r\n## Diff\n";
        var diff = new string('x', 25_000) + token;
        var pack = heading + description + diffHeading + diff;
        var request = Request(pack, tier: "deep") with
        {
            NodeExecutionId = Guid.NewGuid(), NodeStartedAt = DateTime.UtcNow,
            PackSpans = [new("pr-description", heading.Length, description.Length),
                new("diff", heading.Length + description.Length + diffHeading.Length, diff.Length)],
        };
        var location = new ReviewArtifactLocation(request.RunId, request.NodeExecutionId.Value, request.Iteration, request.NodeStartedAt.Value);

        var started = await runner.RunAsync(request, CancellationToken.None);
        started.Status.ShouldBe(ReviewAgentStatus.Pending);
        started.Handle.ShouldStartWith(CliReviewAgentRunner.HandlePrefix);
        (await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None)).Status.ShouldBe(ReviewAgentStatus.Pending);

        try
        {
            await captured.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var partial = await artifacts.ReadAsync(location, request.Attempt, "transcript", CancellationToken.None);
            partial.ShouldNotBeNull();
            partial.ShouldContain("\"status\":\"partial\"");
            partial.ShouldContain("\"sessionId\":\"a21a6466-7681-47ce-aca0-b7bb7c4330bd\"");
            partial.ShouldContain("\"token\":\"***\"");
            partial.ShouldNotContain("fixture-secret");
        }
        finally
        {
            release.SetResult();
        }
        await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
        var done = await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None);

        done.Status.ShouldBe(ReviewAgentStatus.Completed);
        done.Text.ShouldBe(Findings);
        done.Usage.ShouldBe(new ReviewAgentUsage("claude-cli", "claude-opus-5-5", ReviewTransport.OneShot, 12_000, 300, 0.21m, "actual",
                CostSource: ReviewModelPricing.Cli) { CostTable = "claude-code" },
            "GitHub #76: Review:Agents:Cli CostBasis wins over the environment and PriceMultiplier scales the 0.42 list price");
        var sent = cli.Requests.ShouldHaveSingleItem();
        sent.Model.ShouldBe(ReviewAgentCliSettings.PinnedModels.Deep, "GitHub #392: a full id, not the CLI's alias");
        sent.Tools.ShouldBe(["Read", "Grep", "Glob"]);
        sent.Timeout.ShouldBe(TimeSpan.FromMinutes(90));
        sent.Prompt.ShouldContain(pack.ReplaceLineEndings("\n"), customMessage: "the pack is inline even past InlinePackMaxChars");
        sent.Prompt.ShouldNotContain("/api/review-runs/");
        sent.Prompt.ShouldContain("No checkout of the repository is available");
        sent.Prompt.ShouldNotContain("high-trust private environment", customMessage: "GitHub #154: no built-in threat model in the brief");
        sent.WorkingDirectory.ShouldStartWith(root);
        cli.DirectoryExisted.ShouldBe([true]);
        Directory.Exists(sent.WorkingDirectory).ShouldBeFalse();
        checkout.Calls.ShouldBeEmpty();
        (await artifacts.ListAsync(location, CancellationToken.None)).Where(part => part.Part == "input").Select(part => part.Attempt).ShouldBe([request.Attempt]);
        (await artifacts.ListAsync(location, CancellationToken.None)).Where(part => part.Part == "output").Select(part => part.Attempt).ShouldBe([request.Attempt]);
        var input = await artifacts.ReadAsync(location, request.Attempt, "input", CancellationToken.None);
        input.ShouldBe(sent.Prompt.Replace(token, "ghp_***", StringComparison.Ordinal));
        var provenance = await artifacts.ReadAsync(location, request.Attempt, ReviewArtifactParts.PromptSpans, CancellationToken.None);
        using var map = JsonDocument.Parse(provenance!);
        var spans = map.RootElement.GetProperty("spans").EnumerateArray().ToArray();
        var descriptionSpan = spans.Single(span => span.GetProperty("source").GetString() == "pr-description");
        input!.Substring(descriptionSpan.GetProperty("start").GetInt32(), descriptionSpan.GetProperty("length").GetInt32())
            .ShouldBe(description);
        var diffSpan = spans.Single(span => span.GetProperty("source").GetString() == "diff");
        input.Substring(diffSpan.GetProperty("start").GetInt32(), diffSpan.GetProperty("length").GetInt32())
            .ShouldBe(diff.Replace(token, "ghp_***", StringComparison.Ordinal));
        var retained = await artifacts.ReadAsync(location, request.Attempt, "output", CancellationToken.None);
        retained!.ShouldContain(Findings);
        retained.ShouldContain("diagnostic");
        retained.ShouldContain("Tokens: 12000 in, 300 out");
        var transcript = await artifacts.ReadAsync(location, request.Attempt, "transcript", CancellationToken.None);
        transcript.ShouldNotBeNull();
        transcript.ShouldContain("\"status\":\"completed\"");
        transcript.ShouldContain("\"eventOffset\":2");
        transcript.ShouldContain("""{"type":"result","result":"raw answer"}""");
        Directory.Delete(root, recursive: true);
    }

    /// <summary>
    /// Regression (found live, 2026-11-23): the runner was the scoped IReviewAgentRunner through a
    /// factory, so each executor scope disposed the singleton when it ended and cancelled the reviewer
    /// it had just started ("stopped because the server is shutting down").
    /// </summary>
    [Test]
    public async Task A_reviewer_outlives_the_scope_that_started_it()
    {
        var root = NewRoot();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new FakeClaudeCli(async _ =>
        {
            await release.Task;
            return new ClaudeCliResult(Findings, "claude-sonnet-5-5", 1000, 50, 0.05m);
        });
        var settings = new ReviewAgentSettings { Transport = ReviewAgentTransports.Cli };
        var services = new ServiceCollection();
        services.AddSingleton<IClaudeCli>(cli);
        services.AddSingleton<IReviewCheckout>(new FakeCheckout());
        services.AddSingleton(Options.Create(settings));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ILogger<CliReviewAgentRunner>>(NullLogger<CliReviewAgentRunner>.Instance);
        services.AddSingleton(sp => new CliReviewAgentRunner(sp.GetRequiredService<IClaudeCli>(), sp.GetRequiredService<IReviewCheckout>(),
            sp.GetRequiredService<IOptions<ReviewAgentSettings>>(), TimeProvider.System, NullLogger<CliReviewAgentRunner>.Instance, root));
        services.AddScoped<IReviewAgentRunner, SelectedReviewAgentRunner>();
        await using var provider = services.BuildServiceProvider();
        var request = Request("## Diff\n+ x");

        string handle;
        await using (var scope = provider.CreateAsyncScope())
            handle = (await scope.ServiceProvider.GetRequiredService<IReviewAgentRunner>().RunAsync(request, CancellationToken.None)).Handle!;

        release.SetResult();
        await provider.GetRequiredService<CliReviewAgentRunner>().Completion(handle)!.WaitAsync(TimeSpan.FromSeconds(30));
        await using (var scope = provider.CreateAsyncScope())
        {
            var done = await scope.ServiceProvider.GetRequiredService<IReviewAgentRunner>().RunAsync(request with { Handle = handle }, CancellationToken.None);
            done.Status.ShouldBe(ReviewAgentStatus.Completed, "ending the starting scope must not stop the reviewer");
            done.Text.ShouldBe(Findings);
        }

        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    [Test]
    public async Task One_shot_activity_reports_capacity_and_streamed_usage_without_artifact_storage()
    {
        var root = NewRoot();
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new FakeClaudeCli(async call =>
        {
            await call.CaptureEventLineAsync!("not JSON");
            await call.CaptureEventLineAsync("""
                {"type":"assistant","message":{"id":"msg-1","model":"sonnet-resolved","usage":{"input_tokens":20,"cache_read_input_tokens":80,"output_tokens":3}}}
                """);
            await call.CaptureEventLineAsync("""
                {"type":"assistant","message":{"id":"msg-1","model":"sonnet-resolved","usage":{"input_tokens":20,"cache_read_input_tokens":80,"output_tokens":5}}}
                """);
            reported.TrySetResult();
            await release.Task;
            return new ClaudeCliResult(Findings, "sonnet-resolved", 123, 7, 0m);
        });
        var settings = new ReviewAgentSettings();
        settings.Cli.MaxParallel = 1;
        using var runner = new CliReviewAgentRunner(cli, new FakeCheckout(), Options.Create(settings), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, root);
        var request = Request("## Diff\n+ x");
        var first = (await runner.RunAsync(request, CancellationToken.None)).Handle!;
        string? second = null;
        try
        {
            await reported.Task.WaitAsync(TimeSpan.FromSeconds(10));
            second = (await runner.RunAsync(request, CancellationToken.None)).Handle!;
            runner.GetActivity(second)!.Status.ShouldBe(ReviewNodeStatus.Pending);
            runner.GetActivity(second)!.StartedAt.ShouldBeNull();
            var active = runner.GetActivity(first)!;
            active.Status.ShouldBe(ReviewNodeStatus.Running);
            active.StartedAt.ShouldNotBeNull();
            active.Model.ShouldBe("sonnet-resolved");
            active.InputTokens.ShouldBe(100);
            active.OutputTokens.ShouldBe(5);
        }
        finally
        {
            release.TrySetResult();
            await runner.Completion(first)!.WaitAsync(TimeSpan.FromSeconds(10));
            if (second is not null)
                await runner.Completion(second)!.WaitAsync(TimeSpan.FromSeconds(10));
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }

        runner.GetActivity(first)!.Status.ShouldBe(ReviewNodeStatus.Waiting);
        runner.GetActivity(first)!.InputTokens.ShouldBe(123);
        runner.GetActivity("cli:lost").ShouldBeNull();
    }

    [Test]
    public async Task An_eval_reviewer_holds_at_most_the_eval_limit_and_a_live_reviewer_queued_after_a_second_eval_one_takes_the_free_slot()
    {
        // CARD-2524: Review:Agents:Cli:MaxParallel 2 with Review:Evals:MaxParallel 1. One eval call runs, a second waits, and a live
        // call started after it takes the other slot at once.
        var root = NewRoot();
        using var started = new SemaphoreSlim(0);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new FakeClaudeCli(async _ =>
        {
            started.Release();
            await release.Task;
            return new ClaudeCliResult(Findings, "claude-sonnet-5-5", 10, 5, 0.01m);
        });
        var settings = new ReviewAgentSettings();
        settings.Cli.MaxParallel = 2;
        using var runner = new CliReviewAgentRunner(cli, new FakeCheckout(), Options.Create(settings), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, root, evals: Options.Create(new ReviewEvalBudgetSettings { MaxParallel = 1 }));
        // A run each, so no call follows another's prefix warm-up.
        ReviewAgentRequest For(ReviewReviewerSlotKind kind) => Request("## Diff\n+ x") with { RunId = Guid.NewGuid(), SlotKind = kind };
        var handles = new List<string>();
        try
        {
            var firstEval = (await runner.RunAsync(For(ReviewReviewerSlotKind.Eval), CancellationToken.None)).Handle!;
            handles.Add(firstEval);
            (await started.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();
            var secondEval = (await runner.RunAsync(For(ReviewReviewerSlotKind.Eval), CancellationToken.None)).Handle!;
            handles.Add(secondEval);
            var live = (await runner.RunAsync(For(ReviewReviewerSlotKind.Live), CancellationToken.None)).Handle!;
            handles.Add(live);

            (await started.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue("the live reviewer takes the second slot");
            runner.GetActivity(live)!.StartedAt.ShouldNotBeNull();
            runner.GetActivity(secondEval)!.StartedAt.ShouldBeNull("the second eval reviewer waits for the eval slot");
            runner.GetActivity(secondEval)!.Status.ShouldBe(ReviewNodeStatus.Pending);
            cli.Requests.Count.ShouldBe(2);
        }
        finally
        {
            release.TrySetResult();
            foreach (var handle in handles)
                await runner.Completion(handle)!.WaitAsync(TimeSpan.FromSeconds(10));
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }

        cli.Requests.Count.ShouldBe(3, "the second eval reviewer runs once the first one ends");
    }

    [Test]
    public async Task A_mapped_repo_is_checked_out_at_the_head_and_removed_afterwards_and_a_failure_fails_the_poll()
    {
        var root = NewRoot();
        var cli = new FakeClaudeCli(request => request.Model == ReviewAgentCliSettings.PinnedModels.Standard
            ? Task.FromResult(new ClaudeCliResult(Findings, "claude-sonnet-5-5", 10, 5, 0.01m))
            : throw new ClaudeCliException("claude -p failed (exit 1, error_during_execution): API Error: 529 overloaded"));
        var checkout = new FakeCheckout();
        var settings = new ReviewAgentSettings { Repos = [new ReviewAgentRepo { Repo = "acme/widgets", LocalPath = @"C:\repos\widgets" }] };
        using var runner = new CliReviewAgentRunner(cli, checkout, Options.Create(settings), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, root);

        var request = Request("## Diff\n+ x", tier: "standard");
        var started = await runner.RunAsync(request, CancellationToken.None);
        await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
        (await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None)).Status.ShouldBe(ReviewAgentStatus.Completed);

        var sent = cli.Requests.ShouldHaveSingleItem();
        sent.Prompt.ShouldContain("Your worktree is checked out at the reviewed head");
        checkout.Calls.ShouldBe([$"add C:\\repos\\widgets 7 {request.HeadSha} {sent.WorkingDirectory}", $"remove C:\\repos\\widgets {sent.WorkingDirectory}"]);

        var deep = request with { Tier = "deep" };
        var failing = await runner.RunAsync(deep, CancellationToken.None);
        await runner.Completion(failing.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
        var error = await Should.ThrowAsync<ReviewAgentRunnerException>(() => runner.RunAsync(deep with { Handle = failing.Handle }, CancellationToken.None));
        error.Message.ShouldContain("API Error: 529 overloaded");
        error.Message.ShouldContain($"claude -p {ReviewAgentCliSettings.PinnedModels.Deep}");
        checkout.Calls.Count.ShouldBe(4, "the worktree is removed after a failure too");
        Directory.Delete(root, recursive: true);
    }

    /// <summary>CARD-2842: such a folder has no record of who made it, so its delete is refused, and with it every reviewer that needs the path.</summary>
    [Test]
    public async Task A_folder_left_by_an_older_server_is_not_in_the_way()
    {
        var root = NewRoot();
        var cli = new FakeClaudeCli(_ => Task.FromResult(new ClaudeCliResult(Findings, "claude-sonnet-5-5", 10, 5, 0.01m)));
        var settings = new ReviewAgentSettings { Repos = [new ReviewAgentRepo { Repo = "acme/widgets", LocalPath = @"C:\repos\widgets" }] };
        var checkout = new FakeCheckout();
        using var runner = new CliReviewAgentRunner(cli, checkout, Options.Create(settings), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, root);
        var request = Request("## Diff\n+ x", tier: "standard");
        var older = Directory.CreateDirectory(Path.Combine(root, $"{request.RunId:N}-{request.Iteration}")).FullName;

        var started = await runner.RunAsync(request, CancellationToken.None);
        await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));

        cli.Requests.ShouldHaveSingleItem();
        checkout.Calls.ShouldNotContain(call => call.EndsWith(older));
        Directory.Delete(root, recursive: true);
    }

    /// <summary>CARD-2842: the runner used to delete the folder itself, right through a volume mounted in it.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_folder_the_checkout_refuses_to_delete_is_left_alone(bool mapped)
    {
        var root = NewRoot();
        var cli = new FakeClaudeCli(_ => Task.FromResult(new ClaudeCliResult(Findings, "claude-sonnet-5-5", 10, 5, 0.01m)));
        var settings = new ReviewAgentSettings { Repos = [new ReviewAgentRepo { Repo = "acme/identity", LocalPath = @"C:\repos\identity" }] };
        if (mapped) settings.Repos.Add(new ReviewAgentRepo { Repo = "acme/widgets", LocalPath = @"C:\repos\widgets" });
        using var runner = new CliReviewAgentRunner(cli, new FakeCheckout { Keeps = true }, Options.Create(settings), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, root);
        var request = Request("## Diff\n+ x", tier: "standard") with
        {
            PackageCheckouts = [new ReviewPackageCheckout("acme/identity", new string('c', 40), ".antiphon-packages/Acme.Identity@1.5.3")],
        };

        var started = await runner.RunAsync(request, CancellationToken.None);
        await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));

        Directory.Exists(Path.Combine(cli.Requests.ShouldHaveSingleItem().WorkingDirectory, ".antiphon-packages", "Acme.Identity@1.5.3")).ShouldBeTrue();
        Directory.Delete(root, recursive: true);
    }

    /// <summary>
    /// GitHub #232: the first-party package sources the packs offered are cut into the reviewers' shared folder from their mirrors at the tag's
    /// commit, beside the reviewed code; one that cannot be checked out is left out and the reviewer still runs; they go before the folder.
    /// </summary>
    [Test]
    public async Task C232_offered_package_sources_are_cut_into_the_shared_folder_and_removed_before_it()
    {
        var root = NewRoot();
        var mirrors = Path.Combine(root, "mirrors");
        var cli = new FakeClaudeCli(_ => Task.FromResult(new ClaudeCliResult(Findings, "claude-sonnet-5-5", 10, 5, 0.01m)));
        var checkout = new FakeCheckout { Fail = path => path.Contains("other", StringComparison.Ordinal) };
        var settings = new ReviewAgentSettings
        {
            MirrorRoot = mirrors,
            Repos = [new ReviewAgentRepo { Repo = "acme/widgets", LocalPath = @"C:\repos\widgets" }],
        };
        using var runner = new CliReviewAgentRunner(cli, checkout, Options.Create(settings), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, root);
        var identitySha = new string('c', 40);
        var otherSha = new string('d', 40);
        var request = Request("## Diff\n+ x", tier: "standard") with
        {
            PackageCheckouts =
            [
                new ReviewPackageCheckout("acme/identity", identitySha, ".antiphon-packages/Acme.Identity@1.5.3"),
                new ReviewPackageCheckout("acme/other", otherSha, ".antiphon-packages/Acme.Other@2.0.0"),
            ],
        };

        var started = await runner.RunAsync(request, CancellationToken.None);
        await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
        (await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None)).Status.ShouldBe(ReviewAgentStatus.Completed);

        var sent = cli.Requests.ShouldHaveSingleItem();
        var identity = CliReviewAgentRunner.MirrorPath(mirrors, "acme/identity")!;
        var other = CliReviewAgentRunner.MirrorPath(mirrors, "acme/other")!;
        var package = Path.Combine(sent.WorkingDirectory, ".antiphon-packages", "Acme.Identity@1.5.3");
        checkout.Calls.ShouldBe(
        [
            $"add C:\\repos\\widgets 7 {request.HeadSha} {sent.WorkingDirectory}",
            $"add {identity}  {identitySha} {package}",
            $"add {other}  {otherSha} {Path.Combine(sent.WorkingDirectory, ".antiphon-packages", "Acme.Other@2.0.0")}",
            $"remove {identity} {package}",
            $"remove C:\\repos\\widgets {sent.WorkingDirectory}",
        ], "the failed package is left out and the reviewer still runs; the package worktree goes before the folder");
        checkout.Remotes[1].ShouldBe(new ReviewCheckoutRemote("acme/identity", CreateMirror: true));
        Directory.Delete(root, recursive: true);
    }

    private static async Task<ReviewAgentRequest> ShardedRequest(string? baseline = null)
    {
        const string patch = "diff --git a/A.cs b/A.cs\n--- a/A.cs\n+++ b/A.cs\n@@ -1 +1 @@\n+UseIdentity();\n";
        var diff = ReviewPackDiff.Build(["A.cs"], ReviewDiffAnchors.Sections(patch), budget: 32);
        var group = new ReviewGroup("correctness", ["SEED-0001"], false, "deep", 100);
        var shards = ReviewPackShards.Assign(diff, [(group.Key, null)], 1_000);
        var package = new ResolvedPackageSource("Acme.Identity", "1.5.3", "acme/identity", "v1.5.3", new string('c', 40),
            null, ["App.csproj"], false) { Groups = [group.Key] };
        var prefix = diff.Parts.Single().Text;
        var (pack, reference) = await ReviewSelectionSteps.ComposePackAsync(null!, group, new Dictionary<string, ReviewCheck>(),
            prefix, [new("diff", 0, prefix.Length)], "policy", null, 4_000, CancellationToken.None, diff,
            packageSources: ReviewPackageSources.Section([package], group.Key), configBaseline: baseline, shards: shards);
        return Request(pack, group.Tier) with { PackHash = reference.Hash, PackSpans = reference.Spans };
    }

    [Test]
    public async Task The_shard_span_follows_the_package_sources_and_config_baseline_in_pack_order()
    {
        const string baseline = "\n## Review configuration against the base\n";
        var request = await ShardedRequest(baseline);
        var spans = request.PackSpans.ShouldNotBeNull();

        spans.Select(s => s.Source).ShouldBe(["diff", "package-sources", "review-config-baseline", ReviewPackShards.SpanSource, "checks", "policy"]);
        var sections = spans.Select(s => request.Pack.Substring(s.Start, s.Length)).ToArray();
        sections[2].ShouldBe(baseline);
        sections[3].ShouldContain("+UseIdentity();");
        string.Concat(sections).ShouldBe(request.Pack);
    }

    [Test]
    public async Task A_reviewer_with_package_sources_and_a_diff_shard_completes_and_records_both_in_the_prompt_artifact()
    {
        var request = await ShardedRequest();
        var location = new ReviewArtifactLocation(request.RunId, Guid.NewGuid(), request.Iteration, DateTime.UtcNow);
        request = request with { ArtifactLocation = location };
        var root = Directory.CreateTempSubdirectory("review-shard-");
        try
        {
            var settings = Options.Create(new ReviewArtifactSettings { Path = Path.Combine(root.FullName, "artifacts") });
            var artifacts = new FileReviewArtifactStore(settings, TimeProvider.System, NullLogger<FileReviewArtifactStore>.Instance);
            var cli = new FakeClaudeCli(_ => Task.FromResult(Answer(Findings)));
            using var runner = new CliReviewAgentRunner(cli, new FakeCheckout(), Options.Create(new ReviewAgentSettings()),
                TimeProvider.System, NullLogger<CliReviewAgentRunner>.Instance, root.FullName, artifacts, artifactSettings: settings);

            var started = await runner.RunAsync(request, CancellationToken.None);
            await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(5));
            var done = await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None);
            done.Status.ShouldBe(ReviewAgentStatus.Completed);
            var input = await artifacts.ReadAsync(location, request.Attempt, "input", CancellationToken.None);
            input.ShouldBe(cli.Requests.ShouldHaveSingleItem().Prompt);
            var map = await artifacts.ReadAsync(location, request.Attempt, ReviewArtifactParts.PromptSpans, CancellationToken.None);
            using var json = JsonDocument.Parse(map.ShouldNotBeNull());
            var spans = json.RootElement.GetProperty("spans").Deserialize<ReviewPromptSpan[]>(JsonSerializerOptions.Web)!;
            string Slice(ReviewPromptSpan span) => input!.Substring(span.Start, span.Length);
            Slice(spans.Single(s => s.Source == "package-sources")).ShouldContain("Acme.Identity 1.5.3");
            Slice(spans.Single(s => s.Source == ReviewPackShards.SpanSource)).ShouldContain("+UseIdentity();");
            string.Concat(spans.Select(Slice)).ShouldBe(input);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task C340_groups_with_their_own_shards_and_package_sources_share_one_byte_identical_prefix()
    {
        // GitHub #340: each group's diff shard, package sources and config baseline follow the shared section, so the shared prompt
        // prefix (system text for the CLI, the cache breakpoint for the API) ends before them and is the same bytes for every group.
        const string patch = "diff --git a/A.cs b/A.cs\n--- a/A.cs\n+++ b/A.cs\n@@ -1 +1 @@\n+UseIdentity();\n"
            + "diff --git a/B.cs b/B.cs\n--- a/B.cs\n+++ b/B.cs\n@@ -1 +1 @@\n+UseOther();\n";
        var diff = ReviewPackDiff.Build(["A.cs", "B.cs"], ReviewDiffAnchors.Sections(patch), budget: 32);
        var correctness = new ReviewGroup("correctness", ["SEED-0001"], false, "deep", 100);
        var style = new ReviewGroup("style", ["SEED-0002"], false, "deep", 100);
        var shards = ReviewPackShards.Assign(diff, [(correctness.Key, null), (style.Key, null)], 60);
        var package = new ResolvedPackageSource("Acme.Identity", "1.5.3", "acme/identity", "v1.5.3", new string('c', 40),
            null, ["App.csproj"], false) { Groups = [correctness.Key] };
        var prefix = string.Concat(diff.Parts.Select(p => p.Text));

        async Task<(ReviewAgentRequest Request, string Text)> Compose(ReviewGroup group, string? baseline)
        {
            var (pack, reference) = await ReviewSelectionSteps.ComposePackAsync(null!, group, new Dictionary<string, ReviewCheck>(),
                prefix, [new("diff", 0, prefix.Length)], "policy", null, 4_000, CancellationToken.None, diff,
                packageSources: ReviewPackageSources.Section([package], group.Key), configBaseline: baseline, shards: shards);
            return (Request(pack, group.Tier) with { GroupKey = group.Key, PackHash = reference.Hash, PackSpans = reference.Spans }, "BRIEF\n" + pack);
        }

        var (first, firstText) = await Compose(correctness, "\n## Review configuration against the base\n");
        var (second, secondText) = await Compose(style, null);
        first.PackSpans!.Count(s => s.Source == ReviewPackShards.SpanSource).ShouldBe(1, "each group holds a shard of its own");
        second.PackSpans!.Count(s => s.Source == ReviewPackShards.SpanSource).ShouldBe(1);
        first.Pack.ShouldNotBe(second.Pack);

        var firstEnd = ReviewPromptPrefix.SharedEnd(first, firstText, 6).ShouldNotBeNull();
        var secondEnd = ReviewPromptPrefix.SharedEnd(second, secondText, 6).ShouldNotBeNull();
        firstText[..firstEnd].ShouldBe("BRIEF\n" + prefix);
        secondText[..secondEnd].ShouldBe(firstText[..firstEnd], "the same system text, so every group after the first reads it from the cache");
        firstText[firstEnd..].ShouldStartWith(ReviewPackageSources.Section([package], correctness.Key), Case.Sensitive,
            "the group's own sections go with its checks");
        ReviewPromptPrefix.AffinityKey(new ReviewReviewerSettings { CacheAffinity = ReviewReviewerSettings.CacheAffinityPack }, second, secondText[..secondEnd])
            .ShouldBe(ReviewPromptPrefix.AffinityKey(new ReviewReviewerSettings { CacheAffinity = ReviewReviewerSettings.CacheAffinityPack }, first, firstText[..firstEnd]));
    }

    [Test]
    public void Prompt_spans_recover_out_of_order_check_context_and_skip_an_overlap_without_rewinding()
    {
        var request = Request("ctx\r\ndiff - rules  ") with
        {
            PackSpans = [new("diff", 5, 4), new("check-context", 0, 5), new("duplicate", 6, 2), new("policy", 12, 7)],
        };

        CliReviewAgentRunner.PromptSpans(request, ">ctx\ndiff - rules<", 1).ShouldBe(
        [
            new ReviewPromptSpan("brief-template", 0, 1), new("check-context", 1, 4), new("diff", 5, 4),
            new("pack-template", 9, 3), new("policy", 12, 5), new("brief-template", 17, 1),
        ]);
    }

    [Test]
    public async Task An_unknown_handle_says_the_run_was_lost_and_to_refresh()
    {
        using var runner = new CliReviewAgentRunner(new FakeClaudeCli(_ => throw new InvalidOperationException("not called")), new FakeCheckout(),
            Options.Create(new ReviewAgentSettings()), TimeProvider.System, NullLogger<CliReviewAgentRunner>.Instance, NewRoot());

        var error = await Should.ThrowAsync<ReviewAgentRunnerException>(() =>
            runner.RunAsync(Request("pack") with { Handle = "cli:0123456789abcdef0123456789abcdef" }, CancellationToken.None));

        error.Message.ShouldContain("was lost");
        error.Message.ShouldContain("Refresh the run");
    }

    private static ReviewAgentRequest Request(string pack, string? tier = null) => new(
        Guid.Parse("6f1d3c52-0a5b-4c8e-9d61-2f7a0e4b9c13"), 1, 1, "correctness", pack, "abcdef0123456789", ["SEED-0001"], "acme/widgets", 7,
        new string('b', 40), 1, Tier: tier);

    private static ClaudeCliResult Answer(string text) => new(text, "claude-haiku-5-5", 900, 40, 0.0012m);

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "antiphon-review-cli-tests", Guid.NewGuid().ToString("N"));

    private sealed class FakeClaudeCli(Func<ClaudeCliRequest, Task<ClaudeCliResult>> answer) : IClaudeCli
    {
        public List<ClaudeCliRequest> Requests { get; } = [];
        public List<bool> DirectoryExisted { get; } = [];

        public Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct)
        {
            lock (Requests)
            {
                // GitHub #162 follow-up: the shared prefix rides as appended system text (a file read during the call); the recorded
                // prompt is the whole text the model sees, system part first.
                Requests.Add(request.AppendSystemPromptFile is { } file ? request with { Prompt = File.ReadAllText(file) + request.Prompt } : request);
                DirectoryExisted.Add(Directory.Exists(request.WorkingDirectory));
            }

            return answer(request);
        }
    }

    private sealed class FakeCheckout : IReviewCheckout
    {
        public List<string> Calls { get; } = [];

        /// <summary>CARD-2842: the folder is refused, such as for a volume mounted in it.</summary>
        public bool Keeps { get; init; }

        public List<ReviewCheckoutRemote?> Remotes { get; } = [];

        /// <summary>GitHub #232: a repo path whose checkout fails.</summary>
        public Func<string, bool>? Fail { get; init; }

        public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct)
        {
            lock (Calls)
            {
                Calls.Add($"add {repoPath} {prNumber} {headSha} {directory}");
                Remotes.Add(remote);
            }
            if (Fail?.Invoke(repoPath) == true)
                throw new ReviewAgentRunnerException($"git worktree add at {headSha} in {repoPath} failed: scripted");
            Directory.CreateDirectory(directory);
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string repoPath, string directory, CancellationToken ct)
        {
            lock (Calls)
                Calls.Add($"remove {repoPath} {directory}");
            if (!Keeps && Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
            return Task.CompletedTask;
        }
    }
}
