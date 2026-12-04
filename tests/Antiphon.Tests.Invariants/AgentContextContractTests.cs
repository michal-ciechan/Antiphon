using System.Text.RegularExpressions;
using Antiphon.Tests.TestHelpers;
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
    private static readonly Regex ExtraCheckout = new(
        @"\bgit\s+(?:-C\s+\S+\s+)?(?:clone|worktree\s+add)\b|"
        + @"\b(?:fresh|clean|scratch|isolated|separate|temporary|disposable|pristine|detached)[\s-]+(?:git[\s-]+)?(?:clone|checkout)s?\b|"
        + @"\b(?:scratch|temporary|disposable|detached)[\s-]+worktrees?\b|"
        + @"\b(?:checkouts?|worktrees?|copies)\b[^.!?\n]{0,70}\b(?:under|in|into)\s+`?/tmp\b",
        GuideMatching);
    private static readonly Regex VerificationContext = new(@"\b(?:checkpoints?|verification|verify|evidence|receipts?)\b", GuideMatching);
    private static readonly Regex Paragraph = new(@"(?m)(?:^[^\S\r\n]*\S[^\r\n]*(?:\r?\n|$))+");

    // Match individual lines by path and exact text so an adjacent recommendation still fails.
    private static readonly (string Path, string Line, string Reason)[] CheckpointGuidanceExceptions =
    [
        ("docs/testing-and-build.md", "`--clean-source` and the PowerShell `-CleanSource` switch are deprecated no-ops.",
            "Compatibility note for pre-CARD-2274 callers."),
        ("scripts/run-checkpoint.ps1", "if ($CleanSource) { $row.Add('--clean-source') }",
            "Compatibility forwarding to the deprecated no-op."),
        ("scripts/run-checkpoint.ps1", "if ($StrictSource) { $row.Add('--strict-source') }",
            "PowerShell forwarding for release callers."),
        ("tools/Antiphon.Checkpoints/Program.cs", """(runtime.Output ?? Console.Out).WriteLine("NOTE: --clean-source is deprecated and has no effect. Run the checkpoint in your own worktree.");""",
            "Compatibility diagnostic for the deprecated option."),
    ];

    [Test]
    public void the_universal_agent_context_stays_within_the_raw_utf8_byte_budget()
    {
        var bytes = File.ReadAllBytes(Path.Combine(FindRepoRoot(), "AGENTS.md"));

        bytes.Length.ShouldBeLessThanOrEqualTo(
            AgentContextByteLimit,
            "AGENTS.md is loaded by every project-facing agent; measure raw UTF-8 bytes, not characters");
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
        var paths = MergeArtifactPaths.ReadTracked(root).Where(IsAgentGuidance).Order(StringComparer.Ordinal).ToArray();
        paths.ShouldContain("docs/testing-and-build.md");
        paths.ShouldContain("server/Bundles/stage-code.md");
        var violations = new List<string>();

        foreach (var path in paths)
        {
            var text = File.ReadAllText(Path.Combine(root, path)).ReplaceLineEndings("\n");
            var lines = text.Split('\n');
            foreach (Match paragraph in Paragraph.Matches(text))
            {
                var matches = SourceSwitch.Matches(paragraph.Value).Cast<Match>();
                if (VerificationContext.IsMatch(paragraph.Value))
                    matches = matches.Concat(ExtraCheckout.Matches(paragraph.Value).Cast<Match>());

                foreach (var offset in matches.Select(match => match.Index).Distinct().Order())
                {
                    var index = text.AsSpan(0, paragraph.Index + offset).Count('\n');
                    var line = lines[index].Trim();
                    if (!CheckpointGuidanceExceptions.Any(entry => entry.Path == path && entry.Line == line))
                        violations.Add($"{path}:{index + 1}: {line}");
                }
            }
        }

        violations.ShouldBeEmpty("Run task checkpoints in the assigned worktree using head-mode receipts. "
            + "Reserve strict proof for Merge and rc.\n" + string.Join('\n', violations.Distinct()));
    }

    private static bool IsAgentGuidance(string path)
    {
        if (path is "AGENTS.md" or "CLAUDE.md" or "scripts/run-checkpoint.ps1"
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

        return path is "scripts/lib/Antiphon.Scripts/CheckpointsCommand.cs"
            or "server/Application/Core/PipelineDefinitions.cs"
            or "server/Application/Services/InstructionBundles.cs"
            or "server/Application/Services/AgentTaskDispatcher.cs"
            or "server/Application/Services/AgentTaskReplyService.cs";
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
