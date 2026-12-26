using System.Collections.Immutable;
using Antiphon.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1018/ANT1019 (<see cref="BuildSlotClientClockAnalyzer"/>, CARD-2072) on small compilations: a stub BuildSlotClient with the
/// real constructor's parameters. The construction shapes are the ones BuildSlotClientClockGuardTests mapped by syntax.
/// </summary>
[Category("Unit")]
public sealed class BuildSlotClientClockAnalyzerTests
{
    private const string Client = """
        namespace Antiphon.Checkpoints
        {
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            public sealed class BuildSlotClient
            {
                public BuildSlotClient(object handler, string endpoint, TimeSpan? grace = null,
                    TimeSpan? wait = null, Func<DateTimeOffset>? clock = null,
                    Func<TimeSpan, CancellationToken, Task>? delay = null, Action<string>? log = null,
                    int? pid = null, string? processStartUtc = null, object? holders = null,
                    string? sensitiveToken = null, Func<TimeSpan, CancellationToken, Task>? renewalDelay = null,
                    TimeProvider? timeProvider = null, (string? TaskId, string? SessionId)? owner = null, bool guessedAddress = false) { }
            }
        }

        """;

    private const string Prelude = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Antiphon.Checkpoints;
        using Slot = Antiphon.Checkpoints.BuildSlotClient;

        public sealed class OtherClient
        {
            public OtherClient(object handler, string endpoint, TimeSpan? wait = null, Func<DateTimeOffset>? clock = null) { }
        }

        public sealed class Fixture
        {
            public async Task Run(object handler, string endpoint, TimeSpan grace, TimeSpan wait, TimeSpan w,
                Func<TimeSpan, CancellationToken, Task> d, Func<TimeSpan, CancellationToken, Task> Delay, TimeProvider time, DateTimeOffset start)
            {
                var now = DateTimeOffset.UtcNow;

        """;

    private const string Epilogue = """

                await Task.CompletedTask;
            }
        }
        """;

    private static readonly Lazy<MetadataReference[]> References = new(() =>
    {
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        string[] names = ["System.Private.CoreLib", "System.Runtime"];
        return names.Select(name => platform.First(path => Path.GetFileNameWithoutExtension(path) == name))
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray();
    });

    /// <summary>The diagnostics the rule reports, as "id line", for the files.</summary>
    private static async Task<string[]> Reported(params (string Path, string Source)[] files)
    {
        var trees = files.Select(file => CSharpSyntaxTree.ParseText(file.Source, new CSharpParseOptions(LanguageVersion.Preview),
            @"C:\repo\" + file.Path.Replace('/', '\\'))).ToArray();
        var compilation = CSharpCompilation.Create("Antiphon.Tests", trees, References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ShouldBeEmpty("the fixture compiles");
        var diagnostics = await compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new BuildSlotClientClockAnalyzer()))
            .GetAnalyzerDiagnosticsAsync();
        diagnostics.ShouldAllBe(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return diagnostics.OrderBy(diagnostic => diagnostic.Location.SourceTree?.FilePath).ThenBy(diagnostic => diagnostic.Location.SourceSpan.Start)
            .Select(diagnostic => diagnostic.Id + " " + (diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1)).ToArray();
    }

    private static Task<string[]> InTests(string statements) =>
        Reported(("tests/Antiphon.Checkpoints/BuildSlotClient.cs", Client), ("tests/Antiphon.Tests/Checkpoints/SlotCases.cs", Prelude + statements + Epilogue));

    private static readonly int First = Prelude.Split('\n').Length;

    [Test]
    public async Task The_pre_fix_c1616_construction_is_reported_and_the_fixed_one_is_not()
    {
        // Verbatim shapes from 23cdd65037 (CheckpointAdmissionContractTests.cs:425) and its fix 3d3876410e.
        (await InTests("""
                    var queued = new BuildSlotClient(handler,
                        endpoint, pid: 101, processStartUtc: "s",
                        wait: TimeSpan.FromSeconds(1), clock: () => now,
                        delay: (_, _) => { now += TimeSpan.FromSeconds(1); return Task.CompletedTask; });
                    var fixedOne = new BuildSlotClient(handler,
                        endpoint, pid: 101, processStartUtc: "s",
                        wait: TimeSpan.FromSeconds(1), timeProvider: time,
                        delay: (_, _) => Task.CompletedTask);
            """)).ShouldBe(["ANT1018 " + First]);
    }

    [Test]
    [Arguments("positional", """var c = new BuildSlotClient(handler, "u", grace, wait, () => now, Delay, pid: 1);""", true)]
    [Arguments("positional-delay-only", """var c = new BuildSlotClient(handler, "u", TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(2), null, (_, _) => Task.CompletedTask);""", true)]
    [Arguments("qualified", """var c = new Antiphon.Checkpoints.BuildSlotClient(handler, "u", wait: w, delay: d);""", true)]
    [Arguments("alias", """var c = new Slot(handler, "u", wait: w, delay: d);""", true)]
    [Arguments("target-typed", """BuildSlotClient c = new(handler, "u", wait: w, clock: () => now);""", true)]
    [Arguments("default-wait", """var c = new BuildSlotClient(handler, "u", grace: grace, clock: () => now, delay: d);""", false)]
    [Arguments("null-wait", """var c = new BuildSlotClient(handler, "u", wait: null, clock: () => now);""", false)]
    [Arguments("default-literal-clock", """var c = new BuildSlotClient(handler, "u", wait: w, clock: default, delay: null);""", false)]
    [Arguments("real-time", """var c = new BuildSlotClient(handler, "u", wait: TimeSpan.FromSeconds(1));""", false)]
    [Arguments("positional-provider", """var c = new BuildSlotClient(handler, "u", null, w, null, d, null, 1, "s", null, null, null, time);""", false)]
    [Arguments("other-type", """var c = new OtherClient(handler, "u", wait: w, clock: () => now);""", false)]
    public async Task Construction_shapes_bind_to_the_constructor(string name, string statement, bool reported)
    {
        (await InTests(statement)).ShouldBe(reported ? ["ANT1018 " + First] : [], name);
    }

    [Test]
    public async Task A_construction_outside_tests_is_not_checked()
    {
        (await Reported(("tests/Antiphon.Checkpoints/BuildSlotClient.cs", Client),
            ("tools/Antiphon.Checkpoints/Slots/Caller.cs", Prelude + """var c = new BuildSlotClient(handler, "u", wait: w, delay: d);""" + Epilogue)))
            .ShouldBeEmpty();
    }

    [Test]
    public async Task A_client_without_a_parameter_the_rule_reads_is_reported()
    {
        (await Reported(("tests/Antiphon.Checkpoints/BuildSlotClient.cs", Client.Replace("TimeProvider? timeProvider = null, ", "")),
            ("tests/Antiphon.Tests/Checkpoints/SlotCases.cs", "public sealed class Empty { }")))
            .ShouldBe(["ANT1019 7"]);
    }
}
