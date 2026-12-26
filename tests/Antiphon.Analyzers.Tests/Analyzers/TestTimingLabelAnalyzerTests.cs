using Antiphon.Analyzers;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1035 (<see cref="TestTimingLabelAnalyzer"/>, CARD-1620) with a stub recorder, compiled into the project (a linked
/// TestTiming.cs) and referenced as metadata (Antiphon.Tests.Support.Core). Replaces the call-site scan of
/// TestTimingOperationLabelTests.
/// </summary>
[Category("Unit")]
public sealed class TestTimingLabelAnalyzerTests
{
    private const string Recorder = """
        using System;
        namespace Antiphon.Tests.TestHelpers;
        public enum TestPhaseKind { OurCode, Fixture }
        public static class TestTiming
        {
            public static IDisposable BeginPhase(TestPhaseKind phase, string operation) => null!;
            public static IDisposable BeginFixturePhase(string fixtureId, TestPhaseKind phase, string operation) => null!;
        }
        public sealed class TestTimingSession
        {
            public const string OperationVocabulary = "clone|shape-git|"
                + "heartbeat and health barrier|";
            public IDisposable BeginPhase(TestPhaseKind phase, string operation) => null!;
            public IDisposable BeginFixturePhase(string fixtureId, TestPhaseKind phase, string operation) => null!;
        }
        """;

    private const string Calls = """
        using Antiphon.Tests.TestHelpers;
        static class Probe
        {
            const string Seed = "seed";
            static void Run(TestTimingSession session, string computed)
            {
                using var a = TestTiming.BeginPhase(TestPhaseKind.OurCode, "clone");
                using var b = TestTiming.BeginFixturePhase("fixture", TestPhaseKind.Fixture, "heartbeat and health barrier");
                using var c = session.BeginPhase(TestPhaseKind.OurCode, "shape-git");
                using var d = TestTiming.BeginPhase(TestPhaseKind.OurCode, "card9999-unlisted");
                using var e = session.BeginFixturePhase("fixture", TestPhaseKind.Fixture, Seed);
                using var f = TestTiming.BeginPhase(operation: "Clone", phase: TestPhaseKind.OurCode);
                using var g = TestTiming.BeginPhase(TestPhaseKind.OurCode, computed);
                using var h = Other.BeginPhase(TestPhaseKind.OurCode, "not-the-recorder");
            }
        }
        static class Other { public static System.IDisposable BeginPhase(TestPhaseKind phase, string operation) => null!; }
        """;

    private static readonly string[] Expected =
    [
        "ANT1035 \"card9999-unlisted\" is not in TestTimingSession.OperationVocabulary (tests/Shared/TestTiming.cs); add it there, or the recorder writes it as \"omitted\"",
        "ANT1035 \"seed\" is not in TestTimingSession.OperationVocabulary (tests/Shared/TestTiming.cs); add it there, or the recorder writes it as \"omitted\"",
        "ANT1035 \"Clone\" is not in TestTimingSession.OperationVocabulary (tests/Shared/TestTiming.cs); add it there, or the recorder writes it as \"omitted\"",
    ];

    [Test]
    public async Task A_constant_label_outside_a_linked_recorders_vocabulary_is_reported()
    {
        (await AnalyzerRun.Reported(new TestTimingLabelAnalyzer(), "Antiphon.Herdr.Tests", AnalyzerRun.Framework,
            [("tests/Shared/TestTiming.cs", Recorder), ("tests/Antiphon.Herdr.Tests/Probe.cs", Calls)])).ShouldBe(Expected);
    }

    [Test]
    public async Task A_constant_label_outside_a_referenced_recorders_vocabulary_is_reported()
    {
        var support = AnalyzerRun.Library("Antiphon.Tests.Support.Core", ("tests/Shared/TestTiming.cs", Recorder));
        (await AnalyzerRun.Reported(new TestTimingLabelAnalyzer(), "Antiphon.Tests", [.. AnalyzerRun.Framework, support],
            [("tests/Antiphon.Tests/Probe.cs", Calls)])).ShouldBe(Expected);
    }

    [Test]
    public void The_repository_vocabulary_is_read_from_the_recorders_constant()
    {
        var labels = TestTimingSession.OperationVocabulary.Split('|', StringSplitOptions.RemoveEmptyEntries);
        labels.ShouldContain("shape-git");
        labels.ShouldAllBe(label => label.Length > 0 && label.Trim() == label);
    }
}
