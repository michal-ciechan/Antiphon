using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data.Seeding;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0058 slice 1 — the bundle catalog and the composer.
///
/// <para>Everything here is pure: the catalog is embedded in the server assembly and the composer
/// takes no services, so these tests exercise the real thing with no database, no clock and no pty.
/// The two constants that FORWARD to the catalog (<c>CheckInterpretation.Contract</c>,
/// <c>DelegationReportFormatter.OrchestratorContract</c>) are pinned here as forwards; that the
/// check interpreter's own suite still passes UNMODIFIED against the moved text is the proof the
/// move was faithful, and it must stay that way.</para>
/// </summary>
[Category("Unit")]
public class InstructionBundleTests
{
    [Test]
    public void C1015_Composed_workers_keep_generated_evidence_untracked()
    {
        foreach (var role in new[] { AgentTaskRole.Code, AgentTaskRole.Review, AgentTaskRole.Debug, AgentTaskRole.Docs })
        {
            var text = InstructionBundleComposer.Compose(InstructionBundles.ForDelegate(AgentTaskKind.Worker, role)).Text;
            text.ShouldContain("Generated evidence stays gitignored", customMessage: "c1015-common-ignored");
            text.ShouldContain("1048576 bytes", customMessage: "c1015-common-cap");
            text.ShouldContain("individual report paths", customMessage: "c1015-common-individual");
            text.ShouldContain("outside checkpoint directories", customMessage: "c1015-common-directory");
        }
    }

    [Test]
    public void C1015_Code_keeps_range_guard_and_exact_source()
    {
        var stage = InstructionBundles.TextOf(InstructionBundles.StageCode);
        var composed = InstructionBundleComposer.Compose(InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Code)).Text;
        foreach (var text in new[] { stage, composed })
        {
            text.ShouldContain("scripts/antiphon evidence-diff", customMessage: "c1015-code-range");
            text.ShouldContain("--base <full task base>", customMessage: "c1015-code-range");
            text.ShouldContain("actual tested SHA", customMessage: "c1015-code-source");
            text.ShouldContain("unedited CHECKPOINT lines", customMessage: "c1015-code-verbatim");
        }
    }

    [Test]
    public void C1015_Review_remains_read_only_and_checks_history()
    {
        var stage = InstructionBundles.TextOf(InstructionBundles.StageReview);
        var composed = InstructionBundleComposer.Compose(InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Review)).Text;
        foreach (var text in new[] { stage, composed })
        {
            text.ShouldContain("Read-only", customMessage: "c1015-review-read-only");
            text.ShouldContain("Read-only, including PCs; fix nothing.", customMessage: "c1015-review-read-only");
            text.ShouldContain("scripts/antiphon evidence-diff", customMessage: "c1015-review-range");
            text.ShouldContain("--base <candidate base>", customMessage: "c1015-review-range");
        }
    }

    [Test]
    public void C2626_review_bundle_keeps_scratch_out_of_the_tracked_review_layer()
    {
        // CARD-2626: .gitignore un-ignores .antiphon/review/ (the tracked review layer), so Review
        // scratch written there leaves the slot dirty and custody quarantines it. Both path tokens
        // must survive any rewording: where scratch goes, and the one place it must not.
        var stage = InstructionBundles.TextOf(InstructionBundles.StageReview);
        var composed = InstructionBundleComposer.Compose(InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Review)).Text;
        foreach (var text in new[] { stage, composed })
        {
            text.ShouldContain("ignored .antiphon/<name>/", customMessage: "c2626-scratch-destination");
            text.ShouldContain("never .antiphon/review/", customMessage: "c2626-tracked-layer-excluded");
        }
    }

    [Test]
    public void C1015_SourceLanding_keeps_its_external_evidence_exception()
    {
        var text = InstructionBundleComposer.Compose(InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Mutation)).Text;
        var start = text.IndexOf("SOURCELANDING MUTATION EXCEPTION:", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        var end = text.IndexOf("- COMMIT AND PUSH", start, StringComparison.Ordinal);
        end.ShouldBeGreaterThan(start);
        var exception = text[start..end];
        exception.ShouldContain("assigned external evidence root", customMessage: "c1015-source-external");
        exception.ShouldContain("never commit/push", customMessage: "c1015-source-no-commit");
    }

    [Test]
    public void C1011_composed_windows_routing_contract()
    {
        var text = C1011Collapse(InstructionBundleComposer.Compose([InstructionBundles.Orchestrator]).Text);
        text.ShouldContain("OS needs do not authorize --ignore-routing-pin.", customMessage: "os-pin");
        var omitted = System.Text.RegularExpressions.Regex.Match(text, @"Normally omit (.*?) to preserve").Groups[1].Value;
        omitted.ShouldContain("--kind", customMessage: "omit-kind");
        omitted.ShouldContain("--level", customMessage: "omit-level");
        text.ShouldContain("docs/orchestration-loop.md#windows-review-and-debug-routing", customMessage: "owner-pointer");
        C1011Read(".claude/skills/antiphon-orchestrator/SKILL.md")
            .ShouldContain("orchestration-loop.md#windows-review-and-debug-routing", customMessage: "orchestrator-skill-pointer");
        C1011Read(".claude/skills/antiphon-delegate/SKILL.md")
            .ShouldContain("orchestration-loop.md#windows-review-and-debug-routing", customMessage: "delegate-skill-pointer");
    }

    [Test]
    public void C1011_model_kind_and_tier_contract()
    {
        var text = C1011Collapse(InstructionBundleComposer.Compose([InstructionBundles.Orchestrator]).Text);
        text.ShouldContain("`--kind` selects `ClaudeCode`, `Grok`, or `Codex`", customMessage: "kind-values");
        text.ShouldContain("`--level` selects `Frontier`, `High`, `Medium`, or `Low`", customMessage: "level-values");
        text.ShouldContain("Model-tier names are **not AgentKind values**.");
        text.ShouldContain("Never pass a model-tier name as either flag.");
        text.ShouldContain("server/Application/Services/ModelLevelAliases.cs");
    }

    [Test]
    public void C1011_owner_role_wide_policy_and_fallback()
    {
        var owner = C1011Owner();
        owner.ShouldContain("Review and Debug on every platform, including Linux", customMessage: "all-platforms");
        var policy = System.Text.RegularExpressions.Regex.Match(owner, @"Policy on release: ([^.]+)").Groups[1].Value;
        policy.ShouldContain("Required", customMessage: "required-strength");
        policy.ShouldContain("Human", customMessage: "human-provenance");
        owner.ShouldContain("Human Required");
        owner.ShouldContain("Grok/High then ClaudeCode/High", customMessage: "required-pair");
        owner.ShouldContain("grok-4.7");
        owner.ShouldContain("opus");
        owner.ShouldContain("Startup failure requires explicit authorized recovery; do not retry Grok automatically.", customMessage: "startup-recovery");
        var recoveryAt = owner.IndexOf("### Explicit startup recovery", StringComparison.Ordinal);
        recoveryAt.ShouldBeGreaterThanOrEqualTo(0);
        var recovery = owner[recoveryAt..];
        recovery.ShouldContain("--platform Windows", customMessage: "recovery-platform");
        recovery.ShouldContain("--kind ClaudeCode --level High");
        recovery.ShouldContain("no --ignore-routing-pin", customMessage: "recovery-no-bypass");
    }

    [Test]
    public void C1011_qualification_gates()
    {
        var owner = C1011Owner();
        owner.ShouldContain("Actual ModernConPty requires real Review evidence; WQ-1 is excluded by the operator for CARD-1022.", customMessage: "modern-review");
        owner.ShouldContain("A fresh worktree must reach Ready. Record whether trust appeared; send no startup input without observed trust, or exactly one y if it appeared, then require cleared trust and Ready.", customMessage: "fresh-startup");
        owner.ShouldContain("Delivery requires a matching complete UserPrompt transcript.", customMessage: "whole-receipt");
        owner.ShouldContain("Settlement requires a final report and confirmed release ownership.", customMessage: "release-owner");
        owner.ShouldContain("WQ-2 and WQ-3 gate prompt landing and Debug pin activation; WQ-1 is operator-excluded.", customMessage: "preland-gate");
        owner.ShouldContain("Backend configuration must be restored and the actual restored host verified.", customMessage: "backend-restored");
        owner.ShouldContain("### Activation after qualification and independent Final/Full Review", customMessage: "final-full-review");
    }

    [Test]
    public void C1011_activation_order()
    {
        var owner = C1011Owner();
        var land = owner.IndexOf("confirmed land", StringComparison.Ordinal);
        var restart = owner.IndexOf("canonical restart and /api/version", StringComparison.Ordinal);
        var normalizedOwner = owner.Replace("`", "", StringComparison.Ordinal);
        var freshState = normalizedOwner.IndexOf(
            "Serialize affected dispatches; re-read role/card pins, /api/runner-defaults, /api/session-runners, pipeline and host occupancy.",
            StringComparison.Ordinal);
        var freshRestart = normalizedOwner.IndexOf("canonical restart and /api/version", StringComparison.Ordinal);
        var freshPin = normalizedOwner.IndexOf("pin write and readback", StringComparison.Ordinal);
        var pin = owner.IndexOf("pin write and readback", StringComparison.Ordinal);
        var refresh = owner.IndexOf("bundle stamp and idle-gated refresh", StringComparison.Ordinal);
        var debug = owner.IndexOf("WQ-4 complete receipt and release", StringComparison.Ordinal);
        land.ShouldBeGreaterThanOrEqualTo(0, "confirmed-land");
        restart.ShouldBeGreaterThanOrEqualTo(0, "canonical-restart");
        pin.ShouldBeGreaterThanOrEqualTo(0, "pin-readback");
        refresh.ShouldBeGreaterThanOrEqualTo(0, "refresh-before-canary");
        debug.ShouldBeGreaterThanOrEqualTo(0, "debug-confirmation");
        freshState.ShouldBeGreaterThanOrEqualTo(0, "fresh-state");
        restart.ShouldBeGreaterThan(land);
        pin.ShouldBeGreaterThan(restart, "canonical-before-pin");
        refresh.ShouldBeGreaterThan(pin);
        debug.ShouldBeGreaterThan(refresh);
        freshState.ShouldBeGreaterThan(freshRestart, "fresh-state-after-restart");
        freshState.ShouldBeLessThan(freshPin, "fresh-state-before-pin");
        owner.ShouldContain("Preserve unrelated Human card exceptions.", customMessage: "preserve-exceptions");
        owner.ShouldContain("Queued tasks retain their recorded selection.", customMessage: "queued-selection");
    }

    private static string C1011Read(string relative) => File.ReadAllText(Path.Combine(DelegateScriptRunner.RepoRoot, relative));
    private static string C1011Collapse(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");
    private static string C1011Owner()
    {
        var text = C1011Read("docs/orchestration-loop.md");
        const string heading = "## Windows Review and Debug routing";
        var start = text.IndexOf(heading, StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0, "owner-section");
        var end = text.IndexOf("\n## ", start + heading.Length, StringComparison.Ordinal);
        return C1011Collapse(end < 0 ? text[start..] : text[start..end]);
    }

    [Test]
    public void C807_ShippedReviewExampleParses()
    {
        var text = InstructionBundles.TextOf(InstructionBundles.StageReview);
        const string subjectPlaceholder = "<reviewed source task's full GUID: owner unless brief names --from-task>";
        const string shaPlaceholder = "<full SHA actually reviewed>";
        const string scopePlaceholder = "<Full|Interim|None>";
        foreach (var placeholder in new[] { subjectPlaceholder, shaPlaceholder, scopePlaceholder })
            text.Split(placeholder, StringSplitOptions.None).Length.ShouldBe(2, placeholder);

        var subject = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var sha = new string('A', 40);
        var parsed = ReviewEvidence.TryParse(text.Replace(subjectPlaceholder, subject.ToString("D"))
            .Replace(shaPlaceholder, sha).Replace(scopePlaceholder, "Full"));
        parsed.Found.ShouldBeTrue();
        parsed.Usable.ShouldBeTrue();
        parsed.SubjectTaskId.ShouldBe(subject);
        parsed.ReviewedSourceSha.ShouldBe(sha.ToLowerInvariant());
        parsed.Scope.ShouldBe(VerificationScope.Full);
        parsed.Warning.ShouldBeNull();
    }

    [Test]
    public void Channel_sources_do_not_instruct_universal_pdf_conversion()
    {
        ChannelPreamble.TelegramPresetTemplate.ShouldNotContain("Prefer PDF for documents");
        InstructionBundles.All["orchestrator"].Text.ShouldNotContain("Prefer PDF");
    }

    [Test]
    public void Phone_with_attachments_and_append_keeps_the_command_line_budget_guard()
    {
        var composed = InstructionBundleComposer.Compose(
            [InstructionBundles.BoardApi], "style-phone", "Keep the exact path C:\\src\\phone evidence. ");
        Should.NotThrow(() => InstructionBundleComposer.EnsureWithinCommandLineBudget(
            composed, ["--name", "Phone"], new DelegationSettings().CommandLineBudgetChars, "Phone"));
        var ex = Should.Throw<InvalidOperationException>(() => InstructionBundleComposer.EnsureWithinCommandLineBudget(
            composed, ["--name", "Phone"], 200, "Phone"));
        ex.Message.ShouldContain("Nothing was truncated");
    }

    [Test]
    public void C499_V08_CodeBriefCarriesTheTaskScopedProgressClaimContract()
    {
        var id = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "code", Goal = "build it",
            Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = @"C:\repo", CreatedAt = DateTime.UtcNow,
        };
        var brief = DelegationReportFormatter.BuildBrief(task, new DelegationSettings());
        brief.ShouldContain($"[antiphon-progress:{id:D} commit=");
        brief.ShouldContain("before the `--- next stage ---` block");
        brief.ShouldNotContain("Repair owner");
    }

    [Test]
    public void C499_V08b_RepairBriefNamesOwnerSourceBaselineAndAssignedCheckout()
    {
        var id = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var baseline = new ProgressBaselineSnapshot(1, DateTime.UtcNow, DateTime.UtcNow,
            new ProgressSourceBaseline(@"C:\repo", @"C:\repo", id, @"C:\wt\repair", "refs/heads/feat/card-task-repair", new string('a', 40),
                new ProgressRemoteBaseline(ProgressRemoteState.Present, new string('a', 40), new string('b', 64))),
            new ProgressSourceBaseline(@"C:\repo", @"C:\repo", owner, @"C:\wt\owner", "refs/heads/feat/card-task-owner", new string('c', 40),
                new ProgressRemoteBaseline(ProgressRemoteState.Present, new string('c', 40), new string('b', 64))));
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "repair", Goal = "fix attribution",
            Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = @"C:\wt\repair", WorktreePath = @"C:\wt\repair",
            WorktreeBranch = "feat/card-task-repair", RepairSourceTaskId = owner,
            ProgressBaselineJson = TaskProgressJson.SerializeBaseline(baseline),
            CreatedAt = DateTime.UtcNow,
        };
        var brief = DelegationReportFormatter.BuildBrief(task, new DelegationSettings());
        brief.ShouldContain(owner.ToString("D"));
        brief.ShouldContain("refs/heads/feat/card-task-owner");
        brief.ShouldContain(new string('c', 40));
        brief.ShouldContain(@"C:\wt\repair");
        brief.ShouldContain("feat/card-task-repair");
        brief.ShouldContain("integration: not requested");
        task.MergeTargetRef = "feat/card-task-owner";
        DelegationReportFormatter.BuildBrief(task, new DelegationSettings())
            .ShouldContain("integration: requested into feat/card-task-owner");
    }

    [Test]
    public void C470_composed_roles_separate_vr_from_pc()
    {
        string Compose(AgentTaskRole role) => InstructionBundleComposer.Compose(
            InstructionBundles.ForDelegate(AgentTaskKind.Worker, role)).Text;
        var code = Compose(AgentTaskRole.Code);
        foreach (var text in new[] { "Run required V-n/R-n", "Commit and push", "pending for Mutation", "even with zero PCs", "full commit SHA", "original Code task ID", "Never next: land/deploy" })
            code.ShouldContain(text);
        code.ShouldNotContain("Run each PC-n as red-then-green");
        code.ShouldContain("MUTATION RUNNER ONLY");
        var mutation = Compose(AgentTaskRole.Mutation);
        foreach (var text in new[] { "HEAD=L", "clean tracked source/index", "exact methods", "intended assertion red", "restore fixed bytes", "restored green", "missing PC", "next: decide", "final SHA", "original Code task ID", "Never commit or push" })
            mutation.ShouldContain(text);
        var review = Compose(AgentTaskRole.Review);
        review.ShouldContain("Read-only");
        review.ShouldContain("PCs may remain pending");
        review.ShouldNotContain("run the listed PCs");
        var design = Compose(AgentTaskRole.TestDesign);
        design.ShouldContain("ordinary V/R floor (Code)");
        design.ShouldContain("PC floor (Mutation)");
    }

    [Test]
    public void the_orchestrator_preset_prompt_is_embedded_and_not_attachable()
    {
        var text = AgentPresets.LoadOrchestratorTemplate();
        text.ShouldContain("{project}");
        text.ShouldContain("{board}");
        text.ShouldContain("{directory}");
        InstructionBundles.Attachable.Select(b => b.Key).ShouldNotContain("Presets.orchestrator-prompt");
        InstructionBundles.All.Keys.ShouldNotContain("Presets.orchestrator-prompt");
        AgentPresets.Find("orchestrator")!.SystemPromptTemplate.ShouldBe(text);
    }

    [Test]
    public void the_orchestrator_preset_enables_remote_control_and_the_full_feature_pipeline()
    {
        var orchestrator = AgentPresets.Find(AgentPresets.Orchestrator)!;
        orchestrator.RemoteControlEnabled.ShouldBeTrue();
        orchestrator.DefaultWorkflowTemplateId.ShouldBe(AgentPresets.FullFeaturePipelineTemplateId);
        orchestrator.DefaultWorkflowTemplateId.ShouldBe(DatabaseSeeder.BmadFullTemplateId);

        var worker = AgentPresets.Find(AgentPresets.Worker)!;
        worker.RemoteControlEnabled.ShouldBeFalse();
        worker.DefaultWorkflowTemplateId.ShouldBeNull();
    }

    [Test]
    public void the_catalog_holds_exactly_the_bundles_that_ship()
    {
        // Pinned rather than counted: the resource glob is `Bundles\*.md` minus README.md, so a file
        // added, renamed or accidentally embedded shows up HERE rather than in an agent's system
        // prompt. Adding a bundle is meant to cost this one line.
        InstructionBundles.All.Keys.Order().ShouldBe([
            "board-api", "check-interpreter", "delegate-basics", "diagnose", "orchestrator",
            "output-distiller",
            // CARD-0146 S3: one standing-rule block per pipeline-stage role. Adding a stage is
            // meant to cost this one line plus the ForDelegate map.
            "stage-code", "stage-investigate", "stage-mutation", "stage-plan", "stage-review", "stage-test-design",
            "standing-instructions",
            // One per AgentReplyStyle value (CARD-0060), style-normal included — see AgentReplyStyles
            // for why the one that is never composed still ships as a file.
            "style-brief", "style-caveman", "style-explanatory", "style-normal", "style-phone", "style-terse",
        ]);
    }

    [Test]
    public void every_bundle_has_text_and_an_eight_hex_digit_content_version()
    {
        foreach (var bundle in InstructionBundles.All.Values)
        {
            bundle.Text.ShouldNotBeNullOrWhiteSpace(bundle.Key);
            bundle.Text.ShouldNotContain("\r", customMessage:
                $"{bundle.Key}: line endings are normalised to LF on load, so the version cannot "
                + "change with nothing but the checkout");
            bundle.Text.Trim().ShouldBe(bundle.Text, $"{bundle.Key}: outer blank space is trimmed on load");
            bundle.Version.Length.ShouldBe(8, bundle.Key);
            bundle.Version.ShouldMatch("^[0-9a-f]{8}$", $"{bundle.Key}: lowercase hex, stable to read aloud");
        }
    }

    [Test]
    public void the_version_is_the_content_hash_so_two_bundles_never_share_one()
    {
        var versions = InstructionBundles.All.Values.Select(b => b.Version).ToList();

        versions.Distinct().Count().ShouldBe(versions.Count);
        // Same catalog, same versions, forever — the load is cached and derived from content alone.
        InstructionBundles.Get(InstructionBundles.DelegateBasics).Version
            .ShouldBe(InstructionBundles.All[InstructionBundles.DelegateBasics].Version);
    }

    [Test]
    public void no_bundle_carries_a_channel_preamble_placeholder()
    {
        // ChannelPreamble.Render substitutes over the WHOLE composed append (AgentControlService),
        // so a bundle containing either token would have it rewritten out from under it — with the
        // agent's name or its channel list appearing mid-rule. Cheaper to pin than to restructure
        // the render, and this is the pin.
        foreach (var bundle in InstructionBundles.All.Values)
        {
            bundle.Text.ShouldNotContain(ChannelPreamble.AgentNamePlaceholder, customMessage: bundle.Key);
            bundle.Text.ShouldNotContain(ChannelPreamble.ChannelsPlaceholder, customMessage: bundle.Key);
        }
    }

    [Test]
    public void a_rendered_bundle_leads_with_its_versioned_header()
    {
        var bundle = InstructionBundles.Get(InstructionBundles.DelegateBasics);

        bundle.Header.ShouldBe($"[bundle:delegate-basics v{bundle.Version}]");
        bundle.Render().ShouldBe($"{bundle.Header}\n{bundle.Text}");
        bundle.Stamp.ShouldBe($"delegate-basics v{bundle.Version}");
    }

    [Test]
    public void every_bundle_summarises_itself_in_its_opening_sentence()
    {
        // The attachment picker (slice 6) shows this next to the key, so an operator is not choosing
        // from filenames. Derived rather than a second field: every bundle already opens by saying
        // what it is, and a hand-written summary would be one more thing to leave stale.
        InstructionBundles.Get(InstructionBundles.Orchestrator).Summary
            .ShouldBe("You are an orchestrator.");
        InstructionBundles.Get(InstructionBundles.BoardApi).Summary
            .ShouldBe("Working the Antiphon board.");

        foreach (var bundle in InstructionBundles.All.Values)
        {
            bundle.Summary.ShouldNotBeNullOrWhiteSpace(bundle.Key);
            bundle.Summary.Length.ShouldBeLessThanOrEqualTo(200, bundle.Key);
            bundle.Summary.ShouldNotContain("\n", customMessage: bundle.Key);
        }
    }

    [Test]
    public void an_unknown_key_throws_and_names_the_ones_that_exist()
    {
        var ex = Should.Throw<KeyNotFoundException>(() => InstructionBundles.Get("delegate-basic"));

        ex.Message.ShouldContain("delegate-basics", customMessage: "a typo must be diagnosable from the message");
        ex.Message.ShouldContain("server/Bundles/");
    }

    // ---- composition order ---------------------------------------------------------------------

    [Test]
    public void bundles_compose_in_declared_order_under_their_headers()
    {
        var composed = InstructionBundleComposer.Compose(
            [InstructionBundles.Orchestrator, InstructionBundles.DelegateBasics]);

        composed.Bundles.Select(b => b.Key).ShouldBe(["orchestrator", "delegate-basics"]);
        composed.Text.IndexOf("[bundle:orchestrator", StringComparison.Ordinal)
            .ShouldBeLessThan(composed.Text.IndexOf("[bundle:delegate-basics", StringComparison.Ordinal));
        composed.Text.ShouldBe(string.Join(
            InstructionBundleComposer.BlockSeparator,
            InstructionBundles.Get(InstructionBundles.Orchestrator).Render(),
            // CARD-1213: delegate-basics carries the composition's first {{GIT-COMMON}}.
            C1213Expected.FirstUse(InstructionBundles.Get(InstructionBundles.DelegateBasics).Render())));
    }

    [Test]
    public void a_key_reachable_twice_is_composed_once()
    {
        // The shape this prevents is real from slice 6 on: a bundle attached to an agent by hand that
        // its role already carries. Paying for it twice is the small cost; the agent READING the same
        // rules twice, and inferring emphasis from the repetition, is the real one.
        var composed = InstructionBundleComposer.Compose(
            [InstructionBundles.DelegateBasics, InstructionBundles.BoardApi, InstructionBundles.DelegateBasics]);

        composed.Bundles.Select(b => b.Key).ShouldBe(["delegate-basics", "board-api"]);
        CountOccurrences(composed.Text, "[bundle:delegate-basics").ShouldBe(1);
    }

    [Test]
    public void the_style_block_lands_after_the_bundles_and_the_agents_own_append_lands_last()
    {
        // The order the whole design rests on. The agent's own contract goes last because it is the
        // most specific thing anybody said about this one agent; a general bundle must not get the
        // final word over it. (The style slot is CARD-0060's; any bundle key exercises the position.)
        const string own = "You are Antiphon-Opus. Never speak for the operator.";
        var composed = InstructionBundleComposer.Compose(
            [InstructionBundles.DelegateBasics],
            styleBundleKey: InstructionBundles.BoardApi,
            systemPromptAppend: own);

        var basics = composed.Text.IndexOf("[bundle:delegate-basics", StringComparison.Ordinal);
        var style = composed.Text.IndexOf("[bundle:board-api", StringComparison.Ordinal);
        var appendAt = composed.Text.IndexOf(own, StringComparison.Ordinal);
        basics.ShouldBeLessThan(style);
        style.ShouldBeLessThan(appendAt);
        composed.Text.ShouldEndWith(own, customMessage: "nothing composes after the agent's own text");
        composed.Bundles.Select(b => b.Key).ShouldBe(["delegate-basics", "board-api"]);
        composed.Stamps.ShouldBe([
            InstructionBundles.Get(InstructionBundles.DelegateBasics).Stamp,
            InstructionBundles.Get(InstructionBundles.BoardApi).Stamp,
            // CARD-1213: delegate-basics expands {{GIT-COMMON}}; its stamp follows the bundles.
            InstructionFragments.Get(InstructionFragments.GitCommon).Stamp,
        ]);
    }

    [Test]
    public void with_no_bundles_the_composition_is_the_agents_own_append_byte_for_byte()
    {
        // The property that lets the standing-agent launch path adopt the composer without changing
        // one byte of what it passes today — and, in CARD-0060, that makes the Normal reply style
        // (which resolves to no style bundle at all) a no-op for every agent that already exists.
        const string own = "You are {agentName}. Channels: {channels}.\r\n\r\nTrailing space kept. ";

        var composed = InstructionBundleComposer.Compose(systemPromptAppend: own);

        composed.Text.ShouldBe(own);
        composed.Bundles.ShouldBeEmpty();
        composed.IsEmpty.ShouldBeFalse();
    }

    [Test]
    public void nothing_to_compose_is_empty_so_the_flag_is_omitted_entirely()
    {
        InstructionBundleComposer.Compose().IsEmpty.ShouldBeTrue();
        InstructionBundleComposer.Compose([], null, "   ").IsEmpty.ShouldBeTrue(
            "a whitespace-only append counts as absent, matching the existing launch gate");
        InstructionBundleComposer.Compose().ShouldBe(ComposedInstructions.Empty);
    }

    // ---- the two forwards ----------------------------------------------------------------------

    [Test]
    public void the_check_interpreter_contract_forwards_to_its_bundle()
    {
        CheckInterpretation.Contract.ShouldBe(InstructionBundles.TextOf("check-interpreter"));
        CheckInterpretation.Contract.ShouldNotContain(
            "[bundle:", customMessage: "the forward is the TEXT — a header on the reconciled agent row "
            + "would be a behaviour change, and CheckInterpreterProvisionerTests would say so");
        CheckInterpretation.Contract.ShouldContain($"contract v{CheckInterpretation.ContractVersion}");
        CheckInterpretation.Contract.ShouldContain("exactly one physical line, at most 240 characters");
        CheckInterpretation.Contract.ShouldNotContain("3-5 lines");
        CheckInterpretation.OutputFormatReminder.ShouldContain("exactly one physical line, at most 240 characters");
        CheckInterpretation.OutputFormatReminder.ShouldNotContain("3-5 lines");
        var reporting = DelegationReportFormatter.CheckReportingContract(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), 20_000);
        reporting.ShouldContain("exactly one physical line, at most 240 characters");
        reporting.ShouldNotContain("3-5 lines");
        reporting.ShouldNotContain("--- next stage ---");
    }

    [Test]
    public void the_diagnose_contract_forwards_to_its_bundle_with_the_pinned_hard_rules()
    {
        Diagnosis.Contract.ShouldBe(InstructionBundles.TextOf(InstructionBundles.Diagnose));
        Diagnosis.Contract.ShouldNotContain(
            "[bundle:", customMessage: "the forward is the TEXT — a header on the reconciled agent row "
            + "would be a behaviour change, and DiagnoseProvisionerTests would say so");
        Diagnosis.Contract.ShouldContain($"contract v{Diagnosis.ContractVersion}");
        Diagnosis.Contract.ShouldStartWith("You are the Antiphon DIAGNOSE agent (contract v");
        Diagnosis.Contract.Length.ShouldBeLessThanOrEqualTo(3_000);
        Diagnosis.Contract.ShouldContain(
            "NEVER change, judge, summarise or restate the work. You name it or you label it.");
        Diagnosis.Contract.ShouldContain(
            "NEVER invent a CARD id, a number or a name that is not in the request. Copy or omit.");
        Diagnosis.Contract.ShouldContain(
            "USE NO TOOLS. You have none, and a tool call is refused before it runs.");
        Diagnosis.Contract.ShouldContain("the request is the whole input.");
        Diagnosis.Contract.ShouldContain(
            "Exactly one physical line before the closing line: no preamble, no bullets, no");
        Diagnosis.Contract.ShouldContain("explanation, no sign-off, no second option.");
        Diagnosis.TitleFormatReminder.ShouldContain("never `blocked`");
        Diagnosis.LabelsFormatReminder.ShouldContain("never `blocked`");
        DelegationReportFormatter.DiagnoseReportingContract(
            Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), 20_000)
            .ShouldNotContain("--- next stage ---");
    }

    [Test]
    public void the_output_distiller_contract_forwards_to_its_bundle_with_the_pinned_invariants()
    {
        OutputDistillation.Contract.ShouldBe(InstructionBundles.TextOf(InstructionBundles.OutputDistiller));
        OutputDistillation.Contract.ShouldNotContain(
            "[bundle:", customMessage: "the forward is the TEXT — a header on the reconciled agent row "
            + "would be a behaviour change, and OutputDistillerProvisionerTests would say so");
        OutputDistillation.Contract.ShouldContain($"contract v{OutputDistillation.ContractVersion}");
        OutputDistillation.Contract.ShouldStartWith("You are the Antiphon OUTPUT DISTILLER (contract v");
        OutputDistillation.Contract.Length.ShouldBeLessThanOrEqualTo(3_000);
        OutputDistillation.Contract.ShouldContain(
            "NEVER invent, round, rename or paraphrase an identifier or a number. Copy it or leave it out.");
        OutputDistillation.Contract.ShouldContain(
            "NEVER change the outcome. A report that is blocked or failed stays blocked or failed in your");
        OutputDistillation.Contract.ShouldContain(
            "NEVER investigate. Do not read files, run commands or search. USE NO TOOLS — you have none,");
        OutputDistillation.Contract.ShouldContain(
            "Bullets only, one fact each, at most 6. No heading, no preamble, no sign-off. Nothing after");
        OutputDistillation.Contract.ShouldContain(
            "NEVER drop `next:` or `handoff:` from a `--- next stage ---` block present in the report.");
        OutputDistillation.OutputFormatReminder.ShouldContain("at most 6 bullets");
        OutputDistillation.OutputFormatReminder.ShouldContain("never `blocked`");
        var distillReporting = DelegationReportFormatter.DistillReportingContract(
            Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), 20_000);
        distillReporting.ShouldContain("at most 6 bullets");
        distillReporting.ShouldContain("--- next stage ---");
    }

    [Test]
    public void the_distill_reporting_contract_never_offers_blocked_and_keeps_the_handoff_anchor()
    {
        var id = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var reporting = DelegationReportFormatter.DistillReportingContract(id, 20_000);
        reporting.ShouldContain("at most 6 bullets");
        reporting.ShouldContain("Never emit a `blocked` report token");
        reporting.ShouldContain(DelegationReportFormatter.ReportToken(id, "done"));
        reporting.ShouldContain(DelegationReportFormatter.ReportToken(id, "failed"));
        reporting.ShouldContain("`next:` and `handoff:`");
        reporting.ShouldContain("--- next stage ---");
    }

    [Test]
    public void the_orchestrator_contract_forwards_to_its_bundle_with_its_text_intact()
    {
        DelegationReportFormatter.OrchestratorContract
            .ShouldBe(InstructionBundles.TextOf(InstructionBundles.Orchestrator));
        // Spot-pins on the moved text: this contract had no test of its own before the move, so these
        // are what say the move carried it rather than paraphrased it.
        DelegationReportFormatter.OrchestratorContract.ShouldStartWith("You are an orchestrator.");
        DelegationReportFormatter.OrchestratorContract.ShouldContain("Delegate everything else");
        DelegationReportFormatter.OrchestratorContract.ShouldContain("Use reply for a Blocked task");
        DelegationReportFormatter.OrchestratorContract.ShouldContain("StoppedBeforeFirstPrompt");
        DelegationReportFormatter.OrchestratorContract.ShouldContain("AuthenticationRequired");
        DelegationReportFormatter.OrchestratorContract.ShouldContain("grok login");
        DelegationReportFormatter.OrchestratorContract.ShouldContain("CompletedWithoutProgress");
        DelegationReportFormatter.OrchestratorContract.ShouldContain("Do not paste, log, or repeat credentials");
        DelegationReportFormatter.OrchestratorContract.ShouldContain(
            "If you are channel-bound (Slack/Telegram), the chat sees two kinds of turn.");
        DelegationReportFormatter.OrchestratorContract.ShouldContain(
            "your whole reply is exactly `NO_REPLY`");
        DelegationReportFormatter.OrchestratorContract.ShouldContain(
            "A delegate's own `[[attach:]]` reaches only you, as text.");
        // CARD-0296: the pointer at the read-oriented HTTP surface. Without it an orchestrator
        // greps MapGet for routes that do not exist and reads the 404s as a broken server.
        DelegationReportFormatter.OrchestratorContract.ShouldContain("docs/ops-http.md");
        // CARD-0017: the standing delegate-the-reading rule. Pin phrases, not the paragraph, so a
        // later wording tweak of the carve-out does not fail this; the negative pin is what keeps
        // the old "single file read" loosening from creeping back.
        DelegationReportFormatter.OrchestratorContract.ShouldContain("Delegate the reading.");
        DelegationReportFormatter.OrchestratorContract.ShouldContain("quote exactly or must judge personally");
        DelegationReportFormatter.OrchestratorContract.ShouldContain("frontier-tier");
        DelegationReportFormatter.OrchestratorContract.ShouldNotContain("single file read");
        // CARD-0940: each restored instruction must fail its pin when removed
        // from a scratch copy of the forwarded contract.
        var contract = System.Text.RegularExpressions.Regex.Replace(
            DelegationReportFormatter.OrchestratorContract, @"\s+", " ");
        foreach (var sentence in new[]
        {
            "talk to the caller, and perform authorized canonical pulls/restarts/rollouts.",
            "Delegate everything else - every code edit, every test run, every git operation except authorized pulls/restarts/rollouts.",
            "About to Edit, Write, or build outside an authorized restart? Stop: delegate it.",
        })
        {
            contract.ShouldContain(sentence);
            var scratch = contract.Replace(sentence, "", StringComparison.Ordinal);
            Should.Throw<ShouldAssertException>(() => scratch.ShouldContain(sentence));
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void orchestrator_bundle_points_to_operational_autonomy_without_growing(bool crlfCheckout)
    {
        var bundle = File.ReadAllText(Path.Combine(
            DelegateScriptRunner.RepoRoot, "server", "Bundles", "orchestrator.md"));
        // Exercise Windows checkout bytes even when this test runs on Linux.
        if (crlfCheckout)
            bundle = bundle.ReplaceLineEndings("\r\n");
        bundle = bundle.Replace("\r\n", "\n");
        bundle.ShouldNotContain('\r');
        bundle.ShouldContain("Follow docs/orchestration-loop.md#orchestrator-operational-autonomy-restart-rollout for autonomous AppHost and runner restarts and server2 rollouts.");
        // CARD-1332: the one authoritative size allocation for this body is
        // OrchestratorBundleOwnershipTests.C1332_OrchestratorBodyFitsItsAllocation (11,500 normalised units).
    }

    [Test]
    public void delegate_basics_carries_the_standing_rules_and_none_of_the_days_state()
    {
        var text = InstructionBundles.TextOf(InstructionBundles.DelegateBasics);

        text.ShouldContain("FOREGROUND");
        text.ShouldContain("DO NOT SUB-DELEGATE");
        text.ShouldContain("COMMIT AND PUSH EACH MEANINGFUL SLICE OR FIX");
        text.ShouldContain("IS the explicit request");
        text.ShouldContain("never a \"next step\" to offer");
        text.ShouldContain("A custom output is an MSBuild error");
        text.ShouldContain("PRE-EXISTING RED");

        // The line between a rule and today's state, which is the reason this directory exists: a
        // bundle carrying either of these would be WRONG tomorrow, and wrong for every agent at once.
        text.ShouldNotContain("CS8604", customMessage: "a warning count is state — it belongs in the brief");
        text.ShouldNotContain("JobObject", customMessage: "today's known-red test names are state");
    }

    // ---- the command-line budget ---------------------------------------------------------------

    // CARD-1332: three fixed limits. The transport/default budget and the 500-character reserve are
    // unchanged; the early threshold fails growth 1,500 characters before the reserve boundary. None
    // of them is derived from today's measurement, so growth consumes a fixed allowance.
    private const int C1332TransportLimit = 30_000;
    private const int C1332ReserveChars = 500;
    private const int C1332EarlyThreshold = 28_000;

    /// <summary>A fixed D-format session id (same 36-character width as a real one) so the printed matrix is reproducible.</summary>
    private const string C1332SessionId = "11111111-2222-3333-4444-555555555555";

    private static readonly string[] C1332OtherArgs =
        ["--name", "task-1a2b3c4d", "--model", "opus", "--session-id", C1332SessionId];

    [Test]
    public void the_worst_case_composition_measured_sits_far_under_the_budget()
    {
        // THE MEASUREMENT THAT SETS THE GUARD (plan §9). The worst case a launch can construct:
        // CARD-0470: enumerate actual role compositions with the board API and a reply style.
        // Attaching every stage and specialist together is an intentionally oversized request,
        // not a default delegate launch. The separate overflow test still requires refusal.
        var budget = new DelegationSettings().CommandLineBudgetChars;
        // ChannelPreamble uses AppendLine: Windows adds CRLF even on an LF checkout.
        // Exercise that larger append on every host so Linux cannot hide argv overflow.
        var preset = ChannelPreamble.TelegramPresetTemplate.ReplaceLineEndings("\r\n");
        // Stage bundles are mutually exclusive at launch. Exercise every actual role composition
        // with the board API and a reply style, reserving CARD-0884's 500-char headroom
        // in the whole argv estimate, including the append flag and other arguments.
        var rows = new List<(string Label, ComposedInstructions Composed, int Estimate, string Ledger)>();
        foreach (var role in Enum.GetValues<AgentTaskRole>().Where(r => !AgentTaskRoles.IsSpecialist(r)))
        foreach (var kind in Enum.GetValues<AgentTaskKind>())
        {
            var keys = InstructionBundles.ForDelegate(kind, role, [InstructionBundles.BoardApi, "style-explanatory"]);
            var composed = InstructionBundleComposer.Compose(keys, systemPromptAppend: preset);
            rows.Add(($"{kind}/{role}", composed, C1332EstimateArgv(C1332OtherArgs, composed), C1332Ledger(composed, preset)));
        }

        // CARD-1332 V-5: print every measurement BEFORE enforcing any limit, so a passing run and a
        // failing run both say where the characters went. Headrooms are signed (limit minus estimate).
        var orchestratorBody = InstructionBundles.TextOf(InstructionBundles.Orchestrator).Length;
        var reserveBoundary = C1332TransportLimit - C1332ReserveChars;
        Console.WriteLine(
            $"C1332 limits transport={C1332TransportLimit} reserve-boundary={reserveBoundary} early={C1332EarlyThreshold} "
            + $"orchestrator-body={orchestratorBody} rows={rows.Count}");
        foreach (var row in rows)
            Console.WriteLine(
                $"C1332 {row.Label} composed={row.Composed.Text.Length} argv={row.Estimate} "
                + $"headroom transport={C1332TransportLimit - row.Estimate} reserve={reserveBoundary - row.Estimate} "
                + $"early={C1332EarlyThreshold - row.Estimate} | {row.Ledger}");
        // Ties keep the first row in kind/role enumeration order (every Orchestrator-kind row composes
        // the same text, so the maximum is normally a many-way tie); the tie count is printed.
        var max = rows.MaxBy(row => row.Estimate);
        var tied = rows.Count(row => row.Estimate == max.Estimate);
        Console.WriteLine(
            $"C1332 maximum {max.Label} composed={max.Composed.Text.Length} argv={max.Estimate} tied-rows={tied} "
            + $"headroom transport={C1332TransportLimit - max.Estimate} reserve={reserveBoundary - max.Estimate} "
            + $"early={C1332EarlyThreshold - max.Estimate}");

        // The default budget IS the transport ceiling; the early cap is never derived from the size.
        budget.ShouldBe(C1332TransportLimit, "c1332-default-budget");

        // The diagnostic estimator must agree with the REAL guard in both directions on every row:
        // the exact estimate is admitted and one less is refused. Includes the estimator's empty branch.
        foreach (var (label, composed, estimate, _) in rows)
        {
            Should.NotThrow(() => InstructionBundleComposer.EnsureWithinCommandLineBudget(
                composed, C1332OtherArgs, estimate, label), $"c1332-estimate-exact {label}");
            Should.Throw<InvalidOperationException>(() => InstructionBundleComposer.EnsureWithinCommandLineBudget(
                composed, C1332OtherArgs, estimate - 1, label), $"c1332-estimate-one-less {label}");
        }
        var emptyEstimate = C1332EstimateArgv(C1332OtherArgs, ComposedInstructions.Empty);
        Should.NotThrow(() => InstructionBundleComposer.EnsureWithinCommandLineBudget(
            ComposedInstructions.Empty, C1332OtherArgs, emptyEstimate, "empty"), "c1332-estimate-exact empty");
        Should.Throw<InvalidOperationException>(() => InstructionBundleComposer.EnsureWithinCommandLineBudget(
            ComposedInstructions.Empty, C1332OtherArgs, emptyEstimate - 1, "empty"), "c1332-estimate-one-less empty");

        // The additive ledger accounts for every composed character exactly once.
        foreach (var (label, composed, _, _) in rows)
            C1332LedgerTotal(composed, preset).ShouldBe(composed.Text.Length, $"c1332-contribution-total {label}");

        // Existing bounds in this order: raw composition, the real guard at the reserve boundary, then
        // the fixed early threshold on the maximum row. A reserve control reaches the reserve first.
        foreach (var (label, composed, _, _) in rows)
            composed.Text.Length.ShouldBeLessThan(budget, label);
        foreach (var (label, composed, _, _) in rows)
            Should.NotThrow(() => InstructionBundleComposer.EnsureWithinCommandLineBudget(
                composed, C1332OtherArgs, budget - C1332ReserveChars, $"{label} with 500-char headroom"), $"c1332-argv-reserve {label}");
        max.Estimate.ShouldBeLessThanOrEqualTo(C1332EarlyThreshold,
            $"c1332-argv-early: maximum {max.Label} {max.Estimate} > {C1332EarlyThreshold}");
    }

    /// <summary>
    /// The guard's documented arithmetic (<see cref="InstructionBundleComposer.EnsureWithinCommandLineBudget"/>):
    /// each argument plus three for its space and quotes; an empty append adds nothing, otherwise the
    /// composed text plus 28 (the 22-character flag and two quoted arguments' overhead). Test-only, and
    /// cross-checked against the real guard above so it cannot silently diverge from production.
    /// </summary>
    private static int C1332EstimateArgv(IReadOnlyCollection<string> otherArgs, ComposedInstructions composed) =>
        otherArgs.Sum(argument => argument.Length + 3) + (composed.IsEmpty ? 0 : composed.Text.Length + 28);

    /// <summary>
    /// The additive contribution ledger behind a diagnostic row: each rendered bundle template
    /// (placeholders unexpanded), the block separators, each fragment's replacement delta at its first
    /// use and at later uses, and the literal append. Raw fragment sizes are annotations, never a
    /// second summand, so expansion is counted once.
    /// </summary>
    private static int C1332LedgerTotal(ComposedInstructions composed, string append)
    {
        var total = composed.Bundles.Sum(bundle => bundle.Render().Length);
        total += (composed.Bundles.Count - 1) * InstructionBundleComposer.BlockSeparator.Length;
        foreach (var fragment in composed.Fragments)
        {
            var uses = composed.Bundles.Sum(bundle => CountOccurrences(bundle.Render(), fragment.Placeholder));
            total += fragment.Render().Length - fragment.Placeholder.Length;
            total += (uses - 1) * (fragment.SeeAbove.Length - fragment.Placeholder.Length);
        }
        if (!string.IsNullOrWhiteSpace(append))
            total += InstructionBundleComposer.BlockSeparator.Length + append.Length;
        return total;
    }

    private static string C1332Ledger(ComposedInstructions composed, string append)
    {
        var parts = composed.Bundles.Select(bundle => $"{bundle.Stamp} template={bundle.Render().Length}").ToList();
        var separators = composed.Bundles.Count - 1 + (string.IsNullOrWhiteSpace(append) ? 0 : 1);
        parts.Add($"separators={separators * InstructionBundleComposer.BlockSeparator.Length}");
        foreach (var fragment in composed.Fragments)
        {
            var uses = composed.Bundles.Sum(bundle => CountOccurrences(bundle.Render(), fragment.Placeholder));
            parts.Add($"fragment {fragment.Stamp} uses={uses} first-use-delta={fragment.Render().Length - fragment.Placeholder.Length} "
                + $"later-use-delta={fragment.SeeAbove.Length - fragment.Placeholder.Length} raw={fragment.Text.Length}");
        }
        parts.Add($"append={append.Length}");
        parts.Add($"ledger-total={C1332LedgerTotal(composed, append)}");
        return string.Join("; ", parts);
    }

    [Test]
    public void an_oversized_composition_throws_and_names_what_to_shrink()
    {
        // Never truncates: an agent running under half a contract, with nothing on screen to say so,
        // is worse than a launch that fails loudly.
        var composed = InstructionBundleComposer.Compose(
            [InstructionBundles.DelegateBasics],
            systemPromptAppend: new string('x', 40_000));

        var ex = Should.Throw<InvalidOperationException>(() =>
            InstructionBundleComposer.EnsureWithinCommandLineBudget(
                composed, ["--name", "task-1a2b3c4d"], 30_000, "task 1a2b3c4d"));

        ex.Message.ShouldContain("task 1a2b3c4d");
        ex.Message.ShouldContain("30,000");
        ex.Message.ShouldContain("delegate-basics v", customMessage: "the message names each bundle and its size");
        ex.Message.ShouldContain("Nothing was truncated");
        ex.Message.ShouldContain("estimate");
        ex.Message.ShouldContain("session runner is the final check");
    }

    [Test]
    public void the_test_design_composition_is_past_the_batch_command_ceiling()
    {
        var composed = InstructionBundleComposer.Compose(
            InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.TestDesign, []));
        composed.Text.Length.ShouldBeGreaterThanOrEqualTo(
            8192, $"TestDesign composition is {composed.Text.Length} UTF-16 units");
    }

    [Test]
    public void the_other_arguments_count_towards_the_budget_not_just_the_append()
    {
        // The guard exists to bound the whole command line, so a composition that fits on its own can
        // still be refused beside a very long argument list. Sized to fail on the total alone.
        var composed = InstructionBundleComposer.Compose([InstructionBundles.DelegateBasics]);
        var fat = Enumerable.Repeat(new string('a', 500), 20).ToList();

        composed.Text.Length.ShouldBeLessThan(10_000, "the composition alone is nowhere near the budget");
        Should.Throw<InvalidOperationException>(() =>
            InstructionBundleComposer.EnsureWithinCommandLineBudget(composed, fat, 10_000, "fat args"));
    }

    // ---- the role map --------------------------------------------------------------------------

    [Test]
    [Arguments(AgentTaskRole.Test)]
    [Arguments(AgentTaskRole.Docs)]
    [Arguments(AgentTaskRole.Custom)]
    [Arguments(AgentTaskRole.Debug)]
    [Arguments(AgentTaskRole.Coverage)]
    [Arguments(AgentTaskRole.Commit)]
    [Arguments(AgentTaskRole.Deploy)]
    [Arguments(AgentTaskRole.Merge)]
    public void a_helper_worker_role_carries_only_the_delegate_basics(AgentTaskRole role)
    {
        InstructionBundles.ForDelegate(AgentTaskKind.Worker, role).ShouldBe(["delegate-basics"]);
    }

    [Test]
    [Arguments(AgentTaskRole.Investigate, "stage-investigate")]
    [Arguments(AgentTaskRole.Plan, "stage-plan")]
    [Arguments(AgentTaskRole.TestDesign, "stage-test-design")]
    [Arguments(AgentTaskRole.Mutation, "stage-mutation")]
    [Arguments(AgentTaskRole.Code, "stage-code")]
    [Arguments(AgentTaskRole.Review, "stage-review")]
    public void a_stage_worker_carries_its_stage_bundle_then_the_basics(AgentTaskRole role, string stageKey)
    {
        InstructionBundles.ForDelegate(AgentTaskKind.Worker, role).ShouldBe([stageKey, "delegate-basics"]);
    }

    [Test]
    public void an_investigate_worker_carries_the_stage_bundle_and_a_docs_worker_does_not()
    {
        // Positive control for the IsStage map: Docs is a helper, Investigate is a stage. Dropping
        // the IsStage guard in ForDelegate makes Investigate match Docs and this goes red.
        InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Investigate)
            .ShouldBe([InstructionBundles.StageInvestigate, InstructionBundles.DelegateBasics]);
        InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Docs)
            .ShouldBe([InstructionBundles.DelegateBasics]);
    }

    [Test]
    public void a_sub_orchestrator_carries_its_own_contract_first_then_the_basics()
    {
        InstructionBundles.ForDelegate(AgentTaskKind.Orchestrator, AgentTaskRole.Plan)
            .ShouldBe(["orchestrator", "delegate-basics"]);
        InstructionBundles.ForDelegate(AgentTaskKind.Orchestrator, AgentTaskRole.Investigate)
            .ShouldBe(["orchestrator", "delegate-basics"],
                "a sub-orchestrator is not a pipeline stage even when its role is one");
    }

    [Test]
    [Arguments(AgentTaskRole.Check)]
    [Arguments(AgentTaskRole.Distill)]
    [Arguments(AgentTaskRole.Diagnose)]
    public void a_specialist_task_carries_nothing(AgentTaskRole role)
    {
        // A standing specialist has no tools and a deny-all hook: "commit and push each
        // slice" is an instruction it cannot obey, and its own contract already rides its agent row.
        InstructionBundles.ForDelegate(AgentTaskKind.Worker, role).ShouldBeEmpty();
    }

    [Test]
    public void the_board_api_bundle_is_on_no_role_by_default()
    {
        // It exists for standing agents that work the board, attached per agent (plan slice 6). Every
        // delegate paying for card-API rules it will never use is what the role map is for.
        foreach (var role in Enum.GetValues<AgentTaskRole>())
        foreach (var kind in Enum.GetValues<AgentTaskKind>())
            InstructionBundles.ForDelegate(kind, role).ShouldNotContain(InstructionBundles.BoardApi);
    }

    // ---- CARD-0146 S3 stage bundles -------------------------------------------------------------

    [Test]
    [Arguments(InstructionBundles.StageInvestigate)]
    [Arguments(InstructionBundles.StagePlan)]
    [Arguments(InstructionBundles.StageTestDesign)]
    [Arguments(InstructionBundles.StageCode)]
    [Arguments(InstructionBundles.StageMutation)]
    [Arguments(InstructionBundles.StageReview)]
    public void each_stage_bundle_is_ascii_and_under_the_size_cap(string key)
    {
        var text = InstructionBundles.TextOf(key);
        // CARD-1647: stage-review alone carries the review-rounds evidence lines (reviewRound,
        // reviewedRange) on top of pinned verbatim instructions, so its cap is raised to 2,600.
        // CARD-2626: raised to 2,700 for the scratch-destination line (.antiphon/review/ is the tracked layer).
        // stage-test-design is capped at 10,000 (operator, 2026-11-27): it carries the verification design guidance,
        // including the R10 process-start cost rule (test-performance-standards); the composed argv budget still applies.
        var cap = key switch
        {
            InstructionBundles.StageReview => 2_700,
            InstructionBundles.StageTestDesign => 10_000,
            _ => 2_500,
        };

        text.Length.ShouldBeLessThanOrEqualTo(cap, $"{key} is {text.Length} chars; stage bundles cap at {cap:N0}");
        foreach (var ch in text)
        {
            ((int)ch).ShouldBeLessThan(128, $"{key} is not ASCII-safe (U+{(int)ch:X4})");
        }
        // Kind and today's state belong in routing / the brief, never here.
        text.ShouldNotContain("Grok");
        text.ShouldNotContain("Claude");
        text.ShouldNotContain("Codex");
        text.ShouldNotContain("fable");
        text.ShouldNotContain("JobObject");
        text.ShouldNotContain("CS8604");
    }

    [Test]
    public void stage_bundle_invariants_are_pinned_by_substring()
    {
        var investigate = InstructionBundles.TextOf(InstructionBundles.StageInvestigate);
        investigate.ShouldContain("Forbidden to design or implement a fix");
        investigate.ShouldContain("Not done, noted");

        var plan = InstructionBundles.TextOf(InstructionBundles.StagePlan);
        plan.ShouldContain("A design that only lives in chat is not a plan");
        plan.ShouldContain("## Verification design");
        plan.ShouldNotContain("WIP");

        var testDesign = InstructionBundles.TextOf(InstructionBundles.StageTestDesign);
        testDesign.ShouldContain("Every guard that protects a safety-critical assertion gets a PC-n positive control");
        testDesign.ShouldContain("### Positive controls");
        testDesign.ShouldContain("do not rewrite the fix design");

        var code = InstructionBundles.TextOf(InstructionBundles.StageCode);
        code.ShouldContain("Run required V-n/R-n");
        code.ShouldContain("next: review when implementation and ordinary V/R are complete, even with zero PCs");
        code.ShouldNotContain("fast-forward");
        code.ShouldNotContain("deploy-local");
        // CARD-0585: the closed-list obligation, the unlisted-run rule and the stub rule.
        code.ShouldContain("### Checkpoints");
        code.ShouldContain("is a stub, not done");
        code.ShouldContain("unlisted");
        code.ShouldContain("checkpoint tool");
        testDesign.ShouldContain("### Checkpoints");

        var review = InstructionBundles.TextOf(InstructionBundles.StageReview);
        review.ShouldContain("Read-only");
        review.ShouldContain("Read-only, including PCs; fix nothing.");
        review.ShouldContain("CP-n lines");
        review.ShouldContain("cannot go red");
        review.ShouldContain("checkpoint-tool run");
    }

    /// <summary>
    /// CARD-0589 V-6: every build or test driver goes through the host build-slot gate. The standing
    /// rule lives in delegate-basics (the wrapper, the visible BUILD SLOT lines, exit 4 as a timeout
    /// to report) and Review names a driver run outside the gate as a checkpoint defect.
    /// </summary>
    [Test]
    public void C589_V6_BuildSlotGateIsAStandingRuleReviewEnforces()
    {
        var basics = InstructionBundles.TextOf(InstructionBundles.DelegateBasics);
        basics.ShouldContain("BUILD AND TEST THROUGH THE HOST BUILD-SLOT GATE");
        basics.ShouldContain("scripts/antiphon build-slot --label");
        basics.ShouldContain("scripts/antiphon checkpoints");
        basics.ShouldNotContain("pwsh -NoProfile -File scripts/build-slot.ps1", customMessage: "unit 63: PowerShell runs scripts/antiphon.exe");
        basics.ShouldContain("BUILD SLOT");
        basics.ShouldContain("exit 4");
        basics.ShouldContain("never to retry unleased");

        var review = InstructionBundles.TextOf(InstructionBundles.StageReview);
        review.ShouldContain("build or test driver outside the slot gate");
    }

    [Test]
    public void C467_V21_DeliveryInventoryAndReviewAreMandatory()
    {
        var design = InstructionBundles.TextOf(InstructionBundles.StageTestDesign);
        foreach (var field in new[] { "producer", "destination", "persistence boundary", "recovery", "observable receipt",
            "durable identity", "busy", "already eligible", "crash/enqueue-failure", "matching complete UserPrompt",
            "Declare substitutes", "named positive control" }) design.ShouldContain(field);
        var review = InstructionBundles.TextOf(InstructionBundles.StageReview);
        review.ShouldContain("ordinary V/R evidence");
        review.ShouldContain("Reject a missing producer-to-recipient test");
        review.ShouldContain("matching complete UserPrompt");
    }

    [Test]
    public void a_realistic_code_worker_composition_stays_under_the_command_line_budget()
    {
        // Role pair (stage-code + delegate-basics) plus the one attachment a Code delegate
        // actually carries (board-api). No launch composes the whole catalog.
        var budget = new DelegationSettings().CommandLineBudgetChars;
        var keys = InstructionBundles.ForDelegate(
            AgentTaskKind.Worker, AgentTaskRole.Code, [InstructionBundles.BoardApi]);

        keys.ShouldBe([
            InstructionBundles.StageCode,
            InstructionBundles.DelegateBasics,
            InstructionBundles.BoardApi,
        ]);
        var composed = InstructionBundleComposer.Compose(keys);
        composed.Text.Length.ShouldBeLessThan(budget);
        Should.NotThrow(() => InstructionBundleComposer.EnsureWithinCommandLineBudget(
            composed,
            ["--name", "task-1a2b3c4d", "--model", "opus", "--session-id", Guid.NewGuid().ToString("D")],
            budget,
            "Worker/Code"));
    }

    [Test]
    public void C1065_BlockedSeatInstructionsStayTrueWhileParkingIsOff()
    {
        var basics = InstructionBundles.TextOf(InstructionBundles.DelegateBasics);
        basics.ShouldContain("Commit and push all assigned work before reporting blocked.", customMessage: "c1065-push-before-blocked");
        basics.ShouldContain("unless this task is SourceLanding, ReadOnly, or CommitOnSettle Never", customMessage: "c1065-push-exclusion");
        basics.ShouldContain("A parked session may be released and resumed from that pushed branch.", customMessage: "c1065-resume-branch");
        basics.ShouldContain("Parking will not autosave (CARD-1083).", customMessage: "c1065-card-1083");

        const string planChecklist =
            "only when the plan adds or changes a session that waits for input: what releases a session that waits for input, and after how long? With parking disabled, no automatic release deadline exists (CARD-1083).";
        const string reviewChecklist =
            "For changed input waits: what releases the waiting session, after how long? Parking disabled means no automatic release deadline (CARD-1083).";
        var plan = InstructionBundles.TextOf(InstructionBundles.StagePlan);
        PinSentence(plan, planChecklist, "c1065-release-question");
        var review = InstructionBundles.TextOf(InstructionBundles.StageReview);
        PinSentence(review, reviewChecklist, "c1083-review-deadline");
        plan.ShouldNotContain("Today nothing", Case.Sensitive, "c1083-plan-no-today-nothing");
        review.ShouldNotContain("Today nothing", Case.Sensitive, "c1083-review-no-today-nothing");
    }

    /// <summary>
    /// CARD-1083 V-3. Embedded orchestrator text states the seat, the answer verbs, and the
    /// compressed report contract. Expected sentences are literals, not quotations of the plan.
    /// </summary>
    [Test]
    public void C1083_OrchestratorExplainsBlockedSeatsAndAnswerVerbs()
    {
        var text = Collapse(InstructionBundles.TextOf(InstructionBundles.Orchestrator));
        const string report =
            "A delegate reports `[antiphon-report:<id> done|blocked|failed]`; `report=unmarked` is unverified. "
            + "Blocked notes carry `reason:` / `asks:` / `authority:` / `next:`. Use continue <id> only for a "
            + "Blocked question with standing authority; otherwise reply if you can answer, else surface asks: "
            + "now; never NO_REPLY a blocked note. Dispatch pre-approved sequences with "
            + "--authority \"<the user's own words>\"; keep the work delegated.";
        const string seat =
            "A live Blocked child keeps its runner seat; Reply resumes work without freeing it. "
            + "Parking defaults off (BlockedTaskParking:Enabled=false); do not assume a release deadline. "
            + "Answer or surface it before leaving. At capacity read GET /api/session-runners/{id}/slots: "
            + "a live Blocked owner reads orphan=false with its park field; orphan=true is not a count of free seats.";
        const string refine =
            "Steer Queued, Dispatched or Working tasks with refine <taskId> \"one sentence\". "
            + "Use reply for a Blocked task; refine returns 409 there.";
        PinSentence(text, report, "c1083-orchestrator-report");
        PinSentence(text, seat, "c1083-orchestrator-seat");
        PinSentence(text, refine, "c1083-orchestrator-refine");
        text.ShouldNotContain("A delegate's own report closes with", Case.Sensitive, "c1083-orchestrator-no-old-report");
        text.ShouldNotContain("Taking the work back is the failure mode", Case.Sensitive, "c1083-orchestrator-no-take-back");
        text.ShouldNotContain("If the spec sharpens", Case.Sensitive, "c1083-orchestrator-no-sharpen");
        text.ShouldNotContain("Reply frees the runner seat", Case.Sensitive, "c1083-orchestrator-no-reply-frees");
        text.ShouldContain("BlockedTaskParking:Enabled=false", Case.Sensitive, "c1083-orchestrator-default-off");
    }

    /// <summary>
    /// CARD-1083 V-6. Disk source, after the same LF+Trim normalisation the catalog uses, is the
    /// embedded resource. A source edit without a rebuild fails this; two aliases of one object would not.
    /// </summary>
    [Test]
    public void C1083_EmbeddedBundlesMatchSourceAndRenderedHeaders()
    {
        foreach (var key in new[]
        {
            InstructionBundles.Orchestrator,
            InstructionBundles.DelegateBasics,
            InstructionBundles.StagePlan,
            InstructionBundles.StageReview,
            InstructionBundles.BoardApi,
        })
        {
            var source = File.ReadAllText(Path.Combine(
                DelegateScriptRunner.RepoRoot, "server", "Bundles", key + ".md"));
            var normalised = source.ReplaceLineEndings("\n").Trim();
            var version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalised)))
                .ToLowerInvariant()[..8];
            var bundle = InstructionBundles.Get(key);
            bundle.Text.ShouldBe(normalised, key + "-text");
            bundle.Version.ShouldBe(version, key + "-version");
            bundle.Header.ShouldBe($"[bundle:{key} v{version}]", key + "-header");
            bundle.Render().ShouldBe(bundle.Header + "\n" + bundle.Text, key + "-rendered");
        }

        void ContainsRendered(AgentTaskKind kind, AgentTaskRole role, string key, string[]? attached = null)
        {
            var composed = InstructionBundleComposer.Compose(
                InstructionBundles.ForDelegate(kind, role, attached)).Text;
            // CARD-1213: each listed key holds its composition's first {{GIT-COMMON}}, if any.
            composed.ShouldContain(C1213Expected.FirstUse(InstructionBundles.Get(key).Render()), Case.Sensitive, key + "-composed");
        }

        ContainsRendered(AgentTaskKind.Orchestrator, AgentTaskRole.Plan, InstructionBundles.Orchestrator);
        ContainsRendered(AgentTaskKind.Worker, AgentTaskRole.Plan, InstructionBundles.StagePlan);
        ContainsRendered(AgentTaskKind.Worker, AgentTaskRole.Review, InstructionBundles.StageReview);
        ContainsRendered(AgentTaskKind.Worker, AgentTaskRole.Plan, InstructionBundles.DelegateBasics);
        ContainsRendered(AgentTaskKind.Worker, AgentTaskRole.Plan, InstructionBundles.BoardApi,
            [InstructionBundles.BoardApi]);
    }

    // ---- CARD-1213 S2: shipped compositions carry git-common (V-9/R-9) -------------------------

    private static readonly AgentTaskRole[] C1213NonSpecialistRoles =
    [
        AgentTaskRole.Custom, AgentTaskRole.Plan, AgentTaskRole.Code, AgentTaskRole.Review, AgentTaskRole.Debug,
        AgentTaskRole.Coverage, AgentTaskRole.Docs, AgentTaskRole.Commit, AgentTaskRole.Test, AgentTaskRole.Deploy,
        AgentTaskRole.Merge, AgentTaskRole.Investigate, AgentTaskRole.TestDesign, AgentTaskRole.Mutation,
    ];

    private static readonly AgentTaskRole[] C1213SpecialistRoles =
        [AgentTaskRole.Check, AgentTaskRole.Distill, AgentTaskRole.Diagnose];

    private static readonly (string Label, string Sentence)[] C1213GitContract =
    [
        ("contract-assigned-branch", "- Use only the assigned branch (feat/card-<n>-<stage>-<8hex> or legacy feat/card-task-<8hex>); never create, rename or switch branches."),
        ("contract-commit-push", "- Commit each slice with its real outcome; push after every commit with `git push origin HEAD:refs/heads/<branch>`. Report full 40-hex SHAs."),
        ("contract-no-target-merge", "- Merge the target only as Merge, once per attempt under CARD-2086 (docs/orchestration-loop.md)."),
        ("contract-no-rewrite", "Never rebase, amend, reset or force-push a pushed commit; landing rebases."),
        ("contract-test-first", "- Commit the failing test before its fix, and commit before any long test run, even as WIP."),
        ("contract-review-freeze", "- A branch under Review is frozen for everyone, its author included, until Review settles; Review never checks out, rebases, commits to or pushes its subject branch."),
        ("contract-merge-tree", "- Report `git merge-tree --write-tree origin/master HEAD` after `git fetch origin master`. Require clean."),
        ("contract-push-retry", "- On a push `error in commit_refs`: wait, `git fetch`, check the tip with `git ls-remote`, retry at most three times; never force."),
        ("contract-evidence-custody", "- No secrets in commits, logs or reports. Generated evidence stays gitignored. Code and Review run scripts/antiphon evidence-diff --base <base>."),
    ];

    [Test]
    public void C1213_RoleCompositionsResolve()
    {
        C1213NonSpecialistRoles.Concat(C1213SpecialistRoles).Order()
            .ShouldBe(Enum.GetValues<AgentTaskRole>().Order(), "role-list-complete");
        var fragment = InstructionFragments.Get(InstructionFragments.GitCommon);
        foreach (var kind in new[] { AgentTaskKind.Worker, AgentTaskKind.Orchestrator })
        foreach (var role in C1213NonSpecialistRoles)
        {
            var text = InstructionBundleComposer.Compose(InstructionBundles.ForDelegate(kind, role)).Text;
            text.ShouldNotContain("{{", Case.Sensitive, $"role-unresolved {kind}/{role}");
            CountOccurrences(text, fragment.Render()).ShouldBe(1, $"role-git-common-once {kind}/{role}");
            CountOccurrences(text, fragment.Header + "\n").ShouldBe(1, $"role-git-common-header-once {kind}/{role}");
        }
        foreach (var role in C1213SpecialistRoles)
            InstructionBundleComposer.Compose(InstructionBundles.ForDelegate(AgentTaskKind.Worker, role)).IsEmpty
                .ShouldBeTrue($"role-specialist-empty {role}");
    }

    /// <summary>
    /// S2 amendment: stage-review cannot hold the placeholder (TaskPlatformGuidanceTests pins it at
    /// 2,480 chars; it is 2,475), so in the production Review order the read-only override precedes
    /// git-common, and git-common itself says stage rules narrow it and freezes the subject branch.
    /// </summary>
    [Test]
    public void C1213_ReviewOverrideFollowsFragment()
    {
        var fragment = InstructionFragments.Get(InstructionFragments.GitCommon);
        InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Review)
            .ShouldBe([InstructionBundles.StageReview, InstructionBundles.DelegateBasics], "review-role-map");
        var text = InstructionBundleComposer.Compose(
            InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Review)).Text;

        var review = text.IndexOf("[bundle:stage-review v", StringComparison.Ordinal);
        var readOnly = text.IndexOf("INVARIANTS: Read-only, including PCs; fix nothing.", StringComparison.Ordinal);
        var basics = text.IndexOf("[bundle:delegate-basics v", StringComparison.Ordinal);
        var common = text.IndexOf(fragment.Render(), StringComparison.Ordinal);
        review.ShouldBe(0, "review-order-stage-first");
        readOnly.ShouldBeGreaterThan(review, "review-order-override-in-stage");
        basics.ShouldBeGreaterThan(readOnly, "review-order-basics-after-override");
        common.ShouldBeGreaterThan(basics, "review-order-fragment-in-basics");
        var body = text[common..];
        PinSentence(body, "INVARIANTS (stage rules may narrow, never widen):", "review-order-stage-precedence");
        PinSentence(body, "Review never checks out, rebases, commits to or pushes its subject branch.", "review-order-subject");
    }

    [Test]
    public void C1213_GitContractPins()
    {
        var compositions = new (string Label, string Text)[]
        {
            ("code", InstructionBundleComposer.Compose(InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Code)).Text),
            ("debug", InstructionBundleComposer.Compose(InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Debug)).Text),
            ("review", InstructionBundleComposer.Compose(InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Review)).Text),
            ("mutation", InstructionBundleComposer.Compose(InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Mutation)).Text),
            ("orchestrator", InstructionBundleComposer.Compose(InstructionBundles.ForDelegate(AgentTaskKind.Orchestrator, AgentTaskRole.Plan)).Text),
        };
        foreach (var (composition, text) in compositions)
        foreach (var (label, sentence) in C1213GitContract)
        {
            PinSentence(text, sentence, $"{label} {composition}");
            CountOccurrences(text, sentence).ShouldBe(1, $"{label} {composition} once");
        }
        InstructionBundles.TextOf(InstructionBundles.Orchestrator)
            .ShouldContain("Delegates carry git-common; never restate git rules in briefs.", Case.Sensitive, "contract-orchestrator-briefs");
    }

    [Test]
    public void C2086_Only_own_branch_Merge_can_absorb_one_master_advance()
    {
        var merge = InstructionBundleComposer.Compose(
            InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Merge)).Text;
        merge.ShouldContain("Merge the target only as Merge, once per attempt under CARD-2086 (docs/orchestration-loop.md).",
            Case.Sensitive);

        var procedure = C1011Read("docs/orchestration-loop.md");
        var start = procedure.IndexOf("<a id=\"merge-master-moves-card-2086\"></a>", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        var end = procedure.IndexOf("<a id=", start + 1, StringComparison.Ordinal);
        end.ShouldBeGreaterThan(start);
        var text = Collapse(procedure[start..end]);
        text.ShouldContain("A Merge-role Worktree task integrating into master may merge the updated `origin/master` into its own assigned branch once per attempt.",
            Case.Sensitive);
        text.ShouldContain("Hold lands that touch a running Merge's area", Case.Sensitive);
        text.ShouldContain("Honor pre-authorization in the Merge goal", Case.Sensitive);
        text.ShouldContain("clean or reports only the pin, roster, and index paths listed below", Case.Sensitive);
        text.ShouldContain("1. Recompute `policyHash`", Case.Sensitive);
        text.ShouldContain("2. Recompute `PinnedInputDigest`", Case.Sensitive);
        text.ShouldContain("3. Regenerate `tests/derived-impact-index.json`", Case.Sensitive);
        text.ShouldContain("rerun `land-graph-audit --check` and the final-tree checks at the new tip", Case.Sensitive);
        text.ShouldContain("A second advance in the same attempt stops Blocked", Case.Sensitive);
    }

    [Test]
    public void C1213_StageExceptionsRemain()
    {
        var fragment = InstructionFragments.Get(InstructionFragments.GitCommon);
        var mutation = InstructionBundleComposer.Compose(
            InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Mutation)).Text;
        const string sourceLanding = "SOURCELANDING MUTATION EXCEPTION: never commit/push from the snapshot";
        const string overrides = "This exception overrides the generic commit/push and amendment rules below.";
        PinSentence(mutation, sourceLanding, "stage-exception-mutation");
        PinSentence(mutation, overrides, "stage-exception-mutation-overrides");
        mutation.IndexOf(overrides, StringComparison.Ordinal)
            .ShouldBeLessThan(mutation.IndexOf(fragment.Render(), StringComparison.Ordinal), "stage-exception-mutation-before-common");

        var review = InstructionBundleComposer.Compose(
            InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Review)).Text;
        const string subject = "Review never checks out, rebases, commits to or pushes its subject branch.";
        PinSentence(review, subject, "stage-exception-review-subject");
        PinSentence(review, "INVARIANTS: Read-only, including PCs; fix nothing.", "stage-exception-review-read-only");
    }

    private static string Collapse(string text) =>
        string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static void PinSentence(string text, string sentence, string label)
    {
        text.ShouldContain(sentence, Case.Sensitive, label);
        var removed = text.Replace(sentence, "", StringComparison.Ordinal);
        removed.ShouldNotBe(text, label + "-present");
        Should.Throw<ShouldAssertException>(() => removed.ShouldContain(sentence, Case.Sensitive, label));
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0;
             i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
            count++;
        return count;
    }
}
