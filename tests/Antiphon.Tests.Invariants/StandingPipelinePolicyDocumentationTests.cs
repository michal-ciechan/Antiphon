using System.Text.RegularExpressions;
using Shouldly;
using TUnit.Core;
using Antiphon.Tests.Infrastructure;

namespace Antiphon.Tests.Invariants;

[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class StandingPipelinePolicyDocumentationTests
{
    private static readonly string[] Phrases =
    [
        "never more tasks in one stage than its cap",
        "depth cap",
        "up to four",
        "at most six",
        "effective-settings route",
        "server2",
        "--runner server2",
        "absolutely requires",
        "use the lower effective stage cap",
        "CARD-0881",
        "/api/agent-tasks/pipeline?projectId=",
        "--ignore-concurrency-limit",
        "axis",
    ];

    /// <summary>
    /// CARD-1332: the delivered bundle states the compact rules and points at the owner section;
    /// AGENTS, the owner and the skill keep the complete policy phrases above. The relocated
    /// detail itself is pinned by OrchestratorBundleOwnershipTests.
    /// </summary>
    private static readonly string[] BundlePhrases =
    [
        "effective-settings route",
        "CARD-0881",
        "/api/agent-tasks/pipeline?projectId=",
        "docs/orchestration-loop.md#standing-pipeline-policy",
        "never exceed the lower effective cap",
        "each in its own --worktree",
        "Host budget writes need an operator request",
        "depth cap",
        "--ignore-concurrency-limit",
        "axis",
    ];

    private static string Collapse(string text) => Regex.Replace(text, @"\s+", " ");

    private static string ReadRepoFile(params string[] relative) =>
        File.ReadAllText(Path.Combine(DockerStackDocuments.RepoRoot, Path.Combine(relative)));

    private static string PolicyCopy(string relative)
    {
        var text = ReadRepoFile(relative);
        if (relative == "AGENTS.md")
            return text.Split('\n').Single(line => line.StartsWith("- An orchestrator working a board"));

        var (start, end) = relative switch
        {
            "docs/orchestration-loop.md" => ("### Standing pipeline policy", "### Post-land miss retrospective"),
            "server/Bundles/orchestrator.md" => ("When you are working a board through its pipeline", "Model-tier names are"),
            ".claude/skills/antiphon-orchestrator/SKILL.md" => ("The owner is `docs/orchestration-loop.md` §1", "## 1. Dispatch the next stage"),
            _ => throw new ArgumentOutOfRangeException(nameof(relative)),
        };
        var from = text.IndexOf(start, StringComparison.Ordinal);
        var to = text.IndexOf(end, from + start.Length, StringComparison.Ordinal);
        return text[from..to];
    }

    [Test]
    [Arguments("AGENTS.md")]
    [Arguments("docs/orchestration-loop.md")]
    [Arguments("server/Bundles/orchestrator.md")]
    [Arguments(".claude/skills/antiphon-orchestrator/SKILL.md")]
    public void the_policy_phrases_are_pinned_in_every_copy(string relative)
    {
        var text = Collapse(PolicyCopy(relative));
        var expected = relative == "server/Bundles/orchestrator.md" ? BundlePhrases : Phrases;
        foreach (var phrase in expected)
            text.ShouldContain(phrase, Case.Insensitive, relative);
        foreach (var stale in new[] { "three-route", "GET /api/session-runners", "GET /api/runner-defaults" })
            text.ShouldNotContain(stale, Case.Insensitive, relative);
    }

    [Test]
    public void the_effective_settings_route_is_documented()
    {
        foreach (var relative in new[] { "docs/ops-http.md", "docs/antiphon-api.md" })
        {
            var text = ReadRepoFile(relative);
            foreach (var phrase in new[]
            {
                "/api/agent-tasks/pipeline?projectId=",
                "runnerDefaults",
                "runners",
                "remaining",
                "CARD-0881",
            })
                text.ShouldContain(phrase, Case.Sensitive, relative);
        }

        ReadRepoFile("AGENTS.md").ShouldContain("Use its limits");
    }

    [Test]
    public void the_doc_owns_the_section_and_the_old_wip_reading_is_gone()
    {
        var loop = ReadRepoFile("docs", "orchestration-loop.md");
        var collapsed = Collapse(loop);
        collapsed.ShouldContain("### Standing pipeline policy", Case.Insensitive);
        collapsed.ShouldContain("CARD-0533", Case.Insensitive);
        loop.ShouldNotContain("TestDesign together) is 1");
        loop.ShouldContain("PUT /api/hosts/server2/budget");
        loop.ShouldContain("\"maxInFlight\": <n>, \"reason\": \"<why>\"");
        loop.ShouldNotContain("GET/PUT /api/hosts/server2/budget");
    }

    [Test]
    public void the_bundle_no_longer_states_the_old_override_rule()
    {
        var bundle = ReadRepoFile("server", "Bundles", "orchestrator.md");
        bundle.ShouldNotContain("only when the user asked for parallel work this turn");
        Collapse(bundle).ShouldContain("same source area", Case.Insensitive);
    }

    [Test]
    public void the_agents_index_points_at_the_owner()
    {
        Collapse(ReadRepoFile("AGENTS.md")).ShouldContain("§1 (CARD-0533)", Case.Insensitive);
    }

    [Test]
    public void operational_autonomy_owner_pins_authority_checks_and_human_only_steps()
    {
        const string policySentence = "An orchestrator MAY restart or upgrade the AppHost, restart session runners, and run docker-based server2 rollouts without asking a human.";
        var document = ReadRepoFile("docs", "orchestration-loop.md");
        var start = document.IndexOf("## Orchestrator operational autonomy (restart, rollout)", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        var end = document.IndexOf("\n---", start, StringComparison.Ordinal);
        end.ShouldBeGreaterThan(start);
        var loop = Collapse(document[start..end]);
        loop.ShouldContain(policySentence);
        foreach (var sentence in new[]
        {
            "For a desktop runner restart, use `scripts/antiphon restart-session-runner`; use `--hard` only for a planned supervisor refresh under the AppHost runbook.",
            "`--kill-sessions`, and any other restart, rollout or retire path that stops live sessions, may end only a session that is clearly stale (older than 24 hours and idle, with no Working turn, no live Blocked question awaiting an answer inside that window, and no unpublished work: published, or nothing to publish), while a session younger than 24 hours, one with unpublished or dirty work, or one that is mid-turn, still needs the operator, `-AllowWorktree` stays forbidden, and the stops `RecycleUnpublishedWork`, `RecycleWorktreeDirty` and `RecycleGitAuditUnknown` are unchanged.",
            "Before an AppHost or desktop runner restart, ensure `logs/apphost.restart.lock` and `logs/apphost.launch.lock` are clear; AppHost exit 3 refuses the restart, so inspect ownership and both locks before retrying.",
            // CARD-2436 D-8: the leftover grant follows the pinned stale sentence; the stale sentence above stays byte-for-byte.
            "An orchestrator may pass `--expendable-leftovers` on `drain-temp` when every remaining session on that runner is at least one day old, and it may not pass `--allow-younger` or `--accept-listed-loss`.",
        })
        {
            loop.ShouldContain(sentence);
            var withoutSentence = loop.Replace(sentence, "", StringComparison.Ordinal);
            Should.Throw<ShouldAssertException>(() => withoutSentence.ShouldContain(sentence));
        }
        foreach (var phrase in new[]
        {
            "git pull --rebase", "queued lands have finished", "no worktree is half-reset",
            "GET /api/version", "/health", "child journal", "-AllowWorktree",
            "never pull while a land runs", "user's untracked files",
            "cold first Seed", "scripts/antiphon deploy-server2 --rolling", "deploy-temp", "drain-old", "redeploy-old", "drain-temp",
            "Still requires a human", "Reset", "Prune", "retire-temp",
            "donor tars", "killing a session younger than 24 hours, one that is mid-turn, or one holding unpublished or dirty work, and killing alwaysOn agents", "budgets, routing pins, or settings",
            "spend beyond a sanctioned canary", "secrets", "standing server2 runner container outside",
        })
            loop.ShouldContain(phrase, Case.Insensitive);

        // Remove the authorization sentence in a scratch copy: the same pin must go red.
        var scratch = loop.Replace(policySentence, "", StringComparison.Ordinal);
        Should.Throw<ShouldAssertException>(() => scratch.ShouldContain(policySentence));
        loop.ShouldContain(policySentence); // The original copy was never changed.
    }

    [Test]
    public void operational_autonomy_pointers_reach_the_owner()
    {
        const string anchor = "orchestration-loop.md#orchestrator-operational-autonomy-restart-rollout";
        foreach (var path in new[]
        {
            "AGENTS.md", "server/Bundles/orchestrator.md",
            ".claude/skills/antiphon-orchestrator/SKILL.md",
            "docs/apphost-runbook.md", "docs/bootstrap.md",
        })
            ReadRepoFile(path).ShouldContain(anchor);
        ReadRepoFile("AGENTS.md").ShouldContain("docs/docker-stack.md#staged-server2-rolling-rollout-card-0934");
    }

    [Test]
    public void operational_autonomy_short_copies_pin_the_runner_restart_boundary()
    {
        const string shortSentence = "For a desktop runner restart use `scripts/antiphon restart-session-runner` (`--hard` only for a planned supervisor refresh; `--kill-sessions` ends only a session older than 24 hours that is idle (no Working turn, no live Blocked question awaiting an answer in that window, and no unpublished work); a younger, dirty, or mid-turn session still needs the operator); check `logs/apphost.restart.lock` and `logs/apphost.launch.lock` first, and inspect AppHost exit 3 before retrying.";
        foreach (var relative in new[] { "AGENTS.md", ".claude/skills/antiphon-orchestrator/SKILL.md" })
        {
            var text = Collapse(ReadRepoFile(relative));
            text.ShouldContain(shortSentence);
            var scratch = text.Replace(shortSentence, "", StringComparison.Ordinal);
            Should.Throw<ShouldAssertException>(() => scratch.ShouldContain(shortSentence));
        }
    }

    /// <summary>
    /// CARD-1469 rule 6, repaired after Review 6bebf489 F1. A Reply to a complete report that is Blocked
    /// only by runner sync reopens the task as a new model turn, and a token-only answer then replaces the
    /// retained report with an empty result (Debug fc28850a). The owner states the distinction, every
    /// pointer repeats the prohibition, and no copy carries the old "accepted, stop" Reply instruction.
    /// </summary>
    [Test]
    public void standing_rule_six_never_replies_to_a_sync_blocked_complete_report()
    {
        var document = ReadRepoFile("docs", "orchestration-loop.md");
        var start = document.IndexOf("### Standing operating rules", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0, "c1469-rule-6-owner-heading");
        var end = document.IndexOf("### Post-land miss retrospective", start, StringComparison.Ordinal);
        end.ShouldBeGreaterThan(start, "c1469-rule-6-owner-end");
        var owner = Collapse(document[start..end]);
        foreach (var phrase in new[]
        {
            "6. **Do not Reply to a complete report that is Blocked only by runner sync.**",
            "`runner_sync_lease_busy`",
            "use the pushed branch",
            "settlement sync sweep clears the block",
            "reopens the task as a new model turn",
            "replaces the retained report with an empty result",
            "docs/investigations/2026-10-22-report-contract-and-first-prompt-noise.md",
            "CARD-1472",
            "genuinely missing",
            "ask for the full report",
            "never just \"stop\"",
        })
            owner.ShouldContain(phrase, Case.Sensitive, "c1469-rule-6-owner");

        const string prohibition = "never Reply to a complete report Blocked only by runner sync";
        foreach (var relative in new[]
        {
            "docs/orchestration-loop.md",
            "AGENTS.md",
            "server/Bundles/orchestrator.md",
            ".claude/skills/antiphon-orchestrator/SKILL.md",
            ".claude/skills/antiphon-delegate/SKILL.md",
            "docs/superpowers/plans/2026-10-22-card-1469-standing-operating-rules-plan.md",
        })
        {
            var text = Collapse(ReadRepoFile(relative));
            foreach (var stale in new[]
            {
                "Stop now and do not take another turn",
                "Accepted. The report is final",
                "Settle a blocked task with a complete report",
                "complete-report reply",
            })
                text.ShouldNotContain(stale, Case.Insensitive, $"c1469-rule-6-stale:{relative}");
            if (relative == "docs/orchestration-loop.md" || relative.EndsWith("-plan.md", StringComparison.Ordinal))
                continue;
            text.ShouldContain("docs/orchestration-loop.md#standing-operating-rules", Case.Sensitive, $"c1469-rule-6-pointer:{relative}");
            text.ShouldContain(prohibition, Case.Sensitive, $"c1469-rule-6-prohibition:{relative}");
            text.ShouldContain("full report", Case.Sensitive, $"c1469-rule-6-full-report:{relative}");
        }
    }
}
