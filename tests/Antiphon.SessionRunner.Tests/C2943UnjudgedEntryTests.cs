using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>The rule of the search in a workspace slot for an entry it cannot tell apart. Windows never lists one, so no folder here.</summary>
[Category("Unit")]
public sealed class C2943UnjudgedEntryTests
{
    [Test]
    [Arguments("a", -1, true, "holds a, whose kind is unknown")]
    [Arguments("a", -1, false, "holds a, whose kind is unknown")]
    [Arguments("a\uFFFD", 0x10, true, "holds a name that is not valid UTF-8")]
    [Arguments("a\uFFFD", -1, true, "holds a name that is not valid UTF-8")]
    [Arguments("a\uFFFD", 0x10, false, null)]
    [Arguments("a", 0x410, true, null)]
    [Arguments("a", 0x10, false, null)]
    public void C2943_An_entry_that_cannot_be_told_apart_is_never_passed_over(string name, int attributes, bool linux, string? why) =>
        WorkspaceSlotNestedRepositories.UnjudgedEntry(name, (FileAttributes)attributes, linux).ShouldBe(why);
}
