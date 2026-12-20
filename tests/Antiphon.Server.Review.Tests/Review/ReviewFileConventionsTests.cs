using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #142: the deterministic file-conventions step. Each config source (.gitattributes, .editorconfig, .yamllint), their
/// precedence, inference from sibling files, the LF to CRLF flip that is always reported, final newline, trailing whitespace
/// and indentation on added lines only, the anchor line, the severity settings, and the node's place on every path.
/// Also exercises the production step with base and head blobs from an in-memory code host.
/// </summary>
[Category("Unit")]
public class ReviewFileConventionsTests
{
    private const string FilePath = "tenants/web/values.yaml";
    private const string LfRule = "[*.yaml]\nend_of_line = lf\n";
    private const string FinalNewlineRule = "[*.yaml]\ninsert_final_newline = true\n";
    private const string NoFinalNewlineRule = "[*.yaml]\ninsert_final_newline = false\n";
    private const string LfWithFinalNewlineRules = "[*.yaml]\nend_of_line = lf\ninsert_final_newline = true\n";
    private const string LfBase = "image:\n  tag: 7.1.275\n";
    private const string LfHead = "image:\n  tag: 7.1.287\n";
    private const string CrlfBase = "image:\r\n  tag: 7.1.275\r\n";
    private const string CrlfHead = "image:\r\n  tag: 7.1.287\r\n";
    private const string BinaryBase = "\0image:\r\n  tag: 7.1.275";
    private static readonly CodeHostChangedFile Modified = new(FilePath, CodeHostFileStatus.Modified, 1, 1);

    [Test]
    public async Task Existing_crlf_under_an_lf_rule_is_not_a_finding_after_a_content_edit()
    {
        var output = await CheckAsync(Modified, CrlfBase, CrlfHead, LfRule);

        output.Findings.Select(finding => finding.Check).ShouldBeEmpty("CRLF was already present at base");
    }

    [Test]
    public async Task Existing_missing_final_newline_is_not_a_finding_after_a_content_edit()
    {
        var output = await CheckAsync(Modified, LfBase.TrimEnd('\n'), LfHead.TrimEnd('\n'), FinalNewlineRule);

        output.Findings.Select(finding => finding.Check).ShouldBeEmpty("the final newline was already missing at base");
    }

    [Test]
    public async Task Existing_final_newline_under_a_no_newline_rule_is_not_a_finding_after_a_content_edit()
    {
        var output = await CheckAsync(Modified, LfBase, LfHead, NoFinalNewlineRule);

        output.Findings.Select(finding => finding.Check).ShouldBeEmpty("the unwanted final newline was already present at base");
    }

    [Test]
    public async Task Added_crlf_under_an_lf_rule_is_a_finding()
    {
        var output = await CheckAsync(new(FilePath, CodeHostFileStatus.Added, 2, 0), null, CrlfHead, LfRule);

        var finding = output.Findings.ShouldHaveSingleItem();
        (finding.Check, finding.File, finding.Line).ShouldBe(("file-conventions/line-endings", FilePath, 1));
        finding.Title.ShouldBe("Line endings do not match the repository standard");
    }

    [Test]
    public async Task A_conforming_file_rewritten_to_crlf_is_a_finding_under_an_lf_rule()
    {
        var output = await CheckAsync(Modified, LfBase, CrlfHead, LfRule);

        var finding = output.Findings.ShouldHaveSingleItem();
        (finding.Check, finding.File, finding.Line).ShouldBe(("file-conventions/line-endings", FilePath, 1));
        finding.Title.ShouldBe("Line endings changed LF -> CRLF");
        finding.Body.ShouldContain("the repository standard is LF");
    }

    [Test]
    public async Task A_new_wrong_terminator_is_a_finding_even_without_a_baseline_line_ending_style()
    {
        var output = await CheckAsync(Modified, "tag: 7.1.275", "tag: 7.1.287\r\n", LfRule);

        output.Findings.ShouldHaveSingleItem().Check.ShouldBe("file-conventions/line-endings");
    }

    [Test]
    public async Task Removing_a_required_final_newline_is_a_finding()
    {
        var output = await CheckAsync(Modified, LfBase, LfHead.TrimEnd('\n'), FinalNewlineRule);

        var finding = output.Findings.ShouldHaveSingleItem();
        (finding.Check, finding.File, finding.Line).ShouldBe(("file-conventions/final-newline", FilePath, 2));
        finding.Title.ShouldBe("No newline at end of file");
    }

    [Test]
    public async Task Adding_a_prohibited_final_newline_is_a_finding()
    {
        var output = await CheckAsync(Modified, LfBase.TrimEnd('\n'), LfHead, NoFinalNewlineRule);

        var finding = output.Findings.ShouldHaveSingleItem();
        (finding.Check, finding.File, finding.Line).ShouldBe(("file-conventions/final-newline", FilePath, 2));
        finding.Title.ShouldBe("Newline at end of file");
    }

    [Test]
    public async Task Correcting_crlf_to_lf_under_an_lf_rule_has_no_convention_finding()
    {
        var output = await CheckAsync(Modified, CrlfBase, LfBase, LfRule);

        output.Findings.Select(finding => finding.Check).ShouldBeEmpty("the line-ending rewrite brings the file into compliance");
    }

    [Test]
    public void A_corrective_line_ending_rewrite_with_an_allowed_tag_bump_still_requires_normal_review()
    {
        var rule = new ReviewSimpleChangeRule { Id = "tag-bump", Files = ["tenants/**/values.yaml"], AllowedKeys = ["image.tag"] };
        var verdict = ReviewSimpleChange.Evaluate([new(FilePath, true, CrlfBase, LfHead)], [rule]);

        verdict.Simple.ShouldBeFalse();
        verdict.Broken.ShouldNotBeNull().ShouldContain("line endings changed CRLF -> LF");
    }

    [Test]
    public async Task Binary_attributes_skip_a_file_matching_the_editorconfig_rules()
    {
        var output = await CheckAsync(Modified, LfBase, CrlfHead, LfRule, gitAttributes: "*.yaml binary\n");

        output.Findings.ShouldBeEmpty();
        output.Summary.ShouldContain("1 skipped");
    }

    [Test]
    public async Task A_binary_base_cannot_hide_wrong_line_endings_or_a_missing_final_newline()
    {
        var output = await CheckAsync(Modified, BinaryBase, CrlfHead.TrimEnd('\r', '\n'), LfWithFinalNewlineRules);

        output.Findings.Select(finding => (finding.Check, finding.Line))
            .ShouldBe([("file-conventions/line-endings", 1), ("file-conventions/final-newline", 2)]);
    }

    [Test]
    public async Task A_conforming_text_head_is_checked_after_a_binary_base()
    {
        var output = await CheckAsync(Modified, BinaryBase, LfHead, LfWithFinalNewlineRules);

        output.Findings.ShouldBeEmpty();
        output.Summary.ShouldStartWith("No file-convention findings in 1 files");
    }

    [Test]
    public async Task A_nul_past_8_kb_disqualifies_the_base_as_text()
    {
        var before = new string('x', 8192) + BinaryBase;
        var output = await CheckAsync(Modified, before, CrlfHead.TrimEnd('\r', '\n'), LfWithFinalNewlineRules);

        output.Findings.Select(finding => (finding.Check, finding.Line))
            .ShouldBe([("file-conventions/line-endings", 1), ("file-conventions/final-newline", 2)]);
    }

    [Test]
    public async Task A_nul_past_8_kb_in_the_head_skips_the_file_even_with_a_text_base()
    {
        var after = new string('x', 8192) + BinaryBase;
        var output = await CheckAsync(Modified, LfBase, after, LfWithFinalNewlineRules);

        output.Findings.ShouldBeEmpty();
        output.Summary.ShouldStartWith("No file-convention findings in 0 files");
        output.Summary.ShouldContain("1 skipped");
    }

    [Test]
    public async Task A_base_over_the_text_size_limit_supplies_no_inherited_conventions()
    {
        var before = new string('x', 80) + CrlfBase.TrimEnd('\r', '\n');
        var output = await CheckAsync(Modified, before, CrlfHead.TrimEnd('\r', '\n'), LfWithFinalNewlineRules, maxFileChars: 80);

        output.Findings.Select(finding => (finding.Check, finding.Line))
            .ShouldBe([("file-conventions/line-endings", 1), ("file-conventions/final-newline", 2)]);
    }

    [Test]
    public async Task An_empty_head_has_no_finding_even_with_explicit_rules()
    {
        var output = await CheckAsync(Modified, LfBase, "", "[*.yaml]\nend_of_line = lf\ninsert_final_newline = true\n");

        output.Findings.ShouldBeEmpty();
        output.Summary.ShouldStartWith("No file-convention findings in 1 files");
    }

    [Test]
    public async Task A_rename_uses_the_previous_path_to_find_the_inherited_violation()
    {
        var renamed = new CodeHostChangedFile(FilePath, CodeHostFileStatus.Renamed, 1, 1, "tenants/web/old-values.yaml");
        var output = await CheckAsync(renamed, CrlfBase, CrlfHead, LfRule);

        output.Findings.Select(finding => finding.Check).ShouldBeEmpty("the CRLF base blob lives at the previous path");
    }

    [Test]
    public async Task A_rename_checks_the_original_blob_against_the_destination_rule()
    {
        var renamed = new CodeHostChangedFile(FilePath, CodeHostFileStatus.Renamed, 1, 1, "tenants/web/old-values.yaml");
        const string editorConfig = "[old-values.yaml]\nend_of_line = crlf\n[values.yaml]\nend_of_line = lf\n";
        var output = await CheckAsync(renamed, "tag: 7.1.275", "tag: 7.1.287\r\n", editorConfig);

        var finding = output.Findings.ShouldHaveSingleItem();
        (finding.Check, finding.File).ShouldBe(("file-conventions/line-endings", FilePath));
        finding.Body.ShouldContain(".editorconfig [values.yaml]");
    }

    [Test]
    public async Task A_deleted_file_is_not_read_or_reported()
    {
        var reads = new List<string>();
        var output = await CheckAsync(new(FilePath, CodeHostFileStatus.Deleted, 0, 2), CrlfBase, null, LfRule, reads: reads);

        output.Findings.ShouldBeEmpty();
        reads.ShouldNotContain(FilePath);
    }

    // ---- CARD-2308: bounded reads, binary first, and an unreadable base is unverified, never a clean credit

    /// <summary>
    /// V-1: a head or a base over MaxFileChars is read only through the host's bounded read (with that cap), never whole, including
    /// when the base is also sampled for the repository's stored line endings.
    /// </summary>
    [Test]
    public async Task C2308_a_head_or_base_over_the_cap_is_read_bounded_never_whole()
    {
        var big = new string('x', 100) + "\n";
        foreach (var (before, after, boundedReads) in new[] { (LfBase, big, 1), (big, LfHead, 2) })
        {
            ScriptedCodeHost? scripted = null;
            var whole = new List<string>();
            var output = await CheckAsync(Modified, before, after, LfRule, maxFileChars: 80, arrange: host =>
            {
                scripted = host;
                host.BeforeRead = (path, _) =>
                {
                    lock (whole)
                        whole.Add(path);
                    return Task.CompletedTask;
                };
            });

            whole.ShouldNotContain(FilePath, "the changed file is never read whole");
            scripted.ShouldNotBeNull().BoundedReads.Count(r => r.Path == FilePath && r.MaxChars == 80).ShouldBe(boundedReads,
                "the head, then (when the head fits) the base, are read with MaxFileChars as the cap (a line-ending sample of the base has its own cap)");
            output.Findings.ShouldBeEmpty();
        }
    }

    /// <summary>V-2: a file .gitattributes declares binary is skipped before its head or base is read at all.</summary>
    [Test]
    public async Task C2308_a_declared_binary_file_is_skipped_before_any_read_of_it()
    {
        var reads = new List<string>();
        var output = await CheckAsync(Modified, LfBase, CrlfHead, LfRule, gitAttributes: "*.yaml binary\n", reads: reads);

        reads.ShouldNotContain(FilePath, "binary status is resolved from the base configs first");
        output.Findings.ShouldBeEmpty();
        output.Summary.ShouldContain("1 skipped");
    }

    /// <summary>
    /// V-3: a modified file whose base is missing or refused is reported unverified with a warning naming the file and the reason;
    /// the summary never says "No file-convention findings".
    /// </summary>
    [Test]
    public async Task C2308_an_unreadable_base_is_unverified_and_never_a_clean_summary()
    {
        foreach (var (missing, reason) in new[] { (true, "not found at the base"), (false, "The scripted host reads no files.") })
        {
            var warnings = new List<string>();
            var output = await CheckAsync(Modified, null, LfHead, "root = true\n", stepWarnings: warnings,
                arrange: host => host.MissingFilesReadAsNull = missing);

            output.Findings.ShouldBeEmpty();
            output.Summary.ShouldNotContain("No file-convention findings", Case.Sensitive, "a file that could not be compared is not a clean credit");
            output.Summary.ShouldStartWith("1 of 1 files unverified");
            var warning = output.Warnings.ShouldHaveSingleItem();
            warning.ShouldContain(FilePath);
            warning.ShouldContain(reason);
            warnings.ShouldBe([warning], "the walk carries the warning too");
        }
    }

    /// <summary>V-4: with a refused base, a head-only violation is still a finding, and the file is still reported unverified.</summary>
    [Test]
    public async Task C2308_a_refused_base_keeps_head_only_findings_and_reports_unverified()
    {
        var renamed = new CodeHostChangedFile(FilePath, CodeHostFileStatus.Renamed, 1, 1, "tenants/web/old-values.yaml");
        var output = await CheckAsync(renamed, null, CrlfHead, LfRule, arrange: host => host.ReadFailure = path =>
            path == "tenants/web/old-values.yaml" ? new CodeHostException(CodeHostFailureKind.Unavailable, "base refused") : null);

        output.Findings.ShouldHaveSingleItem().Check.ShouldBe("file-conventions/line-endings");
        output.Summary.ShouldStartWith("1 file-convention findings in 1 of 1 files");
        output.Summary.ShouldContain("1 unverified");
        var warning = output.Warnings.ShouldHaveSingleItem();
        warning.ShouldContain(FilePath);
        warning.ShouldContain("base refused");
    }

    // ---- GitHub #186: EditorConfig describes the working tree; the stored blobs decide

    private const string CrlfEditorConfig = "[*]\nend_of_line = crlf\n";
    private const string NewLfFile = "namespace Acme;\n\npublic sealed class Lease\n{\n}\n";
    private const string NewCrlfFile = "namespace Acme;\r\n\r\npublic sealed class Lock\r\n{\r\n}\r\n";
    private const string Issue186Note = "Repository note: EditorConfig says CRLF (.editorconfig [*] end_of_line = crlf) but all 3 stored files sampled at "
        + "the base (*.cs) use LF; git client normalisation (core.autocrlf) is likely, so line endings are checked against the stored files, not EditorConfig.";

    /// <summary>No .gitattributes, EditorConfig CRLF, every .cs blob at the base LF (a Windows team with core.autocrlf=true).</summary>
    private static readonly IReadOnlyDictionary<string, string> LfBlobs = new Dictionary<string, string>
    {
        ["src/Core/Account.cs"] = "namespace Acme;\n\npublic sealed class Account\n{\n}\n",
        ["src/Core/Ledger.cs"] = "namespace Acme;\n\npublic sealed class Ledger\n{\n}\n",
        ["tests/LedgerTests.cs"] = "namespace Acme.Tests;\n\npublic sealed class LedgerTests\n{\n}\n",
    };

    [Test]
    public async Task Issue_186_new_LF_files_match_the_LF_blobs_when_editorconfig_says_CRLF_and_the_mismatch_is_one_repository_note()
    {
        var warnings = new List<string>();
        var output = await CheckAsync(new("src/Core/Lease.cs", CodeHostFileStatus.Added, 5, 0), null, NewLfFile, CrlfEditorConfig,
            baseFiles: LfBlobs, addedFiles: new Dictionary<string, string> { ["src/Feature/Lease.cs"] = NewLfFile, ["src/Feature/Renewal.cs"] = NewLfFile },
            configure: c => c.InferenceSamples = 5, stepWarnings: warnings);

        output.Findings.ShouldBeEmpty("new LF files match the stored LF blobs, in a folder with siblings and in a new folder");
        output.Warnings.ShouldBe([Issue186Note], "the EditorConfig disagreement is reported once, not per file");
        warnings.ShouldBe([Issue186Note], "the executor appends step warnings to the conventions node's summary");
    }

    [Test]
    public async Task Issue_186_a_new_CRLF_file_differs_from_the_LF_blobs_and_is_still_a_finding()
    {
        var output = await CheckAsync(new("src/Feature/Lock.cs", CodeHostFileStatus.Added, 5, 0), null, NewCrlfFile, CrlfEditorConfig,
            baseFiles: LfBlobs, addedFiles: new Dictionary<string, string> { ["src/Core/Lease.cs"] = NewLfFile },
            configure: c => c.InferenceSamples = 5);

        var finding = output.Findings.ShouldHaveSingleItem();
        (finding.Check, finding.File, finding.Line).ShouldBe(("file-conventions/line-endings", "src/Feature/Lock.cs", 1));
        finding.Body.ShouldBe("5 of 5 lines end with CRLF where the repository standard is LF (3 of 3 files stored at the base in the repository "
            + "(*.cs files) use LF; .editorconfig [*] end_of_line = crlf describes the working tree).");
        output.Warnings.ShouldBe([Issue186Note]);
    }

    [Test]
    public async Task Issue_186_the_line_endings_source_setting_picks_the_source_or_turns_the_rule_off()
    {
        var added = new CodeHostChangedFile("src/Core/Lease.cs", CodeHostFileStatus.Added, 5, 0);

        var editorConfig = await CheckAsync(added, null, NewLfFile, CrlfEditorConfig, baseFiles: LfBlobs,
            configure: c => (c.InferenceSamples, c.LineEndingsSource) = (5, "EditorConfig"));
        editorConfig.Findings.ShouldHaveSingleItem().Body.ShouldBe(
            "5 of 5 lines end with LF where the repository standard is CRLF (.editorconfig [*] end_of_line = crlf).", "the behaviour before #186");
        editorConfig.Warnings.ShouldBeEmpty();
        editorConfig.Summary.ShouldNotBeNull().ShouldContain("Line endings from: editorconfig");

        var gitAttributes = await CheckAsync(added, null, NewCrlfFile, CrlfEditorConfig, baseFiles: LfBlobs,
            configure: c => (c.InferenceSamples, c.LineEndingsSource) = (5, "gitattributes"));
        gitAttributes.Findings.ShouldBeEmpty("no .gitattributes rule: no line-ending standard, and the stored files are not read for one");
        (await CheckAsync(added, null, NewCrlfFile, CrlfEditorConfig, "*.cs text\n", baseFiles: LfBlobs, configure: c => c.LineEndingsSource = "gitattributes"))
            .Findings.ShouldHaveSingleItem().Body.ShouldContain("(.gitattributes: *.cs text (git stores text with LF))");

        var blobs = await CheckAsync(added, null, NewCrlfFile, "[*]\nend_of_line = crlf\n", "*.cs eol=crlf\n", baseFiles: LfBlobs,
            configure: c => c.LineEndingsSource = "blobs");
        // blobs reads the stored files only, over .gitattributes and EditorConfig.
        blobs.Findings.ShouldHaveSingleItem().Body.ShouldEndWith("(3 of 3 files stored at the base in the repository (*.cs files) use LF).");

        var off = await CheckAsync(Modified, LfBase, CrlfHead, LfRule, configure: c => c.LineEndingsSource = "off");
        off.Findings.ShouldBeEmpty("off turns the line-endings rule off, flips included");
        (await CheckAsync(Modified, LfBase, CrlfHead.TrimEnd('\r', '\n'), LfWithFinalNewlineRules, configure: c => c.LineEndingsSource = "off"))
            .Findings.Select(f => f.Check).ShouldBe(["file-conventions/final-newline"], "only the line-endings rule is off");

        var policy = new ReviewPolicySettings
        {
            FileConventions = new() { LineEndingsSource = "working-tree", RepositorySamples = -1 },
            Repos = { ["acme/autocrlf"] = new() { FileConventions = new() { LineEndingsSource = "Blobs" } } },
        };
        ReviewPolicySettingsValidator.Problems(policy).ShouldBe([
            "Review:Policy:FileConventions:LineEndingsSource 'working-tree' is not one of auto, gitattributes, blobs, editorconfig, off.",
            "Review:Policy:FileConventions:RepositorySamples must be 0 or more.",
        ]);
        policy.ForRepo("acme/autocrlf").Policy.FileConventions!.LineEndingsSourceName().ShouldBe("blobs", "a repo entry picks its own source");
        new ReviewFileConventionsSettings().LineEndingsSourceName().ShouldBe("auto", "the default");
    }

    [Test]
    public void Issue_186_stored_blobs_override_only_an_editorconfig_line_ending_and_the_note_needs_a_disagreeing_majority()
    {
        var editor = ReviewFileConventionSources.ParseEditorConfig(CrlfEditorConfig, "");
        var auto = ReviewFileConventionSources.Resolve("src/A.cs", null, [editor], null);
        (auto.EndOfLine!.Value, auto.EndOfLineIsWorkingTree).ShouldBe(("crlf", true));
        ReviewFileConventionSources.Resolve("src/A.cs", null, [editor], null, "editorconfig").EndOfLineIsWorkingTree.ShouldBeFalse();
        ReviewFileConventionSources.Resolve("src/A.cs", null, [editor], null, "gitattributes").EndOfLine.ShouldBeNull();
        ReviewFileConventionSources.Resolve("src/A.cs", null, [editor], null, "blobs").EndOfLine.ShouldBeNull();

        var stored = ReviewFileConventions.Stored([ReviewLineEndings.Lf, ReviewLineEndings.Lf, ReviewLineEndings.None, ReviewLineEndings.Crlf], "src");
        stored.ShouldBe(new ReviewConventionRule<string>("lf", "2 of 3 files stored at the base in src use LF"), "a file with no terminator does not count");
        ReviewFileConventions.Stored([ReviewLineEndings.Lf, ReviewLineEndings.Crlf], "src").ShouldBeNull("a tie is no majority");

        ReviewFileConventions.WithStored(auto, stored).EndOfLine
            .ShouldBe(new ReviewConventionRule<string>("lf", "2 of 3 files stored at the base in src use LF; .editorconfig [*] end_of_line = crlf describes the working tree"));
        ReviewFileConventions.WithStored(auto, new("crlf", "x")).ShouldBe(auto, "agreeing blobs leave EditorConfig as the cited source");
        ReviewFileConventions.WithStored(ReviewFileStandard.None, stored).EndOfLine.ShouldBe(stored);
        var attributes = ReviewFileConventionSources.Resolve("src/A.cs", ReviewFileConventionSources.ParseGitAttributes("* text=auto\n"), [editor], null);
        ReviewFileConventions.WithStored(attributes, new("crlf", "x")).ShouldBe(attributes, ".gitattributes decides what git stores");

        ReviewFileConventions.RepositoryNote("crlf", "src", [ReviewLineEndings.Lf, ReviewLineEndings.Lf, ReviewLineEndings.Crlf], [".cs", ".csproj"])
            .ShouldNotBeNull().ShouldContain("but 2 of 3 stored files sampled at the base (*.cs, *.csproj) use LF");
        ReviewFileConventions.RepositoryNote("lf", "src", [ReviewLineEndings.Lf, ReviewLineEndings.Lf], [".cs"]).ShouldBeNull("they agree");
        ReviewFileConventions.RepositoryNote("crlf", "src", [ReviewLineEndings.Lf], [".cs"]).ShouldBeNull("one file is no majority");
    }

    // ---- GitHub #195: an edited file's own established style wins over .editorconfig

    private const string SpaceEditorConfig = "[*]\nindent_style = space\n";
    private const string SlnPath = "app.sln";

    /// <summary>A Visual Studio solution: every indented line starts with tabs (7 of 7).</summary>
    private const string SlnBase = "Microsoft Visual Studio Solution File, Format Version 12.00\r\nGlobal\r\n"
        + "\tGlobalSection(SolutionConfigurationPlatforms) = preSolution\r\n\t\tDebug|Any CPU = Debug|Any CPU\r\n\t\tRelease|Any CPU = Release|Any CPU\r\n"
        + "\tEndGlobalSection\r\n\tGlobalSection(ProjectConfigurationPlatforms) = postSolution\r\n\t\t{A}.Debug|Any CPU.ActiveCfg = Debug|Any CPU\r\n"
        + "\tEndGlobalSection\r\nEndGlobal\r\n";

    private const string SlnAdded = "\t\t{B}.Debug|Any CPU.ActiveCfg = Debug|Any CPU\r\n\t\t{B}.Debug|Any CPU.Build.0 = Debug|Any CPU\r\n";
    private const string SlnOwnStyle = "file's own style, 7 of 7 indented lines at base; overrides .editorconfig [*] indent_style = space";
    private static readonly CodeHostChangedFile SlnModified = new(SlnPath, CodeHostFileStatus.Modified, 2, 0);

    /// <summary><see cref="SlnBase"/> with <paramref name="added"/> before the last <c>EndGlobalSection</c> (lines 9 on).</summary>
    private static string SlnWith(string added) => SlnBase.Replace("\tEndGlobalSection\r\nEndGlobal", added + "\tEndGlobalSection\r\nEndGlobal", StringComparison.Ordinal);

    [Test]
    public async Task Issue_195_tab_lines_added_to_a_tab_indented_sln_are_not_a_finding_when_editorconfig_says_spaces()
    {
        var output = await CheckAsync(SlnModified, SlnBase, SlnWith(SlnAdded), SpaceEditorConfig);

        output.Findings.ShouldBeEmpty("the added lines indent with tabs like the 7 indented lines at the base");
        output.Summary.ShouldNotBeNull().ShouldContain(
            $"\nFile's own style over the config (PreferExistingFileStyle): app.sln indent-style: tabs ({SlnOwnStyle})");

        var before = await CheckAsync(SlnModified, SlnBase, SlnWith(SlnAdded), SpaceEditorConfig, configure: c => c.PreferExistingFileStyle = false);
        before.Findings.ShouldHaveSingleItem().Body.ShouldBe("2 lines added or changed by this PR indent with tabs (first at line 9); "
            + "the repository indents with spaces (.editorconfig [*] indent_style = space).", "PreferExistingFileStyle false: the behaviour before #195");
        new ReviewFileConventionsSettings().PreferExistingFileStyle.ShouldBeTrue("on by default");
    }

    [Test]
    public async Task Issue_195_the_file_style_is_the_standard_only_for_an_edited_file_with_a_dominant_style()
    {
        var mixed = await CheckAsync(SlnModified, SlnBase, SlnWith("    {C}.Release|Any CPU.ActiveCfg = Release|Any CPU\r\n"), SpaceEditorConfig);
        var finding = mixed.Findings.ShouldHaveSingleItem();
        (finding.Check, finding.Line).ShouldBe(("file-conventions/indent-style", 9));
        finding.Body.ShouldBe($"1 line added or changed by this PR indent with spaces (first at line 9); the file indents with tabs ({SlnOwnStyle}).",
            "the finding says the file's own style disagrees with .editorconfig");

        var added = await CheckAsync(new(SlnPath, CodeHostFileStatus.Added, 12, 0), null, SlnWith(SlnAdded), SpaceEditorConfig);
        added.Findings.ShouldHaveSingleItem("a new file keeps the .editorconfig standard").Body
            .ShouldEndWith("the repository indents with spaces (.editorconfig [*] indent_style = space).");

        const string split = "a\n\tb\n\tc\n  d\n  e\n";
        (await CheckAsync(Modified, split, split + "\tf\n", SpaceEditorConfig)).Findings.ShouldHaveSingleItem().Check
            .ShouldBe("file-conventions/indent-style", "2 of 4 indented lines is no dominant style");

        const string mostlyTabs = "a\n\tb\n\tc\n\td\n  e\n";
        (await CheckAsync(Modified, mostlyTabs, mostlyTabs + "\tf\n", SpaceEditorConfig)).Findings.ShouldHaveSingleItem("3 of 4 is under 0.8");
        (await CheckAsync(Modified, mostlyTabs, mostlyTabs + "\tf\n", SpaceEditorConfig, configure: c => c.FileStyleThreshold = 0.75))
            .Findings.ShouldBeEmpty("the threshold is configurable");
        (await CheckAsync(Modified, SlnBase, SlnWith(SlnAdded), SpaceEditorConfig, configure: c => c.FileStyleMinLines = 8))
            .Findings.ShouldHaveSingleItem("7 indented lines are under FileStyleMinLines 8");

        var converted = SlnWith(SlnAdded).Replace("\t", "    ", StringComparison.Ordinal);
        var conversion = await CheckAsync(SlnModified, SlnBase, converted, SpaceEditorConfig);
        conversion.Findings.ShouldBeEmpty("a PR that converts the whole file to the .editorconfig style is not held to the old style");
        conversion.Summary.ShouldNotBeNull().ShouldNotContain("File's own style");
    }

    [Test]
    public void Issue_195_line_endings_final_newline_trailing_whitespace_and_indent_size_prefer_the_file_style()
    {
        var lf = new ReviewFileStandard { EndOfLine = new("lf", ".editorconfig [*] end_of_line = lf") };
        var crlf = ReviewFileConventions.WithFileStyle(lf, "a\r\nb\r\nc\r\n", "a\r\nb\r\nc\r\nd\n", 0.8, 3);
        crlf.EndOfLine.ShouldBe(new ReviewConventionRule<string>("crlf",
            "file's own style, 3 of 3 lines at base end with CRLF; overrides .editorconfig [*] end_of_line = lf") { FileOwn = true });
        ReviewFileConventions.Evaluate("a\r\nb\r\nc\r\n", "a\r\nb\r\nc\r\nd\n", crlf).ShouldHaveSingleItem().Message
            .ShouldContain("1 of 4 lines end with LF where the file's standard is CRLF (file's own style, 3 of 3 lines at base end with CRLF;");
        ReviewFileConventions.Evaluate("a\r\nb\r\nc\r\n", "a\r\nb\r\nc\r\nd\n", lf).ShouldBeEmpty("before #195 the LF line matched .editorconfig");
        ReviewFileConventions.WithFileStyle(lf, "a\r\nb\r\nc\r\n", "a\nb\nc\nd\n", 0.8, 3).ShouldBe(lf, "the PR converted the file to LF");
        ReviewFileConventions.WithFileStyle(lf, "a\r\nb\r\nc\r\n", "a\r\nb\r\nc\r\nd\n", 0.8, 3, endOfLine: false).ShouldBe(lf,
            "LineEndingsSource gitattributes or editorconfig keeps its source");
        ReviewFileConventions.WithFileStyle(lf, "a\r\nb\r\n", "a\r\nb\r\nd\n", 0.8, 3).ShouldBe(lf, "2 lines are under FileStyleMinLines");

        var noFinal = new ReviewFileStandard { FinalNewline = new(false, ".editorconfig [*] insert_final_newline = false") };
        ReviewFileConventions.WithFileStyle(noFinal, "a\nb\nc\n", "a\nb\nc\nd\n", 0.8, 3).FinalNewline.ShouldBe(new ReviewConventionRule<bool>(true,
            "file's own style, the base ends with a newline; overrides .editorconfig [*] insert_final_newline = false") { FileOwn = true });

        const string untrimmed = "a \nb \nc \n";
        var trim = new ReviewFileStandard { TrimTrailingWhitespace = new(true, ".editorconfig [*] trim_trailing_whitespace = true") };
        ReviewFileConventions.Evaluate(untrimmed, untrimmed + "d \n", trim).ShouldHaveSingleItem().Rule.ShouldBe("trailing-whitespace");
        var kept = ReviewFileConventions.WithFileStyle(trim, untrimmed, untrimmed + "d \n", 0.8, 3);
        kept.TrimTrailingWhitespace!.Source.ShouldBe("file's own style, 3 of 3 non-empty lines at base end with spaces or tabs; "
            + "overrides .editorconfig [*] trim_trailing_whitespace = true");
        ReviewFileConventions.Evaluate(untrimmed, untrimmed + "d \n", kept).ShouldBeEmpty();
        ReviewFileConventions.FileOwnRules(kept).ShouldHaveSingleItem().Rule.ShouldBe("trailing-whitespace");

        var four = ReviewFileConventionSources.Resolve("deploy/values.yaml", null,
            [ReviewFileConventionSources.ParseEditorConfig("[*]\nindent_size = 4\n", "")], null);
        four.IndentSize.ShouldBe(new ReviewConventionRule<int>(4, ".editorconfig [*] indent_size = 4"));
        ReviewFileConventionSources.Resolve("a.yaml", null, [ReviewFileConventionSources.ParseEditorConfig("[*]\nindent_size = tab\n", "")], null)
            .IndentSize.ShouldBeNull();
        const string twoSpaces = "a:\n  b: 1\n  c:\n    d: 2\n";
        ReviewFileConventions.Evaluate(twoSpaces, twoSpaces + "  e: 3\n", four).ShouldHaveSingleItem().Message.ShouldBe(
            "1 line added or changed by this PR indent by a number of spaces that is not a multiple of 4 (first at line 5: 2); "
            + "the repository indents by 4 (.editorconfig [*] indent_size = 4).");
        var two = ReviewFileConventions.WithFileStyle(four, twoSpaces, twoSpaces + "  e: 3\n", 0.8, 3);
        two.IndentSize!.Value.ShouldBe(2);
        ReviewFileConventions.Evaluate(twoSpaces, twoSpaces + "  e: 3\n", two).ShouldBeEmpty();
        ReviewFileConventions.Evaluate(twoSpaces, twoSpaces + "   e: 3\n", two).ShouldHaveSingleItem().Message
            .ShouldEndWith("the file indents by 2 (file's own style, 3 of 3 space-indented lines at base indent by multiples of 2; "
                + "overrides .editorconfig [*] indent_size = 4).");
    }

    [Test]
    public async Task Issue_195_rules_have_their_own_switch_and_excludes_and_exclude_skips_whole_files()
    {
        const string editorConfig = "[*]\nindent_style = space\ntrim_trailing_whitespace = true\n";
        var head = SlnWith("    {C}.Release|Any CPU.ActiveCfg = Release|Any CPU \r\n");
        (await CheckAsync(SlnModified, SlnBase, head, editorConfig)).Findings.Select(f => f.Check)
            .ShouldBe(["file-conventions/trailing-whitespace", "file-conventions/indent-style"]);

        var off = await CheckAsync(SlnModified, SlnBase, head, editorConfig,
            configure: c => c.Rules["indent-style"] = new() { Enabled = false });
        off.Findings.Select(f => f.Check).ShouldBe(["file-conventions/trailing-whitespace"], "only indent-style is off");
        off.Summary.ShouldNotBeNull().ShouldContain("\nRules off: indent-style (Review:Policy:FileConventions:Rules)");

        (await CheckAsync(SlnModified, SlnBase, head, editorConfig, configure: c => c.Rules["Indent-Style"] = new() { Exclude = ["**/*.sln"] }))
            .Findings.Select(f => f.Check).ShouldBe(["file-conventions/trailing-whitespace"], "a rule's Exclude glob turns it off for those paths");

        var reads = new List<string>();
        var excluded = await CheckAsync(SlnModified, SlnBase, head, editorConfig, reads: reads, configure: c => c.Exclude = ["**/*.sln"]);
        excluded.Findings.ShouldBeEmpty();
        excluded.Summary.ShouldNotBeNull().ShouldStartWith("No file-convention findings in 0 files; 1 excluded by Exclude (**/*.sln)");
        reads.ShouldNotContain(SlnPath, "an excluded file is not read");

        const string twoSpaces = "a:\n  b: 1\n  c:\n    d: 2\n";
        const string four = "[*]\nindent_size = 4\n";
        (await CheckAsync(Modified, twoSpaces, twoSpaces + "   e: 3\n", four)).Findings.ShouldBeEmpty("indent-size is off by default");
        (await CheckAsync(Modified, twoSpaces, twoSpaces + "   e: 3\n", four, configure: c => c.Rules["indent-size"] = new() { Enabled = true }))
            .Findings.ShouldHaveSingleItem().Body.ShouldContain("the file indents by 2 (file's own style");

        var bound = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Review:Policy:FileConventions:Rules:indent-style:Enabled"] = "false",
            ["Review:Policy:FileConventions:Rules:trailing-whitespace:Exclude:0"] = "docs/**",
            ["Review:Policy:FileConventions:Exclude:0"] = "**/*.sln",
            ["Review:Policy:FileConventions:FileStyleThreshold"] = "0.9",
        }).Build().GetSection(ReviewPolicySettings.SectionName).Get<ReviewPolicySettings>()!.FileConventions!;
        (bound.RuleOn("indent-style"), bound.RuleOn("final-newline"), bound.RuleOn("indent-size")).ShouldBe((false, true, false));
        bound.RuleExclude("trailing-whitespace").ShouldBe(["docs/**"]);
        (bound.Exclude.ShouldHaveSingleItem(), bound.FileStyleThreshold, bound.PreferExistingFileStyle).ShouldBe(("**/*.sln", 0.9, true));

        var policy = new ReviewPolicySettings
        {
            FileConventions = new()
            {
                Rules = { ["tabs"] = new() { Enabled = false }, ["indent-style"] = new() { Exclude = [""] } },
                Exclude = [" "],
                FileStyleThreshold = 0.5,
                FileStyleMinLines = 0,
            },
        };
        ReviewPolicySettingsValidator.Problems(policy).ShouldBe([
            "Review:Policy:FileConventions:Rules:tabs is not a rule; use one of line-endings, final-newline, trailing-whitespace, indent-style, indent-size.",
            "Review:Policy:FileConventions:Rules:indent-style:Exclude has an empty glob.",
            "Review:Policy:FileConventions:Exclude has an empty glob.",
            "Review:Policy:FileConventions:FileStyleThreshold must be above 0.5 and at most 1.",
            "Review:Policy:FileConventions:FileStyleMinLines must be 1 or more.",
        ]);
    }

    private static async Task<ReviewerOutput> CheckAsync(CodeHostChangedFile file, string? before, string? after,
        string editorConfig, string? gitAttributes = null, List<string>? reads = null, int? maxFileChars = null,
        IReadOnlyDictionary<string, string>? baseFiles = null, IReadOnlyDictionary<string, string>? addedFiles = null,
        Action<ReviewFileConventionsSettings>? configure = null, List<string>? stepWarnings = null, Action<ScriptedCodeHost>? arrange = null)
    {
        var baseSha = new string('a', 40);
        var headSha = new string('b', 40);
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        var added = (addedFiles ?? new Dictionary<string, string>()).Select(a => new CodeHostChangedFile(a.Key, CodeHostFileStatus.Added, 1, 0));
        host.Open(1, "Bump the web image tag", "dana", baseSha, headSha, [file, .. added], "");
        host.FileContents[(baseSha, ".editorconfig")] = editorConfig;
        foreach (var (path, text) in baseFiles ?? new Dictionary<string, string>())
            host.FileContents[(baseSha, path)] = text;
        foreach (var (path, text) in addedFiles ?? new Dictionary<string, string>())
            host.FileContents[(headSha, path)] = text;
        if (gitAttributes is not null)
            host.FileContents[(baseSha, ".gitattributes")] = gitAttributes;
        if (before is not null)
            host.FileContents[(baseSha, file.PreviousPath ?? file.Path)] = before;
        if (after is not null)
            host.FileContents[(headSha, file.Path)] = after;
        if (reads is not null)
        {
            host.ReadFailure = path =>
            {
                reads.Add(path);
                return null;
            };
        }

        arrange?.Invoke(host);
        var hosts = new ReviewCodeHostSettings();
        hosts.ApplyDefaults();
        var conventions = new ReviewFileConventionsSettings { InferenceSamples = 0 };
        if (maxFileChars is { } limit)
            conventions.MaxFileChars = limit;
        configure?.Invoke(conventions);
        using var services = new ServiceCollection()
            .AddSingleton(Options.Create(new ReviewPolicySettings { FileConventions = conventions }))
            .AddSingleton(new CodeHostRouter([host], Options.Create(hosts)))
            .BuildServiceProvider();
        var workflow = ReviewWorkflowYaml.LoadDefault();
        var run = new ReviewRun { Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1 } };
        var iteration = new ReviewIteration { Iteration = 1, BaseSha = baseSha, HeadSha = headSha };
        var walk = new ReviewWalk(services, null!, null!, run, iteration, workflow, TimeProvider.System);

        var result = await ReviewFileConventions.CheckAsync(walk, workflow.Node("conventions").ShouldNotBeNull(), new(), CancellationToken.None);
        result.Kind.ShouldBe(NodeResultKind.Succeeded, result.Summary);
        stepWarnings?.AddRange(walk.Warnings);
        return result.Output.ShouldBeOfType<ReviewerOutput>();
    }

    [Test]
    public void Raw_lines_keep_their_terminators_and_the_style_reads_them()
    {
        var lines = ReviewRawText.Split("a\r\nb\nc\rd");

        lines.ShouldBe([new ReviewRawLine("a", "\r\n"), new ReviewRawLine("b", "\n"), new ReviewRawLine("c", "\r"), new ReviewRawLine("d", "")]);
        ReviewRawText.Style(lines).ShouldBe(ReviewLineEndings.Mixed);
        ReviewRawText.Style(ReviewRawText.Split("a\nb\n")).ShouldBe(ReviewLineEndings.Lf);
        ReviewRawText.Style(ReviewRawText.Split("a\r\nb\r\n")).ShouldBe(ReviewLineEndings.Crlf);
        ReviewRawText.Style(ReviewRawText.Split("one line")).ShouldBe(ReviewLineEndings.None);
        ReviewRawText.Split("").ShouldBeEmpty();
        ReviewRawText.Split("x\n").ShouldBe([new ReviewRawLine("x", "\n")], "a final newline adds no empty line");
    }

    [Test]
    public void Gitattributes_text_and_eol_mean_LF_in_the_repository_binary_skips_and_the_last_match_wins()
    {
        var attributes = ReviewFileConventionSources.ParseGitAttributes("""
            # comment
            * text=auto
            *.png binary
            *.bat -text
            scripts/antiphon text eol=lf
            docs/**/*.md eol=crlf
            """);

        attributes.Count.ShouldBe(5);
        ReviewFileConventionSources.GitAttributesFor(attributes, "src/a/B.cs").ShouldBe(("auto", null, false, ".gitattributes: * text=auto"));
        ReviewFileConventionSources.GitAttributesFor(attributes, "img/logo.png").Binary.ShouldBeTrue();
        ReviewFileConventionSources.GitAttributesFor(attributes, "tools/run.bat").Text.ShouldBe("unset");
        ReviewFileConventionSources.GitAttributesFor(attributes, "scripts/antiphon").ShouldBe(("set", "lf", false, ".gitattributes: scripts/antiphon text eol=lf"));
        ReviewFileConventionSources.GitAttributesFor(attributes, "docs/a/b/c.md").Eol.ShouldBe("crlf");
        ReviewFileConventionSources.GitAttributesFor(attributes, "other/scripts/antiphon").Eol.ShouldBeNull("a pattern with a slash is anchored");

        var cs = ReviewFileConventionSources.Resolve("src/a/B.cs", attributes, [], null);
        cs.TextNormalized.ShouldBeTrue();
        cs.EndOfLine.ShouldBe(new ReviewConventionRule<string>("lf", ".gitattributes: * text=auto (git stores text with LF)"));
        ReviewFileConventionSources.Resolve("docs/a/b/c.md", attributes, [], null).EndOfLine!.Value
            .ShouldBe("lf", "eol=crlf is the checkout; git still stores text with LF");
        ReviewFileConventionSources.Resolve("tools/run.bat", attributes, [], null).EndOfLine.ShouldBeNull("-text: git keeps the bytes");
        ReviewFileConventionSources.Resolve("img/logo.png", attributes, [], null).Binary.ShouldBeTrue();
    }

    [Test]
    public void Editorconfig_sections_apply_by_glob_nearer_files_win_and_root_true_stops_the_search()
    {
        var root = ReviewFileConventionSources.ParseEditorConfig("""
            root = true

            [*]
            end_of_line = crlf
            insert_final_newline = true

            [*.{yml,yaml}]
            indent_style = space
            trim_trailing_whitespace = true

            [Makefile]
            indent_style = tab
            """, "");
        var src = ReviewFileConventionSources.ParseEditorConfig("[*.cs]\nindent_style = tab\nend_of_line = LF\n", "src");

        root.Root.ShouldBeTrue();
        root.Sections.Select(s => s.Glob).ShouldBe(["*", "*.{yml,yaml}", "Makefile"]);

        var yaml = ReviewFileConventionSources.EditorConfigFor([root, src], "deploy/web/values.yaml");
        yaml["end_of_line"].Value.ShouldBe("crlf");
        yaml["indent_style"].ShouldBe(("space", ".editorconfig [*.{yml,yaml}] indent_style = space"));
        yaml["trim_trailing_whitespace"].Value.ShouldBe("true");

        var cs = ReviewFileConventionSources.EditorConfigFor([root, src], "src/Lease.cs");
        cs["end_of_line"].ShouldBe(("lf", "src/.editorconfig [*.cs] end_of_line = lf"), "the nearer file wins");
        cs["indent_style"].Value.ShouldBe("tab");
        ReviewFileConventionSources.EditorConfigFor([root, src], "tools/Makefile")["indent_style"].Value.ShouldBe("tab");

        var nestedRoot = ReviewFileConventionSources.ParseEditorConfig("root = true\n[*]\ninsert_final_newline = false\n", "vendor");
        var vendored = ReviewFileConventionSources.EditorConfigFor([root, nestedRoot], "vendor/lib.c");
        vendored.ContainsKey("end_of_line").ShouldBeFalse("root = true drops the files above it");
        vendored["insert_final_newline"].Value.ShouldBe("false");

        var standard = ReviewFileConventionSources.Resolve("src/Lease.cs", null, [root, src], null);
        (standard.EndOfLine!.Value, standard.FinalNewline!.Value, standard.IndentStyle!.Value).ShouldBe(("lf", true, "tab"));
        standard.TrimTrailingWhitespace.ShouldBeNull();
    }

    [Test]
    public void Yamllint_rules_apply_to_the_yaml_files_it_lints_after_extends_and_win_over_editorconfig()
    {
        var lint = ReviewFileConventionSources.ParseYamlLint("""
            extends: default
            ignore: |
              vendor/
            rules:
              new-lines:
                type: unix
              trailing-spaces: disable
              line-length: disable
            """, ".yamllint.yml").ShouldNotBeNull();

        (lint.NewLinesType, lint.TrailingSpaces, lint.FinalNewline).ShouldBe(("unix", false, true));
        ReviewFileConventionSources.Lints(lint, "deploy/web/values.yaml").ShouldBeTrue();
        ReviewFileConventionSources.Lints(lint, "vendor/chart/values.yaml").ShouldBeFalse("ignored");
        ReviewFileConventionSources.Lints(lint, "src/Lease.cs").ShouldBeFalse();

        var bare = ReviewFileConventionSources.ParseYamlLint("rules:\n  new-lines: { type: dos }\n  new-line-at-end-of-file: enable\n", ".yamllint")!;
        (bare.NewLinesType, bare.TrailingSpaces, bare.FinalNewline).ShouldBe(("dos", false, true), "no extends: only the listed rules");
        ReviewFileConventionSources.ParseYamlLint("- not a mapping", ".yamllint").ShouldBeNull();

        var editor = ReviewFileConventionSources.ParseEditorConfig("[*]\nend_of_line = crlf\ninsert_final_newline = false\n", "");
        var standard = ReviewFileConventionSources.Resolve("deploy/web/values.yaml", null, [editor], lint);
        standard.EndOfLine.ShouldBe(new ReviewConventionRule<string>("lf", ".yamllint.yml: new-lines type unix"));
        standard.FinalNewline.ShouldBe(new ReviewConventionRule<bool>(true, ".yamllint.yml: new-line-at-end-of-file"));
        ReviewFileConventionSources.Resolve("src/Lease.cs", null, [editor], lint).EndOfLine!.Value.ShouldBe("crlf", "yamllint lints YAML only");
    }

    [Test]
    public void A_file_that_was_LF_and_became_CRLF_is_always_reported_once()
    {
        const string before = "image:\n  repository: registry/web\n  tag: 7.1.275\n";
        const string after = "image:\r\n  repository: registry/web\r\n  tag: 7.1.287\r\n";

        var flip = ReviewFileConventions.Evaluate(before, after, ReviewFileStandard.None).ShouldHaveSingleItem();
        flip.Rule.ShouldBe("line-endings");
        flip.Line.ShouldBe(1);
        flip.Title.ShouldBe("Line endings changed LF -> CRLF");
        flip.Message.ShouldStartWith("The line endings changed from LF to CRLF: 3 of 3 lines now end with CRLF");

        var declared = new ReviewFileStandard { EndOfLine = new("lf", ".yamllint.yml: new-lines type unix") };
        var both = ReviewFileConventions.Evaluate(before, after, declared).ShouldHaveSingleItem("one finding per file and rule");
        both.Message.ShouldContain("3 of 3 lines end with CRLF where the repository standard is LF (.yamllint.yml: new-lines type unix)");

        ReviewFileConventions.Evaluate(before, before.Replace("275", "287"), declared).ShouldBeEmpty();
        ReviewFileConventions.Evaluate(null, after, declared).ShouldHaveSingleItem().Title
            .ShouldBe("Line endings do not match the repository standard", "an added file is checked against the standard only");
        ReviewFileConventions.Evaluate(after, after.Replace("287", "288"), ReviewFileStandard.None).ShouldBeEmpty("CRLF before and after: no flip");
    }

    [Test]
    public void A_missing_final_newline_is_reported_by_rule_or_when_the_base_had_one()
    {
        var rule = new ReviewFileStandard { FinalNewline = new(true, ".editorconfig [*] insert_final_newline = true") };

        var missing = ReviewFileConventions.Evaluate(null, "a\nb", rule).ShouldHaveSingleItem();
        (missing.Rule, missing.Line, missing.Title).ShouldBe(("final-newline", 2, "No newline at end of file"));
        ReviewFileConventions.Evaluate(null, "a\nb\n", rule).ShouldBeEmpty();

        var removed = ReviewFileConventions.Evaluate("a\nb\n", "a\nb", ReviewFileStandard.None).ShouldHaveSingleItem();
        removed.Title.ShouldBe("Final newline removed");
        ReviewFileConventions.Evaluate("a\nb", "a\nc", ReviewFileStandard.None).ShouldBeEmpty("the base had none either");
        ReviewFileConventions.Evaluate(null, "a\n", new ReviewFileStandard { FinalNewline = new(false, "x") }).ShouldHaveSingleItem().Title
            .ShouldBe("Newline at end of file");
    }

    [Test]
    public void Trailing_whitespace_and_indentation_are_checked_on_added_lines_only()
    {
        var standard = new ReviewFileStandard
        {
            TrimTrailingWhitespace = new(true, ".editorconfig [*] trim_trailing_whitespace = true"),
            IndentStyle = new("space", ".editorconfig [*] indent_style = space"),
        };
        const string before = "legacy  \n\told tab\nkeep\n";
        const string after = "legacy  \n\told tab\nkeep\nnew \t\n\tnew tab\n  fine\n";

        var violations = ReviewFileConventions.Evaluate(before, after, standard);

        violations.Select(v => (v.Rule, v.Line)).ShouldBe([("trailing-whitespace", 4), ("indent-style", 5)],
            "the legacy trailing spaces and tab are not this PR's");
        violations[0].Message.ShouldStartWith("1 line added or changed by this PR end with spaces or tabs (first at line 4)");
        violations[1].Title.ShouldBe("Indentation uses tabs");

        var tabs = new ReviewFileStandard { IndentStyle = new("tab", "x") };
        ReviewFileConventions.Evaluate(null, "\tok\n    spaces\n \n", tabs).ShouldHaveSingleItem().Line.ShouldBe(2);
    }

    [Test]
    public void Undeclared_rules_are_inferred_from_the_majority_of_sibling_files()
    {
        var siblings = new[] { "a: 1\n  b: 2\n", "c: 3\n  d: 4\n", "e: 5\r\n" };

        var inferred = ReviewFileConventions.Infer(ReviewFileStandard.None, "deploy/web", siblings);

        inferred.EndOfLine.ShouldBe(new ReviewConventionRule<string>("lf", "inferred from 2 of 3 files in deploy/web"));
        inferred.FinalNewline!.Value.ShouldBeTrue();
        inferred.TrimTrailingWhitespace!.Value.ShouldBeTrue();
        inferred.IndentStyle!.Value.ShouldBe("space");

        var violation = ReviewFileConventions.Evaluate(null, "x: 1\r\n", inferred).ShouldHaveSingleItem();
        violation.Message.ShouldContain("where the repository standard is LF (inferred from 2 of 3 files in deploy/web)");

        var declared = new ReviewFileStandard { EndOfLine = new("crlf", "declared") };
        ReviewFileConventions.Infer(declared, "", siblings).EndOfLine!.Source.ShouldBe("declared", "a declared rule is never overridden");
        ReviewFileConventions.Infer(ReviewFileStandard.None, "", ["a\n"]).ShouldBe(ReviewFileStandard.None, "one sibling is not a majority");
        ReviewFileConventions.Infer(ReviewFileStandard.None, "", ["a\n", "b\r\n"]).EndOfLine.ShouldBeNull("a tie is no majority");
    }

    [Test]
    public void A_finding_anchors_on_a_line_with_text()
    {
        var lines = ReviewRawText.Split("first\n   \n\nlast\n");

        ReviewFileConventions.AnchorLine(lines, 1).ShouldBe(1);
        ReviewFileConventions.AnchorLine(lines, 3).ShouldBe(1, "a blank line anchors on the nearest line above with text");
        ReviewFileConventions.AnchorLine(ReviewRawText.Split("\n\nonly\n"), 1).ShouldBe(3, "else the next line with text");
        ReviewFileConventions.AnchorLine(ReviewRawText.Split("  \n\n"), 1).ShouldBeNull();
    }

    [Test]
    public void Globs_follow_gitattributes_and_editorconfig_rules()
    {
        ReviewFileConventionSources.GlobMatches("*.cs", "a/b/C.cs", braces: false).ShouldBeTrue("no slash: the name at any depth");
        ReviewFileConventionSources.GlobMatches("src/*.cs", "src/C.cs", braces: false).ShouldBeTrue();
        ReviewFileConventionSources.GlobMatches("src/*.cs", "src/x/C.cs", braces: false).ShouldBeFalse();
        ReviewFileConventionSources.GlobMatches("src/**/*.cs", "src/x/y/C.cs", braces: false).ShouldBeTrue();
        ReviewFileConventionSources.GlobMatches("/Makefile", "Makefile", braces: false).ShouldBeTrue();
        ReviewFileConventionSources.GlobMatches("*.{yml,yaml}", "a/b.yaml", braces: true).ShouldBeTrue();
        ReviewFileConventionSources.GlobMatches("*.{yml,yaml}", "a/b.json", braces: true).ShouldBeFalse();
        ReviewFileConventionSources.GlobMatches("file{1..3}.txt", "file2.txt", braces: true).ShouldBeTrue();
        ReviewFileConventionSources.GlobMatches("[!a]*.md", "b.md", braces: false).ShouldBeTrue();
        ReviewFileConventionSources.GlobMatches("[!a]*.md", "a.md", braces: false).ShouldBeFalse();
    }

    [Test]
    public void The_severity_is_an_instance_or_repo_policy_with_a_row_per_rule_and_bad_values_stop_startup()
    {
        var settings = new ReviewFileConventionsSettings { Severity = "Nit", RuleSeverities = { ["line-endings"] = "major" } };
        settings.SeverityFor("line-endings").ShouldBe("major");
        settings.SeverityFor("final-newline").ShouldBe("nit");
        new ReviewFileConventionsSettings().SeverityFor("trailing-whitespace").ShouldBe("minor", "the default");

        var policy = new ReviewPolicySettings
        {
            FileConventions = new() { Severity = "loud", RuleSeverities = { ["tabs"] = "minor", ["final-newline"] = "huge" }, MaxFiles = 0 },
            Repos = { ["acme/quiet"] = new() { FileConventions = new() { Enabled = false, InferenceSamples = -1 } } },
        };
        ReviewPolicySettingsValidator.Problems(policy).ShouldBe([
            "Review:Policy:FileConventions:Severity 'loud' is not nit, minor, major or blocker.",
            "Review:Policy:FileConventions:RuleSeverities:tabs is not a rule; use one of line-endings, final-newline, trailing-whitespace, indent-style, indent-size.",
            "Review:Policy:FileConventions:RuleSeverities:final-newline 'huge' is not nit, minor, major or blocker.",
            "Review:Policy:FileConventions:MaxFiles must be 1 or more.",
            "Review:Policy:Repos:acme/quiet:FileConventions:InferenceSamples must be 0 or more.",
        ]);
        policy.ForRepo("acme/quiet").Policy.FileConventions!.Enabled.ShouldBeFalse("a repo entry replaces the instance settings");
        policy.ForRepo("acme/other").Policy.FileConventions!.Severity.ShouldBe("loud");
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings()).ShouldBeEmpty("the defaults pass");
    }

    [Test]
    public void The_conventions_node_runs_before_simple_change_so_it_is_on_every_path_including_simple()
    {
        var workflow = ReviewWorkflowYaml.LoadDefault();

        var node = workflow.Node("conventions").ShouldNotBeNull();
        node.Run.ShouldBe(ReviewFileConventions.Step);
        node.StringParam("onFailure").ShouldBe("continue");
        workflow.Edges.ShouldContain(e => e.From == "thread-verdicts" && e.To == "conventions");
        workflow.Edges.ShouldContain(e => e.From == "conventions" && e.To == "regex-checks" && e.Label == null);
        workflow.Edges.ShouldContain(e => e.From == "regex-checks" && e.To == "simple-change" && e.Label == null);
        workflow.Edges.ShouldContain(e => e.From == "simple-change" && e.To == "needs-human-approval" && e.Label == "simple");
        workflow.Sections.Single(s => s.Id == "intake").NodeIds.ShouldContain("conventions");
        ReviewWorkflowValidator.Validate(workflow).Valid.ShouldBeTrue();
    }
}
