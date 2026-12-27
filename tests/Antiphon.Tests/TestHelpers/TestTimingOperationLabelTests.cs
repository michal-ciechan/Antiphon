using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// CARD-1620: the recorder kept only a fixed operation vocabulary, so every label a call site
// passed outside it (shape-git, card1619-*, c1653-*, seed, prepare, ...) was written as
// "omitted" and a slow span could not be attributed. Each literal a test passes to
// BeginPhase/BeginFixturePhase is in the vocabulary (ANT1035) and every vocabulary label survives
// into the complete record; any other text stays "omitted" so no command line, path or secret
// becomes a label.
[Category("Unit")]
public sealed class TestTimingOperationLabelTests
{
    [Test]
    public void C1620_EveryVocabularyLabelIsKept()
    {
        // The compiler keeps every call-site literal in the vocabulary (TestTimingLabelAnalyzer, ANT1035); the recorder
        // must keep every vocabulary label in turn.
        var labels = TestTimingSession.OperationVocabulary.Split('|', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
        labels.ShouldContain("shape-git");
        labels.ShouldContain("clone");
        var kept = Record(labels);
        var dropped = labels.Where((label, index) => kept[index] != label).ToArray();
        dropped.ShouldBeEmpty("operation labels written as omitted: " + string.Join(", ", dropped));
    }

    [Test]
    public void C1620_UnlistedOperationTextStaysOmitted()
    {
        string[] free =
        [
            "git status --porcelain", "Password=secret", "sk-probe-should-not-leak", "/tmp/repo",
            "SHAPE-GIT", "shape-git ", "shape-git-extra", "",
        ];
        Record(free).ShouldAllBe(label => label == "omitted", "free-text-operation-omitted");
    }

    private static string[] Record(IReadOnlyCollection<string> operations)
    {
        var root = C1514Support.FreshRoot();
        try
        {
            using var session = C1514Support.Open(root);
            session.BeginCase("case-a", "TimingProbe", "Labels", [], 0);
            var at = 1;
            foreach (var operation in operations)
            {
                var id = session.OpenAt("case-a", TestPhaseKind.OurCode, operation, C1514Support.Ms(at), null);
                session.CloseAt(id, C1514Support.Ms(at + 1));
                at += 2;
            }

            session.EndCase("case-a", "Passed", C1514Support.Ms(at));
            var row = C1514Support.Complete(session.ShardPath!, "case-a");
            var recorded = row.GetProperty("phases").EnumerateArray()
                .Select(phase => phase.GetProperty("operation").GetString() ?? "")
                .ToArray();
            recorded.Length.ShouldBe(operations.Count, "one-span-per-operation");
            return recorded;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
