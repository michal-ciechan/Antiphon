using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #120: CLI profiles for the one-shot transports. The built-in registry, the selection precedence (run, group,
/// repo, instance, default), the read-only refusal at startup, run creation and run start, each profile's argument
/// template and parser over recorded output, and the CLI name and version on the reviewer's usage. No process starts.
/// </summary>
[Category("Unit")]
public class ReviewCliProfileTests
{
    // Captured from codex-cli 0.172.0 on 2026-11-27 (CodexExecUnitTests), one event per line.
    private const string CodexTurn = """
        {"type":"thread.started","thread_id":"01a21d07-2f88-7e43-ae73-9e82362e42a1"}
        {"type":"turn.started"}
        {"type":"item.completed","item":{"id":"item_0","type":"command_execution","command":"rg -n TODO","exit_code":0}}
        {"type":"item.completed","item":{"id":"item_1","type":"agent_message","text":"first thought"}}
        {"type":"item.completed","item":{"id":"item_2","type":"agent_message","text":"@abf 1 review-findings/1.0\n=== end"}}
        {"type":"turn.completed","usage":{"input_tokens":17343,"cached_input_tokens":14208,"cache_write_input_tokens":0,"output_tokens":6,"reasoning_output_tokens":0}}
        """;

    private const string Findings = """
        @abf 1 review-findings/1.0
        === checks
        SEED-0001 pass
        === end
        """;

    [Test]
    public void The_built_in_profiles_are_claude_code_by_default_and_an_unknown_or_unsafe_one_is_refused()
    {
        ReviewCliProfiles.Get(null).ShouldBe(ReviewCliProfiles.ClaudeCode);
        ReviewCliProfiles.Get(" Codex ").ShouldBe(ReviewCliProfiles.Codex);
        ReviewCliProfiles.All.Select(p => p.Name).ShouldBe(["claude-code", "codex", "grok"]);
        ReviewCliProfiles.ClaudeCode.ReadOnly.ShouldBe(CliReadOnlyEnforcement.ToolAllowlist);
        ReviewCliProfiles.Codex.ReadOnly.ShouldBe(CliReadOnlyEnforcement.ReadOnlySandbox);
        ReviewCliProfiles.Codex.OutputMode.ShouldBe(CliOutputMode.StreamJson);

        var unknown = Should.Throw<CliProfileRefusedException>(() => ReviewCliProfiles.RequireReadOnly("gemini"));
        unknown.Message.ShouldBe("CLI profile 'gemini' is not a built-in profile; use one of 'claude-code', 'codex', 'grok'.");
        var grok = Should.Throw<CliProfileRefusedException>(() => ReviewCliProfiles.RequireReadOnly("grok"));
        grok.Profile.ShouldBe("grok");
        grok.Message.ShouldStartWith("CLI profile 'grok' cannot enforce the read-only reviewer contract: Grok's headless mode has no documented tool allowlist");
        grok.Message.ShouldEndWith("Choose claude-code or codex.");
    }

    [Test]
    public void The_profile_is_the_runs_then_the_groups_then_the_repos_then_the_instances_then_claude_code()
    {
        var settings = new ReviewAgentSettings
        {
            Cli = { Profile = "claude-code", GroupProfiles = { ["security"] = "codex" } },
            Repos = [new ReviewAgentRepo { Repo = "acme/widgets", CliProfile = "codex" }],
        };

        settings.CliProfileFor("grok", "security", "acme/widgets").ShouldBe(("grok", ReviewCliProfileSource.Run));
        settings.CliProfileFor(null, "security", "acme/other").ShouldBe(("codex", ReviewCliProfileSource.Group));
        settings.CliProfileFor(null, "security-2", "acme/other").ShouldBe(("codex", ReviewCliProfileSource.Group),
            "a numbered split takes its base group's row");
        settings.CliProfileFor(null, "correctness", "ACME/Widgets").ShouldBe(("codex", ReviewCliProfileSource.Repo));
        settings.CliProfileFor(null, "correctness", "acme/other").ShouldBe(("claude-code", ReviewCliProfileSource.Instance));
        new ReviewAgentSettings().CliProfileFor(null, "correctness", "acme/widgets").ShouldBe(("claude-code", ReviewCliProfileSource.Default));
        settings.CliProfileFor(null, "securityx", "acme/other").Source.ShouldBe(ReviewCliProfileSource.Instance);
    }

    [Test]
    public void An_eval_case_carries_its_cli_profile_both_ways()
    {
        var parsed = ReviewEvals.Parse("host: GitHub\nrepo: acme/widgets\nprNumber: 412\ncliProfile: codex\n");
        parsed.CliProfile.ShouldBe("codex");
        ReviewEvals.Write(parsed).ShouldContain("cliProfile: codex");
        ReviewEvals.Write(ReviewEvals.Parse("host: GitHub\nrepo: acme/widgets\nprNumber: 412\n")).ShouldNotContain("cliProfile");
        ReviewCliProfiles.Problem("Case 'grok-412' cliProfile", "grok")!.ShouldStartWith("Case 'grok-412' cliProfile: CLI profile 'grok' cannot enforce");
        ReviewCliProfiles.Problem("Case 'x' cliProfile", null).ShouldBeNull();
    }

    [Test]
    public void Startup_validation_names_each_unknown_or_unsafe_profile_by_its_key()
    {
        new ReviewAgentCliProfileValidator().Validate(null, new ReviewAgentSettings()).Succeeded.ShouldBeTrue();
        new ReviewAgentCliProfileValidator().Validate(null, new ReviewAgentSettings
        {
            Cli = { Profile = "codex", GroupProfiles = { ["security"] = "claude-code" }, Profiles = { ["codex"] = new() { Command = "codex" } } },
        }).Succeeded.ShouldBeTrue();

        var settings = new ReviewAgentSettings
        {
            Cli = { Profile = "gemini", GroupProfiles = { ["security"] = "grok" }, Profiles = { ["opencode"] = new() } },
            Repos = [new ReviewAgentRepo { Repo = "acme/widgets", CliProfile = "Grok" }],
        };
        var result = new ReviewAgentCliProfileValidator().Validate(null, settings);

        result.Failed.ShouldBeTrue();
        var failures = result.Failures!.ToList();
        failures.Count.ShouldBe(4);
        failures[0].ShouldStartWith("Review:Agents:Cli:Profile: CLI profile 'gemini' is not a built-in profile");
        failures[1].ShouldStartWith("Review:Agents:Cli:GroupProfiles:security: CLI profile 'grok' cannot enforce the read-only reviewer contract");
        failures[2].ShouldStartWith("Review:Agents:Repos:0 (acme/widgets): CLI profile 'grok' cannot enforce");
        failures[3].ShouldStartWith("Review:Agents:Cli:Profiles:opencode: 'opencode' is not a built-in CLI profile");

        var decisions = new ReviewDecisionCliProfileValidator().Validate(null, new ReviewDecisionSettings
        {
            Providers = { ["haiku-cli"] = new ReviewDecisionProvider { Dialect = "claude-cli", Model = "haiku", CliProfile = "grok" } },
        });
        decisions.Failures!.ShouldHaveSingleItem().ShouldStartWith("Review:Decisions:Providers:haiku-cli:CliProfile: CLI profile 'grok' cannot enforce");
        new ReviewCompletionCliProfileValidator().Validate(null, new ReviewCompletionSettings
        {
            Providers = { ["cli"] = new ReviewCompletionProvider { Dialect = "claude-cli", Model = "gpt-5.6", CliProfile = "codex" } },
        }).Succeeded.ShouldBeTrue();
    }

    [Test]
    public void The_claude_code_profile_is_the_unchanged_claude_call()
    {
        var request = new ClaudeCliRequest("the prompt", "opus", CliReviewAgentRunner.ReviewerTools, ".", TimeSpan.FromMinutes(1));
        var adapter = CliProfileAdapters.For(ReviewCliProfiles.ClaudeCode);

        adapter.Arguments(request).ShouldBe(["-p", "--model", "opus", "--output-format", "json", "--tools", "Read,Grep,Glob", "--allowedTools",
            "Read,Grep,Glob", "--setting-sources", "", "--no-session-persistence", "--strict-mcp-config"]);
        adapter.Stdin(request).ShouldBe("the prompt");
        adapter.Environment.Keys.ShouldBe(ClaudeCliProcess.NestingMarkers, ignoreOrder: true);
        adapter.Environment.Values.ShouldAllBe(v => v == null);
        adapter.VersionArguments.ShouldBe(["--version"]);
        var settings = new ReviewAgentCliSettings { Command = @"C:\tools\claude.exe" };
        settings.CommandFor(ReviewCliProfiles.ClaudeCode).ShouldBe(@"C:\tools\claude.exe");
        settings.ModelFor(ReviewCliProfiles.ClaudeCode, "deep").ShouldBe("opus");
        settings.ModelFor(ReviewCliProfiles.ClaudeCode, "standard").ShouldBe("sonnet");
    }

    [Test]
    public void The_codex_profile_runs_codex_exec_read_only_with_the_prompt_on_stdin_and_reads_its_events()
    {
        var adapter = CliProfileAdapters.For(ReviewCliProfiles.Codex);
        var request = new ClaudeCliRequest("the prompt", "gpt-5.6-codex", CliReviewAgentRunner.ReviewerTools, ".", TimeSpan.FromMinutes(1), "codex");

        adapter.Arguments(request).ShouldBe(["exec", "--json", "--skip-git-repo-check", "-c", "sandbox_mode=\"read-only\"", "-m", "gpt-5.6-codex", "-"]);
        adapter.Arguments(request with { Model = "", Tools = [] })
            .ShouldBe(["exec", "--json", "--skip-git-repo-check", "-c", "sandbox_mode=\"read-only\"", "-"], "no model: the CLI's own default");
        adapter.Stdin(request).ShouldBe("the prompt");
        adapter.Environment.ShouldBeEmpty();

        var parsed = adapter.Parse(0, CodexTurn.ReplaceLineEndings("\n"), "", request);
        parsed.ShouldBe(new ClaudeCliResult("@abf 1 review-findings/1.0\n=== end", "gpt-5.6-codex", 17343, 6, 0m) { Models = parsed.Models },
            "the last agent message; cached input is a subset of input_tokens; Codex reports no cost");
        parsed.Models.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(new ClaudeCliModelUsage("gpt-5.6-codex", 3135, 6, 14208, 0));
        adapter.Parse(0, CodexTurn.ReplaceLineEndings("\r\n"), "", request with { Model = "" }).Model.ShouldBe("unknown");

        var failed = Should.Throw<ClaudeCliException>(() => adapter.Parse(1,
            """{"type":"turn.started"}""" + "\n" + """{"type":"turn.failed","error":{"message":"stream error: 529 overloaded"}}""", "", request));
        failed.Message.ShouldBe("codex exec reported an error (exit 1): CLI backend overloaded");
        failed.Kind.ShouldBe(ClaudeCliFailureKind.Exit);

        var auth = Should.Throw<ClaudeCliException>(() => adapter.Parse(1,
            """{"type":"error","message":"unexpected status 401 Unauthorized: token sk-fixture-only"}""", "", request));
        auth.Kind.ShouldBe(ClaudeCliFailureKind.Authentication);
        auth.Message.ShouldBe("codex exec authentication failed (exit 1). Sign in on the server with codex login.");

        var cut = Should.Throw<ClaudeCliException>(() => adapter.Parse(0, """{"type":"turn.started"}""", "", request));
        cut.Message.ShouldStartWith("codex exec did not complete the turn:");
        Should.Throw<ClaudeCliException>(() => adapter.Parse(0, """{"type":"turn.completed","usage":{}}""", "", request))
            .Message.ShouldBe("codex exec answered with no agent message.");
    }

    [Test]
    public void The_grok_profile_arguments_are_permission_mode_dontAsk()
    {
        var adapter = CliProfileAdapters.For(ReviewCliProfiles.Grok);
        var request = new ClaudeCliRequest("the prompt", "grok-4.6", ["Read", "Grep", "Glob"], "/repo", TimeSpan.FromMinutes(1), "grok");
        adapter.Arguments(request).ShouldBe([
            "--output-format", "streaming-json",
            "--cwd", "/repo",
            "--permission-mode", "dontAsk",
            "--no-subagents",
            "--disable-web-search",
            "--model", "grok-4.6"]);
    }

    [Test]
    public void The_grok_profile_has_the_documented_headless_shape_and_reads_text_and_its_error_line()
    {
        var adapter = CliProfileAdapters.For(ReviewCliProfiles.Grok);
        var request = new ClaudeCliRequest("the prompt", "grok-4.6", [], ".", TimeSpan.FromMinutes(1), "grok");

        adapter.Arguments(request).ShouldBe(["-p", "the prompt", "--model", "grok-4.6", "--no-subagents", "--disable-web-search"]);
        adapter.Stdin(request).ShouldBeNull("no stdin form is documented");
        adapter.Parse(0, "PONG\n", "", request).ShouldBe(new ClaudeCliResult("PONG", "grok-4.6", 0, 0, 0m));
        var error = Should.Throw<ClaudeCliException>(() => adapter.Parse(1,
            """{"type":"error","message":"Couldn't set model 'card0083-does-not-exist': Invalid params: \"unknown model id\"."}""", "", request));
        error.Message.ShouldBe("grok -p reported an error (exit 1): CLI output contained no recognized public diagnostic.");
    }

    [Test]
    [Arguments("2.1.3 (Claude Code)", "2.1.3")]
    [Arguments("codex-cli 0.172.0\n", "0.172.0")]
    [Arguments("grok 1.0.13 (5e9a58528b76) [stable]", "1.0.13")]
    [Arguments("codex-cli 0.173.0-alpha.2", "0.173.0-alpha.2")]
    [Arguments("dev build", "dev build")]
    [Arguments("  ", null)]
    public void The_version_is_the_version_token_of_the_first_line(string stdout, string? expected)
    {
        CliProfileAdapters.ParseVersion(stdout).ShouldBe(expected);
    }

    [Test]
    public async Task A_grok_request_is_refused_before_anything_is_launched()
    {
        var settings = new ReviewAgentSettings();
        settings.Cli.Profiles["grok"] = new ReviewCliProfileSettings
        {
            Command = Path.Combine(Path.GetTempPath(), $"missing-grok-{Guid.NewGuid():N}", "grok.exe"),
        };
        var cli = new ClaudeCliProcess(Options.Create(settings), NullLogger<ClaudeCliProcess>.Instance);

        var refused = await Should.ThrowAsync<ClaudeCliException>(() =>
            cli.RunAsync(new ClaudeCliRequest("p", "", [], Path.GetTempPath(), TimeSpan.FromSeconds(5), "grok"), CancellationToken.None));

        refused.Kind.ShouldBe(ClaudeCliFailureKind.Refused);
        refused.Message.ShouldContain("cannot enforce the read-only reviewer contract");
        refused.Message.ShouldNotContain("could not be started", customMessage: "nothing was launched");
    }

    [Test]
    public async Task A_group_on_an_unsafe_profile_fails_at_run_start_without_a_checkout_or_a_call()
    {
        var cli = new RecordingCli(_ => throw new InvalidOperationException("not called"));
        var checkout = new RecordingCheckout();
        var settings = new ReviewAgentSettings { Cli = { GroupProfiles = { ["correctness"] = "grok" } } };
        using var runner = new CliReviewAgentRunner(cli, checkout, Options.Create(settings), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, NewRoot());

        var error = await Should.ThrowAsync<ReviewAgentRunnerException>(() => runner.RunAsync(Request(), CancellationToken.None));

        error.Message.ShouldStartWith("Reviewer correctness was not started (Group CLI profile): CLI profile 'grok' cannot enforce the read-only reviewer contract");
        cli.Requests.ShouldBeEmpty();
        checkout.Calls.ShouldBe(0);
    }

    [Test]
    public async Task A_run_profile_reaches_the_cli_with_its_model_and_the_usage_records_the_cli_name_and_version()
    {
        var cli = new RecordingCli(_ => Task.FromResult(new ClaudeCliResult(Findings, "gpt-5.6-codex", 2000, 100, 0m, "codex", "0.172.0")));
        var settings = new ReviewAgentSettings
        {
            Cli = { CostBasis = "actual", Profiles = { ["codex"] = new() { Models = { ["deep"] = "gpt-5.6-codex" }, DefaultModel = "gpt-5.6-mini" } } },
        };
        using var runner = new CliReviewAgentRunner(cli, new RecordingCheckout(), Options.Create(settings), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, NewRoot());
        var request = Request() with { Tier = "deep", CliProfile = "codex" };

        var started = await runner.RunAsync(request, CancellationToken.None);
        await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
        var done = await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None);

        done.Status.ShouldBe(ReviewAgentStatus.Completed);
        done.Usage.ShouldBe(new ReviewAgentUsage("codex-cli", "gpt-5.6-codex", ReviewTransport.OneShot, 2000, 100, 0m, "actual", "codex", "0.172.0",
            ReviewModelPricing.Unpriced), "GitHub #152: Codex reports no cost and no price row is configured");
        var sent = cli.Requests.ShouldHaveSingleItem();
        sent.Profile.ShouldBe("codex");
        sent.Model.ShouldBe("gpt-5.6-codex");
        sent.Tools.ShouldBe(["Read", "Grep", "Glob"]);
    }

    [Test]
    public async Task With_no_profile_configured_the_reviewer_request_names_none()
    {
        var cli = new RecordingCli(_ => Task.FromResult(new ClaudeCliResult(Findings, "claude-sonnet-5-5", 10, 5, 0.01m, "claude-code", "2.1.3")));
        using var runner = new CliReviewAgentRunner(cli, new RecordingCheckout(), Options.Create(new ReviewAgentSettings()), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, NewRoot());

        var started = await runner.RunAsync(Request(), CancellationToken.None);
        await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
        var done = await runner.RunAsync(Request() with { Handle = started.Handle }, CancellationToken.None);

        var sent = cli.Requests.ShouldHaveSingleItem();
        sent.Profile.ShouldBeNull();
        sent.Model.ShouldBe("sonnet");
        done.Usage!.Provider.ShouldBe("claude-cli");
        (done.Usage.CliName, done.Usage.CliVersion).ShouldBe(("claude-code", "2.1.3"));
    }

    [Test]
    public async Task A_decision_provider_sends_its_cli_profile()
    {
        var cli = new RecordingCli(_ => Task.FromResult(new ClaudeCliResult("""{"answers":[{"name":"applies","value":"yes","p":0.9}]}""",
            "gpt-5.6-mini", 10, 5, 0m)));
        var settings = Options.Create(new ReviewDecisionSettings
        {
            Providers = { ["codex-cli"] = new ReviewDecisionProvider { Dialect = "claude-cli", Model = "gpt-5.6-mini", CliProfile = "codex" } },
        });

        var result = await new ClaudeCliDecisionModel(cli, settings).DecideAsync(
            new DecisionRequest("State", [DecisionQuestion.Noul("applies", "Does it apply?")]), new DecisionOptions("codex-cli"), CancellationToken.None);

        result.Answers["applies"].Value.ShouldBe("yes");
        var sent = cli.Requests.ShouldHaveSingleItem();
        sent.Profile.ShouldBe("codex");
        sent.Tools.ShouldBeEmpty();
    }

    private static ReviewAgentRequest Request() => new(
        Guid.Parse("6f1d3c52-0a5b-4c8e-9d61-2f7a0e4b9c13"), 1, 1, "correctness", "## Diff\n+ x", "abcdef0123456789", ["SEED-0001"], "acme/widgets", 7,
        new string('b', 40), 1);

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "antiphon-review-cli-tests", Guid.NewGuid().ToString("N"));

    private sealed class RecordingCli(Func<ClaudeCliRequest, Task<ClaudeCliResult>> answer) : IClaudeCli
    {
        public List<ClaudeCliRequest> Requests { get; } = [];

        public Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct)
        {
            lock (Requests)
                Requests.Add(request);
            return answer(request);
        }
    }

    private sealed class RecordingCheckout : IReviewCheckout
    {
        public int Calls { get; private set; }

        public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct)
        {
            Calls++;
            Directory.CreateDirectory(directory);
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string repoPath, string directory, CancellationToken ct)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }
}
