using Antiphon.Server.Application.Services;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>GitHub #289: the avatar's default alias (initials of the display name or login) and which aliases a person may choose.</summary>
[Category("Unit")]
public sealed class PersonAvatarsTests
{
    [Test]
    [Arguments("Michal Ciechan", "mciechan", "MC")]
    [Arguments("Jean Paul Lemaire", "jpl", "JPL")]
    [Arguments("Ann Marie Van Der Berg", "amvdb", "AMV")]
    [Arguments(null, "svc-bot-reviewer", "SBR")]
    [Arguments(null, "renovate[bot]", "RE")]
    [Arguments(null, "@alice", "AL")]
    [Arguments("  ", "bob", "BO")]
    [Arguments(null, "x", "X")]
    [Arguments(null, "first.last", "FL")]
    public async Task GH289_the_default_alias_is_initials_of_the_display_name_or_login(string? displayName, string login, string alias)
    {
        PersonAvatars.DefaultAlias(displayName, login).ShouldBe(alias);
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("MC", true)]
    [Arguments("JPL", true)]
    [Arguments("🤖", true)]
    [Arguments("ABCD", false)]
    [Arguments("A B", false)]
    [Arguments("", false)]
    public async Task GH289_an_alias_is_one_to_three_characters_without_spaces(string alias, bool valid)
    {
        PersonAvatars.ValidAlias(alias).ShouldBe(valid);
        await Task.CompletedTask;
    }

    [Test]
    public async Task GH289_the_icon_keys_are_unique_lower_case_and_short_enough_to_store()
    {
        PersonAvatars.Icons.Distinct().Count().ShouldBe(PersonAvatars.Icons.Count);
        PersonAvatars.Icons.ShouldAllBe(k => k == k.ToLowerInvariant() && k.Length <= 40);
        await Task.CompletedTask;
    }
}
