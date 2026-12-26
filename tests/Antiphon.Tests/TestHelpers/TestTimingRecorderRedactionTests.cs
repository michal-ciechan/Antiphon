using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// The timing journal with the server's DiagnosticsRedactor installed (TestTimingRedactor, a module initializer of this
/// assembly). The other recorder cases are in Antiphon.TestHarness.Tests, which builds no server project.
/// </summary>
[Category("Unit")]
public sealed class TestTimingRecorderRedactionTests
{
    [Test]
    public void C1514T_SecretsAndBounds()
    {
        var root = C1514Support.FreshRoot();
        using var session = C1514Support.Open(root);
        var bomb = new ThrowingToString();
        var described = TestTiming.DescribeArgument(bomb);
        described.ShouldBe(nameof(ThrowingToString));
        var uri = TestTiming.DescribeArgument(new Uri("https://user:Password=secret@example.invalid/sk-probe-should-not-leak"));
        uri.ShouldBe("Uri");
        TestTiming.NormalizeFreeText("sk-probe-should-not-leak").ShouldBe("omitted");
        TestTiming.NormalizeFreeText("Password=secret").ShouldBe("omitted");
        session.BeginCase("case-a", "TimingProbe", "Secrets", [described, uri], 0);
        for (var i = 0; i < TestTiming.SpanCap; i++)
        {
            var id = session.OpenAt("case-a", TestPhaseKind.DbCreate, "span", C1514Support.Ms(i), null);
            session.CloseAt(id, C1514Support.Ms(i));
        }

        var dropped = session.OpenAt("case-a", TestPhaseKind.DbCreate, "Password=secret", C1514Support.Ms(1), null);
        dropped.ShouldBe(0, "span-budget-recorded");
        session.EndCase("case-a", "Passed", C1514Support.Ms(TestTiming.SpanCap + 1));
        var row = C1514Support.Complete(session.ShardPath!, "case-a");
        row.GetProperty("droppedPhaseCount").GetInt32().ShouldBe(1, "span-budget-recorded");
        var bytes = C1514Support.ReadLiveText(session.ShardPath!);
        bytes.ShouldNotContain("sk-probe-should-not-leak", Case.Sensitive, "secret-canaries-absent");
        bytes.ShouldNotContain("Password=", Case.Sensitive, "secret-canaries-absent");
        bytes.ShouldNotContain("CANARY-tostring", Case.Sensitive, "secret-canaries-absent");
        bytes.ShouldContain(nameof(ThrowingToString), Case.Sensitive, "secret-canaries-absent");
    }

    private sealed class ThrowingToString
    {
        public override string ToString() => throw new InvalidOperationException("CANARY-tostring");
    }
}
