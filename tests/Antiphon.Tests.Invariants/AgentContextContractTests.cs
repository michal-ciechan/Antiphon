using System.Text.RegularExpressions;
using Antiphon.Tests.TestHelpers;
using Markdig;
using Markdig.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-0254 keeps the universal instruction file inside Codex's default project-document budget.
/// The file is a routing index, so every local owner it names must continue to exist.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public class AgentContextContractTests
{
    private const int AgentContextByteLimit = 24_576;
    private const RegexOptions GuideMatching = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex SourceSwitch = new(@"(?<![\w-])(?:--clean-source|-CleanSource|--strict-source|-StrictSource)\b", GuideMatching);
    private static readonly Regex ScratchCommand = new(@"\bnew-review-scratch(?:\.ps1)?\s+(?:--task-id|-TaskId)\b", GuideMatching);
    private static readonly Regex ExtraCheckout = new(
        @"\bgit\s+(?:-[Cc]\s+\S+\s+)*(?:clone|worktree\s+add)\b|"
        + @"\b(?:fresh|clean|scratch|isolated|separate|temporary|disposable|pristine|detached)[\s-]+(?:git[\s-]+)?(?:clone|checkout)s?\b|"
        + @"\b(?:review|checkpoint|verification|evidence)[\s-]+scratch[\s-]+(?:worktree|container)s?\b|"
        + @"\b(?:scratch|temporary|disposable|detached)[\s-]+worktrees?\b|"
        + @"\b(?:checkouts?|worktrees?|clones?|copy|copies|source tree)\b[^.!?\n]{0,70}\b(?:under|in|into)\s+`?/tmp\b",
        GuideMatching);
    private static readonly Regex VerificationContext = new(@"\b(?:checkpoints?|verification|verify|evidence|receipts?)\b", GuideMatching);
    private static readonly Regex Paragraph = new(@"(?m)(?:^[^\S\r\n]*\S[^\r\n]*(?:\r?\n|$))+");
    private const string RunnerProvisioningParagraph =
        "The runner's repository (`PhoneHome__RunnerRepository`, default `/work/repos/antiphon` on the `work` volume) "
        + "is created lazily by the runner on the first workspace mirror: "
        + "an anonymous `git clone --filter=blob:none --no-checkout https://github.com/michal-ciechan/Antiphon.git` as uid 1654. "
        + "Fetches stay anonymous HTTPS; only pushes go over SSH with the deploy key.";

    // Exempt an exact excerpt at its path. A second match beside the excerpt still fails.
    private static readonly (string Path, string Text, string Reason)[] CheckpointGuidanceExceptions =
    [
        ("docs/testing-and-build.md", "`--clean-source` and the PowerShell `-CleanSource` switch are deprecated no-ops.",
            "Compatibility note for pre-CARD-2274 callers."),
        ("scripts/run-checkpoint.ps1", "-CleanSource is a deprecated no-op.",
            "PowerShell compatibility note."),
        ("scripts/run-checkpoint.ps1", "if ($CleanSource) { $row.Add('--clean-source') }",
            "Compatibility forwarding to the deprecated no-op."),
        ("tools/Antiphon.Checkpoints/Program.cs", """(runtime.Output ?? Console.Out).WriteLine("NOTE: --clean-source is deprecated and has no effect. Run the checkpoint in your own worktree.");""",
            "Compatibility diagnostic for the deprecated option."),
        ("docs/orchestration-loop.md", "Produce the invariant receipts with `scripts/antiphon checkpoints run --plan <plan.md> --expected-source-sha <sha> --strict-source`.",
            "Merge invariant receipt procedure."),
        ("docs/release-gates.md", "On native Windows at that candidate, verify a clean checkout, expected SHA,",
            "Native Windows rc candidate prerequisites."),
        ("docs/testing-and-build.md", "Merge invariant producers must pass `--strict-source` so their receipts carry\nexplicit `sourceMode=strict`.",
            "Merge invariant receipt requirement."),
        ("docs/testing-and-build.md", "Use `--strict-source` (PowerShell `-StrictSource`) for other Merge or rc/nightly checkpoints",
            "Strict inventory for release checkpoints."),
        ("docs/testing-and-build.md", "For Merge or rc standalone rows that require detachment, use `--strict-source detached --expected-source-sha <full SHA>`",
            "Tool-owned detached source mode for release rows."),
        ("docs/testing-and-build.md", "Strict source inventory per scheduled Merge or rc build (`run`/`start --strict-source`, CARD-1241).",
            "Release inventory mechanics."),
        ("docs/testing-and-build.md", "For a Merge or rc plan, write the manifest with `import --plan <plan> --out <file>`, add `admissionHash: strict` under `build:` and run it with `--strict-source`.",
            "Strict admission configuration for release plans."),
        ("scripts/run-checkpoint.ps1", "Use -StrictSource for Merge or rc/nightly qualification.",
            "PowerShell release-mode help."),
        ("scripts/run-checkpoint.ps1", "if ($StrictSource) { $row.Add('--strict-source') }",
            "PowerShell forwarding for release callers."),
        ("tools/Antiphon.Checkpoints/Program.cs", "Merge and rc/nightly qualification may use --strict-source. Standalone release rows may use --strict-source detached.",
            "CLI release-mode help."),
        ("tools/Antiphon.Checkpoints/Program.cs", "run and start accept --strict-source without a value",
            "Parser error for an unsupported strict-mode argument."),
        ("docs/testing-and-build.md", "For failure attribution, `--baseline <ref>` runs a diagnostic in a tool-owned detached worktree at the base commit",
            "Tool-managed diagnosis against a prior commit without crediting a task receipt."),
        ("server/Bundles/delegate-basics.md", "Use detached worktrees at the same committed branch tip",
            "Independent unsourced Mutation shards. Ordinary checkpoint rows use the assigned worktree."),
        ("scripts/lib/Antiphon.Nightly/ReviewScratch.cs", "new-review-scratch --task-id <guid> --owner-worktree <dir> [--temp-root <dir>] (legacy registration)",
            "Legacy command synopsis for existing callers."),
        ("docs/docker-stack.md", "the deploy seed `git clone --filter=blob:none --no-checkout`",
            "Runner repository provisioning and retirement audit."),
        ("docs/docker-stack.md", "A worktree the runner registered under its `/tmp`",
            "Read-only retirement audit of an already registered runner worktree."),
        ("docs/docker-stack.md", "A worktree registered anywhere else outside the work volume, under `/tmp`",
            "Scope of the existing retirement audit."),
        ("docs/docker-stack.md", "| Registered review scratch checkout | 24 hours | Registered temp name, absent owner mirror, terminal owner, clean standalone clone with live-origin publication proof. |",
            "Retention rules for existing residue."),
        ("docs/bootstrap.md", "A fresh clone is not evidence that this task or real chat is configured.",
            "Bootstrap warning about local chat configuration."),
        ("docs/cli-upgrade.md", "scratch worktree a review left under the runner's `/tmp`",
            "Historical rollout refusal and recovery."),
        (".claude/skills/antiphon-cli-upgrade/SKILL.md", "or a nested scratch worktree (CARD-2043, one fresh preview and apply, then Debug).",
            "Historical rollout refusal and recovery."),
        ("docs/toonsharp-latest-spec-antiphon-assessment.md", "the clean clone baseline below is the authoritative local file inspection used for this document.",
            "Historical assessment of another repository."),
    ];

    [Test]
    public void the_universal_agent_context_stays_within_the_raw_utf8_byte_budget()
    {
        var bytes = File.ReadAllBytes(Path.Combine(FindRepoRoot(), "AGENTS.md"));
        var crlfByteCount = bytes.Length;
        for (var index = 0; index < bytes.Length; index++)
        {
            if (bytes[index] == '\n' && (index == 0 || bytes[index - 1] != '\r'))
                crlfByteCount++;
        }

        crlfByteCount.ShouldBeLessThanOrEqualTo(
            AgentContextByteLimit,
            "AGENTS.md is loaded by every project-facing agent and must fit in raw UTF-8 bytes on CRLF checkouts");
    }

    [Test]
    public void every_local_owner_document_named_by_the_routing_index_exists()
    {
        var root = FindRepoRoot();
        var core = File.ReadAllText(Path.Combine(root, "AGENTS.md"));
        var owners = Regex.Matches(core, @"\]\((docs/[^)]+\.md)\)")
            .Select(match => match.Groups[1].Value.Replace('/', Path.DirectorySeparatorChar))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        owners.ShouldNotBeEmpty("the universal core must route a reader to living owner documents");
        var missing = owners
            .Where(owner => !File.Exists(Path.Combine(root, owner)))
            .ToArray();

        missing.ShouldBeEmpty("every document named by AGENTS.md's routing index must exist");
    }

    [Test]
    [ParallelLimiter<GitProcessSpawnLimit>]
    public void task_checkpoint_guides_use_the_assigned_worktree()
    {
        var root = FindRepoRoot();
        var paths = MergeArtifactPaths.ReadTracked(root);
        var guidance = paths.Where(IsAgentGuidance).ToArray();
        guidance.ShouldContain("docs/testing-and-build.md");
        guidance.ShouldContain("server/Bundles/stage-code.md");
        guidance.ShouldContain("scripts/lib/Antiphon.Nightly/CheckpointTool.cs");
        var violations = FindCheckpointGuidanceViolations(paths, path => File.ReadAllText(Path.Combine(root, path)));

        violations.ShouldBeEmpty("Run task checkpoints in the assigned worktree using head-mode receipts. "
            + "Reserve strict proof for Merge and rc.\n" + string.Join('\n', violations));
    }

    [Test]
    [Arguments("\n")]
    [Arguments("\r\n")]
    public void checkpoint_context_follows_markdown_sections_lists_and_fences(string lineEnding)
    {
        const string guide = """
            ### Task checkpoints

            1. Make a fresh clone.

            #### Commands

            ```sh
            # Setup

            git clone example
            ```

            1. Prepare the source.

               - Add a detached worktree.

            ### Initial setup

            Make a fresh clone.

            - Run task verification.

              Make a clean clone.

              ```sh
              git worktree add ../scratch
              ```

            - Make a fresh clone.

            ```sh
            # Verification

            git clone example
            ```
            """;

        var violations = FindCheckpointGuidanceViolations(["README.md"], _ => guide.ReplaceLineEndings(lineEnding));

        violations.ShouldBe([
            "README.md:3: fresh clone",
            "README.md:10: git clone",
            "README.md:15: detached worktree",
            "README.md:23: clean clone",
            "README.md:26: git worktree add",
            "README.md:34: git clone",
        ]);
    }

    [Test]
    public void checkpoint_context_carries_from_prose_into_the_introduced_block()
    {
        const string guide = """
            ### Initial setup

            For task checkpoints:
            1. Make a fresh clone.

            2. Use a detached worktree.

            Prepare the next task checkpoint
            ```sh
            git clone example
            ```

            Make a fresh clone.
            """;

        var violations = FindCheckpointGuidanceViolations(["README.md"], _ => guide);

        violations.ShouldBe([
            "README.md:4: fresh clone",
            "README.md:6: detached worktree",
            "README.md:10: git clone",
        ]);
    }

    [Test]
    public void checkpoint_guidance_reports_copied_runner_provisioning_command()
    {
        const string guide = """
            For task checkpoints, run an anonymous `git clone --filter=blob:none --no-checkout https://github.com/michal-ciechan/Antiphon.git` as uid 1654.

            ### Task checkpoints

            Run an anonymous `git clone --filter=blob:none --no-checkout https://github.com/michal-ciechan/Antiphon.git` as uid 1654.
            """;

        var violations = FindCheckpointGuidanceViolations(["docs/docker-stack.md"], _ => guide);

        violations.ShouldBe(["docs/docker-stack.md:1: git clone", "docs/docker-stack.md:5: git clone"]);
    }

    [Test]
    public void checkpoint_guidance_reports_a_verbatim_provisioning_paragraph_outside_its_section()
    {
        const string path = "docs/docker-stack.md";
        var guide = $"""
            # Self-contained Docker stack (CARD-0590)

            ## Shared server2 runner caches (CARD-0849)

            ### Runner checkout: lazy clone and deploy verification (CARD-0631)

            {RunnerProvisioningParagraph}

            ### Task checkpoints

            {RunnerProvisioningParagraph}

            ## Another verification section

            ### Runner checkout: lazy clone and deploy verification (CARD-0631)

            {RunnerProvisioningParagraph}
            """;

        FindCheckpointGuidanceViolations([path], _ => guide)
            .ShouldBe([$"{path}:11: git clone", $"{path}:17: git clone"]);
    }

    [Test]
    public void checkpoint_guidance_keeps_exact_release_and_deprecation_exceptions()
    {
        const string guide = """
            ### Task checkpoints

            `--clean-source` and the PowerShell `-CleanSource` switch are deprecated no-ops. Pass `--clean-source` for task checkpoints.

            Merge invariant producers must pass `--strict-source` so their receipts carry
            explicit `sourceMode=strict`.

            For Merge or rc standalone rows that require detachment, use `--strict-source detached --expected-source-sha <full SHA>`
            """;

        var violations = FindCheckpointGuidanceViolations(["docs/testing-and-build.md"], _ => guide);

        violations.ShouldBe(["docs/testing-and-build.md:3: --clean-source"]);
    }

    [Test]
    public void checkpoint_guidance_scans_the_cli_usage_producer()
    {
        const string producer = "scripts/lib/Antiphon.Nightly/CheckpointTool.cs";
        const string source = """
            public const string Usage = "checkpoints <verb> [arguments...] (pass --clean-source for task checkpoints)";
            """;

        var violations = FindCheckpointGuidanceViolations([producer], _ => source);

        violations.ShouldBe([$"{producer}:1: --clean-source"]);
    }

    private static IReadOnlyList<string> FindCheckpointGuidanceViolations(IEnumerable<string> paths, Func<string, string> readText)
    {
        var violations = new List<string>();

        foreach (var path in paths.Where(IsAgentGuidance).Order(StringComparer.Ordinal))
        {
            var text = readText(path).ReplaceLineEndings("\n");
            var document = path.EndsWith(".md", StringComparison.Ordinal) ? Markdown.Parse(text) : null;
            var checkpointBlocks = document is null ? null : CheckpointBlocks(document, text, inheritedContext: false).ToArray();
            var provisioningStart = path == "docs/docker-stack.md" ? RunnerProvisioningStart(document!, text) : null;
            foreach (Match paragraph in Paragraph.Matches(text))
            {
                var content = paragraph.Value;
                var matches = SourceSwitch.Matches(content).Concat(ScratchCommand.Matches(content));
                if (checkpointBlocks is not null)
                {
                    matches = matches.Concat(ExtraCheckout.Matches(content).Where(match =>
                    {
                        var start = paragraph.Index + match.Index;
                        return checkpointBlocks.Any(span => span.Start <= start && start + match.Length - 1 <= span.End);
                    }));
                }
                else if (VerificationContext.IsMatch(content))
                    matches = matches.Concat(ExtraCheckout.Matches(content));

                foreach (var match in matches.OrderBy(match => match.Index))
                {
                    if (IsCheckpointGuidanceException(path, content, match, paragraph.Index == provisioningStart))
                        continue;

                    var line = 1 + text.AsSpan(0, paragraph.Index + match.Index).Count('\n');
                    violations.Add($"{path}:{line}: {match.Value.ReplaceLineEndings(" ")}");
                }
            }
        }

        return violations.Distinct().ToArray();
    }

    private static IEnumerable<SourceSpan> CheckpointBlocks(ContainerBlock container, string text, bool inheritedContext)
    {
        var checkpointHeadings = new Stack<int>();
        Block? previous = null;
        foreach (var block in container)
        {
            if (block is HeadingBlock heading)
            {
                while (checkpointHeadings.TryPeek(out var level) && level >= heading.Level)
                    checkpointHeadings.Pop();
                if (HasVerificationContext(heading, text))
                    checkpointHeadings.Push(heading.Level);
            }

            var inContext = inheritedContext || checkpointHeadings.Count > 0
                || (block is ListBlock or FencedCodeBlock
                    && previous is ParagraphBlock paragraph && HasVerificationContext(paragraph, text));
            previous = block;
            if (block is ContainerBlock child)
            {
                if (child is ListItemBlock { Count: > 0 } && child[0] is ParagraphBlock introduction)
                    inContext |= HasVerificationContext(introduction, text);

                foreach (var span in CheckpointBlocks(child, text, inContext))
                    yield return span;
            }
            else if (inContext || HasVerificationContext(block, text))
            {
                yield return block.Span;
            }
        }
    }

    private static bool HasVerificationContext(Block block, string text) =>
        VerificationContext.IsMatch(text.AsSpan(block.Span.Start, block.Span.Length));

    private static int? RunnerProvisioningStart(MarkdownDocument document, string text)
    {
        string[] expectedHeadings =
        [
            "# Self-contained Docker stack (CARD-0590)",
            "## Shared server2 runner caches (CARD-0849)",
            "### Runner checkout: lazy clone and deploy verification (CARD-0631)",
        ];
        var headings = new Stack<HeadingBlock>();
        foreach (var block in document)
        {
            if (block is HeadingBlock heading)
            {
                while (headings.TryPeek(out var previous) && previous.Level >= heading.Level)
                    headings.Pop();
                headings.Push(heading);
            }
            else if (block is ParagraphBlock
                && text.AsSpan(block.Span.Start, block.Span.Length).SequenceEqual(RunnerProvisioningParagraph)
                && headings.Reverse().Select(h => text.Substring(h.Span.Start, h.Span.Length)).SequenceEqual(expectedHeadings))
            {
                return block.Span.Start;
            }
        }

        return null;
    }

    private static bool IsCheckpointGuidanceException(string path, string paragraph, Match match, bool originalProvisioning)
    {
        if (originalProvisioning && paragraph.TrimEnd('\n') == RunnerProvisioningParagraph)
            return true;

        foreach (var entry in CheckpointGuidanceExceptions)
        {
            if (entry.Path != path)
                continue;

            var start = paragraph.IndexOf(entry.Text, StringComparison.Ordinal);
            if (start >= 0 && match.Index >= start && match.Index + match.Length <= start + entry.Text.Length)
                return true;
        }

        return false;
    }

    private static bool IsAgentGuidance(string path)
    {
        if (path is "AGENTS.md" or "CLAUDE.md" or "TESTING.md" or "README.md" or "scripts/run-checkpoint.ps1"
            or "tools/Antiphon.Checkpoints/Program.cs" or "tools/Antiphon.Checkpoints/BuildConfinement.cs")
            return true;

        if (path.EndsWith(".md", StringComparison.Ordinal))
            return path.StartsWith(".claude/skills/", StringComparison.Ordinal)
                || path.StartsWith("server/Bundles/", StringComparison.Ordinal)
                // Card artifacts and investigations record particular runs. Standing guides live outside them.
                || (path.StartsWith("docs/", StringComparison.Ordinal)
                    && !path.StartsWith("docs/cards/", StringComparison.Ordinal)
                    && !path.StartsWith("docs/investigations/", StringComparison.Ordinal)
                    && !path.StartsWith("docs/superpowers/", StringComparison.Ordinal));

        return (path.StartsWith("scripts/lib/Antiphon.Scripts/", StringComparison.Ordinal) && path.EndsWith(".cs", StringComparison.Ordinal))
            || path is "scripts/lib/Antiphon.Nightly/CheckpointTool.cs"
            or "scripts/lib/Antiphon.Nightly/ReviewScratch.cs"
            or "server/Application/Core/PipelineDefinitions.cs"
            or "server/Application/Services/InstructionBundles.cs"
            or "server/Application/Services/AgentTaskDispatcher.cs"
            or "server/Application/Services/AgentTaskReplyService.cs"
            or "server/Application/Services/DelegationReportFormatter.cs"
            or "server/Application/Services/DispatchBriefEvidence.cs";
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Antiphon.sln")))
            directory = directory.Parent;

        return directory?.FullName
            ?? throw new DirectoryNotFoundException("Could not locate the Antiphon repository root.");
    }
}
