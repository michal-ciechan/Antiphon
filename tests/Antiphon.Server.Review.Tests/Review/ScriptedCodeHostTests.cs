using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2211: the end-to-end fake host keys scripted PRs by number only, so a host shared by a test class refuses a
/// second <c>Open</c> of a number instead of silently replacing the first case's PR under a run still walking it.
/// </summary>
[Category("Unit")]
public class ScriptedCodeHostTests
{
    private static readonly string Base = new('a', 40);
    private static readonly string Head = new('b', 40);

    [Test]
    public void C2211_Open_refuses_a_number_already_opened_on_the_host()
    {
        var host = new ScriptedCodeHost { RefuseReusedNumbers = true };
        var first = host.Open(119, "Bump web to 7.1.287", "dana", Base, Head, [], "");

        var refused = Should.Throw<InvalidOperationException>(() =>
            host.Open(119, "Release the lease after the save", "dana", Base, new string('c', 40), [], ""));

        refused.Message.ShouldContain("PR 119");
        refused.Message.ShouldContain("Bump web to 7.1.287");
        host.Pr(119).ShouldBeSameAs(first);
        host.Pr(119).HeadSha.ShouldBe(Head);
    }

    [Test]
    public void C2211_A_host_without_the_guard_still_replaces_a_number()
    {
        var host = new ScriptedCodeHost();
        host.Open(7, "First", "dana", Base, Head, [], "");
        var second = host.Open(7, "Second", "dana", Base, Head, [], "");
        host.Pr(7).ShouldBeSameAs(second);
    }
}
