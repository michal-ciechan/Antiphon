namespace Antiphon.Tests.Review;

/// <summary>
/// The variables that ReviewLiveGitHubTests (Antiphon.Tests) runs on, and its name. The tests of the
/// <c>review-live-github</c> command compare what the command sets with them.
/// </summary>
internal static class ReviewLiveGitHubGate
{
    public const string TestClass = "ReviewLiveGitHubTests";
    public const string AppIdVariable = "ANTIPHON_LIVE_GITHUB_APP_ID";
    public const string InstallationVariable = "ANTIPHON_LIVE_GITHUB_INSTALLATION_ID";
    public const string KeyVariable = "ANTIPHON_LIVE_GITHUB_APP_KEY";
    public const string RepoVariable = "ANTIPHON_LIVE_GITHUB_REPO";
    public const string PrVariable = "ANTIPHON_LIVE_GITHUB_PR";
}
