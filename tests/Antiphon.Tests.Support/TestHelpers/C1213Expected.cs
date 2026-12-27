using Antiphon.Server.Application.Services;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// CARD-1213: what a shipped bundle looks like inside a composition when it holds the first
/// placeholder: the fragment's header and text replace it.
/// </summary>
internal static class C1213Expected
{
    public const string Placeholder = "{{GIT-COMMON}}";

    public static string FirstUse(string bundleText) =>
        bundleText.Contains(Placeholder, StringComparison.Ordinal)
            ? bundleText.Replace(Placeholder, InstructionFragments.Get(InstructionFragments.GitCommon).Render(), StringComparison.Ordinal)
            : bundleText;
}
