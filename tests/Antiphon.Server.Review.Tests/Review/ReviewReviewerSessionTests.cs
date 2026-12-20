using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #270: the shared reviewer session (<c>Review:Reviewers:Session</c> <c>shared</c>): which groups chain and in what order, the CLI
/// flags that keep and resume the session, the follow-up prompt that sends only a group's own part, and a resumed call's own share of
/// the totals the CLI reports. The CLI is a fake: no process starts and no model is called.
/// </summary>
[Category("Unit")]
public class ReviewReviewerSessionTests
{
    private const string Findings = "@abf 1 review-findings/1.0\n=== checks\nSEED-0001 pass\n=== end\n";
    private const string SessionId = "6f3c2a10-8d1e-4f5b-9c7a-2e4d6b8f0a12";
    private static readonly Guid RunId = Guid.Parse("c2700000-4c38-4d0e-9a51-6f1f7c2e9d10");

    private static readonly string SharedPack = "## Pull request\nLease fix\n\n## Diff\n"
        + string.Join("\n", Enumerable.Range(0, 200).Select(i => $"+ shared diff line {i}")) + "\n\n";

    private static ReviewGroup G(string key, bool bypass = false, bool own = false, bool shadow = false) =>
        new(key, [key.ToUpperInvariant()], bypass, "standard", 100) { Own = own, Shadow = shadow };

    [Test]
    public void C270_a_shared_session_chains_the_bin_packed_groups_then_own_then_bypass()
    {
        // The grouping emits bypass groups first, then own groups, then the bin.
        ReviewGroup[] groups = [G("security", bypass: true), G("seed-0004", own: true), G("seed-0007", own: true), G("correctness"), G("style")];
        var plan = ReviewReviewerSessions.For(groups, "shared", freshOwn: false, _ => "claude-code opus");
        plan.Order.Select(g => g.Key).ShouldBe(["correctness", "style", "seed-0004", "seed-0007", "security"]);
        plan.Order.Select(g => plan.Links[g.Key].After).ShouldBe([null, "correctness", "style", "seed-0004", "seed-0007"]);

        // FreshSessionForOwn: each own group keeps a context of its own, visited first.
        var fresh = ReviewReviewerSessions.For(groups, "Shared", freshOwn: true, _ => "claude-code opus");
        fresh.Order.Select(g => g.Key).ShouldBe(["seed-0004", "seed-0007", "correctness", "style", "security"]);
        fresh.Links.Keys.Order(StringComparer.Ordinal).ShouldBe(["correctness", "security", "style"]);

        // per-group (the default): no chain, the grouping's order.
        ReviewReviewerSessions.For(groups, null, false, _ => "claude-code opus").Links.ShouldBeEmpty();
        ReviewReviewerSessions.For(groups, "per-group", false, _ => "claude-code opus").Order.ShouldBe(groups);

        // A shadow replica, a group that cannot share and a chain of one keep their own call; chains split by profile and model.
        ReviewGroup[] mixed = [G("a"), G("b"), G("shadow-a", shadow: true), G("c"), G("d")];
        var split = ReviewReviewerSessions.For(mixed, "shared", false,
            g => g.Key switch { "a" or "b" or "shadow-a" => "claude-code opus", "c" => "claude-code haiku", _ => null });
        split.Links.Keys.Order(StringComparer.Ordinal).ShouldBe(["a", "b"]);
        split.Order.Select(g => g.Key).ShouldBe(["shadow-a", "c", "d", "a", "b"]);
    }

    [Test]
    public void C270_only_a_group_on_the_claude_code_cli_profile_can_share_a_session()
    {
        var cli = new ReviewAgentSettings { Transport = ReviewAgentTransports.Cli };
        var group = G("correctness");
        ReviewReviewerSessions.ChainKey(group, cli, null, "acme/widgets", null).ShouldNotBeNull().ShouldStartWith("claude-code ");
        ReviewReviewerSessions.ChainKey(group, cli, null, "acme/widgets", ReviewAgentTransports.Api).ShouldBeNull("the api transport keeps no session");
        ReviewReviewerSessions.ChainKey(group, new ReviewAgentSettings(), null, "acme/widgets", null).ShouldBeNull("delegation, the default transport");
        ReviewReviewerSessions.ChainKey(group, cli, ReviewCliProfiles.CodexName, "acme/widgets", null).ShouldBeNull("only claude-code resumes a session");
        ReviewReviewerSessions.ChainKey(group with { Route = new ReviewModelRoute(ReviewModelChoice.ChainKind, "fast", ReviewModelRoute.CheckSource) },
            cli, null, "acme/widgets", null).ShouldBeNull("a completion chain answers on its own");

        ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings { Session = "both" }, new ReviewAgentSettings())
            .ShouldBe(["Review:Reviewers:Session 'both' is not known; use 'per-group' (the default), 'shared' or 'fork'."]);
        ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings { Session = " Shared " }, new ReviewAgentSettings()).ShouldBeEmpty();
    }

    [Test]
    public void C270_a_shared_session_call_keeps_or_resumes_its_session_instead_of_persisting_none()
    {
        var request = new ClaudeCliRequest("prompt", "opus", [], Path.GetTempPath(), TimeSpan.FromMinutes(1));
        ClaudeCliProcess.Arguments(request).ShouldContain("--no-session-persistence");

        var start = ClaudeCliProcess.Arguments(request with { SessionId = SessionId });
        start.ShouldNotContain("--no-session-persistence");
        start.ShouldNotContain("--resume");
        string.Join(' ', start).ShouldContain($"--session-id {SessionId} --strict-mcp-config");

        var resume = ClaudeCliProcess.Arguments(request with { SessionId = SessionId, ResumeSession = true });
        resume.ShouldNotContain("--no-session-persistence");
        resume.ShouldNotContain("--session-id");
        string.Join(' ', resume).ShouldContain($"--resume {SessionId} --strict-mcp-config");
    }

    [Test]
    public void C270_a_resumed_call_records_only_what_it_added_when_the_cli_reports_the_sessions_totals()
    {
        var before = new ClaudeCliResult("", "opus", 10_000, 500, 0.50m) { Turns = 4, Models = [new("opus", 1_000, 500, 8_000, 1_000, 0.50m)] };
        var totals = new ClaudeCliResult(Findings, "opus", 13_000, 800, 0.70m) { Turns = 6, Models = [new("opus", 1_200, 800, 10_500, 1_300, 0.70m)] };
        var mine = ReviewReviewerSessions.ThisCall(totals, before, streamedInput: 3_000);
        (mine.InputTokens, mine.OutputTokens, mine.CostUsd, mine.Turns, mine.Text).ShouldBe((3_000L, 300L, 0.20m, (int?)2, Findings));
        mine.Models.ShouldNotBeNull().Single().ShouldBe(new ClaudeCliModelUsage("opus", 200, 300, 2_500, 300, 0.20m));

        // A result that counts no more than the call's own stream is the call's alone.
        var own = new ClaudeCliResult(Findings, "opus", 3_000, 300, 0.20m);
        ReviewReviewerSessions.ThisCall(own, before, streamedInput: 3_000).ShouldBeSameAs(own);
        ReviewReviewerSessions.ThisCall(totals, null, streamedInput: 3_000).ShouldBeSameAs(totals, "nothing earlier to take off");
        ReviewReviewerSessions.ThisCall(totals, before, streamedInput: 0).ShouldBeSameAs(totals, "no stream to compare with");
    }

    [Test]
    public async Task C270_a_follow_up_resumes_the_session_with_only_its_own_checks_and_records_its_own_share()
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-review-cli-tests", Guid.NewGuid().ToString("N"));
        var cli = new SessionCli();
        using var runner = new CliReviewAgentRunner(cli, new NoCheckout(), Options.Create(new ReviewAgentSettings { Cli = { CostBasis = "actual" } }),
            TimeProvider.System, NullLogger<CliReviewAgentRunner>.Instance, root,
            reviewers: Options.Create(new ReviewReviewerSettings { PrefixWarmup = "off" }));
        try
        {
            var first = await RunToEndAsync(runner, Group("correctness", "SEED-0001") with { Session = new ReviewAgentSession(SessionId, Resume: false) });
            var second = await RunToEndAsync(runner, Group("seed-0002", "SEED-0002") with { Session = new ReviewAgentSession(SessionId, Resume: true) });

            var (start, followUp) = (cli.Calls[0], cli.Calls[1]);
            (start.Request.SessionId, start.Request.ResumeSession).ShouldBe((SessionId, false));
            (followUp.Request.SessionId, followUp.Request.ResumeSession).ShouldBe((SessionId, true));
            followUp.Request.WorkingDirectory.ShouldBe(start.Request.WorkingDirectory, "a session resumes from the folder it was kept in");
            // The first call sends the shared prefix as system text and its group's part on stdin, as a one-shot call does.
            start.Request.Prompt.ShouldStartWith("## Checks\n### SEED-0001");
            // The follow-up: the same system text (so the conversation is read from the prompt cache), the preface, then its own checks only.
            followUp.Appended.ShouldNotBeNull().ShouldBe(start.Appended);
            followUp.Request.Prompt.ShouldStartWith(ReviewReviewerSessions.FollowUpPreface
                + "## Checks\n### SEED-0002\nLook for seed-0002 problems in the diff.\n");
            followUp.Request.Prompt.ShouldContain("Assigned checks (each gets one row in the checks record): SEED-0002",
                Case.Sensitive, "the brief's own trailer for the group: who it is and which checks it answers");
            followUp.Request.Prompt.ShouldNotContain("shared diff line");
            followUp.Request.Prompt.ShouldNotContain("SEED-0001");

            // The fake reports the session's totals so far; each call records what it added.
            (first.InputTokens, first.OutputTokens, first.CostUsd).ShouldBe((3_000L, 300L, 0.20m));
            (second.InputTokens, second.OutputTokens, second.CostUsd).ShouldBe((3_000L, 300L, 0.20m));
        }
        finally
        {
            await runner.DisposeAsync();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task C2604_resumes_charge_only_each_calls_usage()
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-review-cli-tests", Guid.NewGuid().ToString("N"));
        var cli = new CumulativeModelsCli();
        try
        {
            await using var runner = new CliReviewAgentRunner(cli, new NoCheckout(),
                Options.Create(new ReviewAgentSettings { Cli = { CostBasis = "actual" } }),
                TimeProvider.System, NullLogger<CliReviewAgentRunner>.Instance, root,
                reviewers: Options.Create(new ReviewReviewerSettings { PrefixWarmup = "off", SessionConfigDirectory = Path.Combine(root, "config") }));
            var start = await RunToEndAsync(runner, Group("correctness", "SEED-0001") with { Session = new(SessionId, Resume: false) });
            var first = await RunToEndAsync(runner, Group("style", "SEED-0002") with { Session = new(SessionId, Resume: true) });
            var second = await RunToEndAsync(runner, Group("security", "SEED-0003") with { Session = new(SessionId, Resume: true) });

            cli.Calls.ShouldBe([(SessionId, false), (SessionId, true), (SessionId, true)], "session-flags");
            Check(start, 9_280_010, 700, 10, 8_900_000, 380_000, 4.10m, "start");
            Check(first, 33_264, 800, 6, 30_646, 2_612, 0.23m, "first-resume");
            Check(second, 384_354, 612, 4, 382_612, 1_738, 0.10m, "second-resume");
            (start.CostUsd + first.CostUsd + second.CostUsd).ShouldBe(4.43m, "session-cost");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }

        static void Check(ReviewAgentUsage call, long input, long output, long fresh, long read, long write, decimal cost, string label) =>
            (call.InputTokens, call.OutputTokens, call.UncachedInputTokens, call.CacheReadTokens, call.CacheWriteTokens,
                call.CostUsd, call.Turns, call.CostSource, call.Model)
            .ShouldBe((input, output, (long?)fresh, (long?)read, (long?)write, cost, (int?)1, "cli", "claude-opus-5-5"), label);
    }

    [Test]
    public void C2604_resumed_model_deltas_feed_table_and_cli_pricing()
    {
        var before = new ClaudeCliResult("", "opus", 1_120, 50, 0.552m)
        {
            Turns = 2, Models = [new("opus", 100, 50, 1_000, 20, 0.50m), new("helper", 20, 9, 30, 4, 0.05m)],
        };
        var opus = new ClaudeCliModelUsage("opus", 102, 55, 1_400, 30, 0.56m);
        var helper = new ClaudeCliModelUsage("helper", 23, 11, 37, 5, 0.07m);
        var added = new ClaudeCliModelUsage("Helper", 4, 1, 8, 2, 0.01m);
        var report = new ClaudeCliResult(Findings, "opus", 412, 5, 0.645m, "claude-code", "2.1.327")
        {
            Turns = 5, Models = [helper, added, opus], CredentialFingerprint = "test-fingerprint", CapReason = "MaxTurns",
        };
        var providers = new Dictionary<string, ReviewProviderPriceSettings>
        {
            ["claude-cli"] = new() { Prices = { ["opus"] = new() { Input = 4m, Output = 20m, CacheRead = 0.2m, CacheWrite = 5m } } },
        };
        ClaudeCliResult Resume(ClaudeCliResult result) => ReviewReviewerSessions.ThisCall(result, before, result.InputTokens);

        // Some results include the helpers in usage, others count only the main model.
        var main = Resume(report);
        var combined = Resume(report with { InputTokens = 437, OutputTokens = 8 });
        var mainPrice = ReviewModelPricing.Price(providers, ReviewCliProfiles.ClaudeCode, "opus", main, null);
        var combinedPrice = ReviewModelPricing.Price(providers, ReviewCliProfiles.ClaudeCode, "opus", combined, null);
        (mainPrice.CostUsd, mainPrice.Source).ShouldBe((0.030238m, "mixed"), "main-price");
        (combinedPrice.CostUsd, combinedPrice.Source).ShouldBe((0.030238m, "mixed"), "combined-price");
        CheckUsage(main, 412, 5, "main-usage");
        CheckUsage(combined, 437, 8, "combined-usage");

        // A higher cost alone proves nothing. For ownMain the combined delta coincidentally matches usage too.
        var ownSplit = report with { InputTokens = 1_611 };
        var ambiguous = report with { InputTokens = 436 };
        var ownMain = report with
        {
            InputTokens = 1_532, OutputTokens = 55, CostUsd = 0.630m, Models = [opus, new("helper", 1_140, 11, 30, 4, 0.07m)],
        };
        Resume(ownSplit).ShouldBeSameAs(ownSplit, "own-split");
        Resume(ambiguous).ShouldBeSameAs(ambiguous, "inconclusive");
        Resume(ownMain).ShouldBeSameAs(ownMain, "own-main");

        var reset = Resume(report with
        {
            CostUsd = 0.010m, Models = [helper with { CostUsd = 0.01m, OutputTokens = 8 }, added, opus with { CostUsd = null }],
        });
        reset.CostUsd.ShouldBe(0.010m, "reset-cost");
        reset.Models.ShouldNotBeNull("reset-models").OrderBy(m => m.Model, StringComparer.Ordinal).ToArray().ShouldBe(
            [new("Helper", 4, 1, 8, 2, 0.01m), new("helper", 3, 0, 7, 1, 0.01m), new("opus", 2, 5, 400, 10)], "reset-models");

        var boundary = report with { InputTokens = 1_540, OutputTokens = 55, Models = null };
        ReviewReviewerSessions.ThisCall(boundary, before, streamedInput: 1_400).InputTokens.ShouldBe(1_540, "stream-boundary");

        static void CheckUsage(ClaudeCliResult call, long input, long output, string label)
        {
            (call.InputTokens, call.OutputTokens, call.Turns, call.CostUsd).ShouldBe((input, output, (int?)5, 0.093m), label);
            (call.Text, call.Model, call.CliName, call.CliVersion, call.CredentialFingerprint, call.CapReason)
                .ShouldBe((Findings, "opus", "claude-code", "2.1.327", "test-fingerprint", "MaxTurns"), label);
            call.Models.ShouldNotBeNull(label).OrderBy(m => m.Model, StringComparer.Ordinal).ToArray().ShouldBe(
                [new("Helper", 4, 1, 8, 2, 0.01m), new("helper", 3, 2, 7, 1, 0.02m), new("opus", 2, 5, 400, 10, 0.06m)], label);
        }
    }

    [Test]
    public void C339_a_resumed_follow_up_is_priced_from_its_own_usage_when_model_usage_holds_the_session()
    {
        // GitHub #339, the issue's last Opus follow-up (Claude Code 2.1.327): usage is this call's own; modelUsage and
        // total_cost_usd are the session's so far.
        const string Opus = "claude-opus-5-5";
        const string Stdout = """
            {"type":"result","subtype":"success","is_error":false,"result":"done","total_cost_usd":4.43,
             "usage":{"input_tokens":4,"cache_creation_input_tokens":1738,"cache_read_input_tokens":382612,"output_tokens":612},
             "modelUsage":{"claude-opus-5-5":{"inputTokens":40,"outputTokens":4100,"cacheReadInputTokens":9313258,"cacheCreationInputTokens":384350,"costUSD":4.43}}}
            """;
        var answer = ClaudeCliProcess.Parse(0, Stdout.ReplaceLineEndings(" "), "");
        answer.CallUsage.ShouldBe(new ClaudeCliModelUsage(Opus, 4, 612, 382_612, 1_738));
        (answer.InputTokens, answer.CostUsd, answer.Models.ShouldNotBeNull().Single().CacheReadTokens).ShouldBe((384_354L, 4.43m, 9_313_258L));
        var providers = new Dictionary<string, ReviewProviderPriceSettings>
        {
            ["claude-cli"] = new() { Prices = { [Opus] = new() { Input = 5m, Output = 25m, CacheRead = 0.5m, CacheWrite = 6.25m } } },
        };
        ReviewModelPricing.Price(providers, ReviewCliProfiles.ClaudeCode, Opus, answer, null).CostUsd.ShouldBeGreaterThan(5m, "as recorded before");

        // No earlier report (a restart), or one that is not where this call resumed (calls overlapped): the call's own usage
        // still prices it, and the CLI's cost shrinks in proportion (Claude's ratios: input 1, output 5, read 0.1, write 1.25).
        var overlapped = new ClaudeCliResult("", Opus, 300_000, 500, 3.90m) { Models = [new(Opus, 30, 3_600, 8_100_000, 380_000, 3.90m)] };
        foreach (var (before, label) in new[] { ((ClaudeCliResult?)null, "no earlier report"), (overlapped, "not at the resume point") })
        {
            var mine = ReviewReviewerSessions.ThisCall(answer, before, streamedInput: 384_354);
            (mine.InputTokens, mine.OutputTokens, mine.CostUsd, mine.Text).ShouldBe((384_354L, 612L, 0.134535m, "done"), label);
            mine.Models.ShouldNotBeNull(label).Single().ShouldBe(new ClaudeCliModelUsage(Opus, 4, 612, 382_612, 1_738, 0.134535m), label);
            CliReviewAgentRunner.PromptCache(mine).ShouldBe((382_612L, 1_738L, 4L), label);
            ReviewModelPricing.Price(providers, ReviewCliProfiles.ClaudeCode, Opus, mine, null).CostUsd.ShouldBe(0.2174885m, label);
            ReviewModelPricing.Price(null, ReviewCliProfiles.ClaudeCode, Opus, mine, null).CostUsd.ShouldBe(0.134535m, label + " (CLI cost)");
        }

        // A helper model's history comes off the earlier report where every field grew; the cost is the models' sum.
        var withHelper = answer with
        {
            CostUsd = 4.45m, Models = [answer.Models!.Single(), new("claude-haiku-5-5", 20, 300, 5_000, 100, 0.02m)],
        };
        var helperBefore = overlapped with { Models = [overlapped.Models!.Single(), new("claude-haiku-5-5", 15, 200, 4_000, 80, 0.015m)] };
        var split = ReviewReviewerSessions.ThisCall(withHelper, helperBefore, streamedInput: 384_354);
        split.Models.ShouldNotBeNull().ShouldBe([
            new(Opus, 4, 612, 382_612, 1_738, 0.134535m), new("claude-haiku-5-5", 5, 100, 1_000, 20, 0.005m)]);
        split.CostUsd.ShouldBe(0.139535m);

        // A call whose modelUsage is its own (no more than its usage) is left as it is.
        var own = answer with { Models = [new(Opus, 4, 612, 382_612, 1_738, 0.13m)], CostUsd = 0.13m };
        ReviewReviewerSessions.ThisCall(own, null, streamedInput: 384_354).ShouldBeSameAs(own);
        ReviewReviewerSessions.ThisCall(own, overlapped, streamedInput: 384_354).ShouldBeSameAs(own);
    }

    [Test]
    public void C2522_a_resume_that_finds_no_conversation_keeps_that_public_reason()
    {
        var stdout = "{\"type\":\"result\",\"subtype\":\"error_during_execution\",\"is_error\":true,\"total_cost_usd\":0}";
        var failure = Should.Throw<ClaudeCliException>(() => ClaudeCliProcess.Parse(1, stdout, $"No conversation found with session ID: {SessionId}\n"));
        failure.Message.ShouldContain(ReviewReviewerSessions.NoConversationDiagnostic);
        failure.Message.ShouldNotContain(SessionId, Case.Sensitive, "the session id stays out of the public reason");
        ReviewReviewerSessions.IsNoConversation(failure.Message).ShouldBeTrue();
        ReviewReviewerSessions.IsNoConversation("claude -p reported an error (exit 1): CLI backend overloaded").ShouldBeFalse();
        ReviewReviewerSessions.IsNoConversation(null).ShouldBeFalse();
    }

    [Test]
    public void C2522_a_shared_session_moves_the_cli_config_directory_only_when_the_default_cannot_be_written()
    {
        var root = Path.Combine(Path.GetTempPath(), "review-root");
        var home = Path.Combine(Path.GetTempPath(), "review-home");
        var claude = Path.Combine(home, ".claude");
        var credentials = Path.Combine(claude, ".credentials.json");
        string? Unset(string name) => null;
        string? Set(string name) => name == ReviewReviewerSessions.ConfigDirectoryVariable ? "/srv/claude" : null;
        var configured = Path.Combine(Path.GetTempPath(), "claude-sessions");

        // A read-only home with no CLAUDE_CONFIG_DIR and no sign-in file: the private folder under the work root.
        ReviewReviewerSessions.ConfigDirectory(null, root, home, Unset, _ => false, _ => false).ShouldBe(Path.Combine(root, "claude-config"));
        ReviewReviewerSessions.ConfigDirectory("  ", root, home, Unset, _ => false, _ => false).ShouldBe(Path.Combine(root, "claude-config"));
        // The setting always wins.
        ReviewReviewerSessions.ConfigDirectory($" {configured} ", root, home, Set, _ => true, _ => true).ShouldBe(configured);
        // A writable default, the server's own CLAUDE_CONFIG_DIR, or a sign-in a moved directory would lose: the CLI keeps its own.
        ReviewReviewerSessions.ConfigDirectory(null, root, home, Unset, _ => true, _ => false).ShouldBeNull();
        ReviewReviewerSessions.ConfigDirectory(null, root, home, Set, _ => false, _ => false).ShouldBeNull();
        ReviewReviewerSessions.ConfigDirectory(null, root, home, Unset, _ => false, file => file == credentials).ShouldBeNull();
        ReviewReviewerSessions.ConfigDirectory(null, root, "", Unset, _ => false, _ => false).ShouldBeNull();
    }

    [Test]
    [Arguments("shared")]
    [Arguments("fork")]
    public void C2530_startup_warns_about_the_private_config_directory(string session)
    {
        var root = Path.Combine(Path.GetTempPath(), "review-root");
        var home = Path.Combine(Path.GetTempPath(), "review-home");
        string? Unset(string name) => null;

        ReviewReviewerSessions.ConfigDirectory(" ", root, home, Unset, _ => false, _ => false)
            .ShouldBe(Path.Combine(root, "claude-config"));
        var warning = ReviewReviewerSessions.StartupWarning(session, " ", home, Unset, _ => false, _ => false).ShouldNotBeNull();
        warning.ShouldContain($"{Path.Combine(home, ".claude")} cannot be written");
        warning.ShouldContain("private claude-config folder");
        warning.ShouldContain("work root");
        warning.ShouldContain("settings.json is not copied");
        warning.ShouldContain("Set Review:Reviewers:SessionConfigDirectory or CLAUDE_CONFIG_DIR to a writable folder");
        warning.ShouldNotContain("cannot resume");
    }

    /// <summary>
    /// GitHub #292 (ask 4): startup warns that follow-ups cannot resume when an unwritable directory is pinned
    /// by configuration, the environment or a sign-in. The automatic private fallback has its own notice.
    /// </summary>
    [Test]
    public void GH292_startup_warns_when_shared_sessions_cannot_be_kept()
    {
        var home = Path.Combine(Path.GetTempPath(), "review-home");
        var claude = Path.Combine(home, ".claude");
        var credentials = Path.Combine(claude, ".credentials.json");
        string? Unset(string name) => null;
        string? Set(string name) => name == ReviewReviewerSessions.ConfigDirectoryVariable ? " /srv/claude " : null;
        const string Shared = ReviewReviewerSettings.SessionShared;

        ReviewReviewerSessions.StartupWarning(Shared, " /srv/sessions ", home, Unset, _ => false, _ => false).ShouldBe(
            "Review:Reviewers:Session is shared, but SessionConfigDirectory '/srv/sessions' cannot be written, so follow-up reviewer groups "
            + "cannot resume the shared session and each runs on its own.");
        ReviewReviewerSessions.StartupWarning(Shared, null, home, Set, dir => dir != "/srv/claude", _ => false).ShouldBe(
            "Review:Reviewers:Session is shared, but CLAUDE_CONFIG_DIR '/srv/claude' cannot be written, so follow-up reviewer groups cannot "
            + "resume the shared session and each runs on its own; set Review:Reviewers:SessionConfigDirectory to a writable folder.");
        ReviewReviewerSessions.StartupWarning(Shared, null, home, Unset, _ => false, file => file == credentials).ShouldNotBeNull()
            .ShouldContain($"{claude} cannot be written and holds a Claude Code sign-in (.credentials.json)");

        // Quiet when sessions are per-group, the selected directory is writable or there is no home to probe.
        ReviewReviewerSessions.StartupWarning(null, " /srv/sessions ", home, Set, _ => false, _ => true).ShouldBeNull();
        ReviewReviewerSessions.StartupWarning(ReviewReviewerSettings.SessionPerGroup, null, home, Unset, _ => false, _ => true).ShouldBeNull();
        ReviewReviewerSessions.StartupWarning(" Shared ", "/srv/sessions", home, Unset, _ => true, _ => true).ShouldBeNull();
        ReviewReviewerSessions.StartupWarning(Shared, null, home, Set, _ => true, _ => true).ShouldBeNull();
        ReviewReviewerSessions.StartupWarning(Shared, null, home, Unset, _ => true, _ => true).ShouldBeNull();
        ReviewReviewerSessions.StartupWarning(ReviewReviewerSettings.SessionPerGroup, null, home, Unset, _ => false, _ => false).ShouldBeNull();
        ReviewReviewerSessions.StartupWarning(Shared, null, "", Unset, _ => false, _ => true).ShouldBeNull();
    }

    [Test]
    public async Task C2522_shared_session_calls_run_with_the_session_config_directory_and_other_calls_without_it()
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-review-cli-tests", Guid.NewGuid().ToString("N"));
        var config = Path.Combine(root, "sessions-config");
        var cli = new SessionCli();
        using var runner = new CliReviewAgentRunner(cli, new NoCheckout(), Options.Create(new ReviewAgentSettings { Cli = { CostBasis = "actual" } }),
            TimeProvider.System, NullLogger<CliReviewAgentRunner>.Instance, root,
            reviewers: Options.Create(new ReviewReviewerSettings { PrefixWarmup = "off", SessionConfigDirectory = config }));
        try
        {
            await RunToEndAsync(runner, Group("correctness", "SEED-0001") with { Session = new ReviewAgentSession(SessionId, Resume: false) });
            await RunToEndAsync(runner, Group("seed-0002", "SEED-0002") with { Session = new ReviewAgentSession(SessionId, Resume: true) });
            await RunToEndAsync(runner, Group("seed-0004", "SEED-0004"));

            var (start, followUp, alone) = (cli.Calls[0].Request, cli.Calls[1].Request, cli.Calls[2].Request);
            start.LaunchEnvironment.ShouldNotBeNull()[ReviewReviewerSessions.ConfigDirectoryVariable].ShouldBe(config);
            followUp.LaunchEnvironment.ShouldNotBeNull()[ReviewReviewerSessions.ConfigDirectoryVariable]
                .ShouldBe(config, "the follow-up resumes from the store the first call kept its session in");
            Directory.Exists(config).ShouldBeTrue("the directory is made before the CLI starts");
            (alone.LaunchEnvironment?.ContainsKey(ReviewReviewerSessions.ConfigDirectoryVariable) ?? false)
                .ShouldBeFalse("a one-shot call keeps the CLI's own config directory");
        }
        finally
        {
            await runner.DisposeAsync();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// GitHub #342: <c>fork</c> chains the same groups as <c>shared</c>, but every one forks the chain's base session instead of following the
    /// group before it, so none waits on another. The base id is a UUID fixed by run, iteration and chain, the same for every group.
    /// </summary>
    [Test]
    public void C342_a_fork_session_links_every_chained_group_to_its_chains_base_and_none_to_another_group()
    {
        ReviewGroup[] groups = [G("security", bypass: true), G("seed-0004", own: true), G("correctness"), G("style"), G("alone", shadow: true)];
        var plan = ReviewReviewerSessions.For(groups, " Fork ", freshOwn: false, _ => "claude-code opus");
        // A shadow replica keeps its own call.
        plan.Links.Keys.Order(StringComparer.Ordinal).ShouldBe(["correctness", "security", "seed-0004", "style"]);
        plan.Links.Values.ShouldAllBe(link => link.Fork && link.After == null && link.Chain == "claude-code opus");
        ReviewReviewerSessions.For(groups, "fork", freshOwn: true, _ => "claude-code opus").Links.ContainsKey("seed-0004")
            .ShouldBeFalse("FreshSessionForOwn keeps an own group out of the fork chain as well");

        ReviewReviewerSettings.ParseSession(" FORK ").ShouldBe(ReviewReviewerSettings.SessionFork);
        ReviewReviewerSettings.SharesSession("fork").ShouldBeTrue();
        ReviewReviewerSettings.SharesSession("per-group").ShouldBeFalse();
        ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings { Session = "fork" }, new ReviewAgentSettings()).ShouldBeEmpty();
        ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings { ForkMaxBaseAgeSeconds = -1 }, new ReviewAgentSettings())
            .ShouldBe(["Review:Reviewers:ForkMaxBaseAgeSeconds must not be negative."]);

        var id = ReviewReviewerSessions.BaseId(RunId, 1, "claude-code opus");
        Guid.TryParse(id, out _).ShouldBeTrue(id);
        id[14].ShouldBe('5', "a name-based UUID");
        ReviewReviewerSessions.BaseId(RunId, 1, "claude-code opus").ShouldBe(id, "every group and every pass finds the same base");
        ReviewReviewerSessions.BaseId(RunId, 2, "claude-code opus").ShouldNotBe(id, "a new iteration forks a new base");
        ReviewReviewerSessions.BaseId(RunId, 1, "claude-code haiku").ShouldNotBe(id, "each chain has its own base");
    }

    [Test]
    public void C342_a_fork_call_resumes_the_base_in_a_session_of_its_own()
    {
        var request = new ClaudeCliRequest("prompt", "opus", [], Path.GetTempPath(), TimeSpan.FromMinutes(1)) { SessionId = SessionId };
        string.Join(' ', ClaudeCliProcess.Arguments(request with { ResumeSession = true, ForkSession = true }))
            .ShouldContain($"--resume {SessionId} --fork-session --strict-mcp-config");
        ClaudeCliProcess.Arguments(request with { ResumeSession = true }).ShouldNotContain("--fork-session");
        ClaudeCliProcess.Arguments(request with { ForkSession = true }).ShouldNotContain("--fork-session", "only a resumed session forks");
    }

    [Test]
    public void C342_the_collate_line_reports_each_chains_base_write_each_forks_cache_use_and_the_fallbacks()
    {
        var chain = new Antiphon.Server.Application.Review.Execution.ReviewForkChain(SessionId, 280_000, 1.75m,
        [
            new("correctness", 280_000, 600, 400, RewrotePack: false),
            new("style", 1_200, 279_500, 300, RewrotePack: true),
        ]);
        ReviewReviewerSessions.DescribeForks([chain], 1).ShouldBe("Fork sessions: base 6f3c2a10 wrote 280,000 cache tokens ($1.75); "
            + "correctness read 280,000, wrote 600, 400 uncached, style read 1,200, wrote 279,500, 300 uncached (wrote the pack again: a cache miss); "
            + "1 group ran on its own instead (one-shot)");
        ReviewReviewerSessions.DescribeForks(null, 2).ShouldBe("Fork sessions: 2 groups ran on their own instead (one-shot)");
        ReviewReviewerSessions.DescribeForks([], 0).ShouldBeNull();
    }

    /// <summary>
    /// GitHub #342: three groups forking one chain. The first to arrive runs the base call (the shared prefix as system text, a one-word
    /// request on stdin) while the others wait; then all three forks run at once, each resuming the base with <c>--fork-session</c>, the
    /// same system text, tools and model, and only its own part. Each records only its own usage; the base's rides on one of them, for the
    /// fan-out to charge. A base older than <c>ForkMaxBaseAgeSeconds</c> gets one throwaway refresh fork first.
    /// </summary>
    [Test]
    public async Task C342_forks_wait_for_one_base_call_then_run_together_with_their_own_parts_and_their_own_usage()
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-review-cli-tests", Guid.NewGuid().ToString("N"));
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-18T12:00:00Z"));
        var cli = new ForkCli(forks: 3);
        var baseId = ReviewReviewerSessions.BaseId(RunId, 1, "claude-code opus");
        try
        {
            await using var runner = new CliReviewAgentRunner(cli, new NoCheckout(),
                Options.Create(new ReviewAgentSettings { Cli = { CostBasis = "actual", MaxParallel = 4 } }), clock,
                NullLogger<CliReviewAgentRunner>.Instance, root,
                reviewers: Options.Create(new ReviewReviewerSettings { SessionConfigDirectory = Path.Combine(root, "config"), ForkMaxBaseAgeSeconds = 240 }));
            ReviewAgentRequest Fork(string group, string check) =>
                Group(group, check) with { Session = new ReviewAgentSession(baseId, Resume: true) { Fork = true } };

            var usages = await Task.WhenAll(
                RunToEndAsync(runner, Fork("correctness", "SEED-0001")),
                RunToEndAsync(runner, Fork("style", "SEED-0002")),
                RunToEndAsync(runner, Fork("security", "SEED-0003")));

            cli.Events.Take(2).ShouldBe(["base-start", "base-end"], "no fork starts before the base call's cache write is complete");
            cli.Events.Count(e => e == "base-start").ShouldBe(1, "one base call per chain");
            var baseCall = cli.Calls.Single(c => !c.Request.ResumeSession);
            (baseCall.Request.SessionId, baseCall.Request.Prompt).ShouldBe((baseId, ReviewReviewerSessions.ForkBasePrompt));
            var forks = cli.Calls.Where(c => c.Request.ResumeSession).ToList();
            forks.Count.ShouldBe(3, "the forks met at once: they ran together, not one after another");
            foreach (var fork in forks)
            {
                (fork.Request.SessionId, fork.Request.ForkSession).ShouldBe((baseId, true));
                fork.Appended.ShouldNotBeNull().ShouldBe(baseCall.Appended, "the base's system text exactly, or the cache prefix breaks");
                (fork.Request.Model, fork.Request.Tools).ShouldBe((baseCall.Request.Model, baseCall.Request.Tools));
                fork.Request.Prompt.ShouldStartWith(ReviewReviewerSessions.ForkPreface + "## Checks\n### SEED-000");
                fork.Request.Prompt.ShouldNotContain("shared diff line", Case.Sensitive, "the pack is the base's");
            }
            baseCall.Appended.ShouldNotBeNull().ShouldContain("shared diff line 199");

            usages.ShouldAllBe(u => u.CostUsd == 0.20m && u.CacheReadTokens == 280_000 && u.CacheWriteTokens == 600);
            var charged = usages.Where(u => u.ForkBase != null).ShouldHaveSingleItem().ForkBase.ShouldNotBeNull();
            (charged.CostUsd, charged.CacheWriteTokens, charged.OutputTokens).ShouldBe((1.75m, (long?)280_000, 5L));

            // Five minutes on, the base is past ForkMaxBaseAgeSeconds: one cheap throwaway fork reads it back into the cache first.
            clock.Advance(TimeSpan.FromMinutes(5));
            cli.Reset(forks: 1);
            var late = await RunToEndAsync(runner, Fork("style", "SEED-0002"));
            cli.Calls.Select(c => (c.Request.ResumeSession, c.Request.ForkSession)).ShouldBe([(true, true), (true, true)]);
            cli.Calls[0].Request.Prompt.ShouldBe(ReviewReviewerSessions.ForkBaseRefreshPrompt);
            late.ForkBase.ShouldNotBeNull().CostUsd.ShouldBe(0.01m, "the refresh is the chain's, charged on the fan-out");
            late.CostUsd.ShouldBe(0.20m);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<ReviewAgentUsage> RunToEndAsync(CliReviewAgentRunner runner, ReviewAgentRequest request)
    {
        var started = await runner.RunAsync(request, CancellationToken.None);
        await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
        var done = await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None);
        done.Status.ShouldBe(ReviewAgentStatus.Completed, $"{request.GroupKey}-status");
        return done.Usage.ShouldNotBeNull($"{request.GroupKey}-usage");
    }

    /// <summary>One reviewer group: the shared pack prefix, then the group's own checks (the pack spans say where they start).</summary>
    private static ReviewAgentRequest Group(string group, string check)
    {
        var checks = $"## Checks\n### {check}\nLook for {group} problems in the diff.\n";
        return new ReviewAgentRequest(RunId, 1, 1, group, SharedPack + checks, $"{group}-pack-hash", [check], "acme/widgets", 7, new string('c', 40), 1,
            Tier: "deep", PackSpans: [new("diff", 0, SharedPack.Length), new("checks", SharedPack.Length, checks.Length)]);
    }

    /// <summary>A CLI whose calls each make one model call of 3,000 input tokens, and whose result reports the session's totals so far.</summary>
    private sealed class SessionCli : IClaudeCli
    {
        public List<(ClaudeCliRequest Request, string? Appended)> Calls { get; } = [];

        public async Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct)
        {
            var appended = request.AppendSystemPromptFile is { } file ? await File.ReadAllTextAsync(file, ct) : null;
            int index;
            lock (Calls)
            {
                index = Calls.Count;
                Calls.Add((request, appended));
            }

            await request.CaptureEventLineAsync!("""{"type":"system","subtype":"init"}""");
            await request.CaptureEventLineAsync("{\"type\":\"assistant\",\"message\":{\"id\":\"m" + index + "\",\"model\":\"claude-opus-5-5\",\"usage\":{\"input_tokens\":3000,\"cache_read_input_tokens\":0,\"cache_creation_input_tokens\":0,\"output_tokens\":300}}}");
            var calls = index + 1;
            return new ClaudeCliResult(Findings, "claude-opus-5-5", 3_000L * calls, 300L * calls, 0.20m * calls);
        }
    }

    /// <summary>Claude reports this call's usage alongside the session's running modelUsage and cost.</summary>
    private sealed class CumulativeModelsCli : IClaudeCli
    {
        public List<(string? Id, bool Resume)> Calls { get; } = [];

        public async Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct)
        {
            const string model = "claude-opus-5-5";
            var index = Calls.Count;
            Calls.Add((request.SessionId, request.ResumeSession));
            var (fresh, output, read, write, inputTokens, outputTokens, cacheReadInputTokens, cacheCreationInputTokens, costUSD) = index switch
            {
                0 => (10, 700, 8_900_000, 380_000, 10, 700, 8_900_000, 380_000, 4.10m),
                1 => (6, 800, 30_646, 2_612, 16, 1_500, 8_930_646, 382_612, 4.33m),
                2 => (4, 612, 382_612, 1_738, 20, 2_112, 9_313_258, 384_350, 4.43m),
                _ => throw new InvalidOperationException("Unexpected reviewer call"),
            };
            var usage = new { input_tokens = fresh, output_tokens = output, cache_read_input_tokens = read, cache_creation_input_tokens = write };
            await request.CaptureEventLineAsync!(JsonSerializer.Serialize(new { type = "assistant", message = new { id = $"m{index}", model, usage } }));
            var line = JsonSerializer.Serialize(new
            {
                type = "result", subtype = "success", is_error = false, result = Findings, usage, total_cost_usd = costUSD,
                modelUsage = new Dictionary<string, object>
                {
                    [model] = new { inputTokens, outputTokens, cacheReadInputTokens, cacheCreationInputTokens, costUSD },
                },
            });
            await request.CaptureEventLineAsync(line);
            return ClaudeCliProcess.Parse(0, line, "");
        }
    }

    /// <summary>
    /// GitHub #342: a CLI for fork sessions. A base call (a new session) writes the 280,000-token pack to the cache; a refresh fork reads it
    /// for a cent; a group's fork reads it and reports only its own usage. The group forks of a round wait until all of them have started.
    /// </summary>
    private sealed class ForkCli(int forks) : IClaudeCli
    {
        private TaskCompletionSource _met = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _waiting = forks;

        public List<(ClaudeCliRequest Request, string? Appended)> Calls { get; } = [];
        public List<string> Events { get; } = [];

        public void Reset(int forks)
        {
            lock (Calls)
            {
                Calls.Clear();
                Events.Clear();
                (_met, _waiting) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), forks);
            }
        }

        public async Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct)
        {
            const string model = "claude-opus-5-5";
            var appended = request.AppendSystemPromptFile is { } file ? await File.ReadAllTextAsync(file, ct) : null;
            lock (Calls)
                Calls.Add((request, appended));
            if (!request.ResumeSession)
            {
                lock (Calls)
                    Events.Add("base-start");
                await Task.Delay(100, ct);
                lock (Calls)
                    Events.Add("base-end");
                return new ClaudeCliResult("ready", model, 280_010, 5, 1.75m) { Models = [new(model, 10, 5, 0, 280_000, 1.75m)] };
            }

            if (request.Prompt == ReviewReviewerSessions.ForkBaseRefreshPrompt)
                return new ClaudeCliResult("ready", model, 280_020, 5, 0.01m) { Models = [new(model, 20, 5, 280_000, 0, 0.01m)] };

            lock (Calls)
            {
                Events.Add("fork-start");
                if (--_waiting == 0)
                    _met.TrySetResult();
            }
            await _met.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            var usage = new { input_tokens = 400, cache_read_input_tokens = 280_000, cache_creation_input_tokens = 600, output_tokens = 300 };
            await request.CaptureEventLineAsync!(JsonSerializer.Serialize(new { type = "assistant", message = new { id = "f", model, usage } }));
            return new ClaudeCliResult(Findings, model, 281_000, 300, 0.20m) { Models = [new(model, 400, 300, 280_000, 600, 0.20m)] };
        }
    }

    private sealed class NoCheckout : IReviewCheckout
    {
        public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct) =>
            throw new InvalidOperationException("no repo row, no checkout");

        public Task RemoveAsync(string repoPath, string directory, CancellationToken ct) => Task.CompletedTask;
    }
}
