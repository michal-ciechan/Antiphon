using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// A class the impact selection books to a project whose discovery does not hold it: only a class that exists in text
/// alone, or one the pinned policy keeps outside the rc, may be let through.
/// </summary>
[Category("Unit")]
public sealed class RcImpactSelectedClassTests
{
    private const string Main = "tests/Antiphon.Tests", Other = "tests/Other.Tests";
    private const string Tested = "public class LostTests { [Test] public void Runs() { } }";

    private static Dictionary<string, string> Sources(params (string Path, string Text)[] files)
    {
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Main + "/Antiphon.Tests.csproj"] = "<Project />",
            [Other + "/Other.Tests.csproj"] = "<Project />",
        };
        foreach (var (path, text) in files) inputs[path] = text;
        return inputs;
    }

    private static void Refused(string label, params (string Path, string Text)[] files) =>
        Should.Throw<NightlyRefusal>(() => RcImpactSelectedClass.Owners(Sources(files), Main, "LostTests"), label)
            .Message.ShouldBe("impact-selected-class: declared in the booked project, compiled into it or under no project", label);

    [Test]
    public void Text_that_only_names_the_class_owes_nothing()
    {
        RcImpactSelectedClass.Owners(Sources(
            (Main + "/Raw.cs", "class A { const string S = \"\"\"\n    " + Tested + "\n    \"\"\"; }"),
            (Main + "/Verbatim.cs", "class B { const string S = @\"\n" + Tested + "\n\"; }"),
            (Main + "/Comment.cs", "/*\n" + Tested + "\n*/ class C { }"),
            (Main + "/Use.cs", "class D { LostTests? X; }")), Main, "LostTests").ShouldBeEmpty();
    }

    [Test]
    public void A_class_the_project_itself_declares_stays_refused()
    {
        Refused("plain", (Main + "/Lost.cs", Tested));
        Refused("empty", (Main + "/Lost.cs", "public class LostTests { }"));
        Refused("nested", (Main + "/Lost.cs", "class Outer { class Inner { " + Tested + " } }"));
        Refused("conditional", (Main + "/Lost.cs", "#if NEVER\n" + Tested + "\n#endif\n"));
        Refused("record", (Main + "/Lost.cs", "public record LostTests;"));
        Refused("beside-text", (Main + "/Text.cs", "class A { const string S = \"class LostTests\"; }"), (Main + "/Lost.cs", Tested));
    }

    [Test]
    public void A_class_declared_twice_stays_refused()
    {
        Refused("own-and-other", (Other + "/Lost.cs", Tested), (Main + "/Lost.cs", Tested));
        Refused("own-twice", (Main + "/One.cs", Tested), (Main + "/Two.cs", "partial class LostTests { }"));
        RcImpactSelectedClass.Owners(Sources((Other + "/Lost.cs", Tested), ("tests/Third.Tests/Third.Tests.csproj", "<Project />"),
            ("tests/Third.Tests/Lost.cs", Tested)), Main, "LostTests").ShouldBe([Other, "tests/Third.Tests"], "every owner owes it");
    }

    [Test]
    public void A_declaration_under_no_project_stays_refused() => Refused("shared", ("tests/Shared/Lost.cs", Tested));

    [Test]
    public void A_linked_declaration_stays_refused_when_it_may_hold_a_test()
    {
        foreach (var include in new[] { "../Other.Tests/Lost.cs", @"..\Other.Tests\Lost.cs", "../Other.Tests/**/*.cs", "$(OtherTests)/Lost.cs", "A.cs;../Other.Tests/Lost.cs" })
        {
            var link = (Main + "/Antiphon.Tests.csproj", $"<Project><ItemGroup><Compile Include=\"{include}\" /></ItemGroup></Project>");
            Refused(include, link, (Other + "/Lost.cs", Tested));
            Refused(include + " inherited", link, (Other + "/Lost.cs", "public class LostTests : Cases { }"));
            Refused(include + " attributed", link, (Other + "/Lost.cs", "[InheritsTests] public class LostTests { }"));
            RcImpactSelectedClass.Owners(Sources(link, (Other + "/Lost.cs", "public partial class LostTests { static void Build() { } }")),
                Main, "LostTests").ShouldBe([Other], include + " builder");
        }
    }

    [Test]
    public void Only_a_project_the_pinned_policy_lists_as_a_child_with_a_reason_is_outside_the_rc()
    {
        static ExecutionPolicy Policy(params PolicyProjectDisposition[] rows) => new() { ProjectDispositions = rows };
        static PolicyProjectDisposition Row(string role, string reason) => new() { Project = Other + "/Other.Tests.csproj", Role = role, Reason = reason };
        void Refuse(string label, ExecutionPolicy policy) =>
            Should.Throw<NightlyRefusal>(() => RcImpactSelectedClass.OutsideReason(policy, Other), label).Message.ShouldBe("impact-selected-class: no child row with a reason keeps the declaring project out of the rc", label);

        RcImpactSelectedClass.OutsideReason(Policy(Row("child", "Live lane only.")), Other).ShouldBe("Live lane only.");
        Refuse("no-list", new ExecutionPolicy());
        Refuse("missing", Policy(new PolicyProjectDisposition { Project = "tests/Third.Tests/Third.Tests.csproj", Role = "child", Reason = "Other." }));
        Refuse("primary", Policy(Row("primary", "A suite.")));
        Refuse("no-reason", Policy(Row("child", " ")));
        Refuse("listed-twice", Policy(Row("child", "One."), Row("primary", "Two.")));
    }
}
