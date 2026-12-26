using Antiphon.Analyzers;
using Microsoft.CodeAnalysis;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1023-ANT1027 (<see cref="RunnerBoundaryAnalyzer"/>, the Codex and Herdr boundaries in the session runner) on small
/// compilations: stub Codex, Herdr and contracts assemblies, and a runner compilation that references them. Ported from the
/// scan vectors of CodexRunnerBoundaryGuardTests and HerdrRunnerBoundaryGuardTests.
/// </summary>
[Category("Unit")]
public sealed class RunnerBoundaryAnalyzerTests
{
    private const string Codex = """
        namespace Antiphon.SessionRunner;

        public interface ICodexRunnerBackend { }
        public interface ICodexQuotaProbe { }
        public interface ICodexPhoneHomeSettings { }
        public sealed class CodexCliVersionProbe { }
        public sealed class CodexQuotaProbeSettings { }
        public sealed class CodexTranscriptTailer { public static void Tail() { } }
        public static class CodexRunnerComposition { public static void AddCodexRunner() { } }
        public sealed class RolloutReader { }
        """;

    private const string Herdr = """
        namespace Antiphon.SessionRunner;

        public interface IHerdrRunnerBackend { }
        public interface IHerdrRunnerSessionState { }
        public sealed class HerdrClient { }
        public sealed class HerdrPaneProbe { public static bool Alive() => true; }
        """;

    private const string Contracts = """
        namespace Antiphon.SessionRunner.Contracts;

        public sealed class CodexLaunchDto { }
        public static class HerdrProblemTypes { public const string Refused = "r"; }
        """;

    private static readonly Lazy<MetadataReference[]> Backends = new(() =>
    [
        AnalyzerRun.Library("Antiphon.SessionRunner.Codex", ("src/Antiphon.SessionRunner.Codex/Codex.cs", Codex)),
        AnalyzerRun.Library("Antiphon.SessionRunner.Herdr", ("src/Antiphon.SessionRunner.Herdr/Herdr.cs", Herdr)),
        AnalyzerRun.Library("Antiphon.SessionRunner.Contracts", ("src/Antiphon.SessionRunner.Contracts/Contracts.cs", Contracts)),
    ]);

    private static Task<string[]> Reported(string assembly, params (string Path, string Source)[] files) =>
        AnalyzerRun.Reported(new RunnerBoundaryAnalyzer(), assembly, [.. AnalyzerRun.Framework, .. Backends.Value], files);

    // The two allow-listed runner files, each naming its rows, so no row is stale.
    private static readonly (string Path, string Source)[] Listed =
    [
        ("src/Antiphon.SessionRunner/SessionRunnerRuntime.cs", """
            namespace Antiphon.SessionRunner;
            public sealed class SessionRunnerRuntime
            {
                public SessionRunnerRuntime(HerdrClient? herdr, CodexCliVersionProbe? codexCliProbe) { }
                internal CodexCliVersionProbe? CodexCliProbe { get; set; }
            }
            """),
        ("src/Antiphon.SessionRunner/PhoneHomeSettings.cs", """
            namespace Antiphon.SessionRunner;
            public sealed class PhoneHomeSettings { public CodexQuotaProbeSettings CodexQuota { get; set; } = new(); }
            """),
    ];

    private static Task<string[]> InRunner(params (string Path, string Source)[] files) =>
        Reported(RunnerBoundaryAnalyzer.RunnerAssembly, [.. Listed, .. files]);

    [Test]
    public async Task A_codex_or_herdr_type_named_outside_the_allow_list_is_reported()
    {
        (await InRunner(("src/Antiphon.SessionRunner/RunnerSessions.cs", """
            namespace Antiphon.SessionRunner;
            sealed class RunnerSessions
            {
                void Run()
                {
                    CodexTranscriptTailer.Tail();
                    var alive = HerdrPaneProbe.Alive();
                    CodexCliVersionProbe? probe = null;
                }
            }
            """))).ShouldBe(
        [
            "ANT1023 CodexTranscriptTailer is named in src/Antiphon.SessionRunner/RunnerSessions.cs; runner code reaches Codex through ICodexRunnerBackend, ICodexQuotaProbe or ICodexPhoneHomeSettings",
            "ANT1025 HerdrPaneProbe is named in src/Antiphon.SessionRunner/RunnerSessions.cs; runner code reaches Herdr through IHerdrRunnerBackend and its ports",
            "ANT1023 CodexCliVersionProbe is named in src/Antiphon.SessionRunner/RunnerSessions.cs; runner code reaches Codex through ICodexRunnerBackend, ICodexQuotaProbe or ICodexPhoneHomeSettings",
        ]);
    }

    [Test]
    public async Task Ports_contracts_comments_strings_same_named_members_and_other_assemblies_types_are_not_reported()
    {
        (await InRunner(("src/Antiphon.SessionRunner/Widget.cs", """
            using Antiphon.SessionRunner.Contracts;
            namespace Antiphon.SessionRunner;
            sealed class Widget
            {
                // CodexTranscriptTailer and HerdrClient are named here only in a comment.
                const string Text = "CodexTranscriptTailer HerdrPaneProbe";
                ICodexRunnerBackend? codex; ICodexQuotaProbe? quota; ICodexPhoneHomeSettings? settings;
                IHerdrRunnerBackend? herdr; IHerdrRunnerSessionState? state;
                CodexLaunchDto? dto; string problem = HerdrProblemTypes.Refused;
                RolloutReader? reader;
                int HerdrClient => 1;
                int Read() => HerdrClient;
            }
            """))).ShouldBeEmpty();
    }

    [Test]
    public async Task An_alias_is_seen_through()
    {
        (await InRunner(("src/Antiphon.SessionRunner/Aliased.cs", """
            using Tailer = Antiphon.SessionRunner.CodexTranscriptTailer;
            namespace Antiphon.SessionRunner;
            sealed class Aliased { void Run() => Tailer.Tail(); }
            """))).ShouldBe(
        [
            "ANT1023 CodexTranscriptTailer is named in src/Antiphon.SessionRunner/Aliased.cs; runner code reaches Codex through ICodexRunnerBackend, ICodexQuotaProbe or ICodexPhoneHomeSettings",
            "ANT1023 CodexTranscriptTailer is named in src/Antiphon.SessionRunner/Aliased.cs; runner code reaches Codex through ICodexRunnerBackend, ICodexQuotaProbe or ICodexPhoneHomeSettings",
        ]);
    }

    [Test]
    public async Task A_row_whose_file_no_longer_names_its_type_is_stale()
    {
        (await Reported(RunnerBoundaryAnalyzer.RunnerAssembly,
            ("src/Antiphon.SessionRunner/SessionRunnerRuntime.cs", """
                namespace Antiphon.SessionRunner;
                public sealed class SessionRunnerRuntime { public SessionRunnerRuntime(IHerdrRunnerBackend? herdr, ICodexRunnerBackend? codex) { } }
                """),
            Listed[1])).ShouldBe(
        [
            "ANT1024 src/Antiphon.SessionRunner/SessionRunnerRuntime.cs no longer names CodexCliVersionProbe; delete its row from RunnerBoundaryAnalyzer.CodexAllowed",
            "ANT1026 src/Antiphon.SessionRunner/SessionRunnerRuntime.cs no longer names HerdrClient; delete its row from RunnerBoundaryAnalyzer.HerdrAllowed",
        ]);
    }

    [Test]
    public async Task The_abstractions_are_checked_and_a_backend_assembly_is_not()
    {
        const string Probe = """
            namespace Antiphon.SessionRunner;
            sealed class Probe { bool Alive() => HerdrPaneProbe.Alive(); }
            """;
        (await Reported(RunnerBoundaryAnalyzer.AbstractionsAssembly, ("src/Antiphon.SessionRunner.Abstractions/Probe.cs", Probe))).ShouldBe(
        [
            "ANT1025 HerdrPaneProbe is named in src/Antiphon.SessionRunner.Abstractions/Probe.cs; runner code reaches Herdr through IHerdrRunnerBackend and its ports",
        ]);
        (await Reported("Antiphon.SessionRunner.Herdr.Extra", ("src/Antiphon.SessionRunner.Herdr/Probe.cs", Probe))).ShouldBeEmpty();
    }

    [Test]
    public async Task Runner_code_holds_no_codex_type_and_no_codex_herdr_or_a2a_file()
    {
        (await InRunner(
            ("src/Antiphon.SessionRunner/CodexAuthProbe.cs", "namespace Antiphon.SessionRunner; sealed class AuthProbe { }"),
            ("src/Antiphon.SessionRunner/ICodexThing.cs", "namespace Antiphon.SessionRunner; interface IThing { }"),
            ("src/Antiphon.SessionRunner/HerdrPanes.cs", "namespace Antiphon.SessionRunner; sealed class Panes { }"),
            ("src/Antiphon.SessionRunner/A2A/RunnerA2ARegistration.cs", "namespace Antiphon.SessionRunner; sealed class Registration { }"),
            ("src/Antiphon.SessionRunner/RunnerCodexThing.cs", """
                namespace Antiphon.SessionRunner;
                sealed class CodexHelper { enum CodexKind { A } }
                interface ICodexQuotaProbeExtra { }
                sealed class RunnerCodexThing { }
                """),
            ("src/Antiphon.SessionRunner/Nested/A2A.cs", "namespace Antiphon.SessionRunner; sealed class Nested { }"))).ShouldBe(
        [
            "ANT1027 this file in src/Antiphon.SessionRunner/A2A/RunnerA2ARegistration.cs; Codex code belongs in src/Antiphon.SessionRunner.Codex and Herdr code in src/Antiphon.SessionRunner.Herdr",
            "ANT1027 this file in src/Antiphon.SessionRunner/CodexAuthProbe.cs; Codex code belongs in src/Antiphon.SessionRunner.Codex and Herdr code in src/Antiphon.SessionRunner.Herdr",
            "ANT1027 this file in src/Antiphon.SessionRunner/HerdrPanes.cs; Codex code belongs in src/Antiphon.SessionRunner.Codex and Herdr code in src/Antiphon.SessionRunner.Herdr",
            "ANT1027 this file in src/Antiphon.SessionRunner/ICodexThing.cs; Codex code belongs in src/Antiphon.SessionRunner.Codex and Herdr code in src/Antiphon.SessionRunner.Herdr",
            "ANT1027 type CodexHelper in src/Antiphon.SessionRunner/RunnerCodexThing.cs; Codex code belongs in src/Antiphon.SessionRunner.Codex and Herdr code in src/Antiphon.SessionRunner.Herdr",
            "ANT1027 type CodexKind in src/Antiphon.SessionRunner/RunnerCodexThing.cs; Codex code belongs in src/Antiphon.SessionRunner.Codex and Herdr code in src/Antiphon.SessionRunner.Herdr",
            "ANT1027 type ICodexQuotaProbeExtra in src/Antiphon.SessionRunner/RunnerCodexThing.cs; Codex code belongs in src/Antiphon.SessionRunner.Codex and Herdr code in src/Antiphon.SessionRunner.Herdr",
        ]);
    }

    [Test]
    public void The_allow_lists_name_runner_files_and_backend_types()
    {
        foreach (var (group, path, name) in RunnerBoundaryAnalyzer.CodexAllowed.Concat(RunnerBoundaryAnalyzer.HerdrAllowed))
        {
            group.ShouldMatch("^R[0-9]+$");
            RunnerBoundaryAnalyzer.RunnerPath(path).ShouldBe(path);
            RunnerBoundaryAnalyzer.IsBackendFile(path).ShouldBeFalse();
            (name.StartsWith("Codex", StringComparison.Ordinal) || name.StartsWith("Herdr", StringComparison.Ordinal)).ShouldBeTrue(name);
        }
    }
}
