using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// CARD-2280: <c>kind: regex</c> over the raw added lines of a diff. The S1 witness returns no findings;
/// the matcher lands in the next slice.
/// </summary>
public static class ReviewRegexChecks
{
    public const string Step = "RegexChecks";
    public const string Group = "regex-checks";

    public static ReviewerOutput Evaluate(string diff, IReadOnlyList<ReviewCheck> checks)
    {
        _ = diff;
        _ = checks;
        return new([], [], null, []);
    }
}
