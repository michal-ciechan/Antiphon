namespace Antiphon.Tests.TestHelpers;

/// <summary>Sentences that every delegate brief must carry. The brief tests and the dispatch recovery tests compare with them.</summary>
internal static class DelegateBriefText
{
    // CARD-1213 review dd8ce0cf F1: the self-contained branch protections a runner brief carries.
    internal const string BranchProtections =
        "never rebase, amend or reset a pushed commit, and never force-push; landing rebases onto the target itself";
}
