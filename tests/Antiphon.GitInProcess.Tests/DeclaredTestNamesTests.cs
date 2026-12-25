using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-2730. One inline file, every written form of a <c>Test</c> attribute.
/// A comment, a string and an inactive <c>#if</c> are not tests.
/// </summary>
[Category("Unit")]
public sealed class DeclaredTestNamesTests
{
    private const string Source = """
        using Alias = TUnit.Core.Test;
        using AliasAttribute = NUnit.Framework.TestAttribute;
        using NotAnAlias = TUnit.Core.Timeout;

        public class Forms
        {
            [Test]
            public void Bare()
            {
                const string sample = "[Test] public void InString() {}";
            }

            [Timeout(1), Test]
            public void SharedList() {}

            [TUnit
                .Core
                .Test]
            public void SplitOverLines() {}

            [TUnit.Core.Test]
            public void FullName() {}

            [global::TUnit.Core.Test]
            public void GlobalName() {}

            [Alias]
            public void Alias() {}

            [AliasAttribute]
            public void AliasAttribute() {}

            [NotAnAlias]
            public void NotAnAlias() {}

            [TestCase]
            public void TestCase() {}

            // [Test]
            // public void InComment() {}
        }

        public partial class PartialHost
        {
            [Test]
            public void PartialOne() {}
        }

        public partial class PartialHost
        {
            [Test]
            public void PartialTwo() {}
        }

        public class Outer
        {
            public class Inner
            {
                [Test]
                public void Nested() {}
            }
        }

        #if false
        public class Hidden
        {
            [Test]
            public void Inactive() {}
        }
        #endif
        """;

    [Test]
    public void Inline_forms_count_full_names_global_and_aliases()
    {
        var path = Path.Combine(Path.GetTempPath(), "declared-test-names-" + Guid.NewGuid().ToString("N") + ".cs");
        try
        {
            File.WriteAllText(path, Source);
            DeclaredTestNames.From([path]).ShouldBe(
            [
                "Alias",
                "AliasAttribute",
                "Bare",
                "FullName",
                "GlobalName",
                "Nested",
                "PartialOne",
                "PartialTwo",
                "SharedList",
                "SplitOverLines",
            ]);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
