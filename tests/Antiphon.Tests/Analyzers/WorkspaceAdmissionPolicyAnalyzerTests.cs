using System.Collections.Immutable;
using Antiphon.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1005 and ANT1006 (<see cref="WorkspaceAdmissionPolicyAnalyzer"/>) on small compilations with the policy enum at its real
/// name. They replace WorkspaceAdmissionPolicyGuardTests.
/// </summary>
[Category("Unit")]
public sealed class WorkspaceAdmissionPolicyAnalyzerTests
{
    private const string Policy = """
        namespace Antiphon.Server.Application.Interfaces;

        public enum WorkspaceAdmissionWaitPolicy { Background, Interactive, Immediate }

        public interface IWorkspaceReservationJournal
        {
            bool TryAdmitConsumerAsync(string workspace, WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background);
        }
        """;

    private const string Journal = """
        using Antiphon.Server.Application.Interfaces;

        namespace Antiphon.Server.Infrastructure.Data;

        public sealed class WorkspaceReservationJournal : IWorkspaceReservationJournal
        {
            public bool TryAdmitConsumerAsync(string workspace, WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background)
            {
                var interactive = admissionWait == WorkspaceAdmissionWaitPolicy.Interactive;
                var budget = admissionWait switch { WorkspaceAdmissionWaitPolicy.Interactive => 1, _ => 0 };
                return interactive || budget > 0 || admissionWait is not WorkspaceAdmissionWaitPolicy.Interactive;
            }
        }
        """;

    private const string Endpoint = """
        using Antiphon.Server.Application.Interfaces;

        namespace Antiphon.Server.Api.Endpoints;

        public static class AgentEndpoints
        {
            public static bool Create(IWorkspaceReservationJournal journal) =>
                journal.TryAdmitConsumerAsync("w", admissionWait: WorkspaceAdmissionWaitPolicy.Interactive);
        }
        """;

    private static readonly MetadataReference[] Framework = [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)];

    private static async Task<string[]> Reported(string assembly, params (string Path, string Source)[] files)
    {
        var trees = files.Select(file => CSharpSyntaxTree.ParseText(file.Source, new CSharpParseOptions(LanguageVersion.Preview), @"C:\repo\" + file.Path));
        var compilation = CSharpCompilation.Create(assembly, trees, Framework, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty("the fixture compiles");
        var diagnostics = await compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new WorkspaceAdmissionPolicyAnalyzer()))
            .GetAnalyzerDiagnosticsAsync();
        diagnostics.ShouldAllBe(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return diagnostics.OrderBy(diagnostic => diagnostic.Location.SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Location.SourceSpan.Start)
            .Select(diagnostic => diagnostic.Id + " " + diagnostic.GetMessage()).ToArray();
    }

    private static Task<string[]> Server(params (string Path, string Source)[] files) => Reported("Antiphon.Server",
        [("server/Application/Interfaces/WorkspaceAdmissionWaitPolicy.cs", Policy),
            ("server/Infrastructure/Data/WorkspaceReservationJournal.cs", Journal),
            ("server/Api/Endpoints/AgentEndpoints.cs", Endpoint), .. files]);

    [Test]
    public async Task Handlers_select_interactive_and_reads_are_allowed_anywhere()
    {
        (await Server()).ShouldBeEmpty();
    }

    [Test]
    public async Task A_background_caller_selecting_interactive_is_reported()
    {
        (await Server(("server/Application/Services/LandWorker.cs", """
            using Antiphon.Server.Application.Interfaces;

            namespace Antiphon.Server.Application.Services;

            public sealed class LandWorker(IWorkspaceReservationJournal journal)
            {
                public bool Run() => journal.TryAdmitConsumerAsync("w", WorkspaceAdmissionWaitPolicy.Interactive);
                public WorkspaceAdmissionWaitPolicy Pick(bool fast) => fast ? WorkspaceAdmissionWaitPolicy.Interactive : default;
            }
            """))).ShouldBe([
            "ANT1005 WorkspaceAdmissionWaitPolicy.Interactive is selected in server/Application/Services/LandWorker.cs; only HTTP handlers (server/Api/Endpoints/) may select it",
            "ANT1005 WorkspaceAdmissionWaitPolicy.Interactive is selected in server/Application/Services/LandWorker.cs; only HTTP handlers (server/Api/Endpoints/) may select it",
        ]);
    }

    [Test]
    public async Task An_alias_or_using_static_is_seen_through()
    {
        // The source census this replaced banned both, because it could not follow them.
        var reported = await Server(("server/Application/Services/Cleanup.cs", """
            using Wait = Antiphon.Server.Application.Interfaces.WorkspaceAdmissionWaitPolicy;
            using static Antiphon.Server.Application.Interfaces.WorkspaceAdmissionWaitPolicy;

            namespace Antiphon.Server.Application.Services;

            public static class Cleanup
            {
                public static Wait Aliased() => Wait.Interactive;
                public static Wait Imported() => Interactive;
            }
            """));
        reported.Length.ShouldBe(2, string.Join("\n", reported));
        reported.ShouldAllBe(message => message.StartsWith("ANT1005 ", StringComparison.Ordinal));
    }

    [Test]
    public async Task An_entry_point_without_the_background_default_is_reported()
    {
        (await Server(("server/Application/Services/WorkspaceUseAdmission.cs", """
            using Antiphon.Server.Application.Interfaces;

            namespace Antiphon.Server.Application.Services;

            public sealed class WorkspaceUseAdmission
            {
                public bool AdmitWorkspaceAsync(string workspace, WorkspaceAdmissionWaitPolicy admissionWait) => true;
                public bool AcquireAsync(WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Immediate) => true;
                public bool MeasureAdmissionLock(WorkspaceAdmissionWaitPolicy admissionWait = default) => true;
                public bool Unrelated(WorkspaceAdmissionWaitPolicy admissionWait) => true;
            }
            """), ("server/Application/Services/AgentTaskReplyService.cs", """
            using Antiphon.Server.Application.Interfaces;

            namespace Antiphon.Server.Application.Services;

            // A helper that shares an entry point's name passes its caller's policy on; only the entry-point files are held.
            public sealed class AgentTaskReplyService
            {
                private static bool AdmitWorkspaceAsync(string task, WorkspaceAdmissionWaitPolicy admissionWait) => true;
            }
            """))).ShouldBe([
            "ANT1006 WorkspaceUseAdmission.AdmitWorkspaceAsync parameter admissionWait must default to WorkspaceAdmissionWaitPolicy.Background",
            "ANT1006 WorkspaceUseAdmission.AcquireAsync parameter admissionWait must default to WorkspaceAdmissionWaitPolicy.Background",
        ]);
    }

    [Test]
    public async Task A_test_project_is_not_checked()
    {
        (await Reported("Antiphon.Server.Settings.Tests",
            ("server/Application/Interfaces/WorkspaceAdmissionWaitPolicy.cs", Policy),
            ("tests/Antiphon.Server.Settings.Tests/Probe.cs", """
                using Antiphon.Server.Application.Interfaces;
                public static class Probe { public static WorkspaceAdmissionWaitPolicy Pick() => WorkspaceAdmissionWaitPolicy.Interactive; }
                """))).ShouldBeEmpty();
    }
}
